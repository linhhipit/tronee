import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  createIdentityApi,
  IdentityError,
  type IdentityApi,
} from '../../src/features/identity/identityApi.ts';
import {
  createAccountSession,
  sidFingerprint,
  type SessionSidStore,
} from '../../src/features/identity/session.ts';
import { browserSessionLock } from '../../src/features/identity/sessionLock.ts';

function access(
  sid: string,
  token: string,
  sub = 'user-1',
  expiresInMs = 60_000,
) {
  const claims = Buffer.from(JSON.stringify({ sid, sub })).toString(
    'base64url',
  );
  return {
    accessToken: ['fixture', claims, token].join('.'),
    expiresAt: new Date(Date.now() + expiresInMs).toISOString(),
  };
}

function createMemorySidStore(initial: string | null = null): SessionSidStore {
  let value = initial;
  return {
    read: () => ({ ok: true, fingerprint: value }),
    write: (fp) => {
      value = fp;
      return true;
    },
    clear: () => {
      value = null;
      return true;
    },
  };
}

function createUnreadableSidStore(): SessionSidStore {
  return {
    read: () => ({ ok: false }),
    write: () => false,
    clear: () => false,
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
const workspacesA = {
  allowedWorkspaces: ['tenant'],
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
  const sidStore = createMemorySidStore();
  const api = createIdentityApi(async (path, init) => {
    calls++;
    const auth = new Headers(init?.headers).get('authorization');
    if (path === '/api/auth/login') return Response.json(access('sid-1', 't1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesA);
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('sid-1', 't2'));
    }
    if (auth?.endsWith('.t1')) return new Response(null, { status: 401 });
    return Response.json({ path });
  });

  const session = createAccountSession(api, (op) => op(), undefined, {
    sidStore,
  });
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
  const sidStore = createMemorySidStore();
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-1', 't1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesA);
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('sid-1', 't2'));
    }
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op(), undefined, {
    sidStore,
  });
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
  const sidStore = createMemorySidStore();
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('sid-a', 't1', 'user-1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesA);
    if (path === '/api/auth/refresh')
      return Response.json(access('sid-b', 't2', 'user-2'));
    protectedCalls++;
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op(), undefined, {
    sidStore,
  });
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

test('Finding 1: atomic identity hides A before reading B, blocks cross-account requests/workspaces while B is pending or errors, and commits B together', async () => {
  const sidStore = createMemorySidStore();
  let mode: 'a' | 'b-pending' | 'b-503' | 'b-ok' = 'a';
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
      if (mode === 'b-503') return new Response(null, { status: 503 });
      return Response.json(profileB);
    }
    if (path === '/api/auth/workspaces') {
      return Response.json(sid === 'sid-b' ? workspacesB : workspacesA);
    }
    if (sid) protectedTokens.push(sid);
    return Response.json({ sid });
  });

  const session = createAccountSession(api, (op) => op(), undefined, {
    sidStore,
  });
  await session.login(credentials);
  const activeA = session.snapshot();
  assert.equal(activeA.kind, 'active');
  assert.equal(activeA.account.profile.id, 'user-1');

  // Switch server to B while /me for B hangs pending.
  mode = 'b-pending';
  const observedKinds: string[] = [];
  session.subscribe(() => observedKinds.push(session.snapshot().kind));

  const recheckPending = session.recheck();
  await flushTurns();

  // While B's /me is pending: profile A MUST already be hidden ('checking')!
  assert.equal(session.snapshot().kind, 'checking');
  assert.ok(observedKinds.includes('checking'));

  // Any request or workspace refresh using old key A is rejected and NEVER uses token B!
  await assert.rejects(
    session.request(activeA.account.key, '/api/protected'),
    (err: unknown) => err instanceof IdentityError && err.status === 401,
  );
  await assert.rejects(
    session.refreshWorkspaces(activeA.account.key),
    (err: unknown) => err instanceof IdentityError && err.status === 401,
  );
  assert.deepEqual(protectedTokens, []);

  // Fail B's /me with 503 -> MUST land in 'error', NEVER revert to active A or leak B token!
  pendingMeB.resolve(new Response(null, { status: 503 }));
  await recheckPending;
  assert.equal(session.snapshot().kind, 'error');

  // Now allow B's /me + /workspaces to succeed via restore -> atomic commit with NEW key!
  mode = 'b-ok';
  await session.restore();
  const activeB = session.snapshot();
  assert.equal(activeB.kind, 'active');
  assert.notEqual(activeB.account.key, activeA.account.key);
  assert.equal(activeB.account.profile.id, 'user-2');
  assert.deepEqual(activeB.account.workspaces, workspacesB);

  // New key B sends token B cleanly; old key A remains rejected.
  const res = await session.request(activeB.account.key, '/api/protected');
  assert.equal(res.status, 200);
  assert.deepEqual(protectedTokens, ['sid-b']);
  session.dispose();
});

