import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import {
  createIdentityApi,
  IdentityError,
  type IdentityApi,
} from '../../src/features/identity/identityApi.ts';
import { createAccountSession } from '../../src/features/identity/session.ts';
import { browserSessionLock } from '../../src/features/identity/sessionLock.ts';

const tokenLifetimeMs = 60_000;

function access(
  sid: string,
  token: string,
  sub = 'user-1',
  expiresInMs = tokenLifetimeMs,
) {
  const claims = Buffer.from(JSON.stringify({ sid, sub })).toString(
    'base64url',
  );
  return {
    accessToken: ['fixture', claims, token].join('.'),
    expiresAt: new Date(Date.now() + expiresInMs).toISOString(),
  };
}

function accessWithoutSid(token: string, sub = 'user-1') {
  const claims = Buffer.from(JSON.stringify({ sub })).toString('base64url');
  return {
    accessToken: ['fixture', claims, token].join('.'),
    expiresAt: new Date(Date.now() + 60_000).toISOString(),
  };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

async function flushTurns() {
  for (let i = 0; i < 4; i++) {
    await new Promise<void>((resolve) => setTimeout(resolve, 0));
  }
}

// Only Date is fake. A slow runner cannot expire a token before the test does.
function installClock(t: TestContext) {
  t.mock.timers.enable({ apis: ['Date'], now: Date.now() });
  const start = Date.now();
  return {
    expireTokens: () => t.mock.timers.tick(tokenLifetimeMs + 1),
    // The user or the system sets the clock back.
    rewind: () => t.mock.timers.setTime(start),
  };
}

// Waits for a step of the fixture instead of a fixed number of turns.
async function until(step: () => boolean, label: string) {
  for (let turn = 0; turn < 1_000 && !step(); turn++) {
    await new Promise<void>((resolve) => setTimeout(resolve, 0));
  }
  assert.ok(step(), `Never happened: ${label}`);
}

function installLifecycleGlobals(t: TestContext) {
  const events = new Map<string, Set<EventListener>>();
  const intervals = new Map<number, () => void>();
  let visibilityState: DocumentVisibilityState = 'visible';
  let timerSeq = 0;
  const savedAdd = Object.getOwnPropertyDescriptor(
    globalThis,
    'addEventListener',
  );
  const savedRem = Object.getOwnPropertyDescriptor(
    globalThis,
    'removeEventListener',
  );
  const savedDoc = Object.getOwnPropertyDescriptor(globalThis, 'document');
  const add = (name: string, fn: EventListener) => {
    let set = events.get(name);
    if (!set) {
      set = new Set();
      events.set(name, set);
    }
    set.add(fn);
  };
  const remove = (name: string, fn: EventListener) => {
    events.get(name)?.delete(fn);
  };
  Object.defineProperty(globalThis, 'addEventListener', {
    configurable: true,
    value: add,
  });
  Object.defineProperty(globalThis, 'removeEventListener', {
    configurable: true,
    value: remove,
  });
  Object.defineProperty(globalThis, 'document', {
    configurable: true,
    value: {
      get visibilityState() {
        return visibilityState;
      },
      addEventListener: add,
      removeEventListener: remove,
    },
  });
  t.mock.method(globalThis, 'setInterval', (fn: () => void) => {
    const id = ++timerSeq;
    intervals.set(id, fn);
    return id;
  });
  t.mock.method(globalThis, 'clearInterval', (id: number) => {
    intervals.delete(id);
  });
  t.after(() => {
    if (savedAdd)
      Object.defineProperty(globalThis, 'addEventListener', savedAdd);
    else Reflect.deleteProperty(globalThis, 'addEventListener');
    if (savedRem)
      Object.defineProperty(globalThis, 'removeEventListener', savedRem);
    else Reflect.deleteProperty(globalThis, 'removeEventListener');
    if (savedDoc) Object.defineProperty(globalThis, 'document', savedDoc);
    else Reflect.deleteProperty(globalThis, 'document');
  });
  return {
    events,
    intervals,
    setVisible(v: DocumentVisibilityState) {
      visibilityState = v;
    },
    fire(name: string) {
      for (const fn of events.get(name) ?? []) fn(new Event(name));
    },
    tickTimers() {
      for (const fn of intervals.values()) fn();
    },
  };
}

const credentials = {
  email: 'fixture@example.invalid',
  password: ['synthetic', 'session'].join('-'),
};
const profileA = {
  id: 'user-1',
  email: 'user-1@example.invalid',
  displayName: 'Người dùng A',
};
const profileB = {
  id: 'user-2',
  email: 'user-2@example.invalid',
  displayName: 'Người dùng B',
};
const workspacesTenant = {
  allowedWorkspaces: ['tenant'],
  adminPermissions: [],
  requiresAdminMfa: false,
};
const workspacesLandlord = {
  allowedWorkspaces: ['tenant', 'landlord'],
  adminPermissions: [],
  requiresAdminMfa: false,
};
const workspacesB = {
  allowedWorkspaces: ['landlord'],
  adminPermissions: [],
  requiresAdminMfa: false,
};

function bearerSid(init?: RequestInit) {
  const auth = new Headers(init?.headers).get('authorization') ?? '';
  const seg = auth.replace(/^Bearer\s+/i, '').split('.')[1];
  if (!seg) return null;
  return (
    (JSON.parse(Buffer.from(seg, 'base64url').toString()) as { sid?: string })
      .sid ?? null
  );
}

test('two protected 401s share one refresh and retry each read once', async () => {
  let refreshes = 0;
  let calls = 0;
  const api = createIdentityApi(async (path, init) => {
    calls++;
    const auth = new Headers(init?.headers).get('authorization');
    if (path === '/api/auth/login') return Response.json(access('sid-1', 't1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('sid-1', 't2'));
    }
    if (auth?.endsWith('.t1')) return new Response(null, { status: 401 });
    return Response.json({ path });
  });

  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');

  const [first, second] = await Promise.all([
    session.request(active.account.key, '/api/orders'),
    session.request(active.account.key, '/api/invoices'),
  ]);
  assert.equal(refreshes, 1);
  assert.equal(first.status, 200);
  assert.equal(second.status, 200);
  assert.equal(session.snapshot().kind, 'active');
  assert.ok(calls >= 6);
  session.dispose();
});

test('a second unauthorized result stops at one refresh and clears the account to expired', async () => {
  let refreshes = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-1', 't1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('sid-1', 't2'));
    }
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');

  await assert.rejects(
    session.request(active.account.key, '/api/protected'),
    (error: unknown) => error instanceof IdentityError && error.status === 401,
  );
  assert.equal(refreshes, 1);
  assert.equal(session.snapshot().kind, 'expired');
  session.dispose();
});

test('a cookie rotated to a different sub or sid cannot replay a protected request in the old session', async () => {
  let protectedCalls = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('sid-a', 't1', 'user-1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    if (path === '/api/auth/refresh')
      return Response.json(access('sid-b', 't2', 'user-2'));
    protectedCalls++;
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');

  await assert.rejects(
    session.request(active.account.key, '/api/protected'),
    (error: unknown) => error instanceof IdentityError && error.status === 401,
  );
  assert.equal(protectedCalls, 1);
  assert.equal(session.snapshot().kind, 'expired');
  session.dispose();
});

test('session writes fail closed if Web Locks and IndexedDB are unavailable', async (t) => {
  const savedLocks = Object.getOwnPropertyDescriptor(globalThis, 'navigator');
  const savedIdb = Object.getOwnPropertyDescriptor(globalThis, 'indexedDB');
  Object.defineProperty(globalThis, 'navigator', {
    configurable: true,
    value: {},
  });
  Object.defineProperty(globalThis, 'indexedDB', {
    configurable: true,
    value: undefined,
  });
  t.after(() => {
    if (savedLocks) Object.defineProperty(globalThis, 'navigator', savedLocks);
    else Reflect.deleteProperty(globalThis, 'navigator');
    if (savedIdb) Object.defineProperty(globalThis, 'indexedDB', savedIdb);
    else Reflect.deleteProperty(globalThis, 'indexedDB');
  });

  const lock = browserSessionLock();
  await assert.rejects(
    lock(async () => 'never'),
    (error: unknown) =>
      error instanceof IdentityError &&
      error.code === 'session_lock_unavailable',
  );
});

test('Finding 1 (server-checked logout): sends sid claim, handles 409 session_superseded without revoking B, and fails closed when sid is missing', async () => {
  let currentCookieSid: string | null = null;
  const revokedSids = new Set<string>();
  let failLogoutOnce = true;
  const sentLogoutSessionIds: Array<string | undefined> = [];

  function makeApi(sub: 'user-1' | 'user-2', sid: string) {
    return createIdentityApi(async (path, init) => {
      if (path === '/api/auth/login') {
        currentCookieSid = sid;
        return Response.json(access(sid, 't1', sub));
      }
      if (path === '/api/auth/me') {
        return Response.json(sub === 'user-1' ? profileA : profileB);
      }
      if (path === '/api/auth/workspaces') {
        return Response.json(sub === 'user-1' ? workspacesTenant : workspacesB);
      }
      if (path === '/api/auth/logout') {
        const parsed =
          typeof init?.body === 'string'
            ? (JSON.parse(init.body) as { sessionId?: string })
            : {};
        sentLogoutSessionIds.push(parsed.sessionId);
        if (failLogoutOnce) {
          failLogoutOnce = false;
          return new Response(null, { status: 503 });
        }
        if (
          parsed.sessionId &&
          currentCookieSid &&
          parsed.sessionId !== currentCookieSid
        ) {
          return Response.json({ code: 'session_superseded' }, { status: 409 });
        }
        if (currentCookieSid) {
          revokedSids.add(currentCookieSid);
          currentCookieSid = null;
        }
        return new Response(null, { status: 204 });
      }
      return new Response(null, { status: 401 });
    });
  }

  const sidA = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa';
  const sidB = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb';
  const tabA = createAccountSession(makeApi('user-1', sidA), (op) => op());
  const tabB = createAccountSession(makeApi('user-2', sidB), (op) => op());

  await tabA.login(credentials);
  await assert.rejects(
    tabA.logout(),
    (err: unknown) => err instanceof IdentityError && err.status === 503,
  );
  assert.equal(tabA.snapshot().kind, 'logout-error');

  // Tab B logs in -> browser cookie is now sidB (no localStorage needed!).
  await tabB.login(credentials);
  assert.equal(currentCookieSid, sidB);

  // Tab A retries -> sends sidA -> server rejects with 409 session_superseded!
  await assert.rejects(tabA.logout(), {
    status: 409,
    code: 'session_superseded',
  });
  assert.deepEqual(sentLogoutSessionIds, [sidA, sidA]);
  assert.equal(revokedSids.has(sidB), false);
  assert.equal(revokedSids.has(sidA), false);
  assert.equal(currentCookieSid, sidB);
  assert.equal(tabA.snapshot().kind, 'logout-error');

  // Missing sid claim fails closed without sending an unguarded HTTP logout.
  let unguardedCalls = 0;
  const noSidApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(accessWithoutSid('t1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    if (path === '/api/auth/logout') {
      unguardedCalls++;
      return new Response(null, { status: 204 });
    }
    return new Response(null, { status: 401 });
  });
  const noSidSession = createAccountSession(noSidApi, (op) => op());
  await noSidSession.login(credentials);
  await assert.rejects(
    noSidSession.logout(),
    (err: unknown) =>
      err instanceof IdentityError && err.code === 'logout_session_unverified',
  );
  assert.equal(unguardedCalls, 0);
  assert.equal(noSidSession.snapshot().kind, 'logout-error');

  tabA.dispose();
  tabB.dispose();
  noSidSession.dispose();
});

test('Finding 2: 401 hides profile synchronously even while sibling fetch or sibling response body hangs', async () => {
  // Case 2a: /me returns 401 while /workspaces fetch hangs indefinitely.
  const hangingWsFetch = deferred<Response>();
  const refreshGateA = deferred<Response>();
  let refreshesA = 0;
  let stageA: 'login' | 'recheck' = 'login';
  const apiA = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-a', 't1'));
    if (path === '/api/auth/me') {
      return stageA === 'login'
        ? Response.json(profileA)
        : new Response(null, { status: 401 });
    }
    if (path === '/api/auth/workspaces') {
      return stageA === 'login'
        ? Response.json(workspacesTenant)
        : await hangingWsFetch.promise;
    }
    if (path === '/api/auth/refresh') {
      refreshesA++;
      return await refreshGateA.promise;
    }
    return new Response(null, { status: 401 });
  });

  const sessionA = createAccountSession(apiA, (op) => op());
  await sessionA.login(credentials);
  assert.equal(sessionA.snapshot().kind, 'active');

  stageA = 'recheck';
  const recheckA = sessionA.recheck();
  await flushTurns();
  // Even though hangingWsFetch NEVER resolved, profile is ALREADY hidden ('checking')
  // and refresh has ALREADY started (max 1)!
  assert.equal(sessionA.snapshot().kind, 'checking');
  assert.equal(refreshesA, 1);

  refreshGateA.resolve(new Response(null, { status: 503 }));
  await recheckA;
  assert.equal(sessionA.snapshot().kind, 'error');
  assert.equal(refreshesA, 1);
  sessionA.dispose();

  // Case 2b: /workspaces returns 401 while /me returned 200 whose .json() body hangs indefinitely!
  const hangingMeBody = deferred<unknown>();
  const refreshGateB = deferred<Response>();
  let refreshesB = 0;
  let stageB: 'login' | 'recheck' = 'login';
  const apiB = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-b', 't1'));
    if (path === '/api/auth/me') {
      if (stageB === 'login') return Response.json(profileA);
      const fakeSlowBodyResponse = {
        ok: true,
        status: 200,
        headers: new Headers({ 'Content-Type': 'application/json' }),
        json: () => hangingMeBody.promise,
      } as unknown as Response;
      return fakeSlowBodyResponse;
    }
    if (path === '/api/auth/workspaces') {
      return stageB === 'login'
        ? Response.json(workspacesTenant)
        : new Response(null, { status: 401 });
    }
    if (path === '/api/auth/refresh') {
      refreshesB++;
      return await refreshGateB.promise;
    }
    return new Response(null, { status: 401 });
  });

  const sessionB = createAccountSession(apiB, (op) => op());
  await sessionB.login(credentials);
  stageB = 'recheck';
  const recheckB = sessionB.recheck();
  await flushTurns();
  assert.equal(sessionB.snapshot().kind, 'checking');
  assert.equal(refreshesB, 1);

  refreshGateB.resolve(new Response(null, { status: 401 }));
  await recheckB;
  assert.equal(sessionB.snapshot().kind, 'expired');
  assert.equal(refreshesB, 1);
  sessionB.dispose();
});

