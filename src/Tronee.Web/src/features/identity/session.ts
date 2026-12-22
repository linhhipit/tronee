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
  | { kind: 'loading' | 'checking' | 'guest' | 'expired' }
  | { kind: 'signing-out'; logoutId: number }
  | { kind: 'error'; error: unknown }
  | { kind: 'logout-error'; error: unknown; logoutId: number }
  | { kind: 'active'; account: Account };

export type LogoutStatus = 'completed' | 'superseded' | 'failed';
export type LogoutOutcome = {
  readonly status: LogoutStatus;
  readonly id: number;
};

export type SidReadResult =
  | { readonly ok: true; readonly fingerprint: string | null }
  | { readonly ok: false };

export type SessionSidStore = {
  read(): SidReadResult;
  write(fingerprint: string): boolean;
  clear(): boolean;
};

export const maxRecheckIntervalMs = 60_000;
const sidStorageKey = 'tronee.session-sid.v1';

const expired = () => new IdentityError(401, 'session_invalid');
const pendingLogoutError = () =>
  new IdentityError(503, 'logout_revocation_pending');
const storageUnavailable = () =>
  new IdentityError(503, 'session_storage_unavailable');

function fnv1a32(value: string, seed: number) {
  let hash = seed >>> 0;
  for (let i = 0; i < value.length; i++) {
    hash ^= value.charCodeAt(i);
    hash = Math.imul(hash, 0x01000193) >>> 0;
  }
  return hash.toString(16).padStart(8, '0');
}

export function sidFingerprint(sid: string) {
  return (
    'v1:' +
    fnv1a32(`0:${sid}`, 0x811c9dc5) +
    fnv1a32(`1:${sid}`, 0x9e3779b1) +
    fnv1a32(`2:${sid}`, 0x85ebca77) +
    fnv1a32(`3:${sid}`, 0xc2b2ae3d)
  );
}

export function browserSessionSidStore(
  storage?: Storage | null,
): SessionSidStore {
  function target(): Storage | null {
    if (storage !== undefined) return storage;
    try {
      return globalThis.localStorage ?? null;
    } catch {
      return null;
    }
  }
  return {
    read(): SidReadResult {
      const store = target();
      if (!store) return { ok: false };
      try {
        const value = store.getItem(sidStorageKey);
        return {
          ok: true,
          fingerprint: typeof value === 'string' && value ? value : null,
        };
      } catch {
        return { ok: false };
      }
    },
    write(fingerprint: string): boolean {
      const store = target();
      if (!store) return false;
      try {
        store.setItem(sidStorageKey, fingerprint);
        return store.getItem(sidStorageKey) === fingerprint;
      } catch {
        return false;
      }
    },
    clear(): boolean {
      const store = target();
      if (!store) return false;
      try {
        store.removeItem(sidStorageKey);
        return true;
      } catch {
        return false;
      }
    },
  };
}

function isAccessExpired(current: Access) {
  return !(Date.parse(current.expiresAt) > Date.now());
}

