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

export type LogoutStatus = 'completed' | 'failed';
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
// The server applied the write, but its account is no longer on screen.
const writeOutlivedSession = () =>
  new IdentityError(409, 'write_completed_session_changed');

function isRead(init?: RequestInit) {
  return ['GET', 'HEAD'].includes((init?.method ?? 'GET').toUpperCase());
}

function abortable<T>(promise: Promise<T>, signal?: AbortSignal | null) {
  if (!signal) return promise;
  return new Promise<T>((resolve, reject) => {
    const abort = () => reject(signal.reason);
    promise
      .then(resolve, reject)
      .finally(() => signal.removeEventListener('abort', abort));
    if (signal.aborted) abort();
    else signal.addEventListener('abort', abort, { once: true });
  });
}

// Reads the whole body, so every way to read it (json, blob, stream, clone, ...)
// comes after the session check that follows. A broken body keeps its status.
function readBody(response: Response) {
  const source = response.body?.getReader();
  const { status, statusText, headers } = response;
  const init = { status, statusText, headers };
  async function readAll() {
    if (!source) return response;
    const chunks: Uint8Array<ArrayBuffer>[] = [];
    try {
      for (;;) {
        const { done, value } = await source.read();
        if (done) return new Response(new Blob(chunks), init);
        chunks.push(value);
      }
    } catch (error) {
      const broken = new ReadableStream({
        start: (controller) => controller.error(error),
      });
      return new Response(broken, init);
    }
  }
  return {
    complete: readAll(),
    // Drops what is still to come. Nobody is left to handle a failed cleanup.
    cancel: () => void source?.cancel().catch(() => {}),
  };
}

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
  accessToken: string,
): Promise<'completed'> {
  try {
    // The bearer token lets the server revoke this session even after another tab
    // replaced or cleared the cookie. 409 means the session was not revoked, so it
    // stays a failed logout.
    await api.logout(sessionId, accessToken);
  } catch (error) {
    if (!(error instanceof IdentityError && error.status === 401)) throw error;
  }
  return 'completed';
}

type ActiveBundle = {
  readonly key: number;
  readonly access: Access;
  readonly account: Account;
};

type PendingLogout = {
  readonly id: number;
  readonly targetSessionId: string | null;
  readonly accessToken: string | null;
};

// One recovery turn sends at most one refresh, whoever needs it.
type Turn = { refresh?: Promise<Access> };

type Flow = { settled: Promise<void> };