test('Finding 3: stale 200 from earlier recheck or request arriving after 401 cannot re-show profile or return stale data', async () => {
  const slowRecheckMe = deferred<Response>();
  const slowProtectedRead = deferred<Response>();
  const refreshGate = deferred<Response>();
  let mode: 'login' | 'race' = 'login';

  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-1', 't1'));
    if (path === '/api/auth/me') {
      return mode === 'login'
        ? Response.json(profileA)
        : await slowRecheckMe.promise;
    }
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    if (path === '/api/auth/refresh') return await refreshGate.promise;
    if (path === '/api/slow-read') return await slowProtectedRead.promise;
    if (path === '/api/trigger-401') return new Response(null, { status: 401 });
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');

  mode = 'race';
  const oldRecheck = session.recheck();
  const oldRead = session.request(active.account.key, '/api/slow-read');
  const trigger401 = session
    .request(active.account.key, '/api/trigger-401')
    .catch((e: unknown) => e);
  await flushTurns();

  // Triggered 401 bumped generation and hid profile into 'checking'.
  assert.equal(session.snapshot().kind, 'checking');

  // Resolve slow 200 from old recheck -> MUST be discarded (snapshot stays 'checking')!
  slowRecheckMe.resolve(Response.json(profileA));
  await oldRecheck;
  assert.equal(session.snapshot().kind, 'checking');

  // Resolve slow 200 from old request -> MUST reject (stale generation)!
  slowProtectedRead.resolve(Response.json({ stale: true }));
  await assert.rejects(
    oldRead,
    (err: unknown) => err instanceof IdentityError && err.status === 401,
  );
  assert.equal(session.snapshot().kind, 'checking');

  // Refresh returns 503 -> transitions to 'error', profile NEVER flashed active!
  refreshGate.resolve(new Response(null, { status: 503 }));
  const triggerErr = await trigger401;
  assert.ok(triggerErr instanceof IdentityError && triggerErr.status === 503);
  assert.equal(session.snapshot().kind, 'error');
  session.dispose();
});

test('Finding 4: aborted or transport-failed recovery exits checking to error, and all recheck signals recover from error/checking', async (t) => {
  const env = installLifecycleGlobals(t);

  // 4a: Abort during refresh after 401 exits 'checking' -> 'error'.
  const refreshGate = deferred<Response>();
  const abortApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-1', 't1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    if (path === '/api/auth/refresh') return await refreshGate.promise;
    return new Response(null, { status: 401 });
  });
  const abortSession = createAccountSession(abortApi, (op) => op());
  await abortSession.login(credentials);
  const activeAbort = abortSession.snapshot();
  assert.equal(activeAbort.kind, 'active');

  const ac = new AbortController();
  const reqAbort = abortSession.request(activeAbort.account.key, '/api/x', {
    signal: ac.signal,
  });
  await flushTurns();
  assert.equal(abortSession.snapshot().kind, 'checking');
  ac.abort(new DOMException('Aborted', 'AbortError'));
  refreshGate.resolve(Response.json(access('sid-1', 't2')));
  await assert.rejects(reqAbort);
  assert.equal(abortSession.snapshot().kind, 'error');
  abortSession.dispose();

  // 4b: Network error on retry fetch (both expired-token branch and 401 branch) exits 'checking' -> 'error'.
  for (const expiresInMs of [-1000, 60_000] as const) {
    let calls = 0;
    const netApi = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access('sid-2', 't1', 'user-1', expiresInMs));
      if (path === '/api/auth/me') return Response.json(profileA);
      if (path === '/api/auth/workspaces')
        return Response.json(workspacesTenant);
      if (path === '/api/auth/refresh')
        return Response.json(access('sid-2', 't2', 'user-1', 60_000));
      calls++;
      if (expiresInMs > 0 && calls === 1)
        return new Response(null, { status: 401 });
      throw new TypeError('Network transport failure');
    });
    const netSession = createAccountSession(netApi, (op) => op());
    await netSession.login(credentials);
    const act = netSession.snapshot();
    assert.equal(act.kind, 'active');
    await assert.rejects(
      netSession.request(act.account.key, '/api/write'),
      TypeError,
    );
    assert.equal(netSession.snapshot().kind, 'error');
    netSession.dispose();
  }

  // 4c: Offline startup 'error' recovers via ALL 5 signals: online, focus, visibilitychange, hint, and periodic timer.
  for (const trigger of [
    'online',
    'focus',
    'visibilitychange',
    'hint',
    'timer',
  ] as const) {
    let online = false;
    let refreshes = 0;
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/refresh') {
        refreshes++;
        if (!online) throw new TypeError('Offline');
        return Response.json(access(`sid-${trigger}`, 't1'));
      }
      if (path === '/api/auth/me') return Response.json(profileA);
      if (path === '/api/auth/workspaces')
        return Response.json(workspacesTenant);
      return new Response(null, { status: 401 });
    });
    const session = createAccountSession(api, (op) => op());
    session.attachLifecycle();
    await session.restore();
    assert.equal(session.snapshot().kind, 'error');
    assert.equal(refreshes, 1);

    online = true;
    env.setVisible('visible');
    if (trigger === 'online') env.fire('online');
    else if (trigger === 'focus') env.fire('focus');
    else if (trigger === 'visibilitychange') env.fire('visibilitychange');
    else if (trigger === 'hint') void session.otherTabChanged();
    else env.tickTimers();

    await flushTurns();
    assert.equal(
      session.snapshot().kind,
      'active',
      `expected recovery from error via ${trigger}`,
    );
    assert.equal(refreshes, 2);
    session.dispose();
  }
});

test('Finding 5: slow refreshWorkspaces from earlier generation cannot overwrite same-session Landlord promotion', async () => {
  const slowOldWs = deferred<Response>();
  let holdNextWs = false;
  let promoted = false;

  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('sid-same', 't1', 'user-1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') {
      if (holdNextWs) {
        holdNextWs = false;
        return await slowOldWs.promise;
      }
      return Response.json(promoted ? workspacesLandlord : workspacesTenant);
    }
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const before = session.snapshot();
  assert.equal(before.kind, 'active');
  assert.deepEqual(before.account.workspaces, workspacesTenant);

  // Start slow refreshWorkspaces on gen 1 (will resolve with old tenant-only permissions).
  holdNextWs = true;
  const staleWsCall = session
    .refreshWorkspaces(before.account.key)
    .catch(() => {});

  // User is approved as Landlord in the SAME session and SAME token -> recheck commits new generation!
  promoted = true;
  await session.recheck();
  const afterPromotion = session.snapshot();
  assert.equal(afterPromotion.kind, 'active');
  assert.notEqual(afterPromotion.account.key, before.account.key);
  assert.deepEqual(afterPromotion.account.workspaces, workspacesLandlord);

  // Slow old refreshWorkspaces resolves with stale tenant-only list -> MUST be ignored!
  slowOldWs.resolve(Response.json(workspacesTenant));
  await staleWsCall;

  const finalSnap = session.snapshot();
  assert.equal(finalSnap.kind, 'active');
  assert.deepEqual(finalSnap.account.workspaces, workspacesLandlord);
  session.dispose();
});

test('Finding 6: request() returns succeeded write response to caller even when post-retry profile verification fails', async () => {
  let writeAttempt = 0;
  let failProfileAfterWrite = false;
  const api = createIdentityApi(async (path, init) => {
    if (path === '/api/auth/login') return Response.json(access('sid-w', 't1'));
    if (path === '/api/auth/refresh')
      return Response.json(access('sid-w', 't2'));
    if (path === '/api/auth/me') {
      return failProfileAfterWrite
        ? new Response(null, { status: 503 })
        : Response.json(profileA);
    }
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    if (path === '/api/contracts' && init?.method === 'POST') {
      writeAttempt++;
      if (writeAttempt === 1) return new Response(null, { status: 401 });
      failProfileAfterWrite = true;
      return Response.json({ id: 'contract-42' }, { status: 201 });
    }
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');

  const response = await session.request(active.account.key, '/api/contracts', {
    method: 'POST',
    body: JSON.stringify({ unit: 'A1' }),
  });
  // Caller receives its 201 Created response intact (NOT thrown as session error)!
  assert.equal(response.status, 201);
  assert.deepEqual(await response.json(), { id: 'contract-42' });
  // Session snapshot independently reflects the profile verification failure.
  assert.equal(session.snapshot().kind, 'error');
  session.dispose();
});

test('Finding 9: guest tab silently rechecks on hint, focus, online, visibilitychange, and timer', async (t) => {
  const env = installLifecycleGlobals(t);

  for (const trigger of [
    'hint',
    'focus',
    'online',
    'visibilitychange',
    'timer',
  ] as const) {
    let signedInOnServer = false;
    let refreshes = 0;
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/refresh') {
        refreshes++;
        if (!signedInOnServer) {
          return Response.json({ code: 'session_invalid' }, { status: 401 });
        }
        return Response.json(access(`sid-guest-${trigger}`, 't1'));
      }
      if (path === '/api/auth/me') return Response.json(profileA);
      if (path === '/api/auth/workspaces')
        return Response.json(workspacesTenant);
      return new Response(null, { status: 401 });
    });

    const session = createAccountSession(api, (op) => op());
    session.attachLifecycle();
    await session.restore();
    assert.equal(session.snapshot().kind, 'guest');

    // While server returns 401, guest recheck stays silently in guest (zero publishes).
    let guestPublishes = 0;
    session.subscribe(() => guestPublishes++);
    env.setVisible('visible');
    if (trigger === 'hint') await session.otherTabChanged();
    else if (trigger === 'focus') env.fire('focus');
    else if (trigger === 'online') env.fire('online');
    else if (trigger === 'visibilitychange') env.fire('visibilitychange');
    else env.tickTimers();
    await flushTurns();
    assert.equal(session.snapshot().kind, 'guest');
    assert.equal(guestPublishes, 0);
    assert.equal(refreshes, 2);

    // Once another tab creates a server session, the guest tab activates on the next signal!
    signedInOnServer = true;
    if (trigger === 'hint') await session.otherTabChanged();
    else if (trigger === 'focus') env.fire('focus');
    else if (trigger === 'online') env.fire('online');
    else if (trigger === 'visibilitychange') env.fire('visibilitychange');
    else env.tickTimers();
    await flushTurns();
    assert.equal(
      session.snapshot().kind,
      'active',
      `expected guest tab to activate on ${trigger}`,
    );
    session.dispose();
  }
});