function tokenClaims(current: Access) {
  // Read opaque sub/sid claims only to detect account switches and target
  // session identity client-side. The API validates every token.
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

function accessSidFingerprint(current: Access | null) {
  const sid = current ? tokenClaims(current)?.sid : null;
  return sid ? sidFingerprint(sid) : null;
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

type AccountReadResult =
  | {
      readonly kind: 'ok';
      readonly profile: Profile;
      readonly workspaces: WorkspaceAccess;
    }
  | { readonly kind: 'unauthorized'; readonly error: IdentityError }
  | { readonly kind: 'error'; readonly error: unknown };

async function readAccountResponses(
  api: IdentityApi,
  accessToken: string,
): Promise<AccountReadResult> {
  const [profileSettled, workspacesSettled] = await Promise.allSettled([
    api.protectedRequest('/api/auth/me', accessToken),
    api.protectedRequest('/api/auth/workspaces', accessToken),
  ]);

  let unauthorizedError: IdentityError | null = null;
  let otherError: unknown = null;

  async function inspect<T>(
    settled: PromiseSettledResult<Response>,
  ): Promise<T | null> {
    if (settled.status === 'rejected') {
      const reason: unknown = settled.reason;
      if (reason instanceof IdentityError && reason.status === 401) {
        unauthorizedError ??= reason;
      } else if (otherError === null) {
        otherError = reason;
      }
      return null;
    }
    if (settled.value.status === 401) {
      try {
        await accountResponse<T>(settled.value);
      } catch (error) {
        unauthorizedError ??=
          error instanceof IdentityError && error.status === 401
            ? error
            : expired();
      }
      return null;
    }
    try {
      return await accountResponse<T>(settled.value);
    } catch (error) {
      if (error instanceof IdentityError && error.status === 401) {
        unauthorizedError ??= error;
      } else if (otherError === null) {
        otherError = error;
      }
      return null;
    }
  }

  const [profile, workspaces] = await Promise.all([
    inspect<Profile>(profileSettled),
    inspect<WorkspaceAccess>(workspacesSettled),
  ]);

  // Always prioritize 401 over network/5xx failures from the sibling request.
  if (unauthorizedError) {
    return { kind: 'unauthorized', error: unauthorizedError };
  }
  if (otherError !== null) {
    return { kind: 'error', error: otherError };
  }
  if (!isValidAccount(profile, workspaces)) {
    return {
      kind: 'error',
      error: new IdentityError(502, 'response_invalid'),
    };
  }
  return { kind: 'ok', profile, workspaces: workspaces! };
}

async function revokeCookie(api: IdentityApi) {
  try {
    // Only 204 (enforced by api.logout) or 401 confirms server-side revocation.
    await api.logout();
  } catch (error) {
    if (!(error instanceof IdentityError && error.status === 401)) throw error;
  }
}

type ActiveBundle = {
  readonly key: number;
  readonly access: Access;
  readonly account: Account;
};

type PendingLogout = {
  readonly id: number;
  readonly targetSidFp: string | null;
};

export function createAccountSession(
  api: IdentityApi,
  lock: SessionLock,
  notifyChange: () => void = () => {},
  options?: {
    readonly recheckIntervalMs?: number;
    readonly sidStore?: SessionSidStore;
  },
) {
  const recheckIntervalMs = Math.min(
    maxRecheckIntervalMs,
    Math.max(1, options?.recheckIntervalMs ?? maxRecheckIntervalMs),
  );
  const sidStore = options?.sidStore ?? browserSessionSidStore();

  // Atomic active identity bundle: token, key, profile, and workspaces only
  // exist and change together inside commitActive().
  let committed: ActiveBundle | null = null;
  let everActive = false;
  let generation = 0;
  let lifecycle = 0;
  let logoutSeq = 0;
  let pendingLogout: PendingLogout | null = null;
  let snapshot: Snapshot = { kind: 'loading' };
  let bootstrap: Promise<void> | undefined;
  let checking: Promise<void> | undefined;
  let renewal:
    | {
        readonly key: number;
        readonly owner: number;
        readonly promise: Promise<Access>;
      }
    | undefined;
  let verifying:
    | {
        readonly key: number;
        readonly owner: number;
        readonly accessToken: string;
        readonly promise: Promise<void>;
      }
    | undefined;
  let inFlightLogout: Promise<LogoutOutcome> | undefined;
  let periodicTimer: ReturnType<typeof setInterval> | undefined;
  let connected = false;
  let disposed = false;
  // Listeners belong to the store (React useSyncExternalStore), never cleared
  // by disconnect/dispose so enabled true -> false -> true keeps consumers synced.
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
    committed = null;
    renewal = undefined;
    verifying = undefined;
    bootstrap = undefined;
    checking = undefined;
  }

  function clear(kind: 'guest' | 'expired') {
    if (kind === 'guest') everActive = false;
    pendingLogout = null;
    invalidate();
    publish({ kind });
  }

  function enterChecking(key: number, owner: number) {
    if (!isCurrent(key, owner)) return;
    committed = null;
    if (snapshot.kind !== 'checking') {
      publish({ kind: 'checking' });
    }
  }

  function failToError(key: number, owner: number, error: unknown) {
    if (!isCurrent(key, owner)) return;
    committed = null;
    publish({ kind: 'error', error });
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
      const id = pendingLogout?.id ?? snapshot.logoutId;
      publish({
        kind: 'logout-error',
        error: pendingLogoutError(),
        logoutId: id,
      });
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
    if (!connected) return;
    connected = false;
    globalThis.removeEventListener?.('focus', onFocusOrOnline);
    globalThis.removeEventListener?.('online', onFocusOrOnline);
    globalThis.document?.removeEventListener(
      'visibilitychange',
      onVisibilityChange,
    );
  }

  // Serializes refresh under mutex and records the refreshed sid fingerprint
  // under the same mutex. Returns the new token locally without mutating committed.
  async function refreshUnderLock(key: number, owner: number): Promise<Access> {
    requireCurrent(key, owner);
    if (renewal && renewal.key === key && renewal.owner === owner) {
      return renewal.promise;
    }
    const promise = lock(async () => {
      requireCurrent(key, owner);
      const next = await api.refresh();
      const fp = accessSidFingerprint(next);
      if (fp) sidStore.write(fp);
      requireCurrent(key, owner);
      return next;
    });
    const entry = { key, owner, promise };
    renewal = entry;
    const release = () => {
      if (renewal === entry) renewal = undefined;
    };
    void promise.then(release, release);
    return promise;
  }

  function commitActive(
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
    const prevAccount = snapshot.kind === 'active' ? snapshot.account : null;
    const unchanged =
      prevAccount !== null &&
      !switched &&
      prevAccount.key === nextKey &&
      JSON.stringify(prevAccount.profile) === JSON.stringify(profile) &&
      JSON.stringify(prevAccount.workspaces) === JSON.stringify(workspaces);
    const nextAccount: Account = unchanged
      ? prevAccount
      : { key: nextKey, profile, workspaces };
    committed = { key: nextKey, access: token, account: nextAccount };
    everActive = true;
    pendingLogout = null;
    if (!unchanged) {
      publish({ kind: 'active', account: nextAccount });
    }
  }

  async function verifyAndCommitToken(
    key: number,
    owner: number,
    previousAccess: Access | null,
    previousProfileId: string | null,
    token: Access,
  ): Promise<void> {
    requireCurrent(key, owner);
    if (
      committed &&
      committed.key === key &&
      committed.access.accessToken === token.accessToken &&
      snapshot.kind === 'active'
    ) {
      return;
    }
    if (
      verifying &&
      verifying.key === key &&
      verifying.owner === owner &&
      verifying.accessToken === token.accessToken
    ) {
      return verifying.promise;
    }
    const promise = (async () => {
      const read = await readAccountResponses(api, token.accessToken);
      requireCurrent(key, owner);
      if (read.kind === 'unauthorized') {
        clear('expired');
        throw read.error;
      }
      if (read.kind === 'error') {
        failToError(key, owner, read.error);
        throw read.error;
      }
      commitActive(
        key,
        owner,
        previousAccess,
        previousProfileId,
        token,
        read.profile,
        read.workspaces,
      );
    })();
    const entry = { key, owner, accessToken: token.accessToken, promise };
    verifying = entry;
    const release = () => {
      if (verifying === entry) verifying = undefined;
    };
    void promise.then(release, release);
    return promise;
  }

  async function restore() {
    if (disposed) return;
    if (bootstrap) return bootstrap;
    const owner = lifecycle;
    const startBundle = committed;
    const previousAccess = startBundle?.access ?? null;
    const previousProfileId = startBundle?.account.profile.id ?? null;
    let activeKey = generation;
    if (!startBundle) {
      committed = null;
      publish({ kind: 'loading' });
    }
    const pending = (async () => {
      try {
        let token = previousAccess;
        let canRefresh = true;
        if (!token || isAccessExpired(token)) {
          token = await refreshUnderLock(activeKey, owner);
          canRefresh = false;
        }
        requireCurrent(activeKey, owner);
        if (previousAccess && !sameSession(previousAccess, token)) {
          generation++;
          activeKey = generation;
          enterChecking(activeKey, owner);
        }
        let read = await readAccountResponses(api, token.accessToken);
        requireCurrent(activeKey, owner);
        if (read.kind === 'unauthorized' && canRefresh) {
          enterChecking(activeKey, owner);
          token = await refreshUnderLock(activeKey, owner);
          requireCurrent(activeKey, owner);
          if (previousAccess && !sameSession(previousAccess, token)) {
            generation++;
            activeKey = generation;
          }
          read = await readAccountResponses(api, token.accessToken);
          requireCurrent(activeKey, owner);
        }
        if (read.kind === 'unauthorized') {
          clear(everActive ? 'expired' : 'guest');
          return;
        }
        if (read.kind === 'error') {
          if (snapshot.kind !== 'active') {
            failToError(activeKey, owner, read.error);
          }
          return;
        }
        commitActive(
          activeKey,
          owner,
          previousAccess,
          previousProfileId,
          token,
          read.profile,
          read.workspaces,
        );
      } catch (error) {
        if (!isCurrent(activeKey, owner)) return;
        if (error instanceof IdentityError && error.status === 401) {
          clear(everActive ? 'expired' : 'guest');
        } else if (snapshot.kind !== 'active') {
          failToError(activeKey, owner, error);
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
    if (disposed) return;
    if (snapshot.kind === 'error') {
      await restore();
      return;
    }
    if (snapshot.kind !== 'active' || !committed) return;
    if (checking) return checking;
    const owner = lifecycle;
    let activeKey = generation;
    const startBundle = committed;
    const previousAccess = startBundle.access;
    const previousProfileId = startBundle.account.profile.id;
    const pending = (async () => {
      try {
        if (isAccessExpired(previousAccess)) {
          const next = await refreshUnderLock(activeKey, owner);
          requireCurrent(activeKey, owner);
          if (!sameSession(previousAccess, next)) {
            generation++;
            activeKey = generation;
            enterChecking(activeKey, owner);
          }
          const read = await readAccountResponses(api, next.accessToken);
          requireCurrent(activeKey, owner);
          if (read.kind === 'unauthorized') {
            clear('expired');
            return;
          }
          if (read.kind === 'error') {
            // If we already hid profile on session switch, move to error;
            // otherwise keep current active state on transient 5xx/network.
            if (snapshot.kind !== 'active') {
              failToError(activeKey, owner, read.error);
            }
            return;
          }
          commitActive(
            activeKey,
            owner,
            previousAccess,
            previousProfileId,
            next,
            read.profile,
            read.workspaces,
          );
          return;
        }

        const initial = await readAccountResponses(
          api,
          previousAccess.accessToken,
        );
        requireCurrent(activeKey, owner);
        if (initial.kind === 'ok') {
          commitActive(
            activeKey,
            owner,
            previousAccess,
            previousProfileId,
            previousAccess,
            initial.profile,
            initial.workspaces,
          );
          return;
        }
        if (initial.kind === 'error') {
          // Transient 5xx/network without 401 keeps current active state.
          return;
        }

        // Any 401 hides the profile immediately before attempting one refresh.
        enterChecking(activeKey, owner);
        const refreshed = await refreshUnderLock(activeKey, owner);
        requireCurrent(activeKey, owner);
        if (!sameSession(previousAccess, refreshed)) {
          generation++;
          activeKey = generation;
        }
        const retry = await readAccountResponses(api, refreshed.accessToken);
        requireCurrent(activeKey, owner);
        if (retry.kind === 'unauthorized') {
          clear('expired');
          return;
        }
        if (retry.kind === 'error') {
          failToError(activeKey, owner, retry.error);
          return;
        }
        commitActive(
          activeKey,
          owner,
          previousAccess,
          previousProfileId,
          refreshed,
          retry.profile,
          retry.workspaces,
        );
      } catch (error) {
        if (!isCurrent(activeKey, owner)) return;
        if (error instanceof IdentityError && error.status === 401) {
          clear('expired');
        } else if (snapshot.kind !== 'active') {
          // After hiding profile (e.g. 401 or session switch), refresh 5xx/network
          // moves to error with retry instead of restoring active.
          failToError(activeKey, owner, error);
        }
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
    const startBundle = committed;
    if (!startBundle || startBundle.key !== key || snapshot.kind !== 'active') {
      throw expired();
    }
    const previous = startBundle.access;
    const previousProfileId = startBundle.account.profile.id;

    if (isAccessExpired(previous)) {
      enterChecking(key, owner);
      let next: Access;
      try {
        next = await refreshUnderLock(key, owner);
      } catch (error) {
        if (isCurrent(key, owner)) {
          if (error instanceof IdentityError && error.status === 401) {
            clear('expired');
          } else {
            failToError(key, owner, error);
          }
        }
        throw error;
      }
      requireCurrent(key, owner);
      if (!sameSession(previous, next)) {
        clear('expired');
        throw expired();
      }
      init?.signal?.throwIfAborted();
      const response = await api.protectedRequest(path, next.accessToken, init);
      requireCurrent(key, owner);
      if (response.status === 401) {
        clear('expired');
        throw expired();
      }
      await verifyAndCommitToken(key, owner, previous, previousProfileId, next);
      return response;
    }

    const response = await api.protectedRequest(
      path,
      previous.accessToken,
      init,
    );
    requireCurrent(key, owner);
    if (response.status !== 401) return response;

    // Immediately hide profile on 401 before attempting one shared refresh.
    enterChecking(key, owner);
    init?.signal?.throwIfAborted();
    let next: Access;
    try {
      next = await refreshUnderLock(key, owner);
    } catch (error) {
      if (isCurrent(key, owner)) {
        if (error instanceof IdentityError && error.status === 401) {
          clear('expired');
        } else {
          failToError(key, owner, error);
        }
      }
      throw error;
    }
    requireCurrent(key, owner);
    if (!sameSession(previous, next)) {
      clear('expired');
      throw expired();
    }
    init?.signal?.throwIfAborted();
    const retry = await api.protectedRequest(path, next.accessToken, init);
    requireCurrent(key, owner);
    if (retry.status === 401) {
      clear('expired');
      throw expired();
    }
    await verifyAndCommitToken(key, owner, previous, previousProfileId, next);
    return retry;
  }

  async function login(input: Parameters<IdentityApi['login']>[0]) {
    const owner = lifecycle;
    const issued = await lock(async () => {
      if (disposed || owner !== lifecycle) throw expired();
      const result = await api.login(input);
      const fp = accessSidFingerprint(result);
      if (fp) sidStore.write(fp);
      return result;
    });
    if (disposed || owner !== lifecycle) throw expired();
    pendingLogout = null;
    invalidate();
    const key = generation;
    publish({ kind: 'loading' });
    notifyChange();
    try {
      let token = issued;
      let read = await readAccountResponses(api, token.accessToken);
      requireCurrent(key, owner);
      if (read.kind === 'unauthorized') {
        enterChecking(key, owner);
        token = await refreshUnderLock(key, owner);
        requireCurrent(key, owner);
        if (!sameSession(issued, token)) {
          clear('expired');
          throw expired();
        }
        read = await readAccountResponses(api, token.accessToken);
        requireCurrent(key, owner);
      }
      if (read.kind === 'unauthorized') {
        clear('expired');
        throw read.error;
      }
      if (read.kind === 'error') {
        failToError(key, owner, read.error);
        throw read.error;
      }
      commitActive(
        key,
        owner,
        issued,
        null,
        token,
        read.profile,
        read.workspaces,
      );
    } catch (error) {
      if (isCurrent(key, owner)) {
        if (error instanceof IdentityError && error.status === 401) {
          clear('expired');
        } else {
          failToError(key, owner, error);
        }
      }
      throw error;
    }
  }

  async function logout(): Promise<LogoutOutcome> {
    if (disposed) {
      return { status: 'failed', id: pendingLogout?.id ?? 0 };
    }
    if (inFlightLogout) return inFlightLogout;
    const owner = lifecycle;
    const target: PendingLogout =
      pendingLogout &&
      (snapshot.kind === 'logout-error' || snapshot.kind === 'signing-out')
        ? pendingLogout
        : {
            id: ++logoutSeq,
            targetSidFp: committed
              ? accessSidFingerprint(committed.access)
              : null,
          };
    pendingLogout = target;
    invalidate();
    const key = generation;
    publish({ kind: 'signing-out', logoutId: target.id });
    const pending: Promise<LogoutOutcome> = lock(
      async (): Promise<LogoutOutcome> => {
        if (!isCurrent(key, owner)) {
          return { status: 'failed', id: target.id };
        }
        const stored = sidStore.read();
        if (!stored.ok || !target.targetSidFp) {
          throw storageUnavailable();
        }
        if (stored.fingerprint !== target.targetSidFp) {
          clear('expired');
          return { status: 'superseded', id: target.id };
        }
        await revokeCookie(api);
        sidStore.clear();
        if (!isCurrent(key, owner)) {
          return { status: 'failed', id: target.id };
        }
        clear('guest');
        notifyChange();
        return { status: 'completed', id: target.id };
      },
    ).catch((error: unknown) => {
      if (isCurrent(key, owner)) {
        publish({ kind: 'logout-error', error, logoutId: target.id });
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
    const startBundle = committed;
    if (!startBundle || startBundle.key !== key || snapshot.kind !== 'active') {
      throw expired();
    }
    const data = await accountResponse<WorkspaceAccess>(
      await request(key, '/api/auth/workspaces'),
    );
    requireCurrent(key, owner);
    if (
      !committed ||
      committed.key !== key ||
      snapshot.kind !== 'active' ||
      !sameSession(startBundle.access, committed.access) ||
      !Array.isArray(data?.allowedWorkspaces) ||
      !Array.isArray(data.adminPermissions) ||
      typeof data.requiresAdminMfa !== 'boolean'
    ) {
      return;
    }
    if (JSON.stringify(data) !== JSON.stringify(committed.account.workspaces)) {
      const nextAccount: Account = { ...committed.account, workspaces: data };
      committed = { ...committed, account: nextAccount };
      publish({ kind: 'active', account: nextAccount });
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
