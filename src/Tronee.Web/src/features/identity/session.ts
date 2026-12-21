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
  | { kind: 'loading' | 'guest' | 'expired' | 'signing-out' }
  | { kind: 'error'; error: unknown }
  | { kind: 'logout-error'; error: unknown; persisted?: boolean }
  | { kind: 'active'; account: Account };

export type PendingLogoutState = 'absent' | 'present' | 'unavailable';

export type PendingLogoutStorage = {
  read(): PendingLogoutState;
  mark(): boolean;
  clear(): boolean;
  probe(): boolean;
};

export const pendingLogoutStorageKey = 'tronee.logout-pending.v1';
const storageProbeKeyPrefix = 'tronee.logout-probe.v1.';
const maxPersistRetries = 12;
const persistRetryDelayMs = 200;

const expired = () => new IdentityError(401, 'session_invalid');
const pendingRevocationError = () =>
  new IdentityError(503, 'logout_revocation_pending');

export function browserPendingLogoutStorage(
  readStorage: () =>
    | Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>
    | null
    | undefined = () => globalThis.localStorage,
): PendingLogoutStorage {
  return {
    read() {
      try {
        const storage = readStorage();
        if (!storage) return 'unavailable';
        return storage.getItem(pendingLogoutStorageKey) ? 'present' : 'absent';
      } catch {
        return 'unavailable';
      }
    },
    mark() {
      try {
        const storage = readStorage();
        if (!storage) return false;
        // Persist only an opaque random marker, never tokens or profile data.
        const marker = crypto.randomUUID();
        storage.setItem(pendingLogoutStorageKey, marker);
        return storage.getItem(pendingLogoutStorageKey) === marker;
      } catch {
        return false;
      }
    },
    clear() {
      try {
        const storage = readStorage();
        if (!storage) return false;
        storage.removeItem(pendingLogoutStorageKey);
        return true;
      } catch {
        return false;
      }
    },
    probe() {
      let storage:
        Pick<Storage, 'getItem' | 'setItem' | 'removeItem'> | null | undefined;
      const probeKey = storageProbeKeyPrefix + crypto.randomUUID();
      try {
        storage = readStorage();
        if (!storage) return false;
        const value = crypto.randomUUID();
        storage.setItem(probeKey, value);
        if (storage.getItem(probeKey) !== value) {
          try {
            storage.removeItem(probeKey);
          } catch {
            /* ignore probe cleanup failure */
          }
          return false;
        }
        storage.removeItem(probeKey);
        return storage.getItem(probeKey) === null;
      } catch {
        try {
          storage?.removeItem(probeKey);
        } catch {
          /* ignore probe cleanup failure */
        }
        return false;
      }
    },
  };
}

function memoryPendingLogoutStorage(): PendingLogoutStorage {
  let present = false;
  return {
    read: () => (present ? 'present' : 'absent'),
    mark: () => {
      present = true;
      return true;
    },
    clear: () => {
      present = false;
      return true;
    },
    probe: () => true,
  };
}

function defaultPendingLogoutStorage(): PendingLogoutStorage {
  return 'localStorage' in globalThis
    ? browserPendingLogoutStorage()
    : memoryPendingLogoutStorage();
}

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