test('logout completes only on 204 or 401, rejects unexpected 2xx and 5xx, and does not auto-restore from logout-error', async () => {
  let logoutStatus = 200;
  let hintCount = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-1', 't1'));
    if (path === '/api/auth/refresh')
      return Response.json(access('sid-1', 't2'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    if (path === '/api/auth/logout') {
      return new Response(null, { status: logoutStatus });
    }
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(
    api,
    (op) => op(),
    () => {
      hintCount++;
    },
  );
  await session.login(credentials);
  hintCount = 0;

  logoutStatus = 200;
  await assert.rejects(
    session.logout(),
    (err: unknown) =>
      err instanceof IdentityError && err.code === 'response_invalid',
  );
  assert.equal(session.snapshot().kind, 'logout-error');
  assert.equal(hintCount, 0);

  await session.recheck();
  await session.otherTabChanged();
  assert.equal(session.snapshot().kind, 'logout-error');

  logoutStatus = 202;
  await assert.rejects(
    session.logout(),
    (err: unknown) =>
      err instanceof IdentityError && err.code === 'response_invalid',
  );
  assert.equal(session.snapshot().kind, 'logout-error');

  logoutStatus = 503;
  await assert.rejects(
    session.logout(),
    (err: unknown) => err instanceof IdentityError && err.status === 503,
  );
  assert.equal(session.snapshot().kind, 'logout-error');

  await session.restore();
  assert.equal(session.snapshot().kind, 'active');

  logoutStatus = 204;
  const r204 = await session.logout();
  assert.equal(r204.status, 'completed');
  assert.equal(session.snapshot().kind, 'guest');
  assert.equal(hintCount, 1);

  await session.login(credentials);
  hintCount = 0;
  logoutStatus = 401;
  const r401 = await session.logout();
  assert.equal(r401.status, 'completed');
  assert.equal(session.snapshot().kind, 'guest');
  assert.equal(hintCount, 1);
  session.dispose();
});

test('atomic identity hides A before reading B, blocks cross-account requests while B is pending or errors, and commits B together', async () => {
  let mode: 'a' | 'b-pending' | 'b-ok' = 'a';
  const pendingMeB = deferred<Response>();
  const protectedTokens: string[] = [];

  const api = createIdentityApi(async (path, init) => {
    const sid = bearerSid(init);
    if (path === '/api/auth/login') {
      return Response.json(access('sid-a', 'ta1', 'user-1', -1000));
    }
    if (path === '/api/auth/refresh') {
      if (mode === 'a')
        return Response.json(access('sid-a', 'ta2', 'user-1', -1000));
      return Response.json(access('sid-b', 'tb1', 'user-2', 60_000));
    }
    if (path === '/api/auth/me') {
      if (sid === 'sid-a') return Response.json(profileA);
      if (mode === 'b-pending') return await pendingMeB.promise;
      return Response.json(profileB);
    }
    if (path === '/api/auth/workspaces') {
      return Response.json(sid === 'sid-b' ? workspacesB : workspacesTenant);
    }
    if (sid) protectedTokens.push(sid);
    return Response.json({ sid });
  });

  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const activeA = session.snapshot();
  assert.equal(activeA.kind, 'active');

  mode = 'b-pending';
  const recheckPending = session.recheck();
  await flushTurns();
  assert.equal(session.snapshot().kind, 'checking');

  await assert.rejects(
    session.request(activeA.account.key, '/api/protected'),
    (err: unknown) => err instanceof IdentityError && err.status === 401,
  );
  assert.deepEqual(protectedTokens, []);

  pendingMeB.resolve(new Response(null, { status: 503 }));
  await recheckPending;
  assert.equal(session.snapshot().kind, 'error');

  mode = 'b-ok';
  await session.restore();
  const activeB = session.snapshot();
  assert.equal(activeB.kind, 'active');
  assert.notEqual(activeB.account.key, activeA.account.key);
  assert.equal(activeB.account.profile.id, 'user-2');
  assert.deepEqual(activeB.account.workspaces, workspacesB);

  const res = await session.request(activeB.account.key, '/api/protected');
  assert.equal(res.status, 200);
  assert.deepEqual(protectedTokens, ['sid-b']);
  session.dispose();
});

test('failed sibling login 4xx leaves active tab untouched', async () => {
  let activeHints = 0;
  const activeApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-a', 't1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    return new Response(null, { status: 401 });
  });
  const siblingApi = createIdentityApi(async () =>
    Response.json({ code: 'credentials_invalid' }, { status: 401 }),
  );

  const active = createAccountSession(activeApi, (op) => op());
  const sibling = createAccountSession(
    siblingApi,
    (op) => op(),
    () => {
      activeHints++;
      void active.otherTabChanged();
    },
  );

  await active.login(credentials);
  await assert.rejects(
    sibling.login(credentials),
    (err: unknown) => err instanceof IdentityError && err.status === 401,
  );
  assert.equal(activeHints, 0);
  const snap = active.snapshot();
  assert.equal(snap.kind, 'active');
  assert.equal(snap.account.profile.id, 'user-1');
  active.dispose();
  sibling.dispose();
});

test('StrictMode lifecycle attaches listeners and periodic timer only on attachLifecycle and cleans all on dispose', (t) => {
  const env = installLifecycleGlobals(t);
  const api: IdentityApi = createIdentityApi(
    async () => new Response(null, { status: 401 }),
  );
  const session = createAccountSession(api, (op) => op());
  assert.equal(env.events.size, 0);
  assert.equal(env.intervals.size, 0);

  session.attachLifecycle();
  assert.equal(env.events.get('focus')?.size, 1);
  assert.equal(env.events.get('online')?.size, 1);
  assert.equal(env.events.get('visibilitychange')?.size, 1);
  assert.equal(env.intervals.size, 1);

  session.dispose();
  assert.equal(env.events.get('focus')?.size, 0);
  assert.equal(env.events.get('online')?.size, 0);
  assert.equal(env.events.get('visibilitychange')?.size, 0);
  assert.equal(env.intervals.size, 0);

  session.attachLifecycle();
  assert.equal(env.events.get('focus')?.size, 1);
  assert.equal(env.intervals.size, 1);
  session.dispose();
  assert.equal(env.events.get('focus')?.size, 0);
  assert.equal(env.intervals.size, 0);
});

test('stale login, restore, and logout callbacks emit zero publishes after dispose or remount', async () => {
  const loginGate = deferred<Response>();
  const loginApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return await loginGate.promise;
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    return new Response(null, { status: 401 });
  });
  const loginSession = createAccountSession(loginApi, (op) => op());
  let loginPublishes = 0;
  loginSession.subscribe(() => loginPublishes++);
  const pendingLogin = loginSession.login(credentials).catch(() => {});
  loginSession.dispose();
  loginPublishes = 0;
  loginGate.resolve(Response.json(access('sid-1', 't1')));
  await pendingLogin;
  assert.equal(loginPublishes, 0);

  const restoreGate = deferred<Response>();
  let restoreCalls = 0;
  const restoreApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/refresh') {
      restoreCalls++;
      if (restoreCalls === 1) return await restoreGate.promise;
      return Response.json({ code: 'session_invalid' }, { status: 401 });
    }
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    return new Response(null, { status: 401 });
  });
  const restoreSession = createAccountSession(restoreApi, (op) => op());
  let restorePublishes = 0;
  restoreSession.subscribe(() => restorePublishes++);
  const pendingRestore = restoreSession.restore();
  restoreSession.dispose();
  restorePublishes = 0;
  restoreGate.resolve(Response.json(access('sid-stale', 't1')));
  await pendingRestore;
  assert.equal(restorePublishes, 0);

  // Remount same coordinator: late restore from mount 1 cannot touch mount 2.
  const restoreGate2 = deferred<Response>();
  let mountCall = 0;
  const remountApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/refresh') {
      mountCall++;
      if (mountCall === 1) return await restoreGate2.promise;
      return Response.json({ code: 'session_invalid' }, { status: 401 });
    }
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    return new Response(null, { status: 401 });
  });
  const remountSession = createAccountSession(remountApi, (op) => op());
  remountSession.attachLifecycle();
  const mount1Restore = remountSession.restore();
  remountSession.dispose();
  remountSession.attachLifecycle();
  await remountSession.restore();
  assert.equal(remountSession.snapshot().kind, 'guest');
  let postRemountPublishes = 0;
  remountSession.subscribe(() => postRemountPublishes++);
  restoreGate2.resolve(Response.json(access('sid-old', 't1')));
  await mount1Restore;
  assert.equal(postRemountPublishes, 0);
  assert.equal(remountSession.snapshot().kind, 'guest');
  remountSession.dispose();

  const logoutGate = deferred<Response>();
  const logoutApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-2', 't1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesTenant);
    if (path === '/api/auth/logout') return await logoutGate.promise;
    return new Response(null, { status: 401 });
  });
  const logoutSession = createAccountSession(logoutApi, (op) => op());
  await logoutSession.login(credentials);
  let logoutPublishes = 0;
  logoutSession.subscribe(() => logoutPublishes++);
  const pendingLogout = logoutSession.logout().catch(() => {});
  logoutSession.dispose();
  logoutPublishes = 0;
  logoutGate.resolve(new Response(null, { status: 204 }));
  await pendingLogout;
  assert.equal(logoutPublishes, 0);
});

const jsonAccount = (path: unknown) =>
  Response.json(path === '/api/auth/me' ? profileA : workspacesTenant);

function activeKey(session: ReturnType<typeof createAccountSession>) {
  const snapshot = session.snapshot();
  assert.equal(snapshot.kind, 'active');
  return snapshot.account.key;
}

test('logout proves the target session with its own bearer token, also on retry', async () => {
  const sent: Array<string | null> = [];
  let status = 503;
  const api = createIdentityApi(async (path, init) => {
    if (path === '/api/auth/login') return Response.json(access('sid-a', 't1'));
    if (path === '/api/auth/logout') {
      sent.push(bearerSid(init));
      if (status === 409) {
        return Response.json({ code: 'logout_session_unverified' }, { status });
      }
      return new Response(null, { status });
    }
    return jsonAccount(path);
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  for (status of [503, 409]) {
    await assert.rejects(session.logout(), { status });
    assert.equal(session.snapshot().kind, 'logout-error');
  }
  status = 204;
  assert.equal((await session.logout()).status, 'completed');
  assert.deepEqual(sent, ['sid-a', 'sid-a', 'sid-a']);
  session.dispose();
});

test('a refresh 401 hides the profile before its body or the mutex settles', async () => {
  const slowBody = new ReadableStream({ start() {} });
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('sid-a', 't1', 'user-1', -1000));
    if (path === '/api/auth/refresh')
      return new Response(slowBody, { status: 401 });
    return jsonAccount(path);
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  void session.recheck();
  await flushTurns();
  assert.equal(session.snapshot().kind, 'expired');
  session.dispose();
});

test('a profile 401 after a successful refresh hides the profile in the same turn', async () => {
  let revoked = false;
  let refreshes = 0;
  const hanging = deferred<Response>();
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('sid-a', 't1', 'user-1', -1000));
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('sid-a', 't2'));
    }
    if (!revoked) return jsonAccount(path);
    return path === '/api/auth/me'
      ? new Response(null, { status: 401 })
      : await hanging.promise;
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  revoked = true;
  await session.recheck();
  assert.equal(session.snapshot().kind, 'expired');
  assert.equal(refreshes, 1);
  session.dispose();
});

test('concurrent recoveries never deliver a read from an earlier generation', async () => {
  const slow = deferred<Response>();
  let workspaces = workspacesTenant;
  const api = createIdentityApi(async (path, init) => {
    const renewed = new Headers(init?.headers)
      .get('Authorization')
      ?.endsWith('.t2');
    if (path === '/api/auth/login') return Response.json(access('sid-a', 't1'));
    if (path === '/api/auth/refresh')
      return Response.json(access('sid-a', 't2'));
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/me') return Response.json(profileA);
    if (!renewed) return new Response(null, { status: 401 });
    return path === '/api/slow' ? await slow.promise : Response.json({});
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const key = activeKey(session);
  const fast = session.request(key, '/api/fast');
  const stale = session.request(key, '/api/slow');
  assert.equal((await fast).status, 200);
  const renewedKey = activeKey(session);

  // The token stays the same, but the account rights change.
  workspaces = workspacesLandlord;
  await session.recheck();
  assert.notEqual(activeKey(session), renewedKey);
  slow.resolve(Response.json({ stale: true }));
  await assert.rejects(stale, { status: 401 });
  session.dispose();
});

test('logout during profile verification drops the read that waits for it', async () => {
  const gate = deferred<Response>();
  let calls = 0;
  let loggedIn = false;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-a', 't1'));
    if (path === '/api/auth/refresh')
      return Response.json(access('sid-a', 't2'));
    if (path === '/api/data')
      return calls++ === 0
        ? new Response(null, { status: 401 })
        : Response.json({ private: true });
    return loggedIn ? await gate.promise : jsonAccount(path);
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  loggedIn = true;
  const read = session.request(activeKey(session), '/api/data');
  const rejected = assert.rejects(read, { status: 401 });
  await flushTurns();
  await session.logout().catch(() => {});
  gate.resolve(new Response(null, { status: 503 }));
  await rejected;
  session.dispose();
});

test('a write that succeeds during a renewal keeps its result, and never crosses accounts', async (t) => {
  const clock = installClock(t);
  for (const change of ['renewal', 'logout', 'account'] as const) {
    const write = deferred<Response>();
    const read = deferred<Response>();
    let sid = 'sid-a';
    let issued = 0;
    const sent: unknown[] = [];
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/login' || path === '/api/auth/refresh')
        return Response.json(access(sid, `t${++issued}`));
      if (path === '/api/auth/logout')
        return new Response(null, { status: 204 });
      if (path === '/api/properties' || path === '/api/read') sent.push(path);
      if (path === '/api/properties') return await write.promise;
      if (path === '/api/read') return await read.promise;
      return jsonAccount(path);
    });
    const session = createAccountSession(api, (op) => op());
    await session.login(credentials);
    const key = activeKey(session);
    const created = session.request(key, '/api/properties', { method: 'POST' });
    const listed = session.request(key, '/api/read');
    const readRejected = assert.rejects(listed, { status: 401 });
    assert.deepEqual(sent, ['/api/properties', '/api/read']);
    clock.expireTokens();
    if (change === 'renewal') await session.recheck();
    if (change === 'logout') await session.logout();
    if (change === 'account') {
      sid = 'sid-b';
      await session.recheck();
      assert.equal(session.snapshot().kind, 'active');
    }
    write.resolve(Response.json({ id: 'property-1' }, { status: 201 }));
    read.resolve(Response.json({ stale: true }));
    await readRejected;
    if (change === 'renewal') {
      const response = await created;
      assert.equal(response.status, 201);
      assert.deepEqual(await response.json(), { id: 'property-1' });
    } else {
      await assert.rejects(created, {
        code: 'write_completed_session_changed',
      });
    }
    session.dispose();
  }
});

test('signals that arrive during a recovery join it instead of refreshing again', async (t) => {
  const env = installLifecycleGlobals(t);
  for (const start of ['restore', 'recheck', 'request', 'startup'] as const) {
    for (const stage of ['refresh', 'profile'] as const) {
      const refreshGate = deferred<void>();
      const profileGate = deferred<void>();
      let refreshes = 0;
      let recovering = false;
      const api = createIdentityApi(async (path, init) => {
        const renewed = new Headers(init?.headers)
          .get('Authorization')
          ?.endsWith('.t2');
        if (path === '/api/auth/login')
          return Response.json(access('sid-a', 't1', 'user-1', -1000));
        if (path === '/api/auth/refresh') {
          refreshes++;
          await refreshGate.promise;
          return Response.json(access('sid-a', 't2'));
        }
        if (recovering && renewed && path !== '/api/data')
          await profileGate.promise;
        return jsonAccount(path);
      });
      const session = createAccountSession(api, (op) => op());
      session.attachLifecycle();
      if (start !== 'startup') await session.login(credentials);
      recovering = true;
      const running =
        start === 'request'
          ? session.request(activeKey(session), '/api/data')
          : start === 'recheck'
            ? session.recheck()
            : session.restore();
      await flushTurns();
      if (stage === 'profile') {
        refreshGate.resolve();
        await flushTurns();
      }
      env.fire('focus');
      env.fire('online');
      env.fire('visibilitychange');
      env.tickTimers();
      void session.otherTabChanged();
      const explicit = session.restore();
      await flushTurns();
      refreshGate.resolve();
      await flushTurns();
      profileGate.resolve();
      await Promise.all([running, explicit]);
      await flushTurns();
      assert.equal(refreshes, 1, `${start} at ${stage}`);
      assert.equal(session.snapshot().kind, 'active');
      session.dispose();
    }
  }
});

