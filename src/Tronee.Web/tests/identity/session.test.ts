import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  createIdentityApi,
  IdentityError,
} from '../../src/features/identity/identityApi.ts';
import {
  createAccountSession,
  maxRecheckIntervalMs,
} from '../../src/features/identity/session.ts';
import { browserSessionLock } from '../../src/features/identity/sessionLock.ts';

const input = {
  email: 'fixture@example.invalid',
  password: ['synthetic', 'session'].join('-'),
};

function profileFor(id: string, name = 'Người thuê thử') {
  return {
    id,
    email: `${id}@example.invalid`,
    displayName: name,
    role: 'tenant',
    verifiedAt: '2026-12-01T00:00:00Z',
  };
}

function workspacesFor(allowed: string[] = ['tenant']) {
  return {
    allowedWorkspaces: allowed,
    adminPermissions: [],
    requiresAdminMfa: false,
  };
}

function access(sid: string, revision: string, sub = sid) {
  const claims = Buffer.from(JSON.stringify({ sid, sub })).toString(
    'base64url',
  );
  return {
    accessToken: ['fixture', claims, revision].join('.'),
    expiresAt: new Date(Date.now() + 60_000).toISOString(),
  };
}

function withDomEvents() {
  const win = new Map<string, Set<EventListener>>();
  const doc = new Map<string, Set<EventListener>>();
  let visibilityState: DocumentVisibilityState = 'visible';
  const prevAdd = Object.getOwnPropertyDescriptor(
    globalThis,
    'addEventListener',
  );
  const prevRemove = Object.getOwnPropertyDescriptor(
    globalThis,
    'removeEventListener',
  );
  const prevDoc = Object.getOwnPropertyDescriptor(globalThis, 'document');
  const add =
    (map: Map<string, Set<EventListener>>) =>
    (name: string, listener: EventListener) => {
      let set = map.get(name);
      if (!set) {
        set = new Set();
        map.set(name, set);
      }
      set.add(listener);
    };
  const remove =
    (map: Map<string, Set<EventListener>>) =>
    (name: string, listener: EventListener) => {
      map.get(name)?.delete(listener);
    };
  Object.defineProperty(globalThis, 'addEventListener', {
    configurable: true,
    value: add(win),
  });
  Object.defineProperty(globalThis, 'removeEventListener', {
    configurable: true,
    value: remove(win),
  });
  Object.defineProperty(globalThis, 'document', {
    configurable: true,
    value: {
      get visibilityState() {
        return visibilityState;
      },
      addEventListener: add(doc),
      removeEventListener: remove(doc),
    },
  });
  return {
    setVisibility(next: DocumentVisibilityState) {
      visibilityState = next;
    },
    dispatchWindow(name: string) {
      for (const listener of win.get(name) ?? []) listener(new Event(name));
    },
    dispatchDocument(name: string) {
      for (const listener of doc.get(name) ?? []) listener(new Event(name));
    },
    windowCount: (name: string) => win.get(name)?.size ?? 0,
    documentCount: (name: string) => doc.get(name)?.size ?? 0,
    restore() {
      if (prevAdd)
        Object.defineProperty(globalThis, 'addEventListener', prevAdd);
      else Reflect.deleteProperty(globalThis, 'addEventListener');
      if (prevRemove)
        Object.defineProperty(globalThis, 'removeEventListener', prevRemove);
      else Reflect.deleteProperty(globalThis, 'removeEventListener');
      if (prevDoc) Object.defineProperty(globalThis, 'document', prevDoc);
      else Reflect.deleteProperty(globalThis, 'document');
    },
  };
}

