import {
  accountResponse,
  IdentityError,
  type IdentityApi,
  type Profile,
  type WorkspaceAccess,
} from './identityApi.ts';
import type { SessionLock } from './sessionLock.ts';
import {
  logoutIntent,
  sessionStorage,
  type LogoutIntent,
} from './sessionStorage.ts';

type Access = Awaited<ReturnType<IdentityApi['refresh']>>;
export type Account = {
  readonly key: number;
  readonly profile: Profile;
  readonly workspaces: WorkspaceAccess;
};
type Snapshot =
  | { kind: 'loading' | 'guest' | 'expired' | 'signing-out' }
  | { kind: 'error'; error: unknown }
  | { kind: 'logout-error'; error: unknown; persisted?: boolean }
  | { kind: 'active'; account: Account };

type Revocation = {
  readonly intent: LogoutIntent;
  persisted: boolean;
  confirmed: boolean;
  request?: Promise<void>;
};

const expired = () => new IdentityError(401, 'session_invalid');
const storageUnavailable = () =>
  new IdentityError(503, 'session_storage_unavailable');
const pendingError = () => new IdentityError(503, 'logout_revocation_pending');

function isAccessExpired(current: Access) {
  return !(Date.parse(current.expiresAt) > Date.now());
}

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

async function epochOf(access: Access) {
  // The API creates a fresh random sid for every login and keeps it on refresh.
  // Persist a domain-separated fingerprint, never the sid or either token.
  const sid = sessionId(access);
  if (!sid) throw new IdentityError(502, 'response_invalid');
  const input = new TextEncoder().encode('tronee:web:session-epoch:v1:' + sid);
  const hash = await crypto.subtle.digest('SHA-256', input);
  return Array.from(new Uint8Array(hash), (byte) =>
    byte.toString(16).padStart(2, '0'),
  ).join('');
}

async function revokeCookie(api: IdentityApi) {
  try {
    await api.logout();
  } catch (error) {
    if (!(error instanceof IdentityError && error.status === 401)) throw error;
  }
}