test('a request with an expired token shares the refresh of a running recheck', async () => {
  const gate = deferred<void>();
  let refreshes = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('sid-a', 't1', 'user-1', -1000));
    if (path === '/api/auth/refresh') {
      refreshes++;
      await gate.promise;
      return Response.json(access('sid-a', 't2'));
    }
    return jsonAccount(path);
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const recheck = session.recheck();
  await flushTurns();
  const request = session.request(activeKey(session), '/api/data');
  gate.resolve();
  await recheck;
  assert.equal((await request).status, 200);
  assert.equal(refreshes, 1);
  assert.equal(session.snapshot().kind, 'active');
  session.dispose();
});

test('abort leaves checking at once, and a prompt retry reuses the pending refresh', async () => {
  const gate = deferred<void>();
  let refreshes = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-a', 't1'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      await gate.promise;
      return Response.json(access('sid-a', 't2'));
    }
    if (path === '/api/data') return new Response(null, { status: 401 });
    return jsonAccount(path);
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const key = activeKey(session);
  const first = new AbortController();
  const second = new AbortController();
  const requests = [first, second].map((controller) =>
    session.request(key, '/api/data', { signal: controller.signal }),
  );
  await flushTurns();

  // Another caller still needs the recovery after the first abort.
  first.abort();
  await assert.rejects(requests[0]!, { name: 'AbortError' });
  assert.equal(session.snapshot().kind, 'checking');
  second.abort();
  await assert.rejects(requests[1]!, { name: 'AbortError' });
  assert.equal(session.snapshot().kind, 'error');

  const retry = session.restore();
  gate.resolve();
  await retry;
  assert.equal(session.snapshot().kind, 'active');
  assert.equal(refreshes, 1);
  session.dispose();
});

test('an abort after the server answered a write keeps the result and its body', async () => {
  for (const stage of ['first', 'resent'] as const) {
    const verify = deferred<void>();
    let renewed = false;
    let writes = 0;
    let refreshes = 0;
    const api = createIdentityApi(async (path, init) => {
      if (path === '/api/auth/login')
        return Response.json(access('sid-a', 't1'));
      if (path === '/api/auth/refresh') {
        refreshes++;
        renewed = true;
        return Response.json(access('sid-a', 't2'));
      }
      if (path === '/api/properties') {
        writes++;
        if (stage === 'resent' && !renewed)
          return new Response(null, { status: 401 });
        // Like fetch, an aborted signal also breaks a body still being read.
        const body = new ReadableStream({
          start(controller) {
            init?.signal?.addEventListener('abort', () =>
              controller.error(init.signal?.reason),
            );
            setTimeout(() => {
              if (init?.signal?.aborted) return;
              controller.enqueue(new TextEncoder().encode('{"id":"p-1"}'));
              controller.close();
            }, 30);
          },
        });
        return new Response(body, { status: 201 });
      }
      if (renewed) await verify.promise;
      return jsonAccount(path);
    });
    const session = createAccountSession(api, (op) => op());
    await session.login(credentials);
    const controller = new AbortController();
    const created = session.request(activeKey(session), '/api/properties', {
      method: 'POST',
      signal: controller.signal,
    });
    await flushTurns();
    controller.abort();
    // Resolves before verification does, so the caller is not kept waiting.
    const response = await created;
    assert.equal(response.status, 201, stage);
    assert.deepEqual(await response.json(), { id: 'p-1' });

    // The recovery still owns the turn, so a signal does not refresh again.
    const recheck = session.recheck();
    verify.resolve();
    await recheck;
    await flushTurns();
    assert.equal(session.snapshot().kind, 'active');
    assert.equal(refreshes, stage === 'resent' ? 1 : 0);
    assert.equal(writes, stage === 'resent' ? 2 : 1);
    session.dispose();
  }
});

test('a write answered with 204 succeeds when the browser gives the 204 a body', async () => {
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-a', 't1'));
    if (path !== '/api/properties') return jsonAccount(path);
    // Chromium does this. Node gives a 204 no body and hides the problem.
    const response = new Response(new Blob([]).stream());
    Object.defineProperty(response, 'status', { value: 204 });
    return response;
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const response = await session.request(
    activeKey(session),
    '/api/properties',
    { method: 'POST' },
  );
  assert.equal(response.status, 204);
  assert.equal(await response.text(), '');
  assert.equal(session.snapshot().kind, 'active');
  session.dispose();
});

