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
export type Snapshot =
  | { kind: 'loading' | 'guest' | 'expired' | 'signing-out' }
  | { kind: 'error'; error: unknown }
  | { kind: 'logout-error'; error: unknown }
  | { kind: 'active'; account: Account };

export type LogoutResult = 'completed' | 'failed';

export const maxRecheckIntervalMs = 60_000;

const expired = () => new IdentityError(401, 'session_invalid');
const pendingLogoutError = () =>
  new IdentityError(503, 'logout_revocation_pending');

function isAccessExpired(current: Access) {
  return !(Date.parse(current.expiresAt) > Date.now());
}

function tokenClaims(current: Access) {
  // Read opaque sub/sid claims only to detect account switches client-side and
  // avoid mixing profiles across accounts. The API validates every token.
  try {
    const segment = current.accessToken.split('.')[1];
    if (!segment) return null;
    const claims = JSON.parse(
      atob(segment.replace(/-/g, '+').replace(/_/g, '/')),
    ) as { sub?: unknown; sid?: unknown };
    const sid =
      typeof claims.sid === 'string' && claims.sid ? claims.sid : null;
    const sub =
      typeof claims.sub === 'string' && claims.sub ? claims.sub : null;
    return sid || sub ? { sid, sub } : null;
  } catch {
    return null;
  }
}

function sameSession(a: Access | null, b: Access | null) {
  const ca = a ? tokenClaims(a) : null;
  const cb = b ? tokenClaims(b) : null;
  if (!ca || !cb) return false;
  return ca.sid === cb.sid && ca.sub === cb.sub;
}

function isValidAccount(
  profile: Profile | null | undefined,
  workspaces: WorkspaceAccess | null | undefined,
): profile is Profile {
  return Boolean(
    profile &&
    typeof profile.id === 'string' &&
    profile.id &&
    typeof profile.email === 'string' &&
    typeof profile.displayName === 'string' &&
    workspaces &&
    Array.isArray(workspaces.allowedWorkspaces) &&
    Array.isArray(workspaces.adminPermissions) &&
    typeof workspaces.requiresAdminMfa === 'boolean',
  );
}

async function revokeCookie(api: IdentityApi) {
  try {
    // Only 204 (enforced by api.logout) or 401 confirms server-side revocation.
    await api.logout();
  } catch (error) {
    if (!(error instanceof IdentityError && error.status === 401)) throw error;
  }
}