test('two protected 401s share one refresh and retry each read once', async () => {
  let refreshes = 0;
  const api = createIdentityApi(async (path, options) => {
    const auth = new Headers(options?.headers).get('Authorization');
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/me') return Response.json(profileFor('session-a'));
    if (path === '/api/auth/workspaces') return Response.json(workspacesFor());
    return auth?.endsWith('.rotated')
      ? Response.json({ ok: path })
      : new Response(null, { status: 401 });
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');

  const [first, second] = await Promise.all([
    session.request(active.account.key, '/api/one'),
    session.request(active.account.key, '/api/two'),
  ]);
  assert.equal(first.status, 200);
  assert.equal(second.status, 200);
  assert.equal(refreshes, 1);
  session.dispose();
});

test('a second unauthorized result stops at one refresh and clears the account to expired', async () => {
  let refreshes = 0;
  let reads = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/me') return Response.json(profileFor('session-a'));
    if (path === '/api/auth/workspaces') return Response.json(workspacesFor());
    reads++;
    return new Response(null, { status: 401 });
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');

  await assert.rejects(session.request(active.account.key, '/api/protected'), {
    code: 'session_invalid',
  });
  assert.equal(refreshes, 1);
  assert.equal(reads, 2);
  assert.equal(session.snapshot().kind, 'expired');
  session.dispose();
});

test('a cookie rotated to a different sub or sid cannot replay a protected request in the old session', async () => {
  let reads = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial', 'user-a'));
    if (path === '/api/auth/refresh')
      return Response.json(access('session-b', 'rotated', 'user-b'));
    if (path === '/api/auth/me') return Response.json(profileFor('user-a'));
    if (path === '/api/auth/workspaces') return Response.json(workspacesFor());
    reads++;
    return new Response(null, { status: 401 });
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');

  await assert.rejects(session.request(active.account.key, '/api/protected'), {
    code: 'session_invalid',
  });
  assert.equal(reads, 1);
  assert.equal(session.snapshot().kind, 'expired');
  session.dispose();
});

test('session writes fail closed if Web Locks and IndexedDB are unavailable', async () => {
  const lock = browserSessionLock(null, null);
  await assert.rejects(
    lock(async () => 'never'),
    { code: 'session_lock_unavailable' },
  );
});

test('logout completes only on 204 or 401, rejects unexpected 2xx and 5xx, and does not auto-restore from logout-error', async (t) => {
  const dom = withDomEvents();
  const intervals: Array<() => void> = [];
  t.mock.method(globalThis, 'setInterval', (fn: () => void) => {
    intervals.push(fn);
    return intervals.length;
  });
  t.mock.method(globalThis, 'clearInterval', () => {});

  let logoutStatus: number = 200;
  let refreshes = 0;
  let profileReads = 0;
  let hints = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial', 'user-a'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated', 'user-a'));
    }
    if (path === '/api/auth/me') {
      profileReads++;
      return Response.json(profileFor('user-a'));
    }
    if (path === '/api/auth/workspaces') return Response.json(workspacesFor());
    if (path === '/api/auth/logout')
      return new Response(null, { status: logoutStatus });
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(
    api,
    (op) => op(),
    () => {
      hints++;
    },
  );
  try {
    session.attachLifecycle();
    await session.login(input);
    assert.equal(session.snapshot().kind, 'active');
    const hintsBeforeLogout = hints;

    // Unexpected 2xx (200, 202) and 503 must NOT complete logout.
    for (const status of [200, 202, 503] as const) {
      logoutStatus = status;
      await assert.rejects(session.logout());
      assert.equal(session.snapshot().kind, 'logout-error');
      assert.equal(hints, hintsBeforeLogout);
    }

    // Automatic triggers must NOT restore a tab in logout-error.
    refreshes = 0;
    profileReads = 0;
    dom.dispatchWindow('focus');
    dom.dispatchWindow('online');
    dom.dispatchDocument('visibilitychange');
    await session.otherTabChanged();
    for (const tick of intervals) tick();
    await Promise.resolve();
    assert.equal(refreshes, 0);
    assert.equal(profileReads, 0);
    assert.equal(session.snapshot().kind, 'logout-error');

    // Explicit restore ("Tiếp tục phiên") checks with server and restores active.
    await session.restore();
    assert.equal(refreshes, 1);
    assert.equal(session.snapshot().kind, 'active');

    // 204 completes logout, hides profile to guest, and emits hint.
    logoutStatus = 204;
    assert.equal(await session.logout(), 'completed');
    assert.equal(session.snapshot().kind, 'guest');
    assert.equal(hints, hintsBeforeLogout + 1);

    // 401 also completes logout cleanly.
    await session.login(input);
    logoutStatus = 401;
    assert.equal(await session.logout(), 'completed');
    assert.equal(session.snapshot().kind, 'guest');
  } finally {
    session.dispose();
    dom.restore();
  }
});