test('an abort before the server answers a write still cancels it', async () => {
  const api = createIdentityApi(async (path, init) => {
    if (path === '/api/auth/login') return Response.json(access('sid-a', 't1'));
    if (path !== '/api/properties') return jsonAccount(path);
    return await new Promise<Response>((_resolve, reject) => {
      init!.signal!.addEventListener('abort', () =>
        reject(init!.signal!.reason),
      );
    });
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const controller = new AbortController();
  const created = session.request(activeKey(session), '/api/properties', {
    method: 'POST',
    signal: controller.signal,
  });
  await flushTurns();
  controller.abort();
  await assert.rejects(created, { name: 'AbortError' });
  assert.equal(session.snapshot().kind, 'active');
  session.dispose();
});

test('a 401 that arrives after the session was renewed is sent again with the new token', async () => {
  for (const method of ['GET', 'POST']) {
    for (const stage of ['renewed', 'renewing'] as const) {
      const late = deferred<Response>();
      const refresh = deferred<void>();
      const sent: string[] = [];
      let refreshes = 0;
      let expired = false;
      const api = createIdentityApi(async (path, init) => {
        const token = new Headers(init?.headers)
          .get('Authorization')
          ?.split('.')
          .at(-1);
        if (path === '/api/auth/login')
          return Response.json(access('sid-a', 't1'));
        if (path === '/api/auth/refresh') {
          refreshes++;
          await refresh.promise;
          return Response.json(access('sid-a', 't2'));
        }
        if (path === '/api/late') {
          sent.push(token!);
          return token === 't1' ? await late.promise : Response.json({});
        }
        if (expired && token === 't1')
          return new Response(null, { status: 401 });
        return jsonAccount(path);
      });
      const session = createAccountSession(api, (op) => op());
      await session.login(credentials);
      const slow = session.request(activeKey(session), '/api/late', { method });
      expired = true;
      // A recheck renews with its own flow, a request with a shared recovery.
      const other =
        stage === 'renewing'
          ? session.recheck()
          : session.request(activeKey(session), '/api/data');
      await flushTurns();
      if (stage === 'renewed') {
        refresh.resolve();
        await other;
      }
      late.resolve(new Response(null, { status: 401 }));
      await flushTurns();
      refresh.resolve();
      await other;
      assert.equal((await slow).status, 200, `${method} ${stage}`);
      assert.deepEqual(sent, ['t1', 't2']);
      assert.equal(refreshes, 1);
      assert.equal(session.snapshot().kind, 'active');
      session.dispose();
    }
  }
});

test('a late 401 is never sent again for another session or after logout', async () => {
  for (const change of ['logout', 'account'] as const) {
    const late = deferred<Response>();
    let sid = 'sid-a';
    let sends = 0;
    let expired = false;
    const api = createIdentityApi(async (path, init) => {
      if (path === '/api/auth/login' || path === '/api/auth/refresh')
        return Response.json(access(sid, 't-' + sid));
      if (path === '/api/auth/logout')
        return new Response(null, { status: 204 });
      if (path === '/api/late') {
        sends++;
        return await late.promise;
      }
      if (expired && bearerSid(init) === 'sid-a')
        return new Response(null, { status: 401 });
      return jsonAccount(path);
    });
    const session = createAccountSession(api, (op) => op());
    await session.login(credentials);
    const slow = session.request(activeKey(session), '/api/late', {
      method: 'POST',
    });
    const rejected = assert.rejects(slow, { status: 401 });
    if (change === 'logout') await session.logout();
    else {
      sid = 'sid-b';
      expired = true;
      await session.recheck();
      assert.equal(session.snapshot().kind, 'active');
    }
    late.resolve(new Response(null, { status: 401 }));
    await rejected;
    assert.equal(sends, 1);
    session.dispose();
  }
});

test('a late 401 leads to at most one more send, and never with the rejected token', async () => {
  for (const method of ['GET', 'POST']) {
    // renewed: another caller renewed the token, and the new one is rejected too.
    // updated: the same, but the workspaces change before the second 401.
    // unchanged: only the workspaces changed, so the token was never renewed.
    for (const stage of ['renewed', 'updated', 'unchanged'] as const) {
      const late = deferred<Response>();
      const second = deferred<Response>();
      const renewal = deferred<void>();
      const sent: string[] = [];
      let refreshes = 0;
      let workspaces = workspacesTenant;
      const api = createIdentityApi(async (path, init) => {
        const token = new Headers(init?.headers)
          .get('Authorization')
          ?.split('.')
          .at(-1);
        if (path === '/api/auth/login')
          return Response.json(access('sid-a', 't1'));
        if (path === '/api/auth/refresh') {
          refreshes++;
          await renewal.promise;
          return Response.json(access('sid-a', `t${refreshes + 1}`));
        }
        if (path === '/api/late') {
          sent.push(token!);
          if (sent.length > 2) return Response.json({});
          return await (sent.length === 1 ? late : second).promise;
        }
        if (path === '/api/data' && token === 't1')
          return new Response(null, { status: 401 });
        if (path === '/api/auth/workspaces') return Response.json(workspaces);
        return jsonAccount(path);
      });
      const session = createAccountSession(api, (op) => op());
      await session.login(credentials);
      const label = `${method} ${stage}`;
      const slow = session.request(activeKey(session), '/api/late', { method });
      const outcome = slow.then(
        (response) => response.status,
        (error: IdentityError) => error.status,
      );
      if (stage === 'unchanged') {
        const before = activeKey(session);
        workspaces = workspacesLandlord;
        await session.recheck();
        assert.notEqual(activeKey(session), before);
      } else {
        renewal.resolve();
        await session.request(activeKey(session), '/api/data');
      }
      late.resolve(new Response(null, { status: 401 }));
      await flushTurns();
      if (stage === 'unchanged') {
        assert.equal(session.snapshot().kind, 'checking', label);
        assert.deepEqual(sent, ['t1'], label);
        renewal.resolve();
        second.resolve(Response.json({}));
        assert.equal(await outcome, 200, label);
        assert.equal(session.snapshot().kind, 'active', label);
      } else {
        if (stage === 'updated') {
          workspaces = workspacesLandlord;
          await session.recheck();
        }
        second.resolve(new Response(null, { status: 401 }));
        assert.equal(await outcome, 401, label);
        assert.equal(session.snapshot().kind, 'expired', label);
      }
      assert.deepEqual(sent, ['t1', 't2'], label);
      assert.equal(refreshes, 1, label);
      session.dispose();
    }
  }
});

function bearerToken(init?: RequestInit) {
  return new Headers(init?.headers).get('Authorization')?.split('.').at(-1);
}

const settled = (promise: Promise<Response>) =>
  promise.then(
    (response) => response.status,
    (error: IdentityError) => error.status,
  );

test('a renewal that returns the rejected token again ends the request without another send', async (t) => {
  for (const method of ['GET', 'POST']) {
    // direct: the request itself starts the recovery.
    // late: the workspaces changed first, so the 401 belongs to an old generation.
    // joined: another caller found the token expired by the clock and renews it.
    for (const stage of ['direct', 'late', 'joined'] as const) {
      const label = `${method} ${stage}`;
      await t.test(label, async (st) => {
        const clock = installClock(st);
        const answer = deferred<Response>();
        const renewal = deferred<void>();
        const sent: string[] = [];
        const shown: string[] = [];
        let accountReads = 0;
        let refreshes = 0;
        let workspaces = workspacesTenant;
        const api = createIdentityApi(async (path, init) => {
          if (path === '/api/auth/login')
            return Response.json(access('sid-a', 't1'));
          if (path === '/api/auth/refresh') {
            refreshes++;
            await renewal.promise;
            return Response.json(access('sid-a', 't1'));
          }
          if (path === '/api/first' || path === '/api/second') {
            sent.push(`${path} ${bearerToken(init)}`);
            return sent.length === 1 ? await answer.promise : Response.json({});
          }
          accountReads++;
          if (path === '/api/auth/workspaces') return Response.json(workspaces);
          return jsonAccount(path);
        });
        const session = createAccountSession(api, (op) => op());
        await session.login(credentials);
        const outcomes = [
          settled(
            session.request(activeKey(session), '/api/first', { method }),
          ),
        ];
        assert.deepEqual(sent, ['/api/first t1'], label);
        if (stage === 'late') {
          workspaces = workspacesLandlord;
          await session.recheck();
        }
        if (stage === 'joined') {
          clock.expireTokens();
          outcomes.push(
            settled(
              session.request(activeKey(session), '/api/second', { method }),
            ),
          );
          await until(() => refreshes === 1, `${label} refresh`);
        }
        accountReads = 0;
        session.subscribe(() => shown.push(session.snapshot().kind));
        answer.resolve(new Response(null, { status: 401 }));
        await flushTurns();
        assert.equal(session.snapshot().kind, 'checking', label);
        renewal.resolve();

        for (const outcome of outcomes) assert.equal(await outcome, 401, label);
        await flushTurns();
        assert.deepEqual(sent, ['/api/first t1'], label);
        assert.equal(refreshes, 1, label);
        assert.equal(accountReads, 0, label);
        assert.equal(session.snapshot().kind, 'expired', label);
        assert.equal(shown.includes('active'), false, label);
        session.dispose();
      });
    }
  }
});

test('login, restore and rechecks never read the account again with a rejected token', async (t) => {
  for (const start of ['login', 'recheck', 'restore', 'guest'] as const) {
    const label: string = start;
    await t.test(label, async () => {
      const renewal = deferred<void>();
      let rejecting = start === 'login' || start === 'guest';
      let rejections = 0;
      let readsAfterRejection = 0;
      let refreshes = 0;
      const api = createIdentityApi(async (path) => {
        if (path === '/api/auth/login')
          return Response.json(access('sid-a', 't1'));
        if (path === '/api/auth/refresh') {
          refreshes++;
          if (start === 'restore') await renewal.promise;
          return Response.json(access('sid-a', 't1'));
        }
        if (rejections > 0) readsAfterRejection++;
        if (!rejecting) return jsonAccount(path);
        // Both account reads go out together, so count the pair as one rejection.
        await Promise.resolve();
        rejections++;
        return new Response(null, { status: 401 });
      });
      const session = createAccountSession(api, (op) => op());
      if (start === 'login') {
        await assert.rejects(session.login(credentials), { status: 401 });
      } else if (start === 'guest') {
        await session.restore();
        assert.equal(session.snapshot().kind, 'guest');
        rejecting = false;
        await session.recheck();
      } else {
        await session.login(credentials);
        rejecting = true;
        if (start === 'recheck') await session.recheck();
        else {
          // The only caller leaves, then the user retries on the shared refresh.
          const controller = new AbortController();
          const request = session.request(activeKey(session), '/api/data', {
            signal: controller.signal,
          });
          const aborted = assert.rejects(request, { name: 'AbortError' });
          await flushTurns();
          controller.abort();
          await aborted;
          assert.equal(session.snapshot().kind, 'error');
          rejecting = false;
          const restored = session.restore();
          renewal.resolve();
          await restored;
        }
      }
      assert.equal(readsAfterRejection, 0, start);
      assert.equal(refreshes, start === 'guest' ? 2 : 1, start);
      assert.equal(
        session.snapshot().kind,
        start === 'guest' ? 'guest' : 'expired',
        start,
      );
      session.dispose();
    });
  }
});

test('a 401 that arrives during an account read with the same token keeps the profile hidden', async (t) => {
  const clock = installClock(t);
  const late = deferred<Response>();
  const renewal = deferred<void>();
  const reading = deferred<void>();
  let holdReads = false;
  let heldReads = 0;
  let refreshes = 0;
  let sends = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-a', 't1'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      await renewal.promise;
      return Response.json(access('sid-a', 't1'));
    }
    if (path === '/api/late') {
      sends++;
      return sends === 1 ? await late.promise : Response.json({});
    }
    if (holdReads) {
      heldReads++;
      await reading.promise;
    }
    return jsonAccount(path);
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const slow = settled(session.request(activeKey(session), '/api/late'));
  assert.equal(sends, 1);
  clock.expireTokens();
  // An aborted recovery hides the profile. The user then restores the session.
  const controller = new AbortController();
  const aborted = assert.rejects(
    session.request(activeKey(session), '/api/data', {
      signal: controller.signal,
    }),
    { name: 'AbortError' },
  );
  await until(() => refreshes === 1, 'refresh');
  controller.abort();
  await aborted;
  holdReads = true;
  const restored = session.restore();
  renewal.resolve();
  await until(() => heldReads === 2, 'account reads');
  const shown: string[] = [];
  session.subscribe(() => shown.push(session.snapshot().kind));
  late.resolve(new Response(null, { status: 401 }));
  await flushTurns();
  reading.resolve();
  await restored;
  assert.equal(await slow, 401);
  assert.equal(sends, 1);
  assert.equal(shown.includes('active'), false);
  assert.equal(session.snapshot().kind, 'expired');
  session.dispose();
});

const bodyReaders: Record<string, (response: Response) => Promise<unknown>> = {
  json: (response) => response.json(),
  text: (response) => response.text(),
  blob: async (response) => (await response.blob()).text(),
  arrayBuffer: (response) => response.arrayBuffer(),
  bytes: (response) => response.bytes(),
  formData: (response) => response.formData(),
  body: async (response) => {
    const source = response.body!.getReader();
    const chunks: unknown[] = [];
    for (;;) {
      const { done, value } = await source.read();
      if (done) return chunks;
      chunks.push(value);
    }
  },
  clone: (response) => response.clone().text(),
};

// Sends one request whose headers arrive while the body stays open.
async function openBody(
  stage: 'first' | 'late' | 'resent',
  method: string,
  reader: string,
  options: { status?: number; attach?: boolean } = {},
) {
  const late = deferred<Response>();
  const current = {
    sid: 'sid-a',
    revoked: '',
    workspaces: workspacesTenant,
    accountReads: 0,
    cancelled: 0,
  };
  let issued = 0;
  let sends = 0;
  let body!: ReadableStreamDefaultController<Uint8Array>;
  const api = createIdentityApi(async (path, init) => {
    if (path === '/api/auth/login' || path === '/api/auth/refresh') {
      const sub = current.sid === 'sid-a' ? 'user-1' : 'user-2';
      return Response.json(access(current.sid, `t${++issued}`, sub));
    }
    if (path === '/api/auth/logout') return new Response(null, { status: 204 });
    if (bearerSid(init) === current.revoked)
      return new Response(null, { status: 401 });
    if (path === '/api/renew')
      return new Response(null, {
        status: bearerToken(init) === 't1' ? 401 : 200,
      });
    if (path !== '/api/data') {
      current.accountReads++;
      if (bearerSid(init) === 'sid-a')
        return Response.json(
          path === '/api/auth/me' ? profileA : current.workspaces,
        );
      return Response.json(path === '/api/auth/me' ? profileB : workspacesB);
    }
    sends++;
    if (stage === 'late' && sends === 1) return await late.promise;
    if (stage === 'resent' && sends === 1)
      return new Response(null, { status: 401 });
    const stream = new ReadableStream<Uint8Array>({
      start(controller) {
        body = controller;
      },
      cancel() {
        current.cancelled++;
        // A failing cleanup must not surface as an unhandled rejection.
        throw new Error('cancel failed');
      },
    });
    return new Response(stream, {
      status: options.status ?? (method === 'GET' ? 200 : 201),
      headers: {
        'Content-Type':
          reader === 'formData'
            ? 'application/x-www-form-urlencoded'
            : 'application/json',
        'X-Fixture': 'kept',
      },
    });
  });
  const session = createAccountSession(api, (op) => op());
  if (options.attach) session.attachLifecycle();
  await session.login(credentials);
  const received: Response[] = [];
  const outcome = session
    .request(activeKey(session), '/api/data', { method })
    .then((response) => {
      received.push(response);
      return bodyReaders[reader]!(response);
    })
    .then(
      (value) => ({ value, error: null }),
      (error: IdentityError) => ({ value: null, error }),
    );
  if (stage === 'late') {
    await session.request(activeKey(session), '/api/renew');
    late.resolve(new Response(null, { status: 401 }));
  }
  await until(
    () =>
      sends === (stage === 'first' ? 1 : 2) &&
      session.snapshot().kind === 'active',
    `${stage} body`,
  );
  // The headers have arrived, and only the body is still open.
  await flushTurns();
  return {
    session,
    current,
    received,
    outcome,
    // Nobody listens any more once the session has dropped the body.
    write: (text: string) => {
      if (!current.cancelled) body.enqueue(new TextEncoder().encode(text));
    },
    close: () => {
      if (!current.cancelled) body.close();
    },
    fail: (error: Error) => body.error(error),
  };
}

test('a body that ends after logout or an account change never reaches the caller', async (t) => {
  for (const method of ['GET', 'POST']) {
    for (const stage of ['first', 'late', 'resent'] as const) {
      for (const change of ['logout', 'account'] as const) {
        for (const reader of Object.keys(bodyReaders)) {
          const label = [method, stage, change, reader].join(' ');
          await t.test(label, async () => {
            const open = await openBody(stage, method, reader);
            open.write(reader === 'formData' ? 'private=' : '{"private":');
            await flushTurns();
            if (change === 'logout') await open.session.logout();
            else {
              open.current.sid = 'sid-b';
              open.current.revoked = 'sid-a';
              await open.session.recheck();
              const snapshot = open.session.snapshot();
              assert.equal(snapshot.kind, 'active');
              assert.equal(snapshot.account.profile.id, profileB.id);
            }
            open.write('1' + (reader === 'formData' ? '' : '}'));
            open.close();
            const { value, error } = await open.outcome;
            assert.equal(value, null, label);
            assert.ok(error instanceof IdentityError, label);
            // The server applied the write, so its caller must learn that.
            assert.equal(
              error.code,
              method === 'GET'
                ? 'session_invalid'
                : 'write_completed_session_changed',
              label,
            );
            assert.deepEqual(open.received, [], label);
            open.session.dispose();
          });
        }
      }
    }
  }
});

test('a slow body reaches the caller unchanged while the session stays the same', async (t) => {
  for (const method of ['GET', 'POST']) {
    for (const stage of ['first', 'late', 'resent'] as const) {
      for (const reader of Object.keys(bodyReaders)) {
        const label = [method, stage, reader].join(' ');
        await t.test(label, async () => {
          const open = await openBody(stage, method, reader);
          open.write(reader === 'formData' ? 'id=1' : '{"id":1}');
          open.close();
          const { value, error } = await open.outcome;
          assert.equal(error, null, label);
          assert.ok(value, label);
          if (reader === 'json') assert.deepEqual(value, { id: 1 }, label);
          const [response] = open.received;
          assert.equal(response?.status, method === 'GET' ? 200 : 201, label);
          assert.equal(response.headers.get('X-Fixture'), 'kept', label);
          open.session.dispose();
        });
      }
    }
  }
});

test('a broken body keeps the status of a write, or reports completion after logout', async () => {
  for (const change of ['none', 'logout'] as const) {
    const open = await openBody('first', 'POST', 'json');
    if (change === 'logout') await open.session.logout();
    open.fail(new TypeError('connection lost'));
    const { error } = await open.outcome;
    if (change === 'none') {
      assert.equal(open.received[0]?.status, 201);
      assert.equal(error?.message, 'connection lost');
    } else {
      assert.equal(error?.code, 'write_completed_session_changed');
      assert.deepEqual(open.received, []);
    }
    open.session.dispose();
  }
});

// Settles at once or not at all: the body in these tests never ends.
async function settledNow<T>(outcome: Promise<T>, label: string): Promise<T> {
  const late = flushTurns().then(() => {
    throw new Error(`Still waiting for the body: ${label}`);
  });
  return await Promise.race([outcome, late]);
}

test('a session change ends the wait for a body that never ends', async (t) => {
  // 201: the write is known to be done. 503: it failed. 200: a read.
  for (const [method, status, code] of [
    ['POST', 201, 'write_completed_session_changed'],
    ['POST', 503, 'session_invalid'],
    ['GET', 200, 'session_invalid'],
  ] as const) {
    for (const stage of ['first', 'late', 'resent'] as const) {
      for (const change of ['logout', 'account', 'dispose'] as const) {
        const label = [method, status, stage, change].join(' ');
        await t.test(label, async () => {
          const open = await openBody(stage, method, 'json', { status });
          open.write('{"private":');
          await flushTurns();
          assert.equal(open.current.cancelled, 0);
          if (change === 'logout') void open.session.logout();
          else if (change === 'dispose') open.session.dispose();
          else {
            open.current.sid = 'sid-b';
            open.current.revoked = 'sid-a';
            await open.session.recheck();
          }
          const { error } = await settledNow(open.outcome, label);
          assert.equal(error?.code, code);
          assert.deepEqual(open.received, []);
          await flushTurns();
          assert.equal(open.current.cancelled, 1);
          open.session.dispose();
        });
      }
    }
  }
});

test('a resent write reports completion at once when the session ends during verification', async (t) => {
  for (const change of ['logout', 'dispose'] as const) {
    const label: string = change;
    await t.test(label, async () => {
      let writes = 0;
      let heldReads = 0;
      const api = createIdentityApi(async (path) => {
        if (path === '/api/auth/login')
          return Response.json(access('sid-a', 't1'));
        if (path === '/api/auth/refresh')
          return Response.json(access('sid-a', 't2'));
        if (path === '/api/auth/logout')
          return new Response(null, { status: 204 });
        if (path === '/api/properties')
          return ++writes === 1
            ? new Response(null, { status: 401 })
            : Response.json({ id: 'property-1' }, { status: 201 });
        if (writes < 2) return jsonAccount(path);
        heldReads++;
        return await new Promise<Response>(() => {});
      });
      const session = createAccountSession(api, (op) => op());
      await session.login(credentials);
      const created = session.request(activeKey(session), '/api/properties', {
        method: 'POST',
      });
      await until(() => heldReads === 2, 'verification reads');
      await flushTurns();
      // The profile is hidden, so this logout has no session to name and fails.
      if (change === 'logout') void session.logout().catch(() => {});
      else session.dispose();
      await assert.rejects(settledNow(created, label), {
        code: 'write_completed_session_changed',
      });
      assert.equal(writes, 2);
      session.dispose();
    });
  }
});

test('a timer recheck during an open read drops it only if the account view changes', async (t) => {
  for (const change of ['same', 'rights', 'renewal'] as const) {
    const label: string = change;
    await t.test(label, async (st) => {
      const env = installLifecycleGlobals(st);
      const clock = installClock(st);
      const open = await openBody('first', 'GET', 'json', { attach: true });
      const before = activeKey(open.session);
      const { accountReads } = open.current;
      open.write('{"id":');
      if (change === 'rights') open.current.workspaces = workspacesLandlord;
      if (change === 'renewal') clock.expireTokens();
      env.tickTimers();
      await until(
        () => open.current.accountReads === accountReads + 2,
        'timer recheck',
      );
      await flushTurns();
      const after = activeKey(open.session);
      open.write('1}');
      open.close();
      const { value, error } = await open.outcome;
      if (change === 'same') {
        assert.equal(after, before);
        assert.deepEqual(value, { id: 1 });
      } else {
        assert.notEqual(after, before);
        assert.equal(error?.code, 'session_invalid');
        assert.deepEqual(open.received, []);
      }
      assert.equal(open.session.snapshot().kind, 'active');
      open.session.dispose();
    });
  }
});

// One request held at a chosen point, against a small server. Every body stays
// open until the test closes it, and every response that is not handed over must
// be cancelled or aborted.
type Stage = 'first' | 'late' | 'resent';
type Phase = 'headers' | 'verifying' | 'body';

async function holdRequest(
  stage: Stage,
  phase: Phase,
  {
    method = 'POST',
    status = 201,
    signal = undefined as AbortSignal | undefined,
  },
) {
  const late = deferred<void>();
  const headers = deferred<void>();
  const other = deferred<void>();
  const verification = deferred<Response | null>();
  const server = {
    // The session of the browser cookie, or none after a logout elsewhere.
    cookie: 'sid-a' as string | null,
    revoked: new Set<string>(),
    workspaces: workspacesTenant,
    offline: false,
    accountsDown: false,
    refreshBodyHangs: false,
    // Held steps, for the tests that end a session at a chosen point.
    refresh: null as Promise<Response> | null,
    accounts: null as Promise<void> | null,
    lockRelease: null as Promise<void> | null,
    // Answers by path and token, for example '/api/auth/me t2'.
    answers: {} as Record<string, Promise<Response>>,
    answered: [] as string[],
    sent: [] as string[],
  };
  const bodies: Array<{ path: string; status: number; dropped: boolean }> = [];
  const sent: string[] = [];
  const otherSent: string[] = [];
  let issued = 0;
  let verifying = 0;
  let target!: ReadableStreamDefaultController<Uint8Array>;

  function open(path: string, code: number, init?: RequestInit) {
    const entry = { path, status: code, dropped: false };
    bodies.push(entry);
    init?.signal?.addEventListener('abort', () => (entry.dropped = true));
    const stream = new ReadableStream<Uint8Array>({
      start(controller) {
        if (path === '/api/data') target = controller;
      },
      cancel() {
        entry.dropped = true;
        // A failing cleanup must not surface as an unhandled rejection.
        throw new Error('cancel failed');
      },
    });
    return new Response(stream, {
      status: code,
      headers: { 'Content-Type': 'application/json' },
    });
  }

  const api = createIdentityApi(async (path, init) => {
    const url = String(path);
    if (url === '/api/auth/login' || url === '/api/auth/refresh') {
      if (server.offline) throw new TypeError('offline');
      if (url === '/api/auth/refresh' && server.refresh) return server.refresh;
      if (url === '/api/auth/login') server.cookie = 'sid-b';
      if (!server.cookie)
        return server.refreshBodyHangs
          ? open(url, 401, init)
          : new Response(null, { status: 401 });
      const sub = server.cookie === 'sid-a' ? 'user-1' : 'user-2';
      const token = access(server.cookie, `t${++issued}`, sub);
      if (url === '/api/auth/login' && issued === 1) {
        server.cookie = 'sid-a';
        return Response.json(access('sid-a', 't1'));
      }
      return Response.json(token);
    }
    if (url === '/api/auth/logout') return new Response(null, { status: 204 });
    const token = bearerToken(init)!;
    server.sent.push(`${url} ${token}`);
    const answer = server.answers[`${url} ${token}`];
    if (answer) {
      server.answered.push(`${url} ${token}`);
      init?.signal?.addEventListener('abort', () => {
        for (const entry of bodies)
          if (entry.path === url) entry.dropped = true;
      });
      return answer;
    }
    if (url === '/api/data') {
      sent.push(token);
      const isTarget = sent.length === (stage === 'first' ? 1 : 2);
      if (!isTarget) {
        if (stage === 'late') await late.promise;
        return open(url + ' rejected', 401, init);
      }
      if (phase === 'headers') await headers.promise;
      return open(url, status, init);
    }
    if (url === '/api/other') {
      otherSent.push(token);
      // The late 401 has to start the recovery, so that this request joins it.
      if (stage === 'late' && inRecovery && otherSent.length === 1)
        await until(() => session.snapshot().kind === 'checking', 'recovery');
      // During a recovery, this request shares it and is rejected afterwards.
      if (phase !== 'body' && token === 't2' && otherSent.length === 2)
        await other.promise;
      return open(url, 401, init);
    }
    if (url === '/api/more') return open(url, 201, init);
    if (url === '/api/renew' && token !== 't1') return Response.json({});
    if (server.revoked.has(bearerSid(init)!) || url === '/api/renew')
      return open(url, 401, init);
    if (phase === 'verifying' && sent.length === 2 && token === 't2') {
      verifying++;
      const aborted = new Promise<null>((resolve) =>
        init?.signal?.addEventListener('abort', () => resolve(null)),
      );
      const answer = await Promise.race([verification.promise, aborted]);
      if (init?.signal?.aborted) throw init.signal.reason;
      if (server.offline) throw new TypeError('offline');
      if (answer) return open(url, 401, init);
    }
    if (server.accountsDown) throw new TypeError('offline');
    await server.accounts;
    if (bearerSid(init) === 'sid-a')
      return Response.json(
        url === '/api/auth/me' ? profileA : server.workspaces,
      );
    return Response.json(url === '/api/auth/me' ? profileB : workspacesB);
  });

  const session = createAccountSession(api, async (op) => {
    try {
      return await op();
    } finally {
      await server.lockRelease;
    }
  });
  await session.login(credentials);
  const received: Response[] = [];
  const startOther = () =>
    void session.request(activeKey(session), '/api/other').catch(() => {});
  const inRecovery =
    stage === 'resent' ? phase !== 'body' : phase === 'verifying';
  const outcome = session
    .request(activeKey(session), '/api/data', {
      method,
      ...(signal ? { signal } : {}),
    })
    .then(async (response) => {
      received.push(response);
      return { value: await response.json(), error: null };
    })
    .catch((error: IdentityError) => ({ value: null, error }));
  if (stage === 'late') {
    if (inRecovery) {
      // Only the rights changed, so the late 401 has to renew the token itself.
      server.workspaces = workspacesLandlord;
      await session.recheck();
      startOther();
    } else await session.request(activeKey(session), '/api/renew');
    late.resolve();
  } else if (inRecovery) startOther();
  await until(
    () =>
      sent.length === (stage === 'first' ? 1 : 2) &&
      (phase !== 'verifying' || verifying === 2) &&
      (!inRecovery || otherSent.length === 2) &&
      (phase !== 'body' || session.snapshot().kind === 'active'),
    `${stage} ${phase}`,
  );
  await flushTurns();
  assert.equal(session.snapshot().kind, inRecovery ? 'checking' : 'active');
  assert.deepEqual(received, []);

  async function endSession(how: string) {
    if (how === 'logout') void session.logout().catch(() => {});
    else if (how === 'dispose') session.dispose();
    else if (how === 'login') void session.login(credentials);
    else {
      server.revoked.add('sid-a');
      server.cookie = how === 'account' ? 'sid-b' : null;
      if (how === 'request') {
        if (inRecovery) other.resolve();
        else startOther();
      } else {
        // A recovery absorbs the recheck. Its own account read then gets the 401.
        verification.resolve(new Response());
        await session.recheck();
      }
    }
    await flushTurns();
  }
  return {
    session,
    server,
    open,
    bodies,
    received,
    outcome,
    endSession,
    sendHeaders: () => headers.resolve(),
    failHeaders: (error: unknown) => headers.reject(error),
    verify: () => verification.resolve(null),
    finish: () => {
      target.enqueue(new TextEncoder().encode('{"id":1}'));
      target.close();
    },
  };
}

// Cells that cannot happen:
// - first + verifying: only a resent request verifies the account.
// - resent + headers with otherTab or account, late/resent + verifying with
//   account: the running recovery absorbs the recheck and has already refreshed,
//   so nothing reads the cookie or the account again at that point.
function isPossible(stage: Stage, phase: Phase, how: string) {
  if (phase === 'verifying') return stage !== 'first' && how !== 'account';
  if (phase === 'headers' && stage === 'resent')
    return how !== 'otherTab' && how !== 'account';
  return true;
}

const stages = ['first', 'late', 'resent'] as const;

test('every end of a session ends every open response at once', async (t) => {
  let cells = 0;
  for (const how of [
    'logout',
    'otherTab',
    'request',
    'account',
    'login',
    'dispose',
  ]) {
    for (const phase of ['headers', 'verifying', 'body'] as const) {
      for (const stage of stages) {
        if (!isPossible(stage, phase, how)) continue;
        for (const [method, status, code] of [
          ['POST', 201, 'write_completed_session_changed'],
          ['POST', 503, 'session_invalid'],
          ['GET', 200, 'session_invalid'],
        ] as const) {
          cells++;
          const label = [how, phase, stage, method, status].join(' ');
          await t.test(label, async () => {
            const held = await holdRequest(stage, phase, { method, status });
            await held.endSession(how);
            held.sendHeaders();
            const { error } = await settledNow(held.outcome, label);
            assert.equal(error?.code, code);
            assert.deepEqual(held.received, []);
            await flushTurns();
            const target = held.bodies.find(({ path }) => path === '/api/data');
            assert.equal(target?.dropped, true);
            // The 401 answers that nobody reads are dropped as well.
            assert.deepEqual(
              held.bodies.filter(({ dropped }) => !dropped),
              [],
            );
            held.session.dispose();
          });
        }
      }
    }
  }
  assert.equal(cells, 132);
});

test('a change inside one session still delivers the whole result of a write', async (t) => {
  for (const change of ['renewal', 'rights', 'offline'] as const) {
    for (const phase of ['headers', 'verifying', 'body'] as const) {
      for (const stage of stages) {
        // A recovery has already renewed the token and absorbs any recheck. Only
        // its own verification can still meet new rights or a network error.
        const inRecovery =
          phase === 'verifying' || (phase === 'headers' && stage === 'resent');
        if (phase === 'verifying' && stage === 'first') continue;
        if (inRecovery && (phase === 'headers' || change === 'renewal'))
          continue;
        const label = [change, phase, stage].join(' ');
        await t.test(label, async (st) => {
          const clock = installClock(st);
          const held = await holdRequest(stage, phase, {});
          const before = held.session.snapshot();
          if (change === 'rights')
            held.server.workspaces =
              stage === 'late' && inRecovery
                ? workspacesTenant
                : workspacesLandlord;
          else if (!inRecovery) clock.expireTokens();
          if (change === 'offline') held.server.offline = true;
          if (inRecovery) held.verify();
          else await held.session.recheck();
          await flushTurns();
          const after = held.session.snapshot();
          if (change === 'offline')
            assert.equal(after.kind, inRecovery ? 'error' : 'active');
          else {
            assert.equal(after.kind, 'active');
            assert.notEqual(after, before);
          }
          held.sendHeaders();
          await flushTurns();
          held.finish();
          const { value, error } = await held.outcome;
          assert.equal(error, null);
          assert.deepEqual(value, { id: 1 });
          assert.deepEqual(
            held.received.map((response: Response) => response.status),
            [201],
          );
          held.session.dispose();
        });
      }
    }
  }
});

test('another account found after an error ends an open write at once', async () => {
  const held = await holdRequest('resent', 'verifying', {});
  held.server.offline = true;
  held.verify();
  await flushTurns();
  assert.equal(held.session.snapshot().kind, 'error');
  Object.assign(held.server, {
    offline: false,
    cookie: 'sid-b',
    accountsDown: true,
  });
  const shown: string[] = [];
  held.session.subscribe(() => shown.push(held.session.snapshot().kind));
  await held.session.restore();
  assert.deepEqual(shown, ['loading', 'error']);
  const { error } = await settledNow(held.outcome, 'account after error');
  assert.equal(error?.code, 'write_completed_session_changed');
  held.session.dispose();
});

test('a refresh 401 ends an open write before its own body arrives', async () => {
  const held = await holdRequest('first', 'body', {});
  held.server.refreshBodyHangs = true;
  await held.endSession('request');
  assert.equal(held.session.snapshot().kind, 'expired');
  const { error } = await settledNow(held.outcome, 'refresh 401');
  assert.equal(error?.code, 'write_completed_session_changed');
  held.session.dispose();
});

test('a read dropped during verification cancels its body', async (t) => {
  for (const stage of ['late', 'resent'] as const) {
    for (const reason of ['abort', 'offline'] as const) {
      await t.test(`${stage} ${reason}`, async () => {
        const controller = new AbortController();
        const held = await holdRequest(stage, 'verifying', {
          method: 'GET',
          status: 200,
          signal: controller.signal,
        });
        const target = held.bodies.find(({ path }) => path === '/api/data')!;
        if (reason === 'abort') controller.abort();
        else {
          held.server.offline = true;
          held.verify();
        }
        const { error } = await settledNow(held.outcome, reason);
        if (reason === 'abort') assert.equal(error?.name, 'AbortError');
        else assert.equal(error?.code, 'session_invalid');
        assert.deepEqual(held.received, []);
        await flushTurns();
        assert.equal(target.dropped, true);
        held.session.dispose();
      });
    }
  }
});

// Finds the private collection by the tokens that go into it.
function watchRejectedTokens(t: TestContext) {
  let remembered: { size: number } = { size: 0 };
  const note = (list: { size: number }, entry: unknown) => {
    if (String(entry).startsWith('fixture.')) remembered = list;
  };
  const { set } = Map.prototype;
  const { add } = Set.prototype;
  t.mock.method(
    Map.prototype,
    'set',
    function (this: Map<unknown, unknown>, key: unknown, value: unknown) {
      note(this, key);
      return set.call(this, key, value);
    },
  );
  t.mock.method(
    Set.prototype,
    'add',
    function (this: Set<unknown>, value: unknown) {
      note(this, value);
      return add.call(this, value);
    },
  );
  return () => remembered.size;
}

test('rejected tokens are forgotten after their lifetime, whatever the wall clock says', async (t) => {
  let monotonic = 1_000;
  t.mock.method(performance, 'now', () => monotonic);
  t.mock.timers.enable({ apis: ['Date'], now: Date.now() });
  const remembered = watchRejectedTokens(t);
  let login = 0;
  let sends = 0;
  let token = '';
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login' || path === '/api/auth/refresh') {
      if (path === '/api/auth/login') token = `t${++login}`;
      return Response.json(access(`sid-${login}`, token));
    }
    if (path !== '/api/data') return jsonAccount(path);
    sends++;
    return new Response(null, { status: 401 });
  });
  const session = createAccountSession(api, (op) => op());
  for (let round = 1; round <= 50; round++) {
    await session.login(credentials);
    // The wall clock jumps far ahead, but the refresh still returns this token.
    const request = session.request(activeKey(session), '/api/data');
    t.mock.timers.tick(24 * 60 * 60_000);
    await assert.rejects(request, { status: 401 });
    assert.equal(sends, round);
    assert.equal(session.snapshot().kind, 'expired');
    assert.ok(remembered() >= 1 && remembered() <= 4, `${remembered()}`);
    monotonic += 200_000;
  }
  session.dispose();
});