type RequestRecovery = {
  readonly fromGen: number;
  readonly checkingGen: number;
  readonly owner: number;
  readonly previousAccess: Access;
  readonly refreshPromise: Promise<Access>;
  readonly settled: Promise<void>;
  readonly settle: () => void;
  committedGen: number | null;
  verification?: Promise<void>;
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
  // Advances on login, logout and account changes, not on a renewal of one session.
  let boundary = 0;
  let lastAccess: Access | null = null;
  // Tokens that the server answered with 401. A refresh in the same second can
  // return the same string again, and it must never be sent again (D57-164).
  const rejectedTokens = new Set<string>();
  // One entry per response whose body is still open. Each checks its session again
  // on every generation change, so no caller waits for a body it cannot get.
  const openDeliveries = new Set<() => void>();
  // Either a flow (restore, recheck, guest check, login) or a request recovery
  // owns the current turn. Later signals join the owner.
  let flow: Flow | undefined;
  let recovery: RequestRecovery | undefined;
  let turn: Turn | undefined;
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

  function needsRenewal(access: Access) {
    return rejectedTokens.has(access.accessToken) || isAccessExpired(access);
  }

  // Every account read goes through here, so none uses a rejected token, also
  // when the 401 of another request arrives while the account is being read.
  async function readAccount(
    { accessToken }: Access,
    onUnauthorized?: () => void,
  ): Promise<AccountReadResult> {
    if (!rejectedTokens.has(accessToken)) {
      const read = await readAccountResponses(api, accessToken, () => {
        rejectedTokens.add(accessToken);
        onUnauthorized?.();
      });
      if (read.kind !== 'ok' || !rejectedTokens.has(accessToken)) return read;
    }
    onUnauthorized?.();
    return { kind: 'unauthorized', error: expired() };
  }

  function requireCurrent(gen: number, owner: number) {
    if (!isCurrent(gen, owner)) throw expired();
  }

  function bumpGeneration() {
    generation++;
    committed = null;
    flow = undefined;
    recovery = undefined;
    turn = undefined;
    for (const checkAgain of openDeliveries) checkAgain();
    return generation;
  }

  function enterChecking(expectedGen: number, owner: number): number | null {
    if (!isCurrent(expectedGen, owner)) return null;
    // Hiding the profile does not end the turn or change its owner.
    const kept = { flow, turn };
    const nextGen = bumpGeneration();
    ({ flow, turn } = kept);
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

  function startFlow(body: () => Promise<void>): Promise<void> {
    const entry: Flow = { settled: Promise.resolve() };
    const run = (async () => {
      try {
        await body();
      } finally {
        if (flow === entry) {
          flow = undefined;
          turn = undefined;
        }
      }
    })();
    entry.settled = run.catch(() => {});
    flow = entry;
    return run;
  }

  // Refreshes once per turn under the mutex without changing the committed account.
  async function refreshOnce(gen: number, owner: number): Promise<Access> {
    requireCurrent(gen, owner);
    const current = (turn ??= {});
    const requireTurn = () => {
      if (disposed || owner !== lifecycle || turn !== current) throw expired();
    };
    current.refresh ??= lock(async () => {
      requireTurn();
      const next = await api.refresh(() => {
        // Hide the profile on the 401 status, before the body or mutex settles.
        if (turn === current && snapshot.kind === 'active') clear('expired');
      });
      requireTurn();
      return next;
    });
    return current.refresh;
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
    if (lastAccess && !sameSession(lastAccess, token)) boundary++;
    lastAccess = token;
    const nextGen = bumpGeneration();
    const nextAccount: Account = { key: nextGen, profile, workspaces };
    committed = { key: nextGen, access: token, account: nextAccount };
    everActive = true;
    pendingLogout = null;
    publish({ kind: 'active', account: nextAccount });
  }

  // Shared by restore and recheck. Reads the account with the current token, then
  // renews at most once.
  async function runCheck(
    startGen: number,
    owner: number,
    previous: Access | null,
  ) {
    let gen = startGen;
    const hide = () => {
      gen = enterChecking(gen, owner) ?? gen;
    };
    const end = () => {
      if (isCurrent(gen, owner)) clear(everActive ? 'expired' : 'guest');
    };
    try {
      if (previous && !needsRenewal(previous)) {
        const read = await readAccount(previous, hide);
        requireCurrent(gen, owner);
        if (read.kind === 'ok') {
          commitActive(gen, owner, previous, read.profile, read.workspaces);
          return;
        }
        // Transient 5xx/network without 401 keeps the current active state.
        if (read.kind === 'error') return;
      }
      const next = await refreshOnce(gen, owner);
      requireCurrent(gen, owner);
      if (previous && !sameSession(previous, next)) {
        boundary++;
        hide();
      }
      const read = await readAccount(next, end);
      requireCurrent(gen, owner);
      if (read.kind !== 'ok') throw read.error;
      commitActive(gen, owner, next, read.profile, read.workspaces);
    } catch (error) {
      if (!isCurrent(gen, owner)) return;
      if (error instanceof IdentityError && error.status === 401) end();
      else if (snapshot.kind !== 'active') failToError(gen, owner, error);
    }
  }

  async function restore(): Promise<void> {
    if (disposed) return;
    if (flow) return flow.settled;
    if (recovery) return recovery.settled;
    const owner = lifecycle;
    const previous = committed?.access ?? null;
    if (!previous) {
      // A refresh whose only caller aborted may still be running. Reuse it.
      const pending = turn;
      bumpGeneration();
      turn = pending;
      publish({ kind: 'loading' });
    }
    const gen = generation;
    return startFlow(() => runCheck(gen, owner, previous));
  }

  async function checkFromGuest() {
    const owner = lifecycle;
    const gen = generation;
    return startFlow(async () => {
      try {
        const token = await refreshOnce(gen, owner);
        requireCurrent(gen, owner);
        const read = await readAccount(token);
        requireCurrent(gen, owner);
        if (read.kind === 'ok') {
          commitActive(gen, owner, token, read.profile, read.workspaces);
        }
        // On 401 or transient 5xx/network, stay silently in guest.
      } catch {
        // Keep guest silently if no active session exists or network is down.
      }
    });
  }

  async function recheck(): Promise<void> {
    if (disposed) return;
    if (flow) return flow.settled;
    if (recovery) return;
    if (snapshot.kind === 'guest') return checkFromGuest();
    if (['active', 'checking', 'error'].includes(snapshot.kind)) {
      return restore();
    }
    // D57-164, clarifying D57-161: an expired tab ignores every signal. It shows
    // the profile again only after "Tiếp tục với phiên hiện tại" or a login.
  }

  function joinOrStartRecovery(
    sendGen: number,
    owner: number,
    previousAccess: Access,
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
    // Take the turn from a running recheck, including the refresh it started.
    flow = undefined;
    let settle = () => {};
    const settled = new Promise<void>((resolve) => {
      settle = resolve;
    });
    const slot: RequestRecovery = {
      fromGen: sendGen,
      checkingGen,
      owner,
      previousAccess,
      refreshPromise: refreshOnce(checkingGen, owner),
      settled,
      settle,
      committedGen: null,
      callers: 1,
    };
    recovery = slot;
    return slot;
  }

  function isSlotCurrent(slot: RequestRecovery) {
    return (
      isCurrent(slot.checkingGen, slot.owner) ||
      (slot.committedGen !== null && isCurrent(slot.committedGen, slot.owner))
    );
  }

  function verifySlot(slot: RequestRecovery, token: Access) {
    const { checkingGen, owner } = slot;
    slot.verification ??= (async () => {
      const read = await readAccount(token);
      if (!isCurrent(checkingGen, owner)) return;
      if (read.kind === 'unauthorized') clear('expired');
      else if (read.kind === 'error') {
        failToError(checkingGen, owner, read.error);
      } else {
        commitActive(checkingGen, owner, token, read.profile, read.workspaces);
        slot.committedGen = generation;
      }
    })();
    return slot.verification;
  }

  function releaseCaller(slot: RequestRecovery) {
    slot.callers--;
    if (slot.callers > 0) return;
    if (recovery === slot) {
      recovery = undefined;
      turn = undefined;
    }
    slot.settle();
  }

  // Leaves 'checking' at once when the last waiting caller aborts. A refresh in
  // flight stays shared, so a prompt retry does not rotate the cookie again.
  function abandonRecovery(slot: RequestRecovery, error: unknown) {
    const pending = turn;
    releaseCaller(slot);
    if (slot.callers > 0 || !isCurrent(slot.checkingGen, slot.owner)) return;
    failToError(slot.checkingGen, slot.owner, error);
    if (!pending?.refresh) return;
    turn = pending;
    const release = () => {
      if (turn === pending && !flow && !recovery) turn = undefined;
    };
    void pending.refresh.then(release, release);
  }

  // Once the server has answered a write, a later abort must not hide the outcome
  // or cut its body short. Returns the API promise itself: a wrapper would delay
  // hiding the profile after a 401.
  function send(path: string, bearer: string, init?: RequestInit) {
    const response = sendOnce(path, bearer, init);
    // Runs before the caller sees the 401 and decides how to recover.
    void response.then(
      ({ status }) => {
        if (status === 401) rejectedTokens.add(bearer);
      },
      () => {},
    );
    return response;
  }

  function sendOnce(path: string, bearer: string, init?: RequestInit) {
    const signal = init?.signal;
    if (!signal || isRead(init))
      return api.protectedRequest(path, bearer, init);
    const controller = new AbortController();
    const abort = () => controller.abort(signal.reason);
    if (signal.aborted) abort();
    else signal.addEventListener('abort', abort, { once: true });
    const response = api.protectedRequest(path, bearer, {
      ...init,
      signal: controller.signal,
    });
    const detach = () => signal.removeEventListener('abort', abort);
    void response.then(detach, detach);
    return response;
  }

  // Ends the session on screen if it still uses a token that the server rejected.
  function endRejected(token: Access, owner: number) {
    if (
      !disposed &&
      owner === lifecycle &&
      committed?.access.accessToken === token.accessToken
    ) {
      clear('expired');
    }
  }

  // Handles a 401 for a request whose generation has passed. The request is sent
  // at most once more, and never with the token that was just rejected.
  async function retryLate(
    rejected: Access,
    sentBoundary: number,
    owner: number,
    path: string,
    init?: RequestInit,
  ): Promise<Response> {
    const stillUsed = () =>
      committed?.access.accessToken === rejected.accessToken;
    if (!stillUsed()) {
      const running = flow?.settled ?? recovery?.settled;
      if (running) await abortable(running, init?.signal);
    }
    if (disposed || owner !== lifecycle || boundary !== sentBoundary) {
      throw expired();
    }
    if (snapshot.kind === 'error') throw snapshot.error;
    if (!committed || !sameSession(rejected, committed.access)) throw expired();
    const { key, access } = committed;
    // Only the profile or workspaces changed, so the session still needs a renewal.
    if (needsRenewal(access)) {
      return recoverAndRetryRequest(
        joinOrStartRecovery(key, owner, access),
        sentBoundary,
        path,
        init,
      );
    }
    const response = await send(path, access.accessToken, init);
    if (response.status === 401) {
      endRejected(access, owner);
      throw expired();
    }
    return deliver(response, sentBoundary, owner, init, () =>
      isCurrent(key, owner),
    );
  }

  async function recoverAndRetryRequest(
    slot: RequestRecovery,
    sentBoundary: number,
    path: string,
    init?: RequestInit,
  ): Promise<Response> {
    const { checkingGen, owner, previousAccess } = slot;
    const signal = init?.signal;
    let retry: Response;
    let verified = Promise.resolve();
    try {
      const next = await abortable(slot.refreshPromise, signal);
      if (!isSlotCurrent(slot)) throw expired();
      if (!sameSession(previousAccess, next)) throw expired();
      // The renewal may return the token that was just rejected. Stop there.
      const response = rejectedTokens.has(next.accessToken)
        ? null
        : await send(path, next.accessToken, init);
      if (!response || response.status === 401) {
        if (isSlotCurrent(slot)) clear('expired');
        else endRejected(next, owner);
        throw expired();
      }
      retry = response;
      // Verification updates the snapshot only. It never replaces the response.
      if (isCurrent(checkingGen, owner)) verified = verifySlot(slot, next);
      if (isRead(init)) await abortable(verified, signal);
    } catch (error) {
      if (signal?.aborted) abandonRecovery(slot, error);
      else {
        releaseCaller(slot);
        if (isCurrent(checkingGen, owner)) {
          if (error instanceof IdentityError && error.status === 401) {
            clear('expired');
          } else if (slot.callers === 0) {
            failToError(checkingGen, owner, error);
          }
        }
      }
      throw error;
    }
    let released = Promise.resolve();
    if (!isRead(init)) {
      // The server has answered, so an abort only ends the wait. The slot stays
      // open until verification settles, which also leaves 'checking'.
      const verifying = verified.finally(() => releaseCaller(slot));
      released = abortable(verifying, signal).catch(() => {});
    } else releaseCaller(slot);
    return deliver(
      retry,
      sentBoundary,
      owner,
      init,
      () => isSlotCurrent(slot),
      released,
    );
  }

  // The only way a response reaches the caller, after its body and `ready`. A session
  // change ends the wait at once: the outcome of a write is already known then.
  async function deliver(
    response: Response,
    sentBoundary: number,
    owner: number,
    init: RequestInit | undefined,
    isReadCurrent: () => boolean,
    ready: Promise<void> = Promise.resolve(),
  ): Promise<Response> {
    const read = isRead(init);
    const check = () => {
      // A read from a superseded generation never reaches the caller.
      if (read) {
        if (!isReadCurrent()) throw expired();
        return;
      }
      // A renewal never hides the outcome of a write. After logout or an account
      // change, report completion without handing over the old account's data.
      if (disposed || owner !== lifecycle || boundary !== sentBoundary) {
        throw response.ok ? writeOutlivedSession() : expired();
      }
    };
    check();
    const body = readBody(response);
    let checkAgain = () => {};
    const sessionChanged = new Promise<never>((_resolve, reject) => {
      checkAgain = () => {
        try {
          check();
        } catch (error) {
          reject(error);
        }
      };
    });
    openDeliveries.add(checkAgain);
    try {
      const complete = ready.then(() => body.complete);
      const result = await abortable(
        Promise.race([complete, sessionChanged]),
        read ? init?.signal : null,
      );
      check();
      return result;
    } finally {
      openDeliveries.delete(checkAgain);
      body.cancel();
    }
  }

  async function request(
    key: number,
    path: string,
    init?: RequestInit,
  ): Promise<Response> {
    const owner = lifecycle;
    requireCurrent(key, owner);
    init?.signal?.throwIfAborted();
    const startBundle = committed;
    if (!startBundle || startBundle.key !== key || snapshot.kind !== 'active') {
      throw expired();
    }
    const previous = startBundle.access;
    const sentBoundary = boundary;
    const recover = () =>
      recoverAndRetryRequest(
        joinOrStartRecovery(key, owner, previous),
        sentBoundary,
        path,
        init,
      );

    if (needsRenewal(previous)) return recover();

    const response = await send(path, previous.accessToken, init);
    if (response.status === 401) {
      const joinable =
        recovery?.fromGen === key && isCurrent(recovery.checkingGen, owner);
      if (!joinable && !isCurrent(key, owner)) {
        return retryLate(previous, sentBoundary, owner, path, init);
      }
      // Hide synchronously on 401 before waiting on any other operation.
      return recover();
    }
    return deliver(response, sentBoundary, owner, init, () =>
      isCurrent(key, owner),
    );
  }

  async function login(input: Parameters<IdentityApi['login']>[0]) {
    const owner = lifecycle;
    const issued = await lock(async () => {
      if (disposed || owner !== lifecycle) throw expired();
      return api.login(input);
    });
    if (disposed || owner !== lifecycle) throw expired();
    pendingLogout = null;
    boundary++;
    let gen = bumpGeneration();
    publish({ kind: 'loading' });
    notifyChange();
    return startFlow(async () => {
      try {
        let token = issued;
        let read = await readAccount(token, () => {
          gen = enterChecking(gen, owner) ?? gen;
        });
        requireCurrent(gen, owner);
        if (read.kind === 'unauthorized') {
          token = await refreshOnce(gen, owner);
          requireCurrent(gen, owner);
          if (!sameSession(issued, token)) throw expired();
          read = await readAccount(token);
          requireCurrent(gen, owner);
        }
        if (read.kind !== 'ok') throw read.error;
        commitActive(gen, owner, token, read.profile, read.workspaces);
      } catch (error) {
        if (isCurrent(gen, owner)) {
          if (error instanceof IdentityError && error.status === 401) {
            clear('expired');
          } else {
            failToError(gen, owner, error);
          }
        }
        throw error;
      }
    });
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
            accessToken: committed?.access.accessToken ?? null,
          };
    pendingLogout = target;
    boundary++;
    const key = bumpGeneration();
    publish({ kind: 'signing-out', logoutId: target.id });
    const pending: Promise<LogoutOutcome> = (async () => {
      try {
        const serverDecision = await lock(
          async (): Promise<'completed' | 'stale'> => {
            if (!isCurrent(key, owner)) return 'stale';
            if (!target.targetSessionId || !target.accessToken) {
              throw unverifiedLogoutTarget();
            }
            return await revokeSessionOnServer(
              api,
              target.targetSessionId,
              target.accessToken,
            );
          },
        );
        if (serverDecision === 'stale' || !isCurrent(key, owner)) {
          return { status: 'failed', id: target.id };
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