export function createAccountSession(
  api: IdentityApi,
  lock: SessionLock,
  notifyChange: () => void = () => {},
  options?: { readonly recheckIntervalMs?: number },
) {
  const recheckIntervalMs = Math.min(
    maxRecheckIntervalMs,
    Math.max(1, options?.recheckIntervalMs ?? maxRecheckIntervalMs),
  );

  let access: Access | null = null;
  let generation = 0;
  let lifecycle = 0;
  let snapshot: Snapshot = { kind: 'loading' };
  let bootstrap: Promise<void> | undefined;
  let checking: Promise<void> | undefined;
  let renewal: Promise<Access> | undefined;
  let inFlightLogout: Promise<LogoutResult> | undefined;
  let periodicTimer: ReturnType<typeof setInterval> | undefined;
  let connected = false;
  let disposed = false;
  const listeners = new Set<() => void>();

  function publish(value: Snapshot) {
    snapshot = value;
    if (!disposed) for (const listener of listeners) listener();
  }

  function isCurrent(key: number, owner: number) {
    return !disposed && owner === lifecycle && key === generation;
  }

  function requireCurrent(key: number, owner: number) {
    if (!isCurrent(key, owner)) throw expired();
  }

  function invalidate() {
    generation++;
    access = null;
    renewal = undefined;
    bootstrap = undefined;
    checking = undefined;
  }

  function clear(kind: 'guest' | 'expired') {
    invalidate();
    publish({ kind });
  }

  function stopPeriodicTimer() {
    if (periodicTimer !== undefined) {
      clearInterval(periodicTimer);
      periodicTimer = undefined;
    }
  }

  function isVisible() {
    return globalThis.document?.visibilityState !== 'hidden';
  }

  function onFocusOrOnline() {
    if (!disposed) void recheck();
  }

  function onVisibilityChange() {
    if (!disposed && isVisible()) void recheck();
  }

  function attachLifecycle() {
    lifecycle++;
    disposed = false;
    if (snapshot.kind === 'signing-out' && !inFlightLogout) {
      publish({ kind: 'logout-error', error: pendingLogoutError() });
    }
    if (connected) return;
    connected = true;
    globalThis.addEventListener?.('focus', onFocusOrOnline);
    globalThis.addEventListener?.('online', onFocusOrOnline);
    globalThis.document?.addEventListener(
      'visibilitychange',
      onVisibilityChange,
    );
    const owner = lifecycle;
    periodicTimer = setInterval(() => {
      if (!disposed && owner === lifecycle && isVisible()) void recheck();
    }, recheckIntervalMs);
    if (typeof periodicTimer === 'object' && 'unref' in periodicTimer) {
      periodicTimer.unref();
    }
  }

  function dispose() {
    lifecycle++;
    disposed = true;
    invalidate();
    inFlightLogout = undefined;
    stopPeriodicTimer();
    listeners.clear();
    if (!connected) return;
    connected = false;
    globalThis.removeEventListener?.('focus', onFocusOrOnline);
    globalThis.removeEventListener?.('online', onFocusOrOnline);
    globalThis.document?.removeEventListener(
      'visibilitychange',
      onVisibilityChange,
    );
  }

  async function refresh(
    key: number,
    owner: number,
    previous: Access | null,
    allowAccountSwitch: boolean,
  ): Promise<Access> {
    requireCurrent(key, owner);
    if (renewal) return renewal;
    const pending = lock(async () => {
      requireCurrent(key, owner);
      const next = await api.refresh();
      requireCurrent(key, owner);
      if (!allowAccountSwitch && previous && !sameSession(previous, next)) {
        throw expired();
      }
      access = next;
      return next;
    }).catch((error: unknown) => {
      if (
        isCurrent(key, owner) &&
        error instanceof IdentityError &&
        error.status === 401
      ) {
        clear('expired');
      }
      throw error;
    });
    renewal = pending;
    const release = () => {
      if (renewal === pending) renewal = undefined;
    };
    void pending.then(release, release);
    return pending;
  }

  async function fetchAccountPair(
    key: number,
    owner: number,
    initialToken: Access | null,
    allowRefresh: boolean,
    allowAccountSwitch: boolean,
  ) {
    let token = initialToken;
    let canRefresh = allowRefresh;
    if (!token || (canRefresh && isAccessExpired(token))) {
      token = await refresh(key, owner, token, allowAccountSwitch);
      canRefresh = false;
    }
    requireCurrent(key, owner);
    let [profileResponse, workspacesResponse] = await Promise.all([
      api.protectedRequest('/api/auth/me', token.accessToken),
      api.protectedRequest('/api/auth/workspaces', token.accessToken),
    ]);
    requireCurrent(key, owner);
    if (
      (profileResponse.status === 401 || workspacesResponse.status === 401) &&
      canRefresh
    ) {
      token =
        access && access !== token
          ? access
          : await refresh(key, owner, token, allowAccountSwitch);
      requireCurrent(key, owner);
      [profileResponse, workspacesResponse] = await Promise.all([
        api.protectedRequest('/api/auth/me', token.accessToken),
        api.protectedRequest('/api/auth/workspaces', token.accessToken),
      ]);
      requireCurrent(key, owner);
    }
    if (profileResponse.status === 401)
      throw await accountResponse<Profile>(profileResponse);
    if (workspacesResponse.status === 401)
      throw await accountResponse<WorkspaceAccess>(workspacesResponse);
    const [profile, workspaces] = await Promise.all([
      accountResponse<Profile>(profileResponse),
      accountResponse<WorkspaceAccess>(workspacesResponse),
    ]);
    requireCurrent(key, owner);
    if (!isValidAccount(profile, workspaces)) {
      throw new IdentityError(502, 'response_invalid');
    }
    return { token, profile, workspaces };
  }

  function commitAccount(
    key: number,
    owner: number,
    previousAccess: Access | null,
    previousProfileId: string | null,
    token: Access,
    profile: Profile,
    workspaces: WorkspaceAccess,
  ) {
    requireCurrent(key, owner);
    const switched =
      (previousAccess !== null && !sameSession(previousAccess, token)) ||
      (previousProfileId !== null && previousProfileId !== profile.id);
    if (switched) {
      generation++;
    }
    const nextKey = generation;
    access = token;
    if (
      snapshot.kind !== 'active' ||
      switched ||
      JSON.stringify(snapshot.account.profile) !== JSON.stringify(profile) ||
      JSON.stringify(snapshot.account.workspaces) !== JSON.stringify(workspaces)
    ) {
      publish({
        kind: 'active',
        account: { key: nextKey, profile, workspaces },
      });
    }
  }

  async function restore() {
    if (disposed) return;
    if (bootstrap) return bootstrap;
    const owner = lifecycle;
    const hadAccess = access !== null;
    const previousAccess = access;
    const previousProfileId =
      snapshot.kind === 'active' ? snapshot.account.profile.id : null;
    const key = generation;
    if (!hadAccess) publish({ kind: 'loading' });
    const pending = (async () => {
      try {
        const { token, profile, workspaces } = await fetchAccountPair(
          key,
          owner,
          previousAccess,
          true,
          true,
        );
        commitAccount(
          key,
          owner,
          previousAccess,
          previousProfileId,
          token,
          profile,
          workspaces,
        );
      } catch (error) {
        if (!isCurrent(key, owner)) return;
        if (error instanceof IdentityError && error.status === 401) {
          clear(hadAccess ? 'expired' : 'guest');
        } else if (snapshot.kind !== 'active') {
          publish({ kind: 'error', error });
        }
      }
    })();
    bootstrap = pending;
    void pending.finally(() => {
      if (bootstrap === pending) bootstrap = undefined;
    });
    return pending;
  }

  async function recheck() {
    if (disposed || snapshot.kind !== 'active') return;
    if (checking) return checking;
    const owner = lifecycle;
    const key = generation;
    const previousAccess = access;
    const previousProfileId = snapshot.account.profile.id;
    const pending = (async () => {
      try {
        const { token, profile, workspaces } = await fetchAccountPair(
          key,
          owner,
          previousAccess,
          true,
          true,
        );
        commitAccount(
          key,
          owner,
          previousAccess,
          previousProfileId,
          token,
          profile,
          workspaces,
        );
      } catch (error) {
        if (!isCurrent(key, owner)) return;
        if (error instanceof IdentityError && error.status === 401) {
          clear('expired');
        }
        // Keep current active state on transient 5xx or network failures.
      }
    })();
    checking = pending;
    void pending.finally(() => {
      if (checking === pending) checking = undefined;
    });
    return pending;
  }

  async function request(key: number, path: string, init?: RequestInit) {
    const owner = lifecycle;
    requireCurrent(key, owner);
    init?.signal?.throwIfAborted();
    if (!access || snapshot.kind !== 'active') throw expired();
    const previous = access;
    let canRefresh = true;
    let current = previous;
    if (isAccessExpired(previous)) {
      current = await refresh(key, owner, previous, false);
      canRefresh = false;
    }
    requireCurrent(key, owner);
    init?.signal?.throwIfAborted();
    const response = await api.protectedRequest(
      path,
      current.accessToken,
      init,
    );
    requireCurrent(key, owner);
    if (response.status !== 401) return response;
    if (!canRefresh) {
      clear('expired');
      throw expired();
    }
    init?.signal?.throwIfAborted();
    const next =
      access && access !== current && sameSession(current, access)
        ? access
        : await refresh(key, owner, current, false);
    requireCurrent(key, owner);
    init?.signal?.throwIfAborted();
    const retry = await api.protectedRequest(path, next.accessToken, init);
    requireCurrent(key, owner);
    if (retry.status === 401) {
      clear('expired');
      throw expired();
    }
    return retry;
  }

  async function login(input: Parameters<IdentityApi['login']>[0]) {
    const owner = lifecycle;
    const issued = await lock(async () => {
      if (disposed || owner !== lifecycle) throw expired();
      return api.login(input);
    });
    if (disposed || owner !== lifecycle) throw expired();
    invalidate();
    const key = generation;
    access = issued;
    publish({ kind: 'loading' });
    notifyChange();
    try {
      const { token, profile, workspaces } = await fetchAccountPair(
        key,
        owner,
        issued,
        true,
        false,
      );
      commitAccount(key, owner, issued, null, token, profile, workspaces);
    } catch (error) {
      if (isCurrent(key, owner)) {
        if (error instanceof IdentityError && error.status === 401) {
          clear('expired');
        } else {
          publish({ kind: 'error', error });
        }
      }
      throw error;
    }
  }

  async function logout(): Promise<LogoutResult> {
    if (disposed) return 'failed';
    if (inFlightLogout) return inFlightLogout;
    const owner = lifecycle;
    invalidate();
    const key = generation;
    publish({ kind: 'signing-out' });
    const pending: Promise<LogoutResult> = lock(
      async (): Promise<LogoutResult> => {
        if (!isCurrent(key, owner)) return 'failed';
        await revokeCookie(api);
        if (!isCurrent(key, owner)) return 'failed';
        clear('guest');
        notifyChange();
        return 'completed';
      },
    ).catch((error: unknown) => {
      if (isCurrent(key, owner)) {
        publish({ kind: 'logout-error', error });
      }
      throw error;
    });
    inFlightLogout = pending;
    const release = () => {
      if (inFlightLogout === pending) inFlightLogout = undefined;
    };
    void pending.then(release, release);
    return pending;
  }

  async function otherTabChanged() {
    if (disposed) return;
    await recheck();
  }

  async function refreshWorkspaces(key: number) {
    const owner = lifecycle;
    const data = await accountResponse<WorkspaceAccess>(
      await request(key, '/api/auth/workspaces'),
    );
    requireCurrent(key, owner);
    if (
      snapshot.kind !== 'active' ||
      !Array.isArray(data?.allowedWorkspaces) ||
      !Array.isArray(data.adminPermissions) ||
      typeof data.requiresAdminMfa !== 'boolean'
    ) {
      return;
    }
    if (JSON.stringify(data) !== JSON.stringify(snapshot.account.workspaces)) {
      publish({
        kind: 'active',
        account: { ...snapshot.account, workspaces: data },
      });
    }
  }

  return {
    api,
    restore,
    recheck,
    request,
    login,
    logout,
    attachLifecycle,
    dispose,
    subscribe(listener: () => void) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    snapshot: () => snapshot,
    otherTabChanged,
    refreshWorkspaces,
  };
}

export type AccountSession = ReturnType<typeof createAccountSession>;