const refreshStates = ['active', 'checking', 'error', 'loading'] as const;

// An open 201 of session A, and a refresh in flight while the screen shows `state`.
async function holdRefresh(
  t: TestContext,
  state: (typeof refreshStates)[number],
  before: (held: Awaited<ReturnType<typeof holdRequest>>) => void = () => {},
) {
  const clock = installClock(t);
  const held = await holdRequest('first', 'body', {});
  before(held);
  const { session, server } = held;
  const refresh = deferred<Response>();
  const lock = deferred<void>();
  server.refresh = refresh.promise;
  server.lockRelease = lock.promise;
  if (state === 'active') {
    clock.expireTokens();
    void session.recheck();
  } else {
    const caller = new AbortController();
    void session
      .request(activeKey(session), '/api/other', { signal: caller.signal })
      .catch(() => {});
    await flushTurns();
    if (state !== 'checking') caller.abort();
    await flushTurns();
    // The retry after the error joins the refresh that its last caller left.
    if (state === 'loading') void session.restore();
  }
  await flushTurns();
  assert.equal(session.snapshot().kind, state);
  return { ...held, clock, refresh, releaseLock: () => lock.resolve() };
}

test('the result of a refresh ends the last session, whatever is on screen', async (t) => {
  for (const state of refreshStates) {
    for (const result of ['401', 'other account'] as const) {
      await t.test(`${state}, ${result}`, async (st) => {
        const held = await holdRefresh(st, state);
        const { session, server, refresh } = held;
        const shown: string[] = [];
        session.subscribe(() => shown.push(session.snapshot().kind));
        server.cookie = 'sid-b';
        // Neither the body of the 401 nor the mutex settles before the check.
        refresh.resolve(
          result === '401'
            ? held.open('/api/auth/refresh', 401)
            : Response.json(access('sid-b', 'b1', 'user-2')),
        );
        const { error } = await settledNow(held.outcome, state);
        assert.equal(error?.code, 'write_completed_session_changed');
        assert.deepEqual(held.received, []);
        await flushTurns();
        const target = held.bodies.find(({ path }) => path === '/api/data');
        assert.equal(target?.dropped, true);
        if (result === '401') assert.deepEqual(shown, ['expired']);
        held.releaseLock();
        await flushTurns();
        assert.deepEqual(
          shown,
          result === '401'
            ? ['expired']
            : {
                active: ['checking', 'active'],
                checking: ['expired'],
                // The new account waits until the user or a check asks for it.
                error: [],
                loading: ['active'],
              }[state],
        );
        if (state === 'error' && result === 'other account') {
          server.refresh = null;
          await session.restore();
          const after = session.snapshot();
          assert.ok(after.kind === 'active');
          assert.equal(after.account.profile.id, profileB.id);
        }
        session.dispose();
      });
    }
  }
});