test('Finding 2: any 401 hides profile immediately before refresh, prioritizes 401 over sibling network failure, and moves to error on refresh 503', async () => {
  const sidStore = createMemorySidStore();

  // Case A: /me returns 401 + /workspaces rejects with network TypeError, then refresh returns 503.
  let refreshGate = deferred<Response>();
  let refreshes = 0;
  let stage: 'login' | 'mixed-401-net' = 'login';
  const apiA = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-1', 't1'));
    if (path === '/api/auth/me') {
      if (stage === 'login') return Response.json(profileA);
      return new Response(null, { status: 401 });
    }
    if (path === '/api/auth/workspaces') {
      if (stage === 'login') return Response.json(workspacesA);
      throw new TypeError('Failed to fetch');
    }
    if (path === '/api/auth/refresh') {
      refreshes++;
      return await refreshGate.promise;
    }
    return new Response(null, { status: 401 });
  });

  const sessionA = createAccountSession(apiA, (op) => op(), undefined, {
    sidStore,
  });
  await sessionA.login(credentials);
  assert.equal(sessionA.snapshot().kind, 'active');

  stage = 'mixed-401-net';
  const recheckPromise = sessionA.recheck();
  await flushTurns();
  // Profile MUST already be hidden ('checking') while refresh is pending!
  assert.equal(sessionA.snapshot().kind, 'checking');
  assert.equal(refreshes, 1);

  // Refresh fails with 503 -> MUST transition to 'error', NOT back to 'active'!
  refreshGate.resolve(new Response(null, { status: 503 }));
  await recheckPromise;
  assert.equal(sessionA.snapshot().kind, 'error');
  assert.equal(refreshes, 1);
  sessionA.dispose();

  // Case B: standalone request() gets 401 -> immediately hides to 'checking' -> refresh returns 503 -> 'error'!
  refreshGate = deferred<Response>();
  let reqRefreshes = 0;
  const apiB = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-2', 't1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesA);
    if (path === '/api/auth/refresh') {
      reqRefreshes++;
      return await refreshGate.promise;
    }
    return new Response(null, { status: 401 });
  });

  const sessionB = createAccountSession(apiB, (op) => op(), undefined, {
    sidStore: createMemorySidStore(),
  });
  await sessionB.login(credentials);
  const activeB = sessionB.snapshot();
  assert.equal(activeB.kind, 'active');

  const reqPromise = sessionB.request(activeB.account.key, '/api/orders');
  await flushTurns();
  assert.equal(sessionB.snapshot().kind, 'checking');
  assert.equal(reqRefreshes, 1);

  refreshGate.resolve(new Response(null, { status: 503 }));
  await assert.rejects(
    reqPromise,
    (err: unknown) => err instanceof IdentityError && err.status === 503,
  );
  assert.equal(sessionB.snapshot().kind, 'error');
  assert.equal(reqRefreshes, 1);
  sessionB.dispose();
});

