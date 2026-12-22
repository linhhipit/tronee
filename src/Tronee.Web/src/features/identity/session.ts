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

export const maxRecheckIntervalMs = 60_000;

const expired = () => new IdentityError(401, 'session_invalid');
const pendingLogoutError = () =>
  new IdentityError(503, 'logout_revocation_pending');
const unverifiedLogoutTarget = () =>
  new IdentityError(503, 'logout_session_unverified');

function isAccessExpired(current: Access) {
  return !(Date.parse(current.expiresAt) > Date.now());
}

function tokenClaims(current: Access) {
  // Decode JWT payload claims (no client-side signature check; the API validates
  // every token) to obtain sid/sub for account-switch detection and target logout.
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

type AccountReadResult =
  | {
      readonly kind: 'ok';
      readonly profile: Profile;
      readonly workspaces: WorkspaceAccess;
    }
  | { readonly kind: 'unauthorized'; readonly error: IdentityError }
  | { readonly kind: 'error'; readonly error: unknown };

function readAccountResponses(
  api: IdentityApi,
  accessToken: string,
  onUnauthorized?: () => void,
): Promise<AccountReadResult> {
  return new Promise<AccountReadResult>((resolve) => {
    let done = false;
    let finished = 0;
    let profile: Profile | null = null;
    let workspaces: WorkspaceAccess | null = null;
    let otherError: unknown = null;

    function triggerUnauthorized(error: IdentityError) {
      if (done) return;
      done = true;
      // Hide profile and advance generation synchronously on the first 401,
      // without waiting for the sibling request or either response body.
      onUnauthorized?.();
      resolve({ kind: 'unauthorized', error });
    }

    function maybeFinish() {
      if (done || finished < 2) return;
      done = true;
      if (otherError !== null) {
        resolve({ kind: 'error', error: otherError });
        return;
      }
      if (!isValidAccount(profile, workspaces)) {
        resolve({
          kind: 'error',
          error: new IdentityError(502, 'response_invalid'),
        });
        return;
      }
      resolve({ kind: 'ok', profile, workspaces: workspaces! });
    }

    function runOne<T>(
      path: '/api/auth/me' | '/api/auth/workspaces',
      assign: (value: T) => void,
    ) {
      let req: Promise<Response>;
      try {
        req = api.protectedRequest(path, accessToken);
      } catch (error) {
        if (error instanceof IdentityError && error.status === 401) {
          triggerUnauthorized(error);
        } else {
          if (otherError === null) otherError = error;
          finished++;
          maybeFinish();
        }
        return;
      }
      req.then(
        (response) => {
          if (done) return;
          if (response.status === 401) {
            triggerUnauthorized(expired());
            return;
          }
          accountResponse<T>(response).then(
            (value) => {
              if (done) return;
              assign(value);
              finished++;
              maybeFinish();
            },
            (error: unknown) => {
              if (done) return;
              if (error instanceof IdentityError && error.status === 401) {
                triggerUnauthorized(error);
                return;
              }
              if (otherError === null) otherError = error;
              finished++;
              maybeFinish();
            },
          );
        },
        (error: unknown) => {
          if (done) return;
          if (error instanceof IdentityError && error.status === 401) {
            triggerUnauthorized(error);
            return;
          }
          if (otherError === null) otherError = error;
          finished++;
          maybeFinish();
        },
      );
    }

    runOne<Profile>('/api/auth/me', (value) => {
      profile = value;
    });
    runOne<WorkspaceAccess>('/api/auth/workspaces', (value) => {
      workspaces = value;
    });
  });
}

async function revokeSessionOnServer(
  api: IdentityApi,
  sessionId: string,
): Promise<'completed' | 'superseded'> {
  try {
    // Server enforces target sessionId match: 204 completes, 409 session_superseded
    // preserves the newer browser cookie without revoking it.
    await api.logout(sessionId);
    return 'completed';
  } catch (error) {
    if (error instanceof IdentityError) {
      if (error.status === 401) return 'completed';
      if (error.status === 409 && error.code === 'session_superseded') {
        return 'superseded';
      }
    }
    throw error;
  }
}

type ActiveBundle = {
  readonly key: number;
  readonly access: Access;
  readonly account: Account;
};

type PendingLogout = {
  readonly id: number;
  readonly targetSessionId: string | null;
};

type RequestRecovery = {
  readonly fromGen: number;
  readonly checkingGen: number;
  readonly owner: number;
  readonly previousAccess: Access;
  readonly previousProfileId: string;
  readonly refreshPromise: Promise<Access>;
  callers: number;
};

export function createAccountSession(
  api: IdentityApi,
  lock: SessionLock,
  notifyChange: () => void = () => {},
  options?: {
    readonly recheckIntervalMs?: number;
  },
) {
  const recheckIntervalMs = Math.min(
    maxRecheckIntervalMs,
    Math.max(1, options?.recheckIntervalMs ?? maxRecheckIntervalMs),
  );

  // Single monotonic generation counter incremented on every state transition
  // (checking, guest, expired, error, signing-out, logout-error, and every new
  // active bundle commit including workspace updates).
  let committed: ActiveBundle | null = null;
  let everActive = false;
  let generation = 0;
  let lifecycle = 0;
  let logoutSeq = 0;
  let pendingLogout: PendingLogout | null = null;
  let snapshot: Snapshot = { kind: 'loading' };
  let bootstrap: Promise<void> | undefined;
  let checking: Promise<void> | undefined;
  let guestCheck: Promise<void> | undefined;
  let renewal:
    | {
        readonly gen: number;
        readonly owner: number;
        readonly promise: Promise<Access>;
      }
    | undefined;
  let recovery: RequestRecovery | undefined;
  let verifying:
    | {
        readonly gen: number;
        readonly owner: number;
        readonly accessToken: string;
        readonly promise: Promise<void>;
      }
    | undefined;
  let inFlightLogout: Promise<LogoutOutcome> | undefined;
  let periodicTimer: ReturnType<typeof setInterval> | undefined;
  let connected = false;
  let disposed = false;
  // Store-owned listeners (React useSyncExternalStore) survive provider
  // disconnect/reconnect (enabled true -> false -> true).
  const listeners = new Set<() => void>();

  function publish(value: Snapshot) {
    snapshot = value;
    if (!disposed) for (const listener of listeners) listener();
  }

  function isCurrent(gen: number, owner: number) {
    return !disposed && owner === lifecycle && gen === generation;
  }

  function requireCurrent(gen: number, owner: number) {
    if (!isCurrent(gen, owner)) throw expired();
  }

  function bumpGeneration() {
    generation++;
    committed = null;
    renewal = undefined;
    recovery = undefined;
    verifying = undefined;
    bootstrap = undefined;
    checking = undefined;
    guestCheck = undefined;
    return generation;
  }

  function enterChecking(expectedGen: number, owner: number): number | null {
    if (!isCurrent(expectedGen, owner)) return null;
    const nextGen = bumpGeneration();
    publish({ kind: 'checking' });
    return nextGen;
  }

  function clear(kind: 'guest' | 'expired') {
    if (kind === 'guest') everActive = false;
    pendingLogout = null;
    bumpGeneration();
    publish({ kind });
  }

  function failToError(expectedGen: number, owner: number, error: unknown) {
    if (!isCurrent(expectedGen, owner)) return;
    bumpGeneration();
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
      bumpGeneration();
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
    bumpGeneration();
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

  // Runs refresh under mutex and returns the token locally without mutating committed.
  async function refreshUnderLock(gen: number, owner: number): Promise<Access> {
    requireCurrent(gen, owner);
    if (renewal && renewal.gen === gen && renewal.owner === owner) {
      return renewal.promise;
    }
    const promise = lock(async () => {
      requireCurrent(gen, owner);
      const next = await api.refresh();
      requireCurrent(gen, owner);
      return next;
    });
    const entry = { gen, owner, promise };
    renewal = entry;
    const release = () => {
      if (renewal === entry) renewal = undefined;
    };
    void promise.then(release, release);
    return promise;
  }

  function commitActive(
    expectedGen: number,
    owner: number,
    token: Access,
    profile: Profile,
    workspaces: WorkspaceAccess,
  ) {
    requireCurrent(expectedGen, owner);
    const sameActiveBundle =
      snapshot.kind === 'active' &&
      committed !== null &&
      committed.key === expectedGen &&
      committed.access.accessToken === token.accessToken &&
      JSON.stringify(committed.account.profile) === JSON.stringify(profile) &&
      JSON.stringify(committed.account.workspaces) ===
        JSON.stringify(workspaces);
    if (sameActiveBundle) return;

    // Every new committed bundle advances generation atomically with token, key,
    // profile, and workspaces so stale-generation responses are always rejected.
    const nextGen = bumpGeneration();
    const nextAccount: Account = { key: nextGen, profile, workspaces };
    committed = { key: nextGen, access: token, account: nextAccount };
    everActive = true;
    pendingLogout = null;
    publish({ kind: 'active', account: nextAccount });
  }

  async function verifyAndCommitToken(
    expectedGen: number,
    owner: number,
    token: Access,
  ): Promise<void> {
    requireCurrent(expectedGen, owner);
    if (
      verifying &&
      verifying.gen === expectedGen &&
      verifying.owner === owner &&
      verifying.accessToken === token.accessToken
    ) {
      return verifying.promise;
    }
    const promise = (async () => {
      const read = await readAccountResponses(api, token.accessToken);
      requireCurrent(expectedGen, owner);
      if (read.kind === 'unauthorized') {
        clear('expired');
        throw read.error;
      }
      if (read.kind === 'error') {
        failToError(expectedGen, owner, read.error);
        throw read.error;
      }
      commitActive(expectedGen, owner, token, read.profile, read.workspaces);
    })();
    const entry = {
      gen: expectedGen,
      owner,
      accessToken: token.accessToken,
      promise,
    };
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
    let activeGen = generation;
    if (!startBundle) {
      activeGen = bumpGeneration();
      publish({ kind: 'loading' });
    }
    const pending = (async () => {
      try {
        let token = previousAccess;
        let canRefresh = true;
        if (!token || isAccessExpired(token)) {
          token = await refreshUnderLock(activeGen, owner);
          canRefresh = false;
        }
        requireCurrent(activeGen, owner);
        if (previousAccess && !sameSession(previousAccess, token)) {
          const nextGen = enterChecking(activeGen, owner);
          if (nextGen === null) return;
          activeGen = nextGen;
        }
        let read = await readAccountResponses(api, token.accessToken, () => {
          if (canRefresh) {
            const nextGen = enterChecking(activeGen, owner);
            if (nextGen !== null) activeGen = nextGen;
          }
        });
        requireCurrent(activeGen, owner);
        if (read.kind === 'unauthorized' && canRefresh) {
          token = await refreshUnderLock(activeGen, owner);
          requireCurrent(activeGen, owner);
          read = await readAccountResponses(api, token.accessToken);
          requireCurrent(activeGen, owner);
        }
        if (read.kind === 'unauthorized') {
          clear(everActive ? 'expired' : 'guest');
          return;
        }
        if (read.kind === 'error') {
          if (snapshot.kind !== 'active') {
            failToError(activeGen, owner, read.error);
          }
          return;
        }
        commitActive(activeGen, owner, token, read.profile, read.workspaces);
      } catch (error) {
        if (!isCurrent(activeGen, owner)) return;
        if (error instanceof IdentityError && error.status === 401) {
          clear(everActive ? 'expired' : 'guest');
        } else if (snapshot.kind !== 'active') {
          failToError(activeGen, owner, error);
        }
      }
    })();
    bootstrap = pending;
    void pending.finally(() => {
      if (bootstrap === pending) bootstrap = undefined;
    });
    return pending;
  }

  async function checkFromGuest() {
    if (disposed || snapshot.kind !== 'guest') return;
    if (guestCheck) return guestCheck;
    const owner = lifecycle;
    const startGen = generation;
    const pending = (async () => {
      try {
        const token = await refreshUnderLock(startGen, owner);
        requireCurrent(startGen, owner);
        const read = await readAccountResponses(api, token.accessToken);
        requireCurrent(startGen, owner);
        if (read.kind === 'ok') {
          commitActive(startGen, owner, token, read.profile, read.workspaces);
        }
        // On 401 or transient 5xx/network, stay silently in guest.
      } catch {
        // Keep guest silently if no active session exists or network is down.
      }
    })();
    guestCheck = pending;
    void pending.finally(() => {
      if (guestCheck === pending) guestCheck = undefined;
    });
    return pending;
  }

  async function recheck() {
    if (disposed) return;
    if (snapshot.kind === 'error') {
      await restore();
      return;
    }
    if (snapshot.kind === 'checking') {
      if (!checking && !bootstrap && !recovery) {
        await restore();
      }
      return;
    }
    if (snapshot.kind === 'guest') {
      await checkFromGuest();
      return;
    }
    if (snapshot.kind !== 'active' || !committed) return;
    if (checking) return checking;
    const owner = lifecycle;
    let activeGen = generation;
    const startBundle = committed;
    const previousAccess = startBundle.access;
    const pending = (async () => {
      try {
        if (isAccessExpired(previousAccess)) {
          const next = await refreshUnderLock(activeGen, owner);
          requireCurrent(activeGen, owner);
          if (!sameSession(previousAccess, next)) {
            const nextGen = enterChecking(activeGen, owner);
            if (nextGen === null) return;
            activeGen = nextGen;
          }
          const read = await readAccountResponses(api, next.accessToken);
          requireCurrent(activeGen, owner);
          if (read.kind === 'unauthorized') {
            clear('expired');
            return;
          }
          if (read.kind === 'error') {
            if (snapshot.kind !== 'active') {
              failToError(activeGen, owner, read.error);
            }
            return;
          }
          commitActive(activeGen, owner, next, read.profile, read.workspaces);
          return;
        }

        const initial = await readAccountResponses(
          api,
          previousAccess.accessToken,
          () => {
            // Hide synchronously on the first 401 before waiting on sibling
            // request or response body.
            const nextGen = enterChecking(activeGen, owner);
            if (nextGen !== null) activeGen = nextGen;
          },
        );
        requireCurrent(activeGen, owner);
        if (initial.kind === 'ok') {
          commitActive(
            activeGen,
            owner,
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

        // 401 already synchronously hid profile and bumped activeGen above.
        const refreshed = await refreshUnderLock(activeGen, owner);
        requireCurrent(activeGen, owner);
        const retry = await readAccountResponses(api, refreshed.accessToken);
        requireCurrent(activeGen, owner);
        if (retry.kind === 'unauthorized') {
          clear('expired');
          return;
        }
        if (retry.kind === 'error') {
          failToError(activeGen, owner, retry.error);
          return;
        }
        commitActive(
          activeGen,
          owner,
          refreshed,
          retry.profile,
          retry.workspaces,
        );
      } catch (error) {
        if (!isCurrent(activeGen, owner)) return;
        if (error instanceof IdentityError && error.status === 401) {
          clear('expired');
        } else if (snapshot.kind !== 'active') {
          failToError(activeGen, owner, error);
        }
      }
    })();
    checking = pending;
    void pending.finally(() => {
      if (checking === pending) checking = undefined;
    });
    return pending;
  }

  function joinOrStartRecovery(
    sendGen: number,
    owner: number,
    previousAccess: Access,
    previousProfileId: string,
  ): RequestRecovery {
    if (
      recovery &&
      recovery.fromGen === sendGen &&
      recovery.owner === owner &&
      isCurrent(recovery.checkingGen, owner)
    ) {
      recovery.callers++;
      return recovery;
    }
    const checkingGen = enterChecking(sendGen, owner);
    if (checkingGen === null) throw expired();
    const refreshPromise = refreshUnderLock(checkingGen, owner);
    const slot: RequestRecovery = {
      fromGen: sendGen,
      checkingGen,
      owner,
      previousAccess,
      previousProfileId,
      refreshPromise,
      callers: 1,
    };
    recovery = slot;
    return slot;
  }

  async function recoverAndRetryRequest(
    slot: RequestRecovery,
    path: string,
    init?: RequestInit,
  ): Promise<Response> {
    const { checkingGen, owner, previousAccess } = slot;
    let decremented = false;
    const releaseCaller = () => {
      if (decremented) return;
      decremented = true;
      slot.callers = Math.max(0, slot.callers - 1);
      if (recovery === slot && slot.callers === 0) {
        recovery = undefined;
      }
    };
    try {
      init?.signal?.throwIfAborted();
      const next = await slot.refreshPromise;
      const alreadyCommittedSameToken = () =>
        !disposed &&
        owner === lifecycle &&
        committed !== null &&
        committed.access.accessToken === next.accessToken;
      if (!isCurrent(checkingGen, owner) && !alreadyCommittedSameToken()) {
        throw expired();
      }
      if (!sameSession(previousAccess, next)) {
        if (isCurrent(checkingGen, owner)) clear('expired');
        throw expired();
      }
      init?.signal?.throwIfAborted();
      const retry = await api.protectedRequest(path, next.accessToken, init);
      const stillValid =
        isCurrent(checkingGen, owner) || alreadyCommittedSameToken();
      if (!stillValid) throw expired();
      if (retry.status === 401) {
        clear('expired');
        throw expired();
      }
      releaseCaller();
      // Operation succeeded for the caller: run session profile verification
      // separately so verification failures only update snapshot and NEVER throw
      // away the caller's already-succeeded response.
      if (isCurrent(checkingGen, owner)) {
        await verifyAndCommitToken(checkingGen, owner, next).catch(() => {});
      }
      return retry;
    } catch (error) {
      releaseCaller();
      if (isCurrent(checkingGen, owner)) {
        if (error instanceof IdentityError && error.status === 401) {
          clear('expired');
        } else if (slot.callers === 0) {
          // Never leave snapshot stuck in 'checking' on abort or transport error.
          failToError(checkingGen, owner, error);
        }
      }
      throw error;
    }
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
      const slot = joinOrStartRecovery(key, owner, previous, previousProfileId);
      return await recoverAndRetryRequest(slot, path, init);
    }

    const response = await api.protectedRequest(
      path,
      previous.accessToken,
      init,
    );
    if (response.status === 401) {
      // Hide synchronously on 401 before waiting on any other operation.
      const slot = joinOrStartRecovery(key, owner, previous, previousProfileId);
      return await recoverAndRetryRequest(slot, path, init);
    }
    // Non-401 response from a superseded generation is discarded so stale-generation
    // data is never returned to the caller after a 401 or bundle transition.
    requireCurrent(key, owner);
    return response;
  }

  async function login(input: Parameters<IdentityApi['login']>[0]) {
    const owner = lifecycle;
    const issued = await lock(async () => {
      if (disposed || owner !== lifecycle) throw expired();
      return api.login(input);
    });
    if (disposed || owner !== lifecycle) throw expired();
    pendingLogout = null;
    let activeGen = bumpGeneration();
    publish({ kind: 'loading' });
    notifyChange();
    try {
      let token = issued;
      let read = await readAccountResponses(api, token.accessToken, () => {
        const nextGen = enterChecking(activeGen, owner);
        if (nextGen !== null) activeGen = nextGen;
      });
      requireCurrent(activeGen, owner);
      if (read.kind === 'unauthorized') {
        token = await refreshUnderLock(activeGen, owner);
        requireCurrent(activeGen, owner);
        if (!sameSession(issued, token)) {
          clear('expired');
          throw expired();
        }
        read = await readAccountResponses(api, token.accessToken);
        requireCurrent(activeGen, owner);
      }
      if (read.kind === 'unauthorized') {
        clear('expired');
        throw read.error;
      }
      if (read.kind === 'error') {
        failToError(activeGen, owner, read.error);
        throw read.error;
      }
      commitActive(activeGen, owner, token, read.profile, read.workspaces);
    } catch (error) {
      if (isCurrent(activeGen, owner)) {
        if (error instanceof IdentityError && error.status === 401) {
          clear('expired');
        } else {
          failToError(activeGen, owner, error);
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
            targetSessionId: committed
              ? (tokenClaims(committed.access)?.sid ?? null)
              : null,
          };
    pendingLogout = target;
    const key = bumpGeneration();
    publish({ kind: 'signing-out', logoutId: target.id });
    const pending: Promise<LogoutOutcome> = (async () => {
      try {
        const serverDecision = await lock(
          async (): Promise<'completed' | 'superseded' | 'stale'> => {
            if (!isCurrent(key, owner)) return 'stale';
            if (!target.targetSessionId) {
              throw unverifiedLogoutTarget();
            }
            return await revokeSessionOnServer(api, target.targetSessionId);
          },
        );
        if (serverDecision === 'stale' || !isCurrent(key, owner)) {
          return { status: 'failed', id: target.id };
        }
        if (serverDecision === 'superseded') {
          clear('expired');
          return { status: 'superseded', id: target.id };
        }
        // Publish guest only after the mutex has fully released so there is no
        // gap between snapshot 'guest' and the resolved LogoutOutcome.
        clear('guest');
        notifyChange();
        return { status: 'completed', id: target.id };
      } catch (error) {
        if (isCurrent(key, owner)) {
          bumpGeneration();
          publish({ kind: 'logout-error', error, logoutId: target.id });
        }
        throw error;
      }
    })();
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
    const response = await request(key, '/api/auth/workspaces');
    const data = await accountResponse<WorkspaceAccess>(response);
    // Reject any response whose send generation no longer matches the current
    // committed bundle (including same-session role/permission updates).
    if (
      !isCurrent(key, owner) ||
      !committed ||
      committed.key !== key ||
      snapshot.kind !== 'active' ||
      !Array.isArray(data?.allowedWorkspaces) ||
      !Array.isArray(data.adminPermissions) ||
      typeof data.requiresAdminMfa !== 'boolean'
    ) {
      return;
    }
    commitActive(key, owner, committed.access, committed.account.profile, data);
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