test('recheck hides revoked session on 401, keeps active on 5xx, and swaps account atomically on sub/sid change without mixing', async (t) => {
  const dom = withDomEvents();
  const intervals: Array<{ fn: () => void; ms: number }> = [];
  t.mock.method(globalThis, 'setInterval', (fn: () => void, ms: number) => {
    intervals.push({ fn, ms });
    return intervals.length;
  });
  t.mock.method(globalThis, 'clearInterval', () => {});

  let mode: 'a' | '503' | 'b' | 'revoked' = 'a';
  let refreshCount = 0;
  const api = createIdentityApi(async (path, options) => {
    const auth = new Headers(options?.headers).get('Authorization') ?? '';
    if (path === '/api/auth/login')
      return Response.json(access('sid-a', 't1', 'user-a'));
    if (path === '/api/auth/refresh') {
      refreshCount++;
      if (mode === 'revoked')
        return Response.json({ code: 'session_invalid' }, { status: 401 });
      if (mode === '503') return new Response(null, { status: 503 });
      if (mode === 'b') return Response.json(access('sid-b', 't2', 'user-b'));
      return Response.json(access('sid-a', 't1r', 'user-a'));
    }
    if (mode === '503') return new Response(null, { status: 503 });
    if (mode === 'revoked') return new Response(null, { status: 401 });
    if (mode === 'b') {
      if (
        !auth.includes(
          Buffer.from(JSON.stringify({ sid: 'sid-b', sub: 'user-b' })).toString(
            'base64url',
          ),
        )
      ) {
        return new Response(null, { status: 401 });
      }
      if (path === '/api/auth/me')
        return Response.json(profileFor('user-b', 'Tài khoản B'));
      if (path === '/api/auth/workspaces')
        return Response.json(workspacesFor(['landlord']));
    }
    if (path === '/api/auth/me')
      return Response.json(profileFor('user-a', 'Tài khoản A'));
    if (path === '/api/auth/workspaces')
      return Response.json(workspacesFor(['tenant']));
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op());
  try {
    session.attachLifecycle();
    assert.equal(intervals.length, 1);
    assert.ok(intervals[0]!.ms <= maxRecheckIntervalMs);

    await session.login(input);
    const snapA = session.snapshot();
    assert.equal(snapA.kind, 'active');
    assert.equal(snapA.account.profile.id, 'user-a');
    assert.deepEqual(snapA.account.workspaces.allowedWorkspaces, ['tenant']);

    // 503 during recheck keeps current active state.
    mode = '503';
    await session.recheck();
    const after503 = session.snapshot();
    assert.equal(after503.kind, 'active');
    assert.equal(after503.account.key, snapA.account.key);
    assert.equal(after503.account.profile.id, 'user-a');

    // Account switch on server: replaces profile + workspaces atomically with a new key.
    mode = 'b';
    refreshCount = 0;
    await session.otherTabChanged();
    const snapB = session.snapshot();
    assert.equal(snapB.kind, 'active');
    assert.notEqual(snapB.account.key, snapA.account.key);
    assert.equal(snapB.account.profile.id, 'user-b');
    assert.deepEqual(snapB.account.workspaces.allowedWorkspaces, ['landlord']);
    assert.equal(refreshCount, 1);

    // Hidden tab skips periodic recheck; visible periodic recheck catches revocation (401 -> expired).
    mode = 'revoked';
    dom.setVisibility('hidden');
    intervals[0]!.fn();
    await Promise.resolve();
    assert.equal(session.snapshot().kind, 'active');

    dom.setVisibility('visible');
    refreshCount = 0;
    await session.recheck();
    assert.equal(refreshCount, 1);
    assert.equal(session.snapshot().kind, 'expired');
  } finally {
    session.dispose();
    dom.restore();
  }
});

test('delayed refreshWorkspaces from a previous session cannot mix into a replacement account', async () => {
  let releaseOldWorkspaces!: (response: Response) => void;
  let account: 'a' | 'b' = 'a';
  let firstWsRefresh = true;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(
        account === 'a'
          ? access('sid-a', 't1', 'user-a')
          : access('sid-b', 't2', 'user-b'),
      );
    if (path === '/api/auth/me')
      return Response.json(
        account === 'a'
          ? profileFor('user-a', 'Tài khoản A')
          : profileFor('user-b', 'Tài khoản B'),
      );
    if (path === '/api/auth/workspaces') {
      if (account === 'a' && !firstWsRefresh) {
        return await new Promise<Response>((resolve) => {
          releaseOldWorkspaces = resolve;
        });
      }
      firstWsRefresh = false;
      return Response.json(
        account === 'a'
          ? workspacesFor(['tenant'])
          : workspacesFor(['landlord']),
      );
    }
    return new Response(null, { status: 401 });
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(input);
  const snapA = session.snapshot();
  assert.equal(snapA.kind, 'active');

  const staleWs = session.refreshWorkspaces(snapA.account.key);
  await Promise.resolve();

  account = 'b';
  await session.login(input);
  const snapB = session.snapshot();
  assert.equal(snapB.kind, 'active');
  assert.deepEqual(snapB.account.workspaces.allowedWorkspaces, ['landlord']);

  releaseOldWorkspaces(Response.json(workspacesFor(['admin'])));
  await assert.rejects(staleWs, { code: 'session_invalid' });

  const finalSnap = session.snapshot();
  assert.equal(finalSnap.kind, 'active');
  assert.equal(finalSnap.account.profile.id, 'user-b');
  assert.deepEqual(finalSnap.account.workspaces.allowedWorkspaces, [
    'landlord',
  ]);
  session.dispose();
});

test('failed sibling login 4xx leaves active tab untouched', async () => {
  const peerNotifications: Array<() => void> = [];
  const activeApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('sid-a', 't1', 'user-a'));
    if (path === '/api/auth/me') return Response.json(profileFor('user-a'));
    if (path === '/api/auth/workspaces') return Response.json(workspacesFor());
    return new Response(null, { status: 401 });
  });
  const siblingApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json({ code: 'credentials_invalid' }, { status: 400 });
    return new Response(null, { status: 401 });
  });
  const active = createAccountSession(activeApi, (op) => op());
  const sibling = createAccountSession(
    siblingApi,
    (op) => op(),
    () => {
      for (const fn of peerNotifications) fn();
    },
  );
  peerNotifications.push(() => void active.otherTabChanged());

  await active.login(input);
  const before = active.snapshot();
  assert.equal(before.kind, 'active');

  await assert.rejects(sibling.login(input), { status: 400 });
  const after = active.snapshot();
  assert.equal(after.kind, 'active');
  assert.equal(after.account.key, before.account.key);
  assert.equal(after.account.profile.id, 'user-a');
  active.dispose();
  sibling.dispose();
});