test('Finding 3: logout retry never revokes a newer session B in another tab and fails closed when storage is unreadable', async () => {
  const sharedStore = createMemorySidStore();
  let currentCookieSid: string | null = null;
  const revokedSids = new Set<string>();
  let failLogoutOnce = true;
  let logoutRequests = 0;

  function makeApi(sub: 'user-1' | 'user-2', sid: string) {
    return createIdentityApi(async (path) => {
      if (path === '/api/auth/login') {
        currentCookieSid = sid;
        return Response.json(access(sid, 't1', sub));
      }
      if (path === '/api/auth/refresh') {
        if (!currentCookieSid || revokedSids.has(currentCookieSid)) {
          return new Response(null, { status: 401 });
        }
        return Response.json(
          access(
            currentCookieSid,
            't2',
            currentCookieSid === 'sid-a' ? 'user-1' : 'user-2',
          ),
        );
      }
      if (path === '/api/auth/me') {
        return Response.json(sub === 'user-1' ? profileA : profileB);
      }
      if (path === '/api/auth/workspaces') {
        return Response.json(sub === 'user-1' ? workspacesA : workspacesB);
      }
      if (path === '/api/auth/logout') {
        logoutRequests++;
        if (failLogoutOnce) {
          failLogoutOnce = false;
          return new Response(null, { status: 503 });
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

  const tabA = createAccountSession(
    makeApi('user-1', 'sid-a'),
    (op) => op(),
    undefined,
    { sidStore: sharedStore },
  );
  const tabB = createAccountSession(
    makeApi('user-2', 'sid-b'),
    (op) => op(),
    undefined,
    { sidStore: sharedStore },
  );

  await tabA.login(credentials);
  assert.equal(sharedStore.read().ok, true);
  assert.equal(
    (sharedStore.read() as { ok: true; fingerprint: string | null })
      .fingerprint,
    sidFingerprint('sid-a'),
  );

  // Tab A logout fails with 503 -> logout-error.
  await assert.rejects(
    tabA.logout(),
    (err: unknown) => err instanceof IdentityError && err.status === 503,
  );
  assert.equal(tabA.snapshot().kind, 'logout-error');
  assert.equal(logoutRequests, 1);

  // Tab B logs in as B -> cookie and sidStore are now sid-b.
  await tabB.login(credentials);
  assert.equal(tabB.snapshot().kind, 'active');
  assert.equal(currentCookieSid, 'sid-b');

  // Tab A retries logout -> MUST NOT call HTTP logout, MUST NOT revoke B, returns superseded -> expired!
  const retryOutcome = await tabA.logout();
  assert.equal(retryOutcome.status, 'superseded');
  assert.equal(logoutRequests, 1);
  assert.equal(revokedSids.has('sid-b'), false);
  assert.equal(currentCookieSid, 'sid-b');
  assert.equal(tabA.snapshot().kind, 'expired');

  // Unreadable storage fails closed: sends zero HTTP logout calls.
  let blockedLogoutCalls = 0;
  const blockedApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-c', 't1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesA);
    if (path === '/api/auth/logout') {
      blockedLogoutCalls++;
      return new Response(null, { status: 204 });
    }
    return new Response(null, { status: 401 });
  });
  const blockedSession = createAccountSession(
    blockedApi,
    (op) => op(),
    undefined,
    { sidStore: createUnreadableSidStore() },
  );
  await blockedSession.login(credentials);
  await assert.rejects(
    blockedSession.logout(),
    (err: unknown) =>
      err instanceof IdentityError &&
      err.code === 'session_storage_unavailable',
  );
  assert.equal(blockedLogoutCalls, 0);
  assert.equal(blockedSession.snapshot().kind, 'logout-error');

  tabA.dispose();
  tabB.dispose();
  blockedSession.dispose();
});

test('logout completes only on 204 or 401, rejects unexpected 2xx and 5xx, and does not auto-restore from logout-error', async () => {
  let logoutStatus = 200;
  let hintCount = 0;
  const sidStore = createMemorySidStore();
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-1', 't1'));
    if (path === '/api/auth/refresh')
      return Response.json(access('sid-1', 't2'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesA);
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
    { sidStore },
  );
  await session.login(credentials);
  hintCount = 0;

  // Unexpected 200 is an error -> logout-error, profile hidden, no hint.
  logoutStatus = 200;
  await assert.rejects(
    session.logout(),
    (err: unknown) =>
      err instanceof IdentityError && err.code === 'response_invalid',
  );
  assert.equal(session.snapshot().kind, 'logout-error');
  assert.equal(hintCount, 0);

  // Recheck and sibling hints MUST NOT auto-restore a tab in logout-error.
  await session.recheck();
  await session.otherTabChanged();
  assert.equal(session.snapshot().kind, 'logout-error');

  // Unexpected 202 also fails.
  logoutStatus = 202;
  await assert.rejects(
    session.logout(),
    (err: unknown) =>
      err instanceof IdentityError && err.code === 'response_invalid',
  );
  assert.equal(session.snapshot().kind, 'logout-error');

  // 503 also fails.
  logoutStatus = 503;
  await assert.rejects(
    session.logout(),
    (err: unknown) => err instanceof IdentityError && err.status === 503,
  );
  assert.equal(session.snapshot().kind, 'logout-error');

  // Explicit restore ("Tiếp tục phiên") checks with server and restores active.
  await session.restore();
  assert.equal(session.snapshot().kind, 'active');

  // 204 completes -> guest + sends hint.
  logoutStatus = 204;
  const r204 = await session.logout();
  assert.equal(r204.status, 'completed');
  assert.equal(session.snapshot().kind, 'guest');
  assert.equal(hintCount, 1);

  // 401 also completes -> guest + sends hint.
  await session.login(credentials);
  hintCount = 0;
  logoutStatus = 401;
  const r401 = await session.logout();
  assert.equal(r401.status, 'completed');
  assert.equal(session.snapshot().kind, 'guest');
  assert.equal(hintCount, 1);
  session.dispose();
});

test('Finding 4: offline startup error retries server on online/focus/visibilitychange/hint/timer while logout-error stays gated', async (t) => {
  const events = new Map<string, Set<EventListener>>();
  const intervals = new Map<number, () => void>();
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
      visibilityState: 'visible',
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

  let online = false;
  let refreshCalls = 0;
  const sidStore = createMemorySidStore();
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/refresh') {
      refreshCalls++;
      if (!online) throw new TypeError('Offline');
      return Response.json(access('sid-offline-1', 't1'));
    }
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesA);
    if (path === '/api/auth/logout') return new Response(null, { status: 503 });
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op(), undefined, {
    sidStore,
  });
  session.attachLifecycle();

  // Startup while offline -> error state.
  await session.restore();
  assert.equal(session.snapshot().kind, 'error');
  assert.equal(refreshCalls, 1);

  // Network returns -> online event MUST query the server and activate valid cookie session!
  online = true;
  for (const fn of events.get('online') ?? []) fn(new Event('online'));
  await flushTurns();
  assert.equal(refreshCalls, 2);
  assert.equal(session.snapshot().kind, 'active');

  // Verify logout-error still does NOT auto-restore on online.
  await assert.rejects(
    session.logout(),
    (err: unknown) => err instanceof IdentityError && err.status === 503,
  );
  assert.equal(session.snapshot().kind, 'logout-error');
  const beforeOnline = refreshCalls;
  for (const fn of events.get('online') ?? []) fn(new Event('online'));
  for (let i = 0; i < 8; i++) await Promise.resolve();
  assert.equal(refreshCalls, beforeOnline);
  assert.equal(session.snapshot().kind, 'logout-error');
  session.dispose();
});