export function createAccountSession(
  api: IdentityApi,
  lock: SessionLock,
  notifyChange: () => void = () => {},
  storage = sessionStorage(),
) {
  let access: Access | null = null;
  let epoch: string | null = null;
  let generation = 0;
  let revocation: Revocation | null = null;
  let snapshot: Snapshot = { kind: 'loading' };
  let bootstrap: Promise<void> | undefined;
  let renewal: Promise<Access> | undefined;
  let timer: ReturnType<typeof setTimeout> | undefined;
  let retryAttempt = 0;
  let connected = false;
  let disposed = false;
  const listeners = new Set<() => void>();
  const windowEvents = ['pagehide', 'beforeunload', 'focus', 'online'];

  function publish(value: Snapshot) {
    snapshot = value;
    if (!disposed) for (const listener of listeners) listener();
  }

  function invalidate() {
    generation++;
    access = null;
    renewal = undefined;
    bootstrap = undefined;
  }

  function stopTimer() {
    if (timer !== undefined) clearTimeout(timer);
    timer = undefined;
    retryAttempt = 0;
  }

  function clear(kind: 'guest' | 'expired') {
    invalidate();
    stopTimer();
    revocation = null;
    epoch = null;
    publish({ kind });
  }

  function scheduleRetry(current: Revocation) {
    if (
      disposed ||
      revocation !== current ||
      timer !== undefined ||
      (current.persisted && !current.confirmed)
    )
      return;
    const delay = Math.min(5_000, 200 * 2 ** Math.min(retryAttempt, 5));
    timer = setTimeout(() => {
      timer = undefined;
      retryAttempt++;
      if (revocation === current) reconcileRevocation(current);
    }, delay);
    if (typeof timer === 'object' && 'unref' in timer) timer.unref();
  }

  function reconcileRevocation(current: Revocation) {
    const stored = storage.read();
    if (stored && !stored.blocked && stored.epoch !== current.intent.epoch) {
      clear('expired');
      return;
    }
    if (current.confirmed) {
      const result = storage.clear(current.intent);
      if (result === 'unavailable') {
        scheduleRetry(current);
      } else {
        clear(result === 'stale' ? 'expired' : 'guest');
        if (result === 'ok') notifyChange();
      }
      return;
    }
    if (current.persisted && stored && !stored.blocked && !stored.pending) {
      // Another tab completed this epoch's revocation.
      clear('guest');
      return;
    }
    if (!current.persisted) {
      const result = stored ? storage.mark(current.intent) : 'unavailable';
      if (result === 'stale') {
        clear('expired');
      } else if (result === 'ok') {
        current.persisted = true;
        stopTimer();
        if (snapshot.kind === 'logout-error')
          publish({ ...snapshot, persisted: true });
        notifyChange();
      } else {
        scheduleRetry(current);
      }
    }
  }

  function onLifecycleFlush() {
    if (revocation) reconcileRevocation(revocation);
  }

  function attachLifecycle() {
    disposed = false;
    if (connected) return;
    connected = true;
    for (const event of windowEvents)
      globalThis.addEventListener?.(event, onLifecycleFlush);
    globalThis.document?.addEventListener('visibilitychange', onLifecycleFlush);
    onLifecycleFlush();
  }

  function dispose() {
    disposed = true;
    invalidate();
    stopTimer();
    listeners.clear();
    if (!connected) return;
    connected = false;
    for (const event of windowEvents)
      globalThis.removeEventListener?.(event, onLifecycleFlush);
    globalThis.document?.removeEventListener(
      'visibilitychange',
      onLifecycleFlush,
    );
  }

  function adopt(intent: LogoutIntent) {
    invalidate();
    epoch = intent.epoch;
    revocation = { intent, persisted: true, confirmed: false };
    publish({ kind: 'logout-error', error: pendingError(), persisted: true });
  }

  function requireCurrent(key: number) {
    if (disposed || key !== generation) throw expired();
  }

  function requireUsable(key: number, expected = epoch): string {
    requireCurrent(key);
    if (revocation) {
      reconcileRevocation(revocation);
      throw expired();
    }
    const first = storage.read();
    const stored = first && storage.probe() ? storage.read() : null;
    if (!stored || stored.blocked) {
      clear('guest');
      throw storageUnavailable();
    }
    if (expected && expected !== stored.epoch) {
      clear('expired');
      throw expired();
    }
    if (stored.pending) {
      adopt(stored.pending);
      throw pendingError();
    }
    if (!stored.epoch) {
      clear('guest');
      throw expired();
    }
    return stored.epoch;
  }

  function accountFailure(
    key: number,
    error: unknown,
    kind: 'guest' | 'expired',
  ) {
    if (disposed || key !== generation) return;
    if (error instanceof IdentityError && error.status === 401) clear(kind);
    else publish({ kind: 'error', error });
  }

  async function loadAccount(
    key: number,
    current: Access,
    allowRefresh: boolean,
  ) {
    let token = current;
    let canRefresh = allowRefresh;
    requireUsable(key);
    if (canRefresh && isAccessExpired(token)) {
      token = await refresh(key, token);
      canRefresh = false;
    }
    requireUsable(key);
    let [profileResponse, workspacesResponse] = await Promise.all([
      api.protectedRequest('/api/auth/me', token.accessToken),
      api.protectedRequest('/api/auth/workspaces', token.accessToken),
    ]);
    requireUsable(key);
    if (
      (profileResponse.status === 401 || workspacesResponse.status === 401) &&
      canRefresh
    ) {
      const next =
        access && access !== token ? access : await refresh(key, token);
      requireUsable(key);
      [profileResponse, workspacesResponse] = await Promise.all([
        api.protectedRequest('/api/auth/me', next.accessToken),
        api.protectedRequest('/api/auth/workspaces', next.accessToken),
      ]);
      requireUsable(key);
    }
    if (profileResponse.status === 401)
      throw await accountResponse<Profile>(profileResponse);
    if (workspacesResponse.status === 401)
      throw await accountResponse<WorkspaceAccess>(workspacesResponse);
    const [profile, workspaces] = await Promise.all([
      accountResponse<Profile>(profileResponse),
      accountResponse<WorkspaceAccess>(workspacesResponse),
    ]);
    requireUsable(key);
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
    const key = generation;
    let expected: string;
    try {
      expected = requireUsable(key);
    } catch {
      return Promise.resolve();
    }
    if (bootstrap) return bootstrap;
    const hadAccess = access !== null;
    publish({ kind: 'loading' });
    const pending = (async () => {
      try {
        if (!access) {
          await lock(async () => {
            requireUsable(key, expected);
            const issued = await api.refresh();
            const issuedEpoch = await epochOf(issued);
            requireUsable(key, expected);
            if (issuedEpoch !== expected) throw expired();
            epoch = expected;
            access = issued;
          });
        }
        requireUsable(key, expected);
        if (access) await loadAccount(key, access, hadAccess);
      } catch (error) {
        accountFailure(key, error, hadAccess ? 'expired' : 'guest');
      }
    })();
    bootstrap = pending;
    void pending.finally(() => {
      if (bootstrap === pending) bootstrap = undefined;
    });
    return pending;
  }

  function refresh(key: number, previous: Access) {
    const expected = requireUsable(key);
    if (renewal) return renewal;
    const pending = lock(async () => {
      requireUsable(key, expected);
      const next = await api.refresh();
      requireUsable(key, expected);
      const sid = sessionId(previous);
      if (!sid || sid !== sessionId(next)) throw expired();
      access = next;
      return next;
    }).catch((error: unknown) => {
      if (
        key === generation &&
        error instanceof IdentityError &&
        error.status === 401
      )
        clear('expired');
      throw error;
    });
    renewal = pending;
    const release = () => {
      if (renewal === pending) renewal = undefined;
    };
    void pending.then(release, release);
    return pending;
  }

  async function request(key: number, path: string, init?: RequestInit) {
    requireUsable(key);
    init?.signal?.throwIfAborted();
    if (!access || snapshot.kind !== 'active') throw expired();
    const previous = access;
    const first = isAccessExpired(previous)
      ? await refresh(key, previous)
      : previous;
    init?.signal?.throwIfAborted();
    requireUsable(key);
    const response = await api.protectedRequest(path, first.accessToken, init);
    requireUsable(key);
    if (response.status !== 401) return response;
    init?.signal?.throwIfAborted();
    const next =
      access !== first && access ? access : await refresh(key, first);
    requireUsable(key);
    init?.signal?.throwIfAborted();
    const retry = await api.protectedRequest(path, next.accessToken, init);
    requireUsable(key);
    if (retry.status === 401) {
      clear('expired');
      throw expired();
    }
    return retry;
  }

  async function login(input: Parameters<IdentityApi['login']>[0]) {
    const key = await lock(async () => {
      if (disposed) throw expired();
      const attempt = storage.beginLogin();
      if (!attempt) {
        if (!revocation) clear('guest');
        throw storageUnavailable();
      }
      let issued: Access;
      try {
        issued = await api.login(input);
      } catch (error) {
        // The login endpoint's 4xx responses do not install a cookie.
        if (
          error instanceof IdentityError &&
          error.status >= 400 &&
          error.status < 500
        )
          storage.cancelLogin(attempt);
        else if (!revocation) clear('guest');
        throw error;
      }
      let nextEpoch: string;
      try {
        nextEpoch = await epochOf(issued);
        if (
          disposed ||
          !storage.probe() ||
          !storage.commit(attempt, nextEpoch)
        ) {
          throw storageUnavailable();
        }
      } catch (error) {
        if (!revocation) clear('guest');
        try {
          // Still under the cookie lock, so a later login cannot be revoked.
          await revokeCookie(api);
        } catch {
          // A cookie without a matching committed epoch cannot restore.
        }
        throw error;
      }
      clear('guest');
      epoch = nextEpoch;
      access = issued;
      publish({ kind: 'loading' });
      notifyChange();
      return generation;
    });
    try {
      requireUsable(key);
      if (access) await loadAccount(key, access, true);
    } catch (error) {
      accountFailure(key, error, 'expired');
      throw error;
    }
  }

  async function logout() {
    if (disposed) return;
    const stored = storage.read();
    if (revocation) {
      const current = revocation;
      reconcileRevocation(current);
      if (revocation !== current) {
        if (snapshot.kind === 'expired') throw expired();
        return;
      }
      if (current.request) return current.request;
      if (current.confirmed) return;
    } else {
      if (epoch && stored && !stored.blocked && stored.epoch !== epoch) {
        clear('expired');
        throw expired();
      }
      const captured = stored && !stored.blocked ? stored.epoch : epoch;
      if (!captured || snapshot.kind === 'guest' || snapshot.kind === 'expired')
        return;
      invalidate();
      epoch = captured;
      revocation = {
        intent: stored?.pending ?? logoutIntent(captured),
        persisted: Boolean(stored?.pending),
        confirmed: false,
      };
    }
    const current = revocation;
    publish({ kind: 'signing-out' });
    reconcileRevocation(current);
    if (revocation !== current) throw expired();
    if (!current.persisted) notifyChange();
    const pending = lock(async () => {
      if (disposed || revocation !== current) throw expired();
      // This read and the HTTP request run under the same lock as login.
      const latest = storage.read();
      if (!latest || latest.blocked) throw storageUnavailable();
      if (latest.epoch !== current.intent.epoch) {
        clear('expired');
        throw expired();
      }
      if (current.persisted && !latest.pending) {
        clear('guest');
        return;
      }
      await revokeCookie(api);
      current.confirmed = true;
      if (revocation === current) {
        publish({ kind: 'guest' });
        reconcileRevocation(current);
      }
    }).catch((error: unknown) => {
      if (revocation === current) {
        reconcileRevocation(current);
        if (revocation === current && !disposed)
          publish({
            kind: 'logout-error',
            error,
            persisted: current.persisted,
          });
      }
      throw error;
    });
    current.request = pending;
    const release = () => {
      delete current.request;
    };
    void pending.then(release, release);
    return pending;
  }

  return {
    api,
    restore,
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
    otherTabChanged() {
      if (disposed) return;
      if (revocation) reconcileRevocation(revocation);
      else {
        try {
          requireUsable(generation);
        } catch {
          /* state reconciled by the guard */
        }
      }
    },
    async refreshWorkspaces(key: number) {
      const data = await accountResponse<WorkspaceAccess>(
        await request(key, '/api/auth/workspaces'),
      );
      requireUsable(key);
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
