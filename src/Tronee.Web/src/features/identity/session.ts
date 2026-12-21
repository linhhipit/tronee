import {
  accountResponse,
  IdentityError,
  type IdentityApi,
  type Profile,
  type WorkspaceAccess,
} from './identityApi.ts';
import type { SessionLock } from './sessionLock.ts';

type Access = Awaited<ReturnType<IdentityApi['refresh']>>;
export type Account = {
  readonly key: number;
  readonly profile: Profile;
  readonly workspaces: WorkspaceAccess;
};
type Snapshot =
  | { kind: 'loading' | 'guest' | 'expired' }
  | { kind: 'error'; error: unknown }
  | { kind: 'active'; account: Account };

const expired = () => new IdentityError(401, 'session_invalid');

function sessionId(access: Access) {
  // Use the server-issued session identifier only to prevent replay across
  // account changes. The API remains responsible for token validation.
  try {
    const segment = access.accessToken.split('.')[1];
    if (!segment) return null;
    const claims = JSON.parse(
      atob(segment.replace(/-/g, '+').replace(/_/g, '/')),
    ) as {
      sid?: unknown;
    };
    return typeof claims.sid === 'string' ? claims.sid : null;
  } catch {
    return null;
  }
}

export function createAccountSession(
  api: IdentityApi,
  lock: SessionLock,
  notifyChange: () => void = () => {},
  readChange: () => string | null = () => null,
) {
  let snapshot: Snapshot = { kind: 'loading' };
  let access: Access | null = null;
  let generation = 0;
  let cookieRevision = readChange();
  let bootstrap: Promise<void> | undefined;
  let renewal: Promise<Access> | undefined;
  const listeners = new Set<() => void>();

  function publish(value: Snapshot) {
    snapshot = value;
    for (const listener of listeners) listener();
  }

  function clear(kind: 'guest' | 'expired') {
    generation++;
    access = null;
    renewal = undefined;
    cookieRevision = readChange();
    publish({ kind });
  }

  function requireCurrent(key: number) {
    if (key !== generation) throw expired();
  }

  function requireCurrentCookie() {
    const revision = readChange();
    if (revision && revision !== cookieRevision) {
      clear('expired');
      throw expired();
    }
  }

  async function loadAccount(key: number, current: Access) {
    const [profile, workspaces] = await Promise.all([
      api
        .protectedRequest('/api/auth/me', current.accessToken)
        .then(accountResponse<Profile>),
      api
        .protectedRequest('/api/auth/workspaces', current.accessToken)
        .then(accountResponse<WorkspaceAccess>),
    ]);
    requireCurrent(key);
    requireCurrentCookie();
    if (
      !profile ||
      typeof profile.id !== 'string' ||
      !profile.id ||
      typeof profile.email !== 'string' ||
      typeof profile.displayName !== 'string' ||
      !workspaces ||
      !Array.isArray(workspaces.allowedWorkspaces) ||
      !Array.isArray(workspaces.adminPermissions) ||
      typeof workspaces.requiresAdminMfa !== 'boolean'
    ) {
      throw new IdentityError(502, 'response_invalid');
    }
    publish({ kind: 'active', account: { key, profile, workspaces } });
  }

  function restore() {
    if (bootstrap) return bootstrap;
    const key = generation;
    publish({ kind: 'loading' });
    const pending = (async () => {
      try {
        if (!access) {
          await lock(async () => {
            requireCurrent(key);
            const issued = await api.refresh();
            requireCurrent(key);
            access = issued;
            cookieRevision = readChange();
          });
        }
        requireCurrent(key);
        if (access) await loadAccount(key, access);
      } catch (error) {
        if (key !== generation) return;
        if (error instanceof IdentityError && error.status === 401)
          clear('guest');
        else publish({ kind: 'error', error });
      }
    })();
    bootstrap = pending;
    void pending.finally(() => {
      if (bootstrap === pending) bootstrap = undefined;
    });
    return pending;
  }

  function refresh(key: number, previous: Access) {
    if (renewal) return renewal;
    const pending = lock(async () => {
      requireCurrent(key);
      requireCurrentCookie();
      try {
        const next = await api.refresh();
        requireCurrent(key);
        const id = sessionId(previous);
        if (!id || id !== sessionId(next)) throw expired();
        access = next;
        return next;
      } catch (error) {
        if (
          key === generation &&
          error instanceof IdentityError &&
          error.status === 401
        )
          clear('expired');
        throw error;
      }
    });
    renewal = pending;
    const release = () => {
      if (renewal === pending) renewal = undefined;
    };
    void pending.then(release, release);
    return pending;
  }

  async function request(key: number, path: string, init?: RequestInit) {
    requireCurrent(key);
    init?.signal?.throwIfAborted();
    if (!access || snapshot.kind !== 'active') throw expired();
    requireCurrentCookie();
    const previous = access;
    const first =
      Date.parse(previous.expiresAt) <= Date.now()
        ? await refresh(key, previous)
        : previous;
    init?.signal?.throwIfAborted();
    requireCurrent(key);
    const response = await api.protectedRequest(path, first.accessToken, init);
    requireCurrent(key);
    requireCurrentCookie();
    if (response.status !== 401) return response;
    init?.signal?.throwIfAborted();
    const next =
      access !== first && access ? access : await refresh(key, first);
    requireCurrent(key);
    init?.signal?.throwIfAborted();
    const retry = await api.protectedRequest(path, next.accessToken, init);
    requireCurrent(key);
    requireCurrentCookie();
    if (retry.status === 401) {
      clear('expired');
      throw expired();
    }
    return retry;
  }

  return {
    api,
    restore,
    request,
    subscribe(listener: () => void) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    snapshot: () => snapshot,
    async login(input: Parameters<IdentityApi['login']>[0]) {
      const key = await lock(async () => {
        const issued = await api.login(input);
        const nextKey = ++generation;
        access = issued;
        renewal = undefined;
        notifyChange();
        cookieRevision = readChange();
        publish({ kind: 'loading' });
        return nextKey;
      });
      try {
        requireCurrent(key);
        if (access) await loadAccount(key, access);
      } catch (error) {
        if (key === generation) {
          if (error instanceof IdentityError && error.status === 401)
            clear('expired');
          else publish({ kind: 'error', error });
        }
        throw error;
      }
    },
    async logout() {
      const key = generation;
      await lock(async () => {
        requireCurrent(key);
        requireCurrentCookie();
        await api.logout();
        notifyChange();
        clear('guest');
      });
    },
    otherTabChanged() {
      const revision = readChange();
      if (
        snapshot.kind !== 'guest' &&
        (!revision || revision !== cookieRevision)
      )
        clear('expired');
    },
    async refreshWorkspaces(key: number) {
      const data = await accountResponse<WorkspaceAccess>(
        await request(key, '/api/auth/workspaces'),
      );
      requireCurrent(key);
      if (
        snapshot.kind !== 'active' ||
        !Array.isArray(data?.allowedWorkspaces) ||
        !Array.isArray(data.adminPermissions) ||
        typeof data.requiresAdminMfa !== 'boolean'
      )
        return;
      if (
        JSON.stringify(data) !== JSON.stringify(snapshot.account.workspaces)
      ) {
        publish({
          kind: 'active',
          account: { ...snapshot.account, workspaces: data },
        });
      }
    },
  };
}

export type AccountSession = ReturnType<typeof createAccountSession>;