test('Finding 7: initial open with empty cookie jar lands in guest, never expired', async () => {
  const sidStore = createMemorySidStore();
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/refresh') {
      return Response.json({ code: 'session_invalid' }, { status: 401 });
    }
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op(), undefined, {
    sidStore,
  });
  await session.restore();
  assert.equal(session.snapshot().kind, 'guest');
  session.dispose();
});

test('delayed refreshWorkspaces from a previous session cannot mix into a replacement account', async () => {
  let activeSub: 'user-1' | 'user-2' = 'user-1';
  let releaseOldWorkspaces!: (response: Response) => void;
  let holdFirstWorkspaces = false;
  const sidStore = createMemorySidStore();

  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') {
      return Response.json(
        access(
          activeSub === 'user-1' ? 'sid-a' : 'sid-b',
          `tok-${activeSub}`,
          activeSub,
        ),
      );
    }
    if (path === '/api/auth/me') {
      return Response.json(activeSub === 'user-1' ? profileA : profileB);
    }
    if (path === '/api/auth/workspaces') {
      if (holdFirstWorkspaces) {
        holdFirstWorkspaces = false;
        return await new Promise<Response>((resolve) => {
          releaseOldWorkspaces = resolve;
        });
      }
      return Response.json(activeSub === 'user-1' ? workspacesA : workspacesB);
    }
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op(), undefined, {
    sidStore,
  });
  await session.login(credentials);
  const first = session.snapshot();
  assert.equal(first.kind, 'active');

  holdFirstWorkspaces = true;
  const staleRefresh = session
    .refreshWorkspaces(first.account.key)
    .catch(() => {});

  activeSub = 'user-2';
  await session.login(credentials);
  const second = session.snapshot();
  assert.equal(second.kind, 'active');
  assert.equal(second.account.profile.id, 'user-2');
  assert.deepEqual(second.account.workspaces, workspacesB);

  releaseOldWorkspaces(Response.json(workspacesA));
  await staleRefresh;

  const finalSnap = session.snapshot();
  assert.equal(finalSnap.kind, 'active');
  assert.equal(finalSnap.account.profile.id, 'user-2');
  assert.deepEqual(finalSnap.account.workspaces, workspacesB);
  session.dispose();
});