test('a refresh that fails for a moment keeps the result of an open write', async (t) => {
  for (const state of refreshStates) {
    for (const result of ['offline', '503'] as const) {
      await t.test(`${state}, ${result}`, async (st) => {
        const held = await holdRefresh(st, state);
        if (result === '503') {
          held.refresh.resolve(new Response(null, { status: 503 }));
        } else held.refresh.reject(new TypeError('offline'));
        held.releaseLock();
        await flushTurns();
        assert.equal(
          held.session.snapshot().kind,
          state === 'active' ? 'active' : 'error',
        );
        assert.deepEqual(held.received, []);
        held.finish();
        const { value, error } = await settledNow(held.outcome, state);
        assert.equal(error, null);
        assert.deepEqual(value, { id: 1 });
        assert.deepEqual(
          held.received.map((response: Response) => response.status),
          [201],
        );
        held.session.dispose();
      });
    }
  }
});

test('a refresh 401 without a session to end leaves a guest', async () => {
  const api = createIdentityApi(
    async () => new Response(null, { status: 401 }),
  );
  const first = createAccountSession(api, (op) => op());
  const shown: string[] = [];
  first.subscribe(() => shown.push(first.snapshot().kind));
  await first.restore();
  assert.deepEqual(shown, ['loading', 'guest']);
  first.dispose();

  const { session, server, outcome } = await holdRequest('first', 'body', {});
  await session.logout();
  await settledNow(outcome, 'logout');
  const guest = session.snapshot();
  assert.equal(guest.kind, 'guest');
  server.cookie = null;
  await session.recheck();
  assert.equal(session.snapshot(), guest);
  session.dispose();
});

test('a refresh that a login replaced does not touch the new session', async (t) => {
  for (const result of ['401', 'other account'] as const) {
    await t.test(result, async (st) => {
      const held = await holdRefresh(st, 'error');
      const { session, server, refresh } = held;
      server.lockRelease = null;
      await session.login(credentials);
      await settledNow(held.outcome, 'login');
      const current = session.snapshot();
      assert.equal(current.kind, 'active');
      refresh.resolve(
        result === '401'
          ? new Response(null, { status: 401 })
          : Response.json(access('sid-c', 'c1', 'user-3')),
      );
      held.releaseLock();
      await flushTurns();
      assert.equal(session.snapshot(), current);
      session.dispose();
    });
  }
});

test('the old session is of no use while the mutex delays the check of the new one', async (t) => {
  const codeOf = (request: Promise<unknown>) =>
    request.then(
      () => 'delivered',
      (error: IdentityError) => error.code,
    );
  for (const how of [
    'new request',
    'new request, clock set back',
    'workspaces, clock set back',
    'late 401',
    'late 401, clock set back',
  ] as const) {
    for (const method of ['GET', 'POST'] as const) {
      if (how.startsWith('workspaces') && method === 'POST') continue;
      await t.test(`${how} ${method}`, async (st) => {
        const late = deferred<Response>();
        let outcome: Promise<string> | undefined;
        const held = await holdRefresh(st, 'active', ({ session, server }) => {
          if (!how.startsWith('late')) return;
          server.answers['/api/more t1'] = late.promise;
          const key = activeKey(session);
          outcome = codeOf(session.request(key, '/api/more', { method }));
        });
        const { session, server, clock } = held;
        const shown: string[] = [];
        session.subscribe(() => shown.push(session.snapshot().kind));
        server.cookie = 'sid-b';
        held.refresh.resolve(Response.json(access('sid-b', 'b1', 'user-2')));
        await flushTurns();
        // The old account is still on screen here.
        assert.equal(session.snapshot().kind, 'active');
        const sent = server.sent.length;
        if (how.endsWith('back')) clock.rewind();
        const key = activeKey(session);
        if (how.startsWith('late')) late.resolve(held.open('/api/more', 401));
        else if (how.startsWith('new')) {
          outcome = codeOf(session.request(key, '/api/more', { method }));
        } else outcome = codeOf(session.refreshWorkspaces(key));
        // The mutex is still held.
        assert.equal(await settledNow(outcome!, how), 'session_invalid');
        assert.deepEqual(shown, []);
        held.releaseLock();
        await flushTurns();
        assert.deepEqual(shown, ['checking', 'active']);
        const after = session.snapshot();
        assert.ok(after.kind === 'active');
        assert.equal(after.account.profile.id, profileB.id);
        assert.deepEqual(server.sent.slice(sent), [
          '/api/auth/me b1',
          '/api/auth/workspaces b1',
        ]);
        session.dispose();
      });
    }
  }
});

test('a request that fails before its headers reports the end of its session only for a read', async (t) => {
  for (const stage of stages) {
    for (const [name, method, ended, aborted, code] of [
      ['read', 'GET', true, false, 'session_invalid'],
      ['read, session lasts', 'GET', false, false, 'offline'],
      ['read, aborted by the caller', 'GET', true, true, 'aborted'],
      ['write', 'POST', true, false, 'offline'],
      ['write, session lasts', 'POST', false, false, 'offline'],
    ] as const) {
      await t.test(`${stage}, ${name}`, async () => {
        const caller = new AbortController();
        const held = await holdRequest(stage, 'headers', {
          method,
          status: 200,
          signal: caller.signal,
        });
        if (ended) await held.endSession('logout');
        const reason = new Error('aborted');
        if (aborted) caller.abort(reason);
        held.failHeaders(aborted ? reason : new TypeError('offline'));
        const { error } = await settledNow(held.outcome, name);
        assert.equal(error?.code ?? error?.message, code);
        held.session.dispose();
      });
    }
  }
});

test('a late 401 of an ended session does not wait for the new one', async () => {
  const held = await holdRequest('first', 'headers', { status: 401 });
  const accounts = deferred<void>();
  held.server.accounts = accounts.promise;
  void held.session.login(credentials);
  await flushTurns();
  assert.equal(held.session.snapshot().kind, 'loading');
  held.sendHeaders();
  const { error } = await settledNow(held.outcome, 'late 401');
  assert.equal(error?.code, 'session_invalid');
  assert.equal(held.session.snapshot().kind, 'loading');
  accounts.resolve();
  await flushTurns();
  assert.equal(held.session.snapshot().kind, 'active');
  held.session.dispose();
});

test('a request that waits for a refresh ends with its session', async (t) => {
  for (const waiting of ['late', 'recovery'] as const) {
    for (const how of ['logout', 'login', 'dispose'] as const) {
      await t.test(`${waiting}, ${how}`, async (st) => {
        const clock = installClock(st);
        const held = await holdRequest('first', 'headers', { status: 401 });
        const { session, server } = held;
        if (waiting === 'late') {
          // A renewal replaces the token, then the next one stays in flight.
          clock.expireTokens();
          await session.recheck();
          clock.expireTokens();
        }
        const refresh = deferred<Response>();
        server.refresh = refresh.promise;
        if (waiting === 'late') void session.recheck();
        await flushTurns();
        held.sendHeaders();
        await flushTurns();
        assert.equal(
          session.snapshot().kind,
          waiting === 'late' ? 'active' : 'checking',
        );
        await held.endSession(how);
        const { error } = await settledNow(held.outcome, how);
        assert.equal(error?.code, 'session_invalid');
        refresh.resolve(new Response(null, { status: 401 }));
        await flushTurns();
        session.dispose();
      });
    }
  }
});

// An open 201, and a renewal to t2 whose account check is still running. The first
// caller waits for that check. The second one waits for the answer to its resend.
async function holdVerification({
  twoCallers = false,
  holdWorkspaces = false,
} = {}) {
  const held = await holdRequest('first', 'body', {});
  const { session, server } = held;
  const me = deferred<Response>();
  const workspaces = deferred<Response>();
  const resend = deferred<Response>();
  server.answers = {
    '/api/auth/me t2': me.promise,
    '/api/other t2': resend.promise,
    ...(holdWorkspaces
      ? { '/api/auth/workspaces t2': workspaces.promise }
      : {}),
  };
  const caller = new AbortController();
  const key = activeKey(session);
  void session
    .request(key, '/api/renew', { signal: caller.signal })
    .catch(() => {});
  const second = twoCallers
    ? session.request(key, '/api/other').then(
        () => null,
        (error: IdentityError) => error,
      )
    : Promise.resolve(null);
  await flushTurns();
  assert.equal(session.snapshot().kind, 'checking');
  assert.equal(server.answered.includes('/api/other t2'), twoCallers);
  return { ...held, me, workspaces, resend, caller, second };
}

type Held = Awaited<ReturnType<typeof holdRequest>>;
const unauthorized = (held: Held) => held.open('/api/auth/me', 401);