test('StrictMode lifecycle attaches listeners and periodic timer only on attachLifecycle and cleans all on dispose', (t) => {
  const dom = withDomEvents();
  const activeTimers = new Set<number>();
  let nextTimer = 0;
  t.mock.method(globalThis, 'setInterval', () => {
    const id = ++nextTimer;
    activeTimers.add(id);
    return id;
  });
  t.mock.method(globalThis, 'clearInterval', (id: number) => {
    activeTimers.delete(id);
  });
  try {
    const api = createIdentityApi(
      async () => new Response(null, { status: 204 }),
    );
    const expectCounts = (expected: number, label: string) => {
      assert.equal(dom.windowCount('focus'), expected, `${label}: focus`);
      assert.equal(dom.windowCount('online'), expected, `${label}: online`);
      assert.equal(
        dom.documentCount('visibilitychange'),
        expected,
        `${label}: visibilitychange`,
      );
      assert.equal(activeTimers.size, expected, `${label}: periodic timer`);
    };

    // Discarded StrictMode render instance: 0 listeners, 0 timers.
    createAccountSession(api, (op) => op());
    expectCounts(0, 'discarded render');

    const session = createAccountSession(api, (op) => op());
    expectCounts(0, 'before mount');

    session.attachLifecycle();
    expectCounts(1, 'mount 1');
    session.dispose();
    expectCounts(0, 'unmount 1');
    session.attachLifecycle();
    expectCounts(1, 'remount 2');
    session.attachLifecycle();
    expectCounts(1, 'idempotent attach');
    session.dispose();
    expectCounts(0, 'final unmount');
  } finally {
    dom.restore();
  }
});

test('stale login, restore, and logout callbacks emit zero publishes after dispose or remount', async () => {
  let finishLogin!: (response: Response) => void;
  let finishLogout!: (response: Response) => void;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') {
      return await new Promise<Response>((resolve) => {
        finishLogin = resolve;
      });
    }
    if (path === '/api/auth/logout') {
      return await new Promise<Response>((resolve) => {
        finishLogout = resolve;
      });
    }
    if (path === '/api/auth/me') return Response.json(profileFor('user-a'));
    if (path === '/api/auth/workspaces') return Response.json(workspacesFor());
    return new Response(null, { status: 401 });
  });

  // 1. Stale login after dispose + remount emits 0 publishes.
  const loginSession = createAccountSession(api, (op) => op());
  loginSession.attachLifecycle();
  const pendingLogin = loginSession.login(input);
  await Promise.resolve();
  loginSession.dispose();
  loginSession.attachLifecycle();
  let loginPublishes = 0;
  loginSession.subscribe(() => {
    loginPublishes++;
  });
  const remountedSnapshot = loginSession.snapshot();
  finishLogin(Response.json(access('late-sid', 't1', 'user-late')));
  await assert.rejects(pendingLogin, (err: unknown) => {
    assert.ok(err instanceof IdentityError);
    return true;
  });
  assert.equal(loginPublishes, 0);
  assert.deepEqual(loginSession.snapshot(), remountedSnapshot);
  loginSession.dispose();

  // 2. Stale logout after dispose emits 0 publishes and resolves 'failed'.
  const logoutSession = createAccountSession(api, (op) => op());
  logoutSession.attachLifecycle();
  const pendingLogout = logoutSession.logout();
  await Promise.resolve();
  logoutSession.dispose();
  let logoutPublishes = 0;
  logoutSession.subscribe(() => {
    logoutPublishes++;
  });
  finishLogout(new Response(null, { status: 204 }));
  assert.equal(await pendingLogout, 'failed');
  assert.equal(logoutPublishes, 0);
});