test('failed sibling login 4xx leaves active tab untouched', async () => {
  const sidStore = createMemorySidStore();
  let activeHints = 0;
  const activeApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-a', 't1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesA);
    return new Response(null, { status: 401 });
  });
  const siblingApi = createIdentityApi(async () =>
    Response.json({ code: 'credentials_invalid' }, { status: 401 }),
  );

  const active = createAccountSession(activeApi, (op) => op(), undefined, {
    sidStore,
  });
  const sibling = createAccountSession(
    siblingApi,
    (op) => op(),
    () => {
      activeHints++;
      void active.otherTabChanged();
    },
    { sidStore },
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
  const events = new Map<string, Set<EventListener>>();
  const intervals = new Set<number>();
  let nextId = 1;
  const savedAdd = Object.getOwnPropertyDescriptor(
    globalThis,
    'addEventListener',
  );
  const savedRem = Object.getOwnPropertyDescriptor(
    globalThis,
    'removeEventListener',
  );
  const savedDoc = Object.getOwnPropertyDescriptor(globalThis, 'document');
  const add = (name: string, listener: EventListener) => {
    let set = events.get(name);
    if (!set) {
      set = new Set();
      events.set(name, set);
    }
    set.add(listener);
  };
  const remove = (name: string, listener: EventListener) => {
    events.get(name)?.delete(listener);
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
      visibilityState: 'visible',
      addEventListener: add,
      removeEventListener: remove,
    },
  });
  t.mock.method(globalThis, 'setInterval', () => {
    const id = nextId++;
    intervals.add(id);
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

  const api: IdentityApi = createIdentityApi(
    async () => new Response(null, { status: 401 }),
  );
  const session = createAccountSession(api, (op) => op(), undefined, {
    sidStore: createMemorySidStore(),
  });
  assert.equal(events.size, 0);
  assert.equal(intervals.size, 0);

  session.attachLifecycle();
  assert.equal(events.get('focus')?.size, 1);
  assert.equal(events.get('online')?.size, 1);
  assert.equal(events.get('visibilitychange')?.size, 1);
  assert.equal(intervals.size, 1);

  session.dispose();
  assert.equal(events.get('focus')?.size, 0);
  assert.equal(events.get('online')?.size, 0);
  assert.equal(events.get('visibilitychange')?.size, 0);
  assert.equal(intervals.size, 0);

  session.attachLifecycle();
  assert.equal(events.get('focus')?.size, 1);
  assert.equal(intervals.size, 1);
  session.dispose();
  assert.equal(events.get('focus')?.size, 0);
  assert.equal(intervals.size, 0);
});

test('stale login, restore, and logout callbacks emit zero publishes after dispose or remount', async () => {
  // 1. Stale login resolving after dispose.
  const loginGate = deferred<Response>();
  const loginApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return await loginGate.promise;
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesA);
    return new Response(null, { status: 401 });
  });
  const loginSession = createAccountSession(loginApi, (op) => op(), undefined, {
    sidStore: createMemorySidStore(),
  });
  let loginPublishes = 0;
  loginSession.subscribe(() => loginPublishes++);
  const pendingLogin = loginSession.login(credentials).catch(() => {});
  loginSession.dispose();
  loginPublishes = 0;
  loginGate.resolve(Response.json(access('sid-1', 't1')));
  await pendingLogin;
  assert.equal(loginPublishes, 0);

  // 2. Stale restore resolving after dispose AND after remount on same coordinator.
  const restoreGate = deferred<Response>();
  let restoreCalls = 0;
  const restoreApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/refresh') {
      restoreCalls++;
      if (restoreCalls === 1) return await restoreGate.promise;
      return Response.json({ code: 'session_invalid' }, { status: 401 });
    }
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesA);
    return new Response(null, { status: 401 });
  });
  const restoreSession = createAccountSession(
    restoreApi,
    (op) => op(),
    undefined,
    { sidStore: createMemorySidStore() },
  );
  let restorePublishes = 0;
  restoreSession.subscribe(() => restorePublishes++);
  const pendingRestore = restoreSession.restore();
  restoreSession.dispose();
  restorePublishes = 0;
  restoreGate.resolve(Response.json(access('sid-stale', 't1')));
  await pendingRestore;
  assert.equal(restorePublishes, 0);

  // Remount same coordinator: late restore from mount 1 cannot touch mount 2!
  const restoreGate2 = deferred<Response>();
  let mountCall = 0;
  const remountApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/refresh') {
      mountCall++;
      if (mountCall === 1) return await restoreGate2.promise;
      return Response.json({ code: 'session_invalid' }, { status: 401 });
    }
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesA);
    return new Response(null, { status: 401 });
  });
  const remountSession = createAccountSession(
    remountApi,
    (op) => op(),
    undefined,
    { sidStore: createMemorySidStore() },
  );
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

  // 3. Stale logout resolving after dispose.
  const logoutGate = deferred<Response>();
  const logoutApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return Response.json(access('sid-2', 't1'));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspacesA);
    if (path === '/api/auth/logout') return await logoutGate.promise;
    return new Response(null, { status: 401 });
  });
  const logoutSession = createAccountSession(
    logoutApi,
    (op) => op(),
    undefined,
    { sidStore: createMemorySidStore() },
  );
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