export function createAccountSession(
  api: IdentityApi,
  lock: SessionLock,
  notifyChange: () => void = () => {},
  readChange: () => string | null = () => null,
  pendingLogout: PendingLogoutStorage = defaultPendingLogoutStorage(),
) {
  let revocationPending = pendingLogout.read() === 'present';
  let revocationUnpersisted = false;
  let snapshot: Snapshot = revocationPending
    ? {
        kind: 'logout-error',
        error: pendingRevocationError(),
        persisted: true,
      }
    : { kind: 'loading' };
  let access: Access | null = null;
  let generation = 0;
  let cookieRevision = readChange();
  let bootstrap: Promise<void> | undefined;
  let renewal: Promise<Access> | undefined;
  let signOut: Promise<void> | undefined;
  let persistRetryTimer: ReturnType<typeof setTimeout> | undefined;
  let persistRetryCount = 0;
  let lifecycleAttached = false;
  let disposed = false;
  const listeners = new Set<() => void>();

  function publish(value: Snapshot) {
    snapshot = value;
    for (const listener of listeners) listener();
  }

  function stopPersistRetryTimer() {
    if (persistRetryTimer !== undefined) {
      clearTimeout(persistRetryTimer);
      persistRetryTimer = undefined;
    }
    persistRetryCount = 0;
  }

  function retryPersistPendingLogout() {
    if (!revocationPending || !revocationUnpersisted) {
      return !revocationUnpersisted;
    }
    if (!pendingLogout.mark()) return false;
    revocationUnpersisted = false;
    stopPersistRetryTimer();
    notifyChange();
    cookieRevision = readChange();
    if (snapshot.kind === 'logout-error' && snapshot.persisted !== true) {
      publish({
        kind: 'logout-error',
        error: snapshot.error,
        persisted: true,
      });
    }
    return true;
  }

  function schedulePersistRetry() {
    if (
      disposed ||
      !revocationPending ||
      !revocationUnpersisted ||
      persistRetryTimer !== undefined ||
      persistRetryCount >= maxPersistRetries
    ) {
      return;
    }
    persistRetryTimer = setTimeout(() => {
      persistRetryTimer = undefined;
      persistRetryCount++;
      if (retryPersistPendingLogout()) return;
      schedulePersistRetry();
    }, persistRetryDelayMs);
    if (
      typeof persistRetryTimer === 'object' &&
      'unref' in persistRetryTimer &&
      typeof persistRetryTimer.unref === 'function'
    ) {
      persistRetryTimer.unref();
    }
  }

  function onLifecycleFlush() {
    retryPersistPendingLogout();
  }

  function attachLifecycle() {
    disposed = false;
    if (lifecycleAttached) return;
    lifecycleAttached = true;
    if (typeof globalThis.addEventListener === 'function') {
      globalThis.addEventListener('pagehide', onLifecycleFlush);
      globalThis.addEventListener('beforeunload', onLifecycleFlush);
    }
    if (typeof globalThis.document?.addEventListener === 'function') {
      globalThis.document.addEventListener(
        'visibilitychange',
        onLifecycleFlush,
      );
    }
    if (revocationPending && revocationUnpersisted) {
      if (!retryPersistPendingLogout()) schedulePersistRetry();
    }
  }

  function dispose() {
    disposed = true;
    stopPersistRetryTimer();
    if (!lifecycleAttached) return;
    lifecycleAttached = false;
    if (typeof globalThis.removeEventListener === 'function') {
      globalThis.removeEventListener('pagehide', onLifecycleFlush);
      globalThis.removeEventListener('beforeunload', onLifecycleFlush);
    }
    if (typeof globalThis.document?.removeEventListener === 'function') {
      globalThis.document.removeEventListener(
        'visibilitychange',
        onLifecycleFlush,
      );
    }
  }

  attachLifecycle();

  function clear(kind: 'guest' | 'expired') {
    stopPersistRetryTimer();
    generation++;
    access = null;
    renewal = undefined;
    revocationPending = false;
    revocationUnpersisted = false;
    cookieRevision = readChange();
    publish({ kind });
  }

  function lockForPendingRevocation(revision = readChange()) {
    stopPersistRetryTimer();
    if (!revocationPending || snapshot.kind !== 'logout-error') {
      generation++;
      access = null;
      renewal = undefined;
      revocationPending = true;
      revocationUnpersisted = false;
      cookieRevision = revision;
      publish({
        kind: 'logout-error',
        error: pendingRevocationError(),
        persisted: true,
      });
    } else {
      revocationUnpersisted = false;
      cookieRevision = revision;
    }
  }

  function requireNoPendingRevocation(requireWritableStorage = false) {
    if (revocationPending) {
      if (snapshot.kind !== 'logout-error') {
        lockForPendingRevocation();
      }
      throw pendingRevocationError();
    }
    const pendingState = pendingLogout.read();
    if (pendingState === 'present') {
      lockForPendingRevocation();
      throw pendingRevocationError();
    }
    if (
      requireWritableStorage &&
      (pendingState === 'unavailable' || !pendingLogout.probe())
    ) {
      clear('guest');
      throw expired();
    }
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

  async function loadAccount(
    key: number,
    current: Access,
    allowRefresh: boolean,
  ) {
    let token = current;
    let canRefresh = allowRefresh;
    requireCurrent(key);
    requireNoPendingRevocation();
    requireCurrentCookie();
    if (canRefresh && isAccessExpired(token)) {
      token = await refresh(key, token);
      canRefresh = false;
    }
    requireCurrent(key);
    requireNoPendingRevocation();
    requireCurrentCookie();
    let [profileResponse, workspacesResponse] = await Promise.all([
      api.protectedRequest('/api/auth/me', token.accessToken),
      api.protectedRequest('/api/auth/workspaces', token.accessToken),
    ]);
    requireCurrent(key);
    requireNoPendingRevocation();
    requireCurrentCookie();
    if (
      (profileResponse.status === 401 || workspacesResponse.status === 401) &&
      canRefresh
    ) {
      const next =
        access && access !== token ? access : await refresh(key, token);
      requireCurrent(key);
      requireNoPendingRevocation();
      requireCurrentCookie();
      [profileResponse, workspacesResponse] = await Promise.all([
        api.protectedRequest('/api/auth/me', next.accessToken),
        api.protectedRequest('/api/auth/workspaces', next.accessToken),
      ]);
      requireCurrent(key);
      requireNoPendingRevocation();
      requireCurrentCookie();
    }
    if (profileResponse.status === 401)
      throw await accountResponse<Profile>(profileResponse);
    if (workspacesResponse.status === 401)
      throw await accountResponse<WorkspaceAccess>(workspacesResponse);
    const [profile, workspaces] = await Promise.all([
      accountResponse<Profile>(profileResponse),
      accountResponse<WorkspaceAccess>(workspacesResponse),
    ]);
    requireCurrent(key);
    requireNoPendingRevocation();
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
    requireCurrent(key);
    requireNoPendingRevocation();
    requireCurrentCookie();
    publish({ kind: 'active', account: { key, profile, workspaces } });
  }

  function restore() {
    if (revocationPending) {
      retryPersistPendingLogout();
      return Promise.resolve();
    }
    const pendingState = pendingLogout.read();
    if (pendingState === 'present') {
      lockForPendingRevocation();
      return Promise.resolve();
    }
    if (!access && (pendingState === 'unavailable' || !pendingLogout.probe())) {
      // Fail closed when persistent logout storage cannot be read, written and removed.
      clear('guest');
      return Promise.resolve();
    }
    if (bootstrap) return bootstrap;
    const key = generation;
    const hadAccess = access !== null;
    publish({ kind: 'loading' });
    const pending = (async () => {
      try {
        let allowRefresh = true;
        if (!access) {
          await lock(async () => {
            requireCurrent(key);
            requireNoPendingRevocation(true);
            const issued = await api.refresh();
            requireCurrent(key);
            requireNoPendingRevocation(false);
            access = issued;
            cookieRevision = readChange();
          });
          allowRefresh = false;
        }
        requireCurrent(key);
        requireNoPendingRevocation(false);
        if (access) await loadAccount(key, access, allowRefresh);
      } catch (error) {
        if (key !== generation) return;
        if (pendingLogout.read() === 'present') {
          lockForPendingRevocation();
          return;
        }
        if (error instanceof IdentityError && error.status === 401)
          clear(hadAccess ? 'expired' : 'guest');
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
      requireNoPendingRevocation();
      requireCurrentCookie();
      try {
        const next = await api.refresh();
        requireCurrent(key);
        requireNoPendingRevocation();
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
    if (revocationPending) retryPersistPendingLogout();
    requireCurrent(key);
    init?.signal?.throwIfAborted();
    if (!access || snapshot.kind !== 'active') throw expired();
    requireNoPendingRevocation();
    requireCurrentCookie();
    const previous = access;
    const first = isAccessExpired(previous)
      ? await refresh(key, previous)
      : previous;
    init?.signal?.throwIfAborted();
    requireCurrent(key);
    requireNoPendingRevocation();
    const response = await api.protectedRequest(path, first.accessToken, init);
    requireCurrent(key);
    requireNoPendingRevocation();
    requireCurrentCookie();
    if (response.status !== 401) return response;
    init?.signal?.throwIfAborted();
    const next =
      access !== first && access ? access : await refresh(key, first);
    requireCurrent(key);
    requireNoPendingRevocation();
    init?.signal?.throwIfAborted();
    const retry = await api.protectedRequest(path, next.accessToken, init);
    requireCurrent(key);
    requireNoPendingRevocation();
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
    attachLifecycle,
    dispose,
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
        stopPersistRetryTimer();
        access = issued;
        renewal = undefined;
        revocationPending = false;
        revocationUnpersisted = false;
        pendingLogout.clear();
        notifyChange();
        cookieRevision = readChange();
        publish({ kind: 'loading' });
        return nextKey;
      });
      try {
        requireCurrent(key);
        if (access) await loadAccount(key, access, true);
      } catch (error) {
        if (key === generation) {
          if (pendingLogout.read() === 'present') {
            lockForPendingRevocation();
          } else if (error instanceof IdentityError && error.status === 401) {
            clear('expired');
          } else {
            publish({ kind: 'error', error });
          }
        }
        throw error;
      }
    },
    async logout() {
      if (signOut) return signOut;
      if (pendingLogout.read() === 'present') {
        revocationPending = true;
        revocationUnpersisted = false;
      }
      requireCurrentCookie();
      if (
        !revocationPending &&
        (snapshot.kind === 'guest' || snapshot.kind === 'expired')
      ) {
        return;
      }
      const key = ++generation;
      stopPersistRetryTimer();
      access = null;
      renewal = undefined;
      revocationPending = true;
      // Persist and verify the pending-revocation flag before contacting the server.
      revocationUnpersisted = !pendingLogout.mark();
      if (revocationUnpersisted) {
        schedulePersistRetry();
      }
      publish({ kind: 'signing-out' });
      notifyChange();
      cookieRevision = readChange();
      const pending = (async () => {
        try {
          await lock(async () => {
            requireCurrent(key);
            requireCurrentCookie();
            try {
              await api.logout();
            } catch (error) {
              // 401 means the server session is already gone or expired.
              if (!(error instanceof IdentityError && error.status === 401)) {
                throw error;
              }
            }
            requireCurrent(key);
            stopPersistRetryTimer();
            pendingLogout.clear();
            revocationPending = false;
            revocationUnpersisted = false;
            notifyChange();
            cookieRevision = readChange();
            publish({ kind: 'guest' });
          });
        } catch (error) {
          if (key === generation) {
            if (revocationUnpersisted) {
              if (!retryPersistPendingLogout()) {
                schedulePersistRetry();
              }
            }
            publish({
              kind: 'logout-error',
              error,
              persisted: !revocationUnpersisted,
            });
          }
          throw error;
        }
      })();
      signOut = pending;
      const release = () => {
        if (signOut === pending) signOut = undefined;
      };
      void pending.then(release, release);
      return pending;
    },
    otherTabChanged() {
      const revision = readChange();
      if (revocationPending && revocationUnpersisted) {
        if (revision && revision !== cookieRevision) {
          clear('expired');
          return;
        }
        retryPersistPendingLogout();
        return;
      }
      const pendingState = pendingLogout.read();
      if (pendingState === 'present') {
        lockForPendingRevocation(revision);
        return;
      }
      if (revocationPending && pendingState === 'absent') {
        clear(snapshot.kind === 'logout-error' ? 'guest' : 'expired');
        return;
      }
      if (
        snapshot.kind !== 'guest' &&
        (!revision || revision !== cookieRevision)
      )
        clear('expired');
    },
    async refreshWorkspaces(key: number) {
      if (revocationPending) retryPersistPendingLogout();
      requireCurrent(key);
      requireNoPendingRevocation();
      const data = await accountResponse<WorkspaceAccess>(
        await request(key, '/api/auth/workspaces'),
      );
      requireCurrent(key);
      requireNoPendingRevocation();
      requireCurrentCookie();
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
        requireCurrent(key);
        requireNoPendingRevocation();
        requireCurrentCookie();
        publish({
          kind: 'active',
          account: { ...snapshot.account, workspaces: data },
        });
      }
    },
  };
}

export type AccountSession = ReturnType<typeof createAccountSession>;
