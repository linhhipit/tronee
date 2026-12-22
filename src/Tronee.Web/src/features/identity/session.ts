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
  | { kind: 'loading' | 'guest' | 'expired' | 'signing-out' | 'syncing' }
  | { kind: 'error'; error: unknown }
  | { kind: 'logout-error'; error: unknown; persisted?: boolean }
  | { kind: 'active'; account: Account };

type Revocation = {
  role: 'owner' | 'observer';
  readonly intent: LogoutIntent;
  persisted: boolean;
  confirmed: boolean;
  request?: Promise<void>;
  lastError?: unknown;
};

function sameIntent(a: LogoutIntent, b: LogoutIntent) {
  return a.epoch === b.epoch && a.logoutId === b.logoutId;
}
export type RevocationLock = {
  available: boolean;
  held(epoch: string): Promise<boolean>;
  acquire(epoch: string): Promise<boolean>;
  release(epoch: string): void;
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
  revocationLock?: RevocationLock,
) {
  let access: Access | null = null;
  let epoch: string | null = null;
  let generation = 0;
  let revocation: Revocation | null = null;
  let suspendedAccount: Account | null = null;
  let snapshot: Snapshot = { kind: 'loading' };
  let bootstrap: Promise<void> | undefined;
  let renewal: Promise<Access> | undefined;
  let timer: ReturnType<typeof setTimeout> | undefined;
  let retryAttempt = 0;
  let connected = false;
  let disposed = false;
  let lifecycle = 0;
  const listeners = new Set<() => void>();
  const windowEvents = ['pagehide', 'beforeunload', 'focus', 'online'];
  const syncEvents = new Set(['focus', 'online', 'visibilitychange']);

  function publish(value: Snapshot) {
    snapshot = value;
    if (!disposed) for (const listener of listeners) listener();
  }

  async function guardUsable<T>(
    key: number,
    commit: (currentEpoch: string) => T,
    expected = epoch,
    owner = lifecycle,
  ): Promise<T> {
    const current = requireUsable(key, expected, owner);
    if (revocationLock?.available && (await revocationLock.held(current))) {
      requireCurrent(key, owner);
      const stored = storage.read();
      adopt(stored?.pending ?? logoutIntent(current), Boolean(stored?.pending));
      throw pendingError();
    }
    // The lock query can yield while storage, epoch, or lifecycle changes.
    // Re-check lifecycle, generation, and storage synchronously and run the
    // guarded step in the same turn with no intervening await boundary.
    const verified = requireUsable(key, current, owner);
    return commit(verified);
  }

  async function publishActive(
    key: number,
    nextAccount: () => Account | null,
    owner = lifecycle,
  ) {
    await guardUsable(
      key,
      () => {
        const account = nextAccount();
        if (account) {
          suspendedAccount = null;
          publish({ kind: 'active', account });
        }
      },
      epoch,
      owner,
    );
  }

  function invalidate() {
    generation++;
    access = null;
    suspendedAccount = null;
    renewal = undefined;
    bootstrap = undefined;
  }

  function stopTimer() {
    if (timer !== undefined) clearTimeout(timer);
    timer = undefined;
    retryAttempt = 0;
  }

  function clear(kind: 'guest' | 'expired') {
    if (revocation?.role === 'owner')
      revocationLock?.release(revocation.intent.epoch);
    invalidate();
    stopTimer();
    revocation = null;
    epoch = null;
    publish({ kind });
  }

  function scheduleRetry(current: Revocation) {
    if (
      disposed ||
      current.role !== 'owner' ||
      revocation !== current ||
      timer !== undefined ||
      (current.persisted && !current.confirmed)
    )
      return;
    const owner = lifecycle;
    const delay = Math.min(5_000, 200 * 2 ** Math.min(retryAttempt, 5));
    timer = setTimeout(() => {
      timer = undefined;
      retryAttempt++;
      if (!disposed && owner === lifecycle && revocation === current)
        reconcileRevocation(current);
    }, delay);
    if (typeof timer === 'object' && 'unref' in timer) timer.unref();
  }

  async function reconcileObserver(current: Revocation, owner = lifecycle) {
    if (current.role !== 'observer' || revocation !== current) return;
    const stored = storage.read();
    if (stored && !stored.blocked && stored.epoch !== current.intent.epoch) {
      if (!disposed && owner === lifecycle && revocation === current)
        clear(stored.epoch ? 'expired' : 'guest');
      return;
    }
    if (!revocationLock?.available) {
      if (stored && !stored.blocked && !stored.pending) {
        if (!disposed && owner === lifecycle && revocation === current)
          clear('guest');
      } else if (stored && !stored.blocked && stored.pending) {
        if (!current.persisted) {
          current.persisted = true;
          if (
            !disposed &&
            owner === lifecycle &&
            snapshot.kind === 'logout-error'
          )
            publish({ ...snapshot, persisted: true });
        }
      }
      return;
    }
    const lockHeld = await revocationLock.held(current.intent.epoch);
    if (disposed || owner !== lifecycle || revocation !== current) return;
    const latest = storage.read();
    if (!latest || latest.blocked) return;
    if (latest.epoch !== current.intent.epoch) {
      clear(latest.epoch ? 'expired' : 'guest');
      return;
    }
    if (!lockHeld && !latest.pending) {
      clear('guest');
      return;
    }
    const nowPersisted = Boolean(latest.pending);
    if (current.persisted !== nowPersisted) {
      current.persisted = nowPersisted;
      if (snapshot.kind === 'logout-error')
        publish({ ...snapshot, persisted: nowPersisted });
    }
  }

  function reconcileRevocation(current: Revocation) {
    if (current.role !== 'owner') {
      void reconcileObserver(current);
      return;
    }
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

  function onLifecycleFlush(event?: Event) {
    if (revocation) {
      if (revocation.role === 'observer') void reconcileObserver(revocation);
      else reconcileRevocation(revocation);
    } else if (event && syncEvents.has(event.type)) void otherTabChanged();
  }

  function attachLifecycle() {
    lifecycle++;
    disposed = false;
    if (
      revocation?.role === 'owner' &&
      !revocation.request &&
      !revocation.confirmed &&
      snapshot.kind === 'signing-out'
    ) {
      publish({
        kind: 'logout-error',
        error: revocation.lastError ?? pendingError(),
        persisted: revocation.persisted,
      });
    }
    if (connected) return;
    connected = true;
    for (const event of windowEvents)
      globalThis.addEventListener?.(event, onLifecycleFlush);
    globalThis.document?.addEventListener('visibilitychange', onLifecycleFlush);
    onLifecycleFlush();
  }

  function dispose() {
    lifecycle++;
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

  function adopt(intent: LogoutIntent, persisted = true) {
    invalidate();
    epoch = intent.epoch;
    revocation = { role: 'observer', intent, persisted, confirmed: false };
    publish({ kind: 'logout-error', error: pendingError(), persisted });
  }

  function requireCurrent(key: number, owner = lifecycle) {
    if (disposed || owner !== lifecycle || key !== generation) throw expired();
  }

  function requireUsable(
    key: number,
    expected = epoch,
    owner = lifecycle,
  ): string {
    requireCurrent(key, owner);
    if (revocation) {
      reconcileRevocation(revocation);
      throw expired();
    }
    const first = storage.read();
    const stored = first && storage.probe() ? storage.read() : null;
    if (!stored) {
      clear('guest');
      throw storageUnavailable();
    }
    if (stored.blocked) {
      if (!storage.probe()) {
        clear('guest');
        throw storageUnavailable();
      }
      if (snapshot.kind === 'active') {
        suspendedAccount = snapshot.account;
        publish({ kind: 'syncing' });
      } else if (!access && snapshot.kind === 'loading') {
        clear('guest');
      }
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
    owner = lifecycle,
  ) {
    if (disposed || owner !== lifecycle || key !== generation) return;
    if (error instanceof IdentityError && error.status === 401) clear(kind);
    else if (
      error instanceof IdentityError &&
      error.code === 'session_storage_unavailable'
    ) {
      if (!access && snapshot.kind === 'loading') clear(kind);
    } else publish({ kind: 'error', error });
  }

  async function loadAccount(
    key: number,
    current: Access,
    allowRefresh: boolean,
    owner = lifecycle,
  ) {
    let token = current;
    let canRefresh = allowRefresh;
    if (canRefresh && isAccessExpired(token)) {
      token = await refresh(key, token, owner);
      canRefresh = false;
    }
    let [profileResponse, workspacesResponse] = await guardUsable(
      key,
      () =>
        Promise.all([
          api.protectedRequest('/api/auth/me', token.accessToken),
          api.protectedRequest('/api/auth/workspaces', token.accessToken),
        ]),
      epoch,
      owner,
    );
    const needsRetry = await guardUsable(
      key,
      () =>
        (profileResponse.status === 401 || workspacesResponse.status === 401) &&
        canRefresh,
      epoch,
      owner,
    );
    if (needsRetry) {
      const next =
        access && access !== token ? access : await refresh(key, token, owner);
      [profileResponse, workspacesResponse] = await guardUsable(
        key,
        () =>
          Promise.all([
            api.protectedRequest('/api/auth/me', next.accessToken),
            api.protectedRequest('/api/auth/workspaces', next.accessToken),
          ]),
        epoch,
        owner,
      );
      await guardUsable(key, () => {}, epoch, owner);
    }
    if (profileResponse.status === 401)
      throw await accountResponse<Profile>(profileResponse);
    if (workspacesResponse.status === 401)
      throw await accountResponse<WorkspaceAccess>(workspacesResponse);
    const [profile, workspaces] = await Promise.all([
      accountResponse<Profile>(profileResponse),
      accountResponse<WorkspaceAccess>(workspacesResponse),
    ]);
    await publishActive(
      key,
      () => {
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
        return { key, profile, workspaces };
      },
      owner,
    );
  }

  async function restore() {
    const owner = lifecycle;
    if (revocation?.role === 'observer') {
      await reconcileObserver(revocation, owner);
      if (disposed || owner !== lifecycle) return;
      if (!revocation && snapshot.kind === 'guest') return;
    }
    const key = generation;
    if (revocationLock && !revocationLock.available) {
      if (!disposed) clear('guest');
      return;
    }
    let expected: string;
    try {
      expected = await guardUsable(key, (current) => current, epoch, owner);
    } catch {
      return Promise.resolve();
    }
    if (disposed || owner !== lifecycle || key !== generation) return;
    if (bootstrap) return bootstrap;
    const hadAccess = access !== null;
    publish({ kind: 'loading' });
    const pending = (async () => {
      try {
        if (!access) {
          await lock(async () => {
            const issued = await guardUsable(
              key,
              () => api.refresh(),
              expected,
              owner,
            );
            const issuedEpoch = await epochOf(issued);
            await guardUsable(
              key,
              () => {
                if (issuedEpoch !== expected) throw expired();
                epoch = expected;
                access = issued;
              },
              expected,
              owner,
            );
          });
        }
        const currentAccess = await guardUsable(
          key,
          () => access,
          expected,
          owner,
        );
        if (currentAccess)
          await loadAccount(key, currentAccess, hadAccess, owner);
      } catch (error) {
        accountFailure(key, error, hadAccess ? 'expired' : 'guest', owner);
      }
    })();
    bootstrap = pending;
    void pending.finally(() => {
      if (bootstrap === pending) bootstrap = undefined;
    });
    return pending;
  }

  async function refresh(key: number, previous: Access, owner = lifecycle) {
    const expected = await guardUsable(key, (current) => current, epoch, owner);
    requireCurrent(key, owner);
    if (renewal) return renewal;
    const pending = lock(async () => {
      const next = await guardUsable(key, () => api.refresh(), expected, owner);
      return guardUsable(
        key,
        () => {
          const sid = sessionId(previous);
          if (!sid || sid !== sessionId(next)) throw expired();
          access = next;
          return next;
        },
        expected,
        owner,
      );
    }).catch((error: unknown) => {
      if (
        !disposed &&
        owner === lifecycle &&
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
    const owner = lifecycle;
    const previous = await guardUsable(
      key,
      () => {
        init?.signal?.throwIfAborted();
        if (!access || snapshot.kind !== 'active') throw expired();
        return access;
      },
      epoch,
      owner,
    );
    const first = isAccessExpired(previous)
      ? await refresh(key, previous, owner)
      : previous;
    const response = await guardUsable(
      key,
      () => {
        init?.signal?.throwIfAborted();
        return api.protectedRequest(path, first.accessToken, init);
      },
      epoch,
      owner,
    );
    const handled = await guardUsable(
      key,
      () => {
        if (response.status !== 401) return response;
        init?.signal?.throwIfAborted();
        return null;
      },
      epoch,
      owner,
    );
    if (handled) return handled;
    const next =
      access !== first && access ? access : await refresh(key, first, owner);
    const retry = await guardUsable(
      key,
      () => {
        init?.signal?.throwIfAborted();
        return api.protectedRequest(path, next.accessToken, init);
      },
      epoch,
      owner,
    );
    return guardUsable(
      key,
      () => {
        if (retry.status === 401) {
          clear('expired');
          throw expired();
        }
        return retry;
      },
      epoch,
      owner,
    );
  }

  async function login(input: Parameters<IdentityApi['login']>[0]) {
    const owner = lifecycle;
    const key = await lock(async () => {
      if (disposed || owner !== lifecycle) throw expired();
      const attempt = storage.beginLogin();
      if (!attempt) {
        if (!revocation) clear('guest');
        throw storageUnavailable();
      }
      notifyChange();
      let issued: Access;
      try {
        issued = await api.login(input);
      } catch (error) {
        // The login endpoint's 4xx responses do not install a cookie.
        if (
          error instanceof IdentityError &&
          error.status >= 400 &&
          error.status < 500
        ) {
          storage.cancelLogin(attempt);
          notifyChange();
        } else if (!disposed && owner === lifecycle && !revocation) {
          clear('guest');
        }
        throw error;
      }
      let nextEpoch: string;
      try {
        nextEpoch = await epochOf(issued);
        if (disposed || owner !== lifecycle) throw expired();
        if (!storage.probe() || !storage.commit(attempt, nextEpoch)) {
          throw storageUnavailable();
        }
      } catch (error) {
        if (!disposed && owner === lifecycle && !revocation) clear('guest');
        try {
          // Still under the cookie lock, so a later login cannot be revoked.
          await revokeCookie(api);
        } catch {
          // A cookie without a matching committed epoch cannot restore.
        }
        throw error;
      }
      if (disposed || owner !== lifecycle) throw expired();
      clear('guest');
      epoch = nextEpoch;
      access = issued;
      publish({ kind: 'loading' });
      notifyChange();
      return generation;
    });
    if (disposed || owner !== lifecycle) throw expired();
    try {
      const currentAccess = await guardUsable(key, () => access, epoch, owner);
      if (currentAccess) await loadAccount(key, currentAccess, true, owner);
    } catch (error) {
      accountFailure(key, error, 'expired', owner);
      throw error;
    }
  }

  async function logout() {
    if (disposed) return;
    const owner = lifecycle;
    const stored = storage.read();
    if (revocation) {
      const current = revocation;
      if (current.role === 'observer') {
        await reconcileObserver(current, owner);
        if (disposed || owner !== lifecycle) return;
        if (revocation !== current) {
          if (snapshot.kind === 'expired') throw expired();
          return;
        }
        if (
          revocationLock?.available &&
          !(await revocationLock.acquire(current.intent.epoch))
        ) {
          return;
        }
        if (disposed || owner !== lifecycle || revocation !== current) {
          revocationLock?.release(current.intent.epoch);
          return;
        }
        current.role = 'owner';
      } else {
        reconcileRevocation(current);
        if (revocation !== current) {
          if (snapshot.kind === 'expired') throw expired();
          return;
        }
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
      if (
        revocationLock?.available &&
        !(await revocationLock.acquire(captured))
      ) {
        if (disposed || owner !== lifecycle) return;
        const latest = storage.read();
        adopt(
          latest?.pending ?? logoutIntent(captured),
          Boolean(latest?.pending),
        );
        return;
      }
      if (disposed || owner !== lifecycle) {
        revocationLock?.release(captured);
        return;
      }
      invalidate();
      epoch = captured;
      revocation = {
        role: 'owner',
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
      if (
        disposed ||
        revocation !== current ||
        !sameIntent(revocation.intent, current.intent)
      )
        throw expired();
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
      if (
        revocation !== current ||
        !sameIntent(revocation.intent, current.intent)
      )
        return;
      current.confirmed = true;
      revocationLock?.release(current.intent.epoch);
      publish({ kind: 'guest' });
      reconcileRevocation(current);
    }).catch((error: unknown) => {
      if (
        revocation === current &&
        sameIntent(revocation.intent, current.intent)
      ) {
        current.lastError = error;
        reconcileRevocation(current);
        if (revocation === current)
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

  async function otherTabChanged() {
    if (disposed) return;
    const owner = lifecycle;
    if (revocation) {
      if (revocation.role === 'observer') {
        await reconcileObserver(revocation, owner);
      } else {
        reconcileRevocation(revocation);
      }
      return;
    }
    const key = generation;
    try {
      if (snapshot.kind === 'syncing' && suspendedAccount) {
        await publishActive(
          key,
          () => {
            if (snapshot.kind !== 'syncing' || !suspendedAccount) return null;
            const restored = suspendedAccount;
            suspendedAccount = null;
            return restored;
          },
          owner,
        );
      } else {
        await guardUsable(key, () => {}, epoch, owner);
      }
    } catch {
      /* state reconciled by the guard */
    }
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
    otherTabChanged,
    async refreshWorkspaces(key: number) {
      const owner = lifecycle;
      const data = await accountResponse<WorkspaceAccess>(
        await request(key, '/api/auth/workspaces'),
      );
      await publishActive(
        key,
        () => {
          if (
            snapshot.kind !== 'active' ||
            !Array.isArray(data?.allowedWorkspaces) ||
            !Array.isArray(data.adminPermissions) ||
            typeof data.requiresAdminMfa !== 'boolean'
          )
            return null;
          if (
            JSON.stringify(data) === JSON.stringify(snapshot.account.workspaces)
          )
            return null;
          return { ...snapshot.account, workspaces: data };
        },
        owner,
      );
    },
  };
}

export type AccountSession = ReturnType<typeof createAccountSession>;