async function assertWriteEnded(held: Held) {
  const { error } = await settledNow(held.outcome, 'open write');
  assert.equal(error?.code, 'write_completed_session_changed');
  assert.deepEqual(held.received, []);
  await flushTurns();
  const target = held.bodies.find(({ path }) => path === '/api/data');
  assert.equal(target?.dropped, true);
  assert.equal(held.session.snapshot().kind, 'expired');
}

async function assertWriteDelivered(held: Held) {
  assert.deepEqual(held.received, []);
  held.finish();
  const { value, error } = await settledNow(held.outcome, 'open write');
  assert.equal(error, null);
  assert.deepEqual(value, { id: 1 });
}

test('a 401 for the account check ends the session after its last caller left', async (t) => {
  for (const state of ['error', 'loading'] as const) {
    await t.test(state, async () => {
      const held = await holdVerification();
      const { session, server } = held;
      held.caller.abort();
      await flushTurns();
      const refresh = deferred<Response>();
      server.refresh = refresh.promise;
      if (state === 'loading') void session.restore();
      await flushTurns();
      assert.equal(session.snapshot().kind, state);
      held.me.resolve(unauthorized(held));
      await assertWriteEnded(held);
      // The refresh of the retry comes too late to change the screen.
      refresh.resolve(Response.json(access('sid-a', 't3')));
      await flushTurns();
      assert.equal(session.snapshot().kind, 'expired');
      session.dispose();
    });
  }
});

test('a 401 for the resend of a second caller ends the session after a failed account check', async () => {
  const held = await holdVerification({ twoCallers: true });
  held.me.resolve(new Response(null, { status: 503 }));
  await flushTurns();
  assert.equal(held.session.snapshot().kind, 'error');
  held.resend.resolve(unauthorized(held));
  await assertWriteEnded(held);
  const error = await settledNow(held.second, 'second caller');
  assert.equal(error?.code, 'session_invalid');
  held.session.dispose();
});

test('a 401 for a late resend ends the session that is no longer on screen', async (t) => {
  const clock = installClock(t);
  const held = await holdRequest('first', 'body', {});
  const { session, server } = held;
  const late = deferred<Response>();
  const resend = deferred<Response>();
  server.answers = {
    '/api/other t1': late.promise,
    '/api/other t2': resend.promise,
  };
  const other = session.request(activeKey(session), '/api/other').then(
    () => null,
    (error: IdentityError) => error,
  );
  await session.request(activeKey(session), '/api/renew');
  late.resolve(unauthorized(held));
  await flushTurns();
  clock.expireTokens();
  server.offline = true;
  await assert.rejects(session.request(activeKey(session), '/api/renew'));
  assert.equal(session.snapshot().kind, 'error');
  resend.resolve(unauthorized(held));
  await assertWriteEnded(held);
  assert.equal(
    (await settledNow(other, 'late caller'))?.code,
    'session_invalid',
  );
  session.dispose();
});

test('an account check that fails for a moment after its caller left keeps an open write', async () => {
  const held = await holdVerification();
  held.caller.abort();
  await flushTurns();
  held.me.resolve(new Response(null, { status: 503 }));
  await flushTurns();
  assert.equal(held.session.snapshot().kind, 'error');
  await assertWriteDelivered(held);
  held.session.dispose();
});

test('a 401 for an older token does not touch the session of today', async (t) => {
  for (const change of [
    'login',
    'logout',
    'newer token',
    'newer token, not yet checked',
  ] as const) {
    await t.test(change, async () => {
      const held = await holdVerification();
      const { session, server } = held;
      held.caller.abort();
      await flushTurns();
      const newer = deferred<Response>();
      if (change === 'login') await session.login(credentials);
      else if (change === 'logout') {
        await assert.rejects(session.logout());
      } else {
        if (change !== 'newer token')
          server.answers['/api/auth/me t3'] = newer.promise;
        void session.restore();
      }
      await flushTurns();
      const current = session.snapshot();
      assert.equal(
        current.kind,
        {
          login: 'active',
          logout: 'logout-error',
          'newer token': 'active',
          'newer token, not yet checked': 'loading',
        }[change],
      );
      held.me.resolve(unauthorized(held));
      await flushTurns();
      assert.equal(session.snapshot(), current);
      if (change.startsWith('newer')) {
        newer.resolve(Response.json(profileA));
        await flushTurns();
        assert.equal(session.snapshot().kind, 'active');
        await assertWriteDelivered(held);
      }
      session.dispose();
    });
  }
});

test('an idle tab forgets a rejected token when it has expired', async (t) => {
  const remembered = watchRejectedTokens(t);
  const later: Array<{ run: () => void; delay: number }> = [];
  const { setTimeout: start } = globalThis;
  t.mock.method(
    globalThis,
    'setTimeout',
    (run: () => void, delay = 0, ...rest: unknown[]) => {
      if (delay < 60_000) return start(run, delay, ...rest);
      later.push({ run, delay });
      return start(() => {}, 0);
    },
  );
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-a', 't1'));
    if (path === '/api/auth/refresh' || path === '/api/data')
      return new Response(null, { status: 401 });
    return jsonAccount(path);
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);
  const key = activeKey(session);
  // Two requests with the same token are rejected, and then nothing happens.
  await Promise.all(
    [1, 2].map(() =>
      assert.rejects(session.request(key, '/api/data'), { status: 401 }),
    ),
  );
  assert.equal(session.snapshot().kind, 'expired');
  assert.equal(remembered(), 1);
  assert.deepEqual(
    later.map(({ delay }) => delay),
    [600_000],
  );
  for (const { run } of later) run();
  assert.equal(remembered(), 0);
  assert.equal(session.snapshot().kind, 'expired');
  session.dispose();
});

test('new rights do not drop the refresh of a running check', async (t) => {
  for (const result of [
    '401',
    'other account',
    'same session',
    'offline',
  ] as const) {
    await t.test(result, async (st) => {
      const rights = deferred<Response>();
      let updated: Promise<void> | undefined;
      const held = await holdRefresh(st, 'active', ({ session, server }) => {
        server.answers['/api/auth/workspaces t1'] = rights.promise;
        updated = session.refreshWorkspaces(activeKey(session));
      });
      const { session, server, refresh } = held;
      server.workspaces = workspacesLandlord;
      rights.resolve(Response.json(workspacesLandlord));
      await flushTurns();
      const shown: string[] = [];
      session.subscribe(() => shown.push(session.snapshot().kind));
      if (result === 'other account') server.cookie = 'sid-b';
      if (result === 'offline') refresh.reject(new TypeError('offline'));
      else if (result === '401')
        refresh.resolve(held.open('/api/auth/refresh', 401));
      else if (result === 'other account')
        refresh.resolve(Response.json(access('sid-b', 'b1', 'user-2')));
      else refresh.resolve(Response.json(access('sid-a', 't2')));
      if (result === '401' || result === 'other account') {
        // At once, while the mutex is still held.
        const { error } = await settledNow(held.outcome, result);
        assert.equal(error?.code, 'write_completed_session_changed');
      }
      held.releaseLock();
      await flushTurns();
      await settledNow(updated!, 'rights');
      const after = session.snapshot();
      if (result === '401') {
        assert.deepEqual(shown, ['expired']);
      } else if (result === 'other account') {
        assert.deepEqual(shown, ['checking', 'active']);
        assert.ok(after.kind === 'active');
        assert.equal(after.account.profile.id, profileB.id);
        assert.deepEqual(after.account.workspaces, workspacesB);
      } else {
        assert.deepEqual(shown, ['active']);
        assert.ok(after.kind === 'active');
        assert.deepEqual(after.account.workspaces, workspacesLandlord);
        await assertWriteDelivered(held);
      }
      if (result === 'same session') {
        // The renewed token is the one in use.
        await session.request(
          after.kind === 'active' ? after.account.key : 0,
          '/api/renew',
        );
        assert.equal(server.sent.at(-1), '/api/renew t2');
      }
      session.dispose();
    });
  }
});

test('the abort of one caller is not the error of another', async (t) => {
  for (const method of ['GET', 'POST'] as const) {
    await t.test(method, async (st) => {
      const late = deferred<Response>();
      let second: Promise<IdentityError | null> | undefined;
      const held = await holdRefresh(st, 'error', ({ session, server }) => {
        server.answers['/api/more t1'] = late.promise;
        second = session
          .request(activeKey(session), '/api/more', { method })
          .then(
            () => null,
            (error: IdentityError) => error,
          );
      });
      const { session } = held;
      const shown = session.snapshot();
      assert.ok(shown.kind === 'error');
      late.resolve(held.open('/api/more', 401));
      for (const error of [await settledNow(second!, method), shown.error]) {
        assert.ok(error instanceof IdentityError, String(error));
        assert.equal(error.status, 503);
        assert.equal(error.code, 'session_check_interrupted');
      }
      held.releaseLock();
      session.dispose();
    });
  }
});

const accountPaths = ['/api/auth/me', '/api/auth/workspaces'] as const;

// A login whose two account answers stay open until the test decides.
function holdAccount(answers: Record<string, Promise<Response>>) {
  const dropped = new Set<string>();
  const api = createIdentityApi(async (path, init) => {
    const url = String(path);
    if (url === '/api/auth/login') return Response.json(access('sid-a', 't1'));
    if (url === '/api/auth/refresh') return new Response(null, { status: 401 });
    init!.signal!.addEventListener('abort', () => dropped.add(url));
    return answers[url]!;
  });
  const session = createAccountSession(api, (op) => op());
  const login = session.login(credentials).then(
    () => null,
    (error: IdentityError) => error,
  );
  const open = (path: string, type = 'application/json') =>
    new Response(
      new ReadableStream({
        cancel() {
          dropped.add(path);
        },
      }),
      { headers: { 'Content-Type': type } },
    );
  return { session, login, dropped, open };
}

test('one unusable account answer drops both at once, but never hides a 401', async (t) => {
  for (const broken of accountPaths) {
    const other = accountPaths.find((path) => path !== broken)!;
    for (const sibling of ['open body', 'late body', 'late 401'] as const) {
      await t.test(`${broken}, ${sibling}`, async () => {
        const answers = {
          [broken]: deferred<Response>(),
          [other]: deferred<Response>(),
        };
        const held = holdAccount(
          Object.fromEntries(
            Object.entries(answers).map(([path, { promise }]) => [
              path,
              promise,
            ]),
          ),
        );
        if (sibling === 'open body') answers[other]!.resolve(held.open(other));
        await flushTurns();
        answers[broken]!.resolve(held.open(broken, 'text/html'));
        await flushTurns();
        // Nobody will read this one, whatever the other answer says.
        assert.ok(held.dropped.has(broken));
        if (sibling === 'late body') answers[other]!.resolve(held.open(other));
        if (sibling === 'late 401')
          answers[other]!.resolve(new Response(null, { status: 401 }));
        const error = await settledNow(held.login, sibling);
        assert.equal(
          error?.code,
          sibling === 'late 401' ? 'session_invalid' : 'response_invalid',
        );
        assert.equal(
          held.session.snapshot().kind,
          sibling === 'late 401' ? 'expired' : 'error',
        );
        assert.deepEqual([...held.dropped].sort(), accountPaths);
        held.session.dispose();
      });
    }
  }
});

test('an abandoned account check keeps no body open', async (t) => {
  for (const arrival of ['headers first', 'abort first'] as const) {
    await t.test(arrival, async () => {
      const held = await holdVerification({ holdWorkspaces: true });
      const { session } = held;
      const open = () =>
        held.bodies.filter(
          ({ path, dropped }) => path.startsWith('/api/auth/') && !dropped,
        );
      const answer = () => {
        held.me.resolve(held.open('/api/auth/me', 200));
        held.workspaces.resolve(held.open('/api/auth/workspaces', 200));
      };
      if (arrival === 'headers first') {
        answer();
        await flushTurns();
        assert.equal(open().length, 2);
      }
      held.caller.abort();
      await flushTurns();
      assert.equal(session.snapshot().kind, 'error');
      if (arrival === 'abort first') answer();
      await flushTurns();
      assert.deepEqual(open(), []);
      assert.equal(session.snapshot().kind, 'error');
      await assertWriteDelivered(held);
      session.dispose();
    });
  }
});

test('the mutex is free as soon as the server has answered 401', async (t) => {
  for (const action of ['refresh', 'login', 'logout'] as const) {
    await t.test(action, async () => {
      let held = false;
      let cancelled = false;
      const api = createIdentityApi(async (path) => {
        if (path === `/api/auth/${action}` && (action !== 'login' || rejecting))
          return new Response(
            new ReadableStream({
              cancel() {
                cancelled = true;
              },
            }),
            {
              status: 401,
              headers: { 'Content-Type': 'application/problem+json' },
            },
          );
        if (path === '/api/auth/login')
          return Response.json(access('sid-a', 't1'));
        if (path === '/api/data') return new Response(null, { status: 401 });
        return jsonAccount(path);
      });
      let rejecting = false;
      const session = createAccountSession(api, async (op) => {
        held = true;
        try {
          return await op();
        } finally {
          held = false;
        }
      });
      await session.login(credentials);
      rejecting = true;
      const outcome = (
        action === 'login'
          ? session.login(credentials)
          : action === 'logout'
            ? session.logout().then(({ status }) => status)
            : session.request(activeKey(session), '/api/data')
      ).then(
        (value) => value,
        (error: IdentityError) => error.code,
      );
      await flushTurns();
      assert.equal(held, false);
      assert.equal(cancelled, true);
      assert.equal(
        await settledNow(outcome, action),
        {
          login: 'credentials_invalid',
          logout: 'completed',
          refresh: 'session_invalid',
        }[action],
      );
      session.dispose();
    });
  }
});
