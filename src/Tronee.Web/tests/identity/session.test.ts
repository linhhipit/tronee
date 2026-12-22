import assert from 'node:assert/strict';
import { afterEach, beforeEach, test } from 'node:test';
import {
  createIdentityApi,
  IdentityError,
} from '../../src/features/identity/identityApi.ts';
import { createAccountSession } from '../../src/features/identity/session.ts';
import {
  logoutIntent,
  pendingLogoutKey as markerKey,
  pendingLogoutPrefix,
  sessionEpochKey,
  sessionStorage as createSessionStorage,
} from '../../src/features/identity/sessionStorage.ts';
import {
  browserRevocationLock,
  browserSessionLock,
} from '../../src/features/identity/sessionLock.ts';
import { createFakeLockManager } from './fakeWebLocks.ts';

const input = {
  email: 'fixture@example.invalid',
  password: ['synthetic', 'session'].join('-'),
};
const profile = { ...input, id: 'account-test', displayName: 'Người thuê thử' };
const workspaces = {
  allowedWorkspaces: ['tenant', 'landlord'],
  adminPermissions: [],
  requiresAdminMfa: false,
};

function access(sid: string, revision: string) {
  const claims = Buffer.from(JSON.stringify({ sid })).toString('base64url');
  return {
    accessToken: ['fixture', claims, revision].join('.'),
    expiresAt: new Date(Date.now() + 60_000).toISOString(),
  };
}

function fixture(
  handler: (
    path: string,
    options?: RequestInit,
  ) => Response | Promise<Response>,
) {
  const api = createIdentityApi(async (path, options) => {
    if (path === '/api/auth/me') {
      return Response.json({
        id: profile.id,
        email: profile.email,
        displayName: profile.displayName,
      });
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    return handler(String(path), options);
  });
  const session = createAccountSession(api, (operation) => operation());
  return session;
}

test('two protected 401s share one refresh and retry each read once', async () => {
  let refreshes = 0;
  let reads = 0;
  const session = fixture((path, options) => {
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    reads++;
    return new Headers(options?.headers)
      .get('Authorization')
      ?.endsWith('.rotated')
      ? Response.json({ ok: true })
      : new Response(null, { status: 401 });
  });

  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');
  const responses = await Promise.all([
    session.request(active.account.key, '/api/protected'),
    session.request(active.account.key, '/api/protected'),
  ]);
  assert.deepEqual(
    responses.map(({ status }) => status),
    [200, 200],
  );
  assert.equal(refreshes, 1);
  assert.equal(reads, 4);
});

test('a cookie rotated by another login cannot replay a request in that session', async () => {
  let reads = 0;
  const session = fixture((path) => {
    if (path === '/api/auth/refresh')
      return Response.json(access('session-b', 'changed'));
    reads++;
    return new Response(null, { status: 401 });
  });

  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');
  await assert.rejects(session.request(active.account.key, '/api/protected'), {
    code: 'session_invalid',
  });
  assert.equal(session.snapshot().kind, 'expired');
  assert.equal(reads, 1);
});

test('a second unauthorized result stops at one replay and clears the account', async () => {
  let reads = 0;
  const session = fixture((path) => {
    if (path === '/api/auth/refresh')
      return Response.json(access('session-a', 'rotated'));
    reads++;
    return new Response(null, { status: 401 });
  });
  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');
  await assert.rejects(session.request(active.account.key, '/api/protected'), {
    code: 'session_invalid',
  });
  await assert.rejects(session.request(active.account.key, '/api/protected'), {
    code: 'session_invalid',
  });
  assert.equal(reads, 2);
  assert.equal(session.snapshot().kind, 'expired');
});

test('logout invalidates an earlier protected response before it can enter view state', async () => {
  let release: ((response: Response) => void) | undefined;
  const session = fixture((path) => {
    if (path === '/api/auth/logout') return new Response(null, { status: 204 });
    return new Promise((resolve) => {
      release = resolve;
    });
  });
  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');
  const pending = session.request(active.account.key, '/api/protected');
  await session.logout();
  release?.(Response.json({ private: 'synthetic' }));
  await assert.rejects(pending, { code: 'session_invalid' });
  assert.deepEqual(session.snapshot(), { kind: 'guest' });
});

test('session writes fail closed if Web Locks and IndexedDB are unavailable', async () => {
  const lock = browserSessionLock(null, null);
  let called = false;
  await assert.rejects(
    lock(async () => {
      called = true;
    }),
    (error) =>
      error instanceof IdentityError &&
      error.code === 'session_lock_unavailable',
  );
  assert.equal(called, false);
});

test('rejects logout from a stale tab before sending a write for the replacement cookie', async () => {
  let logouts = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/me') {
      return Response.json({
        id: profile.id,
        email: profile.email,
        displayName: profile.displayName,
      });
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/logout') logouts++;
    return new Response(null, { status: 204 });
  });
  const session = createAccountSession(api, (operation) => operation());
  await session.login(input);
  localStorage.setItem(sessionEpochKey, 'replacement');
  await assert.rejects(session.logout(), { code: 'session_invalid' });
  assert.equal(logouts, 0);
  assert.equal(session.snapshot().kind, 'expired');
});

test('logout hides account, blocks access token, and notifies other tabs before a slow revocation', async () => {
  let finish: (response: Response) => void = () => {};
  const slow = new Promise<Response>((resolve) => {
    finish = resolve;
  });
  let logouts = 0;
  let refreshes = 0;
  const peers: Array<() => void> = [];
  const makeSession = () => {
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access('session-a', 'initial'));
      if (path === '/api/auth/me') {
        return Response.json({
          id: profile.id,
          email: profile.email,
          displayName: profile.displayName,
        });
      }
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      if (path === '/api/auth/refresh') {
        refreshes++;
        return Response.json(access('session-a', 'rotated'));
      }
      if (path === '/api/auth/logout') {
        logouts++;
        return slow;
      }
      return new Response(null, { status: 200 });
    });
    const current = createAccountSession(
      api,
      (operation) => operation(),
      () => {
        for (const notify of peers) notify();
      },
    );
    return current;
  };

  const tab1 = makeSession();
  const tab2 = makeSession();
  peers.push(() => tab2.otherTabChanged());
  await tab1.login(input);
  await tab2.restore();
  const active1 = tab1.snapshot();
  const active2 = tab2.snapshot();
  assert.equal(active1.kind, 'active');
  assert.equal(active2.kind, 'active');
  refreshes = 0;

  const firstLogout = tab1.logout();
  const duplicateLogout = tab1.logout();
  try {
    assert.equal(tab1.snapshot().kind, 'signing-out');
    assert.equal(tab2.snapshot().kind, 'logout-error');
    await assert.rejects(tab1.request(active1.account.key, '/api/protected'), {
      code: 'session_invalid',
    });
    await assert.rejects(tab2.request(active2.account.key, '/api/protected'), {
      code: 'session_invalid',
    });
    await tab1.restore();
    assert.equal(refreshes, 0);
    assert.equal(tab1.snapshot().kind, 'signing-out');
  } finally {
    finish(new Response(null, { status: 204 }));
    await Promise.all([firstLogout, duplicateLogout]);
  }
  assert.equal(logouts, 1);
  assert.equal(tab1.snapshot().kind, 'guest');
});

test('offline logout clears local state, blocks restore, and lets retry revoke the server session', async () => {
  let logouts = 0;
  let refreshes = 0;
  let notified = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/me') {
      return Response.json({
        id: profile.id,
        email: profile.email,
        displayName: profile.displayName,
      });
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/logout') {
      if (++logouts === 1) throw new TypeError('Synthetic network offline');
      return new Response(null, { status: 204 });
    }
    return new Response(null, { status: 200 });
  });
  const session = createAccountSession(
    api,
    (operation) => operation(),
    () => {
      notified++;
    },
  );
  await session.login(input);
  notified = 0;
  const active = session.snapshot();
  assert.equal(active.kind, 'active');

  await assert.rejects(session.logout(), TypeError);
  assert.equal(notified, 1);
  assert.equal(session.snapshot().kind, 'logout-error');
  await assert.rejects(session.request(active.account.key, '/api/protected'), {
    code: 'session_invalid',
  });
  await session.restore();
  assert.equal(refreshes, 0);
  assert.equal(session.snapshot().kind, 'logout-error');

  await session.logout();
  assert.equal(logouts, 2);
  assert.equal(session.snapshot().kind, 'guest');
});

test('failed server revocation aborts retry if another tab replaces the cookie', async () => {
  let logouts = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/me') {
      return Response.json({
        id: profile.id,
        email: profile.email,
        displayName: profile.displayName,
      });
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/logout') {
      logouts++;
      return new Response(null, { status: 503 });
    }
    return new Response(null, { status: 200 });
  });
  const session = createAccountSession(api, (operation) => operation());
  await session.login(input);
  await assert.rejects(session.logout(), { status: 503 });
  assert.equal(logouts, 1);
  assert.equal(session.snapshot().kind, 'logout-error');

  localStorage.setItem(sessionEpochKey, 'replacement');
  await assert.rejects(session.logout(), { code: 'session_invalid' });
  assert.equal(logouts, 1);
  assert.equal(session.snapshot().kind, 'expired');
});

test('logout clears local state and hides account even when session lock is unavailable', async () => {
  let failLock = false;
  let logouts = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/me') {
      return Response.json({
        id: profile.id,
        email: profile.email,
        displayName: profile.displayName,
      });
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/logout') {
      logouts++;
      return new Response(null, { status: 204 });
    }
    return new Response(null, { status: 200 });
  });
  const session = createAccountSession(api, async (operation) => {
    if (failLock) throw new IdentityError(503, 'session_lock_unavailable');
    return operation();
  });
  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');

  failLock = true;
  await assert.rejects(session.logout(), { code: 'session_lock_unavailable' });
  assert.equal(logouts, 0);
  assert.equal(session.snapshot().kind, 'logout-error');
  await assert.rejects(session.request(active.account.key, '/api/protected'), {
    code: 'session_invalid',
  });
  await session.restore();
  assert.equal(session.snapshot().kind, 'logout-error');

  failLock = false;
  await session.logout();
  assert.equal(logouts, 1);
  assert.equal(session.snapshot().kind, 'guest');
});

test('retrying a profile read refreshes an expired access token instead of falling back to guest', async (t) => {
  let now = Date.now();
  t.mock.method(Date, 'now', () => now);
  let firstProfile = true;
  let refreshes = 0;
  let usedExpiredToken = false;
  const api = createIdentityApi(async (path, options) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (firstProfile) {
      firstProfile = false;
      return new Response(null, { status: 503 });
    }
    if (
      new Headers(options?.headers).get('Authorization')?.endsWith('.initial')
    ) {
      usedExpiredToken = true;
      return new Response(null, { status: 401 });
    }
    return Response.json({
      id: profile.id,
      email: profile.email,
      displayName: profile.displayName,
    });
  });
  const session = createAccountSession(api, (operation) => operation());
  await assert.rejects(session.login(input), { status: 503 });
  assert.equal(session.snapshot().kind, 'error');

  now += 61_000;
  await session.restore();
  assert.equal(usedExpiredToken, false);
  assert.equal(refreshes, 1);
  assert.equal(session.snapshot().kind, 'active');
});

test('profile read 401 on an unexpired token refreshes once and retries before concluding', async () => {
  let refreshes = 0;
  const api = createIdentityApi(async (path, options) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (
      new Headers(options?.headers).get('Authorization')?.endsWith('.initial')
    ) {
      return new Response(null, { status: 401 });
    }
    return Response.json({
      id: profile.id,
      email: profile.email,
      displayName: profile.displayName,
    });
  });
  const session = createAccountSession(api, (operation) => operation());
  await session.login(input);
  assert.equal(refreshes, 1);
  assert.equal(session.snapshot().kind, 'active');
});

test('profile read stops after one refresh when retry also returns 401', async () => {
  let refreshes = 0;
  let profileReads = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    profileReads++;
    return new Response(null, { status: 401 });
  });
  const session = createAccountSession(api, (operation) => operation());
  await assert.rejects(session.login(input), { status: 401 });
  assert.equal(refreshes, 1);
  assert.equal(profileReads, 2);
  assert.equal(session.snapshot().kind, 'expired');
});

test('retrying a profile read rejects when refresh rotates to a different session id', async (t) => {
  let now = Date.now();
  t.mock.method(Date, 'now', () => now);
  let firstProfile = true;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/refresh')
      return Response.json(access('session-b', 'other'));
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (firstProfile) {
      firstProfile = false;
      return new Response(null, { status: 503 });
    }
    return Response.json({
      id: profile.id,
      email: profile.email,
      displayName: profile.displayName,
    });
  });
  const session = createAccountSession(api, (operation) => operation());
  await assert.rejects(session.login(input), { status: 503 });
  assert.equal(session.snapshot().kind, 'error');

  now += 61_000;
  await session.restore();
  assert.equal(session.snapshot().kind, 'expired');
});

test('explicit login recovers cleanly from logout-error without calling refresh', async () => {
  let refreshes = 0;
  const session = fixture((path) => {
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/logout') {
      throw new TypeError('Synthetic network offline');
    }
    return new Response(null, { status: 200 });
  });
  await session.login(input);
  await assert.rejects(session.logout(), TypeError);
  assert.equal(session.snapshot().kind, 'logout-error');

  await session.login(input);
  assert.equal(refreshes, 0);
  assert.equal(session.snapshot().kind, 'active');
});

test('retrying a profile read after 503 refreshes once on 401 before concluding', async () => {
  let attempts = 0;
  let refreshes = 0;
  const api = createIdentityApi(async (path, options) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    attempts++;
    if (attempts === 1) return new Response(null, { status: 503 });
    if (
      new Headers(options?.headers).get('Authorization')?.endsWith('.initial')
    ) {
      return new Response(null, { status: 401 });
    }
    return Response.json({
      id: profile.id,
      email: profile.email,
      displayName: profile.displayName,
    });
  });
  const session = createAccountSession(api, (operation) => operation());
  await assert.rejects(session.login(input), { status: 503 });
  assert.equal(session.snapshot().kind, 'error');

  await session.restore();
  assert.equal(refreshes, 1);
  assert.equal(session.snapshot().kind, 'active');
});

let restoreFixtureStorage: () => void;
beforeEach(() => {
  restoreFixtureStorage = withLocalStorage(syntheticStorage());
});
afterEach(() => restoreFixtureStorage());

function pendingLogoutKey() {
  return markerKey(localStorage.getItem(sessionEpochKey) ?? '');
}

function writePending() {
  const epoch = localStorage.getItem(sessionEpochKey);
  assert.ok(epoch);
  localStorage.setItem(
    markerKey(epoch),
    epoch + ':' + logoutIntent(epoch).logoutId,
  );
}

test('persisting the same logout from the timer preserves a queued or in-flight revocation', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  for (const when of ['queued', 'in-flight'] as const) {
    const storage = syntheticStorage();
    const restoreStorage = withLocalStorage(storage);
    let writable = true;
    const setItem = storage.setItem;
    storage.setItem = (key, value) => {
      if (!writable) throw new Error('Fixture write failure');
      setItem(key, value);
    };
    let grant = () => {};
    const gate = new Promise<void>((resolve) => {
      grant = resolve;
    });
    let respond: (response: Response) => void = () => {};
    const reply = new Promise<Response>((resolve) => {
      respond = resolve;
    });
    let calls = 0;
    let delayLock = false;
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access('session-a', 'initial'));
      if (path === '/api/auth/me') return Response.json(profile);
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      return ++calls === 1 ? reply : new Response(null, { status: 204 });
    });
    const session = createAccountSession(api, async (operation) => {
      if (delayLock) await gate;
      return operation();
    });
    try {
      await session.login(input);
      writable = false;
      delayLock = when === 'queued';
      const logout = session.logout();
      const rejected = assert.rejects(logout, { status: 503 });
      void rejected.catch(() => {});
      writable = true;
      t.mock.timers.tick(200);
      assert.equal(session.snapshot().kind, 'signing-out');
      const persisted = storage.getItem(pendingLogoutKey());
      assert.ok(persisted, 'timer must persist the intent before the response');
      grant();
      respond(new Response(null, { status: 503 }));
      await rejected;
      assert.equal(session.snapshot().kind, 'logout-error');
      assert.equal(storage.getItem(pendingLogoutKey()), persisted);
      await session.logout();
      assert.equal(calls, 2);
      assert.equal(session.snapshot().kind, 'guest');
    } finally {
      session.dispose();
      restoreStorage();
    }
  }
});

test('blocked storage prevents publishing a new login while a stale logout is awaiting persistence', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  let writable = true;
  const setItem = storage.setItem;
  storage.setItem = (key, value) => {
    if (!writable) throw new Error('Fixture write failure');
    setItem(key, value);
  };
  const makeSession = (sid: string) =>
    createAccountSession(
      createIdentityApi(async (path) => {
        if (path === '/api/auth/login')
          return Response.json(access(sid, 'initial'));
        if (path === '/api/auth/me') return Response.json(profile);
        if (path === '/api/auth/workspaces') return Response.json(workspaces);
        throw new TypeError('Fixture offline logout');
      }),
      (operation) => operation(),
    );
  const tabA = makeSession('session-a');
  const tabB = makeSession('session-b');
  try {
    await tabA.login(input);
    writable = false;
    await assert.rejects(tabA.logout(), TypeError);
    await assert.rejects(tabB.login(input), {
      code: 'session_storage_unavailable',
    });
    assert.equal(tabB.snapshot().kind, 'guest');
    writable = true;
    await tabB.login(input);
    tabA.otherTabChanged();
    assert.equal(tabA.snapshot().kind, 'expired');
    assert.equal(tabB.snapshot().kind, 'active');
  } finally {
    tabA.dispose();
    tabB.dispose();
    restoreStorage();
  }
});

test('a cookie issued during a storage outage cannot later be restored or targeted by the old logout', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  let cookie = 'session-a';
  let allowWrite = true;
  const setItem = storage.setItem;
  storage.setItem = (key, value) => {
    if (!allowWrite) throw new Error('Fixture write failure');
    setItem(key, value);
  };
  let compensations = 0;
  let refreshes = 0;
  let oldLogouts = 0;
  const makeSession = (tab: 'old' | 'replacement' | 'reload') =>
    createAccountSession(
      createIdentityApi(async (path) => {
        if (path === '/api/auth/login') {
          if (tab === 'replacement') {
            cookie = 'session-b';
            allowWrite = false;
          }
          return Response.json(access(cookie, 'initial'));
        }
        if (path === '/api/auth/refresh') {
          refreshes++;
          return Response.json(access(cookie, 'rotated'));
        }
        if (path === '/api/auth/me') return Response.json(profile);
        if (path === '/api/auth/workspaces') return Response.json(workspaces);
        if (tab === 'old') oldLogouts++;
        if (tab === 'replacement') compensations++;
        throw new TypeError('Fixture offline logout');
      }),
      (operation) => operation(),
    );
  const old = makeSession('old');
  const replacement = makeSession('replacement');
  const reloaded = makeSession('reload');
  try {
    await old.login(input);
    await assert.rejects(old.logout(), TypeError);
    assert.equal(oldLogouts, 1);
    await assert.rejects(replacement.login(input), {
      code: 'session_storage_unavailable',
    });
    assert.equal(replacement.snapshot().kind, 'guest');
    assert.equal(compensations, 1);

    allowWrite = true;
    await assert.rejects(old.logout(), { code: 'session_storage_unavailable' });
    assert.equal(oldLogouts, 1);
    assert.equal(old.snapshot().kind, 'logout-error');
    await reloaded.restore();
    assert.equal(reloaded.snapshot().kind, 'guest');
    assert.equal(refreshes, 0);
  } finally {
    old.dispose();
    replacement.dispose();
    reloaded.dispose();
    restoreStorage();
  }
});

test('failed epoch readback keeps an issued cookie fenced after storage recovers', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  let readable = true;
  const getItem = storage.getItem;
  const setItem = storage.setItem;
  storage.getItem = (key) => {
    if (!readable) throw new Error('Fixture readback failure');
    return getItem(key);
  };
  storage.setItem = (key, value) => {
    setItem(key, value);
    if (key === sessionEpochKey) readable = false;
  };
  let refreshes = 0;
  const makeSession = () =>
    fixture((path) => {
      if (path === '/api/auth/refresh') {
        refreshes++;
        return Response.json(access('session-a', 'rotated'));
      }
      throw new TypeError('Fixture offline logout');
    });
  const login = makeSession();
  const reloaded = makeSession();
  try {
    await assert.rejects(login.login(input), {
      code: 'session_storage_unavailable',
    });
    assert.ok(storage.map.get(sessionEpochKey));
    readable = true;
    await reloaded.restore();
    assert.equal(reloaded.snapshot().kind, 'guest');
    assert.equal(refreshes, 0);
  } finally {
    login.dispose();
    reloaded.dispose();
    restoreStorage();
  }
});

function withLocalStorage(
  storage: Pick<Storage, 'getItem' | 'setItem' | 'removeItem'> | (() => never),
) {
  const previous = Object.getOwnPropertyDescriptor(globalThis, 'localStorage');
  if (typeof storage === 'function') {
    Object.defineProperty(globalThis, 'localStorage', {
      configurable: true,
      get: storage,
    });
  } else {
    Object.defineProperty(globalThis, 'localStorage', {
      configurable: true,
      writable: true,
      value: storage,
    });
  }
  return () => {
    if (previous) Object.defineProperty(globalThis, 'localStorage', previous);
    else delete (globalThis as Record<string, unknown>).localStorage;
  };
}

function syntheticStorage() {
  const map = new Map<string, string>();
  return {
    map,
    getItem(key: string) {
      return map.get(key) ?? null;
    },
    setItem(key: string, value: string) {
      map.set(key, String(value));
    },
    removeItem(key: string) {
      map.delete(key);
    },
  };
}

test('persisted pending-logout flag survives reload and blocks refresh until retry succeeds', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  try {
    let offline = true;
    let cookieValid = true;
    let refreshes = 0;
    let profileReads = 0;
    let logouts = 0;
    let flagBeforeServerRequest: string | null = null;

    const makeSession = () => {
      const api = createIdentityApi(async (path) => {
        if (path === '/api/auth/login') {
          cookieValid = true;
          return Response.json(access('session-a', 'initial'));
        }
        if (path === '/api/auth/refresh') {
          refreshes++;
          if (!cookieValid)
            return Response.json({ code: 'session_invalid' }, { status: 401 });
          return Response.json(access('session-a', 'rotated'));
        }
        if (path === '/api/auth/me') {
          profileReads++;
          return Response.json({
            id: profile.id,
            email: profile.email,
            displayName: profile.displayName,
          });
        }
        if (path === '/api/auth/workspaces') return Response.json(workspaces);
        if (path === '/api/auth/logout') {
          logouts++;
          if (logouts === 1) {
            flagBeforeServerRequest = storage.getItem(pendingLogoutKey());
          }
          if (offline) throw new TypeError('Synthetic network offline');
          cookieValid = false;
          return new Response(null, { status: 204 });
        }
        return new Response(null, { status: 200 });
      });
      return createAccountSession(api, (operation) => operation());
    };

    const first = makeSession();
    await first.login(input);
    assert.equal(first.snapshot().kind, 'active');

    await assert.rejects(first.logout(), TypeError);
    assert.equal(
      typeof flagBeforeServerRequest,
      'string',
      'pending-logout flag must be written before sending /api/auth/logout',
    );
    const recordedFlag = String(flagBeforeServerRequest);
    assert.ok(recordedFlag.length > 0);
    assert.ok(!recordedFlag.includes(profile.email));
    assert.ok(!recordedFlag.includes(profile.displayName));
    assert.ok(!recordedFlag.includes('fixture.'));
    assert.equal(first.snapshot().kind, 'logout-error');

    // Simulate reload or opening a new tab while the server cookie is still valid.
    refreshes = 0;
    profileReads = 0;
    const reloaded = makeSession();
    await reloaded.restore();
    assert.equal(reloaded.snapshot().kind, 'logout-error');
    assert.equal(refreshes, 0);
    assert.equal(profileReads, 0);

    // Retry revocation once network recovers: flag must be cleared on 204.
    offline = false;
    await reloaded.logout();
    assert.equal(logouts, 2);
    assert.equal(reloaded.snapshot().kind, 'guest');
    assert.equal(storage.getItem(pendingLogoutKey()), null);

    // Subsequent reload can safely run normal restore (revoked cookie -> guest).
    const afterClear = makeSession();
    await afterClear.restore();
    assert.equal(refreshes, 1);
    assert.equal(afterClear.snapshot().kind, 'guest');
  } finally {
    restoreStorage();
  }
});

test('logout retry keeps persisted flag on 5xx and clears it on 200 or 401', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  try {
    let logoutResponse: () => Response | Promise<Response> = () => {
      throw new TypeError('Synthetic network offline');
    };
    const makeSession = () => {
      const api = createIdentityApi(async (path) => {
        if (path === '/api/auth/login')
          return Response.json(access('session-a', 'initial'));
        if (path === '/api/auth/me') {
          return Response.json({
            id: profile.id,
            email: profile.email,
            displayName: profile.displayName,
          });
        }
        if (path === '/api/auth/workspaces') return Response.json(workspaces);
        if (path === '/api/auth/logout') return logoutResponse();
        return new Response(null, { status: 200 });
      });
      return createAccountSession(api, (operation) => operation());
    };

    const session = makeSession();
    await session.login(input);
    await assert.rejects(session.logout(), TypeError);
    assert.ok(storage.getItem(pendingLogoutKey()));

    // 503 keeps the persisted flag.
    logoutResponse = () => new Response(null, { status: 503 });
    await assert.rejects(session.logout(), { status: 503 });
    assert.ok(storage.getItem(pendingLogoutKey()));
    assert.equal(session.snapshot().kind, 'logout-error');

    // 401 means server session already ended -> clears flag and resolves to guest.
    logoutResponse = () =>
      Response.json({ code: 'session_invalid' }, { status: 401 });
    await session.logout();
    assert.equal(storage.getItem(pendingLogoutKey()), null);
    assert.equal(session.snapshot().kind, 'guest');

    // 200 (2xx) also clears flag and resolves to guest.
    await session.login(input);
    logoutResponse = () => new Response(null, { status: 200 });
    await session.logout();
    assert.equal(storage.getItem(pendingLogoutKey()), null);
    assert.equal(session.snapshot().kind, 'guest');
  } finally {
    restoreStorage();
  }
});

test('explicit login clears persisted pending-logout flag only when login succeeds', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  try {
    let allowLogin = true;
    let refreshes = 0;
    const makeSession = () => {
      const api = createIdentityApi(async (path) => {
        if (path === '/api/auth/login') {
          if (!allowLogin) {
            return Response.json(
              { code: 'credentials_invalid' },
              { status: 401 },
            );
          }
          return Response.json(access('session-b', 'fresh'));
        }
        if (path === '/api/auth/refresh') {
          refreshes++;
          return Response.json(access('session-a', 'stale'));
        }
        if (path === '/api/auth/me') {
          return Response.json({
            id: profile.id,
            email: profile.email,
            displayName: profile.displayName,
          });
        }
        if (path === '/api/auth/workspaces') return Response.json(workspaces);
        if (path === '/api/auth/logout') {
          throw new TypeError('Synthetic network offline');
        }
        return new Response(null, { status: 200 });
      });
      return createAccountSession(api, (operation) => operation());
    };

    const first = makeSession();
    await first.login(input);
    await assert.rejects(first.logout(), TypeError);
    assert.ok(storage.getItem(pendingLogoutKey()));

    // Reloaded tab sees persisted flag; failed login must NOT clear the flag.
    const reloaded = makeSession();
    await reloaded.restore();
    assert.equal(reloaded.snapshot().kind, 'logout-error');
    allowLogin = false;
    await assert.rejects(reloaded.login(input), {
      code: 'credentials_invalid',
    });
    assert.ok(storage.getItem(pendingLogoutKey()));
    assert.equal(reloaded.snapshot().kind, 'logout-error');
    await reloaded.restore();
    assert.equal(refreshes, 0);

    // Successful explicit login clears the flag and activates the new account.
    allowLogin = true;
    await reloaded.login(input);
    assert.equal(storage.getItem(pendingLogoutKey()), null);
    assert.equal(reloaded.snapshot().kind, 'active');
  } finally {
    restoreStorage();
  }
});

test('open sibling tab receives persisted pending-logout flag and clears when resolved', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  try {
    let offline = true;
    let refreshes = 0;
    const peers: Array<() => void> = [];
    const makeSession = () => {
      const api = createIdentityApi(async (path) => {
        if (path === '/api/auth/login')
          return Response.json(access('session-a', 'initial'));
        if (path === '/api/auth/refresh') {
          refreshes++;
          return Response.json(access('session-a', 'rotated'));
        }
        if (path === '/api/auth/me') {
          return Response.json({
            id: profile.id,
            email: profile.email,
            displayName: profile.displayName,
          });
        }
        if (path === '/api/auth/workspaces') return Response.json(workspaces);
        if (path === '/api/auth/logout') {
          if (offline) throw new TypeError('Synthetic network offline');
          return new Response(null, { status: 204 });
        }
        return new Response(null, { status: 200 });
      });
      return createAccountSession(
        api,
        (operation) => operation(),
        () => {
          for (const notify of peers) notify();
        },
      );
    };

    const tab1 = makeSession();
    const tab2 = makeSession();
    peers.push(() => tab2.otherTabChanged());
    await tab1.login(input);
    await tab2.restore();
    const active2 = tab2.snapshot();
    assert.equal(active2.kind, 'active');
    refreshes = 0;

    await assert.rejects(tab1.logout(), TypeError);
    assert.equal(tab1.snapshot().kind, 'logout-error');
    assert.equal(tab2.snapshot().kind, 'logout-error');
    await assert.rejects(tab2.request(active2.account.key, '/api/protected'), {
      code: 'session_invalid',
    });
    await tab2.restore();
    assert.equal(refreshes, 0);

    // Retry from tab1 resolves both tabs cleanly.
    offline = false;
    await tab1.logout();
    assert.equal(tab1.snapshot().kind, 'guest');
    assert.equal(tab2.snapshot().kind, 'guest');
  } finally {
    restoreStorage();
  }
});

test('unavailable localStorage fails closed on restore and preserves in-run logout-error', async () => {
  let readable = false;
  const storage = syntheticStorage();
  const getItem = storage.getItem;
  storage.getItem = (key) => {
    if (!readable) throw new Error('Synthetic storage blocked');
    return getItem(key);
  };
  const restoreStorage = withLocalStorage(storage);
  try {
    let offline = true;
    let refreshes = 0;
    const makeSession = () => {
      const api = createIdentityApi(async (path) => {
        if (path === '/api/auth/login')
          return Response.json(access('session-a', 'initial'));
        if (path === '/api/auth/refresh') {
          refreshes++;
          return Response.json(access('session-a', 'rotated'));
        }
        if (path === '/api/auth/me') {
          return Response.json({
            id: profile.id,
            email: profile.email,
            displayName: profile.displayName,
          });
        }
        if (path === '/api/auth/workspaces') return Response.json(workspaces);
        if (path === '/api/auth/logout') {
          if (offline) throw new TypeError('Synthetic network offline');
          return new Response(null, { status: 204 });
        }
        return new Response(null, { status: 200 });
      });
      return createAccountSession(api, (operation) => operation());
    };

    // Cold-start restore with blocked localStorage fails closed (no cookie refresh).
    const fresh = makeSession();
    await fresh.restore();
    assert.equal(refreshes, 0);
    assert.equal(fresh.snapshot().kind, 'guest');

    await assert.rejects(fresh.login(input), {
      code: 'session_storage_unavailable',
    });
    readable = true;
    await fresh.login(input);
    assert.equal(fresh.snapshot().kind, 'active');
    readable = false;
    await assert.rejects(fresh.logout(), {
      code: 'session_storage_unavailable',
    });
    assert.equal(fresh.snapshot().kind, 'logout-error');
    await fresh.restore();
    assert.equal(refreshes, 0);
    assert.equal(fresh.snapshot().kind, 'logout-error');

    // Retry when storage and network recover completes logout to guest.
    readable = true;
    offline = false;
    await fresh.logout();
    assert.equal(fresh.snapshot().kind, 'guest');
  } finally {
    restoreStorage();
  }
});

test('read-only localStorage where setItem fails blocks cookie restore after reload', async () => {
  for (const mode of ['throws', 'drops'] as const) {
    const map = new Map<string, string>();
    let writable = true;
    const storage = {
      getItem(key: string) {
        return map.get(key) ?? null;
      },
      setItem(key: string, value: string) {
        if (writable) {
          map.set(key, value);
          return;
        }
        if (mode === 'throws') throw new Error('Synthetic QuotaExceededError');
        // In 'drops' mode, setItem silently fails to persist.
      },
      removeItem(key: string) {
        map.delete(key);
      },
    };
    const restoreStorage = withLocalStorage(storage);
    try {
      let refreshes = 0;
      let profileReads = 0;
      const makeSession = () => {
        const api = createIdentityApi(async (path) => {
          if (path === '/api/auth/login')
            return Response.json(access('session-a', 'initial'));
          if (path === '/api/auth/refresh') {
            refreshes++;
            return Response.json(access('session-a', 'rotated'));
          }
          if (path === '/api/auth/me') {
            profileReads++;
            return Response.json({
              id: profile.id,
              email: profile.email,
              displayName: profile.displayName,
            });
          }
          if (path === '/api/auth/workspaces') return Response.json(workspaces);
          if (path === '/api/auth/logout') {
            throw new TypeError('Synthetic network offline');
          }
          return new Response(null, { status: 200 });
        });
        return createAccountSession(api, (operation) => operation());
      };

      const first = makeSession();
      first.attachLifecycle();
      await first.login(input);
      assert.equal(first.snapshot().kind, 'active');
      writable = false;
      await assert.rejects(first.logout(), TypeError);
      const afterLogout = first.snapshot();
      assert.equal(afterLogout.kind, 'logout-error');
      assert.equal(afterLogout.persisted, false);
      await first.restore();
      assert.equal(first.snapshot().kind, 'logout-error');

      // Simulate reload with a still-valid cookie: probe must fail -> guest, no refresh, no profile.
      refreshes = 0;
      profileReads = 0;
      const reloaded = makeSession();
      await reloaded.restore();
      assert.equal(refreshes, 0);
      assert.equal(profileReads, 0);
      assert.equal(reloaded.snapshot().kind, 'guest');
    } finally {
      restoreStorage();
    }
  }
});

test('restore waiting on lock aborts without refresh when another tab sets pending-logout flag first', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  try {
    let refreshes = 0;
    let profileReads = 0;
    let releaseLockA: () => void = () => {};
    let lockARequested: () => void = () => {};
    const waitLockARequested = new Promise<void>((resolve) => {
      lockARequested = resolve;
    });
    const gateLockA = new Promise<void>((resolve) => {
      releaseLockA = resolve;
    });

    const apiA = createIdentityApi(async (path) => {
      if (path === '/api/auth/refresh') {
        refreshes++;
        return Response.json(access('session-a', 'rotated'));
      }
      if (path === '/api/auth/me') {
        profileReads++;
        return Response.json({
          id: profile.id,
          email: profile.email,
          displayName: profile.displayName,
        });
      }
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      return new Response(null, { status: 200 });
    });
    const tabA = createAccountSession(apiA, async (operation) => {
      lockARequested();
      await gateLockA;
      return operation();
    });

    const apiB = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access('session-a', 'initial'));
      if (path === '/api/auth/me') {
        return Response.json({
          id: profile.id,
          email: profile.email,
          displayName: profile.displayName,
        });
      }
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      if (path === '/api/auth/logout') {
        throw new TypeError('Synthetic network offline');
      }
      return new Response(null, { status: 200 });
    });
    const tabB = createAccountSession(apiB, (operation) => operation());
    await tabB.login(input);

    let sawActive = false;
    tabA.subscribe(() => {
      if (tabA.snapshot().kind === 'active') sawActive = true;
    });

    // Tab A begins restore and blocks waiting for the session lock.
    const restoreA = tabA.restore();
    await waitLockARequested;

    // Tab B writes the pending-logout flag before Tab A acquires the lock (no sync event sent to A).
    await assert.rejects(tabB.logout(), TypeError);
    assert.ok(storage.getItem(pendingLogoutKey()));

    // Grant lock to Tab A: it must re-read the flag inside the lock and abort.
    releaseLockA();
    await restoreA;
    assert.equal(refreshes, 0);
    assert.equal(profileReads, 0);
    assert.equal(sawActive, false);
    assert.equal(tabA.snapshot().kind, 'logout-error');
  } finally {
    restoreStorage();
  }
});

test('pending-logout flag appearing between refresh and loadAccount blocks publishing active profile', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  try {
    // Sub-case 1: flag appears during fresh restore between refresh and loadAccount publish.
    let sawActive = false;
    const api1 = createIdentityApi(async (path) => {
      if (path === '/api/auth/refresh') {
        return Response.json(access('session-a', 'rotated'));
      }
      if (path === '/api/auth/me') {
        // Another tab sets the pending-logout flag while profile is in flight (no sync event).
        writePending();
        return Response.json({
          id: profile.id,
          email: profile.email,
          displayName: profile.displayName,
        });
      }
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      return new Response(null, { status: 200 });
    });
    const seed = fixture(() => new Response(null, { status: 200 }));
    await seed.login(input);
    const session1 = createAccountSession(api1, (operation) => operation());
    session1.subscribe(() => {
      if (session1.snapshot().kind === 'active') sawActive = true;
    });
    await session1.restore();
    assert.equal(sawActive, false);
    assert.equal(session1.snapshot().kind, 'logout-error');

    // Sub-case 2: flag appears during restore retry when access already exists in memory.
    storage.removeItem(pendingLogoutKey());
    let sawActive2 = false;
    let firstMe = true;
    const api2 = createIdentityApi(async (path) => {
      if (path === '/api/auth/login') {
        return Response.json(access('session-a', 'initial'));
      }
      if (path === '/api/auth/me') {
        if (firstMe) {
          firstMe = false;
          return new Response(null, { status: 503 });
        }
        writePending();
        return Response.json({
          id: profile.id,
          email: profile.email,
          displayName: profile.displayName,
        });
      }
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      return new Response(null, { status: 200 });
    });
    const session2 = createAccountSession(api2, (operation) => operation());
    session2.subscribe(() => {
      if (session2.snapshot().kind === 'active') sawActive2 = true;
    });
    await assert.rejects(session2.login(input), { status: 503 });
    assert.equal(session2.snapshot().kind, 'error');
    await session2.restore();
    assert.equal(sawActive2, false);
    assert.equal(session2.snapshot().kind, 'logout-error');
  } finally {
    restoreStorage();
  }
});

function withWindowEvents() {
  const target = new EventTarget();
  const docTarget = new EventTarget();
  const windowCounts = new Map<string, number>();
  const docCounts = new Map<string, number>();
  const prevAdd = Object.getOwnPropertyDescriptor(
    globalThis,
    'addEventListener',
  );
  const prevRemove = Object.getOwnPropertyDescriptor(
    globalThis,
    'removeEventListener',
  );
  const prevDoc = Object.getOwnPropertyDescriptor(globalThis, 'document');
  Object.defineProperty(globalThis, 'addEventListener', {
    configurable: true,
    writable: true,
    value: (
      type: string,
      listener: EventListenerOrEventListenerObject,
      options?: boolean | AddEventListenerOptions,
    ) => {
      windowCounts.set(type, (windowCounts.get(type) ?? 0) + 1);
      target.addEventListener(type, listener, options);
    },
  });
  Object.defineProperty(globalThis, 'removeEventListener', {
    configurable: true,
    writable: true,
    value: (
      type: string,
      listener: EventListenerOrEventListenerObject,
      options?: boolean | EventListenerOptions,
    ) => {
      windowCounts.set(type, Math.max(0, (windowCounts.get(type) ?? 0) - 1));
      target.removeEventListener(type, listener, options);
    },
  });
  Object.defineProperty(globalThis, 'document', {
    configurable: true,
    writable: true,
    value: {
      addEventListener: (
        type: string,
        listener: EventListenerOrEventListenerObject,
        options?: boolean | AddEventListenerOptions,
      ) => {
        docCounts.set(type, (docCounts.get(type) ?? 0) + 1);
        docTarget.addEventListener(type, listener, options);
      },
      removeEventListener: (
        type: string,
        listener: EventListenerOrEventListenerObject,
        options?: boolean | EventListenerOptions,
      ) => {
        docCounts.set(type, Math.max(0, (docCounts.get(type) ?? 0) - 1));
        docTarget.removeEventListener(type, listener, options);
      },
    },
  });
  return {
    windowCount(type: string) {
      return windowCounts.get(type) ?? 0;
    },
    documentCount(type: string) {
      return docCounts.get(type) ?? 0;
    },
    dispatchWindow(type: string) {
      target.dispatchEvent(new Event(type));
    },
    dispatchDocument(type: string) {
      docTarget.dispatchEvent(new Event(type));
    },
    restore() {
      if (prevAdd)
        Object.defineProperty(globalThis, 'addEventListener', prevAdd);
      else delete (globalThis as Record<string, unknown>).addEventListener;
      if (prevRemove)
        Object.defineProperty(globalThis, 'removeEventListener', prevRemove);
      else delete (globalThis as Record<string, unknown>).removeEventListener;
      if (prevDoc) Object.defineProperty(globalThis, 'document', prevDoc);
      else delete (globalThis as Record<string, unknown>).document;
    },
  };
}

test('unpersisted logout retries persistence on pagehide, visibilitychange, beforeunload, storage and timer once storage recovers', async () => {
  for (const trigger of [
    'pagehide',
    'beforeunload',
    'visibilitychange',
    'storage',
    'timer',
  ] as const) {
    let storageWritable = true;
    const map = new Map<string, string>();
    const storage = {
      getItem(key: string) {
        return map.get(key) ?? null;
      },
      setItem(key: string, value: string) {
        if (!storageWritable)
          throw new Error('Synthetic temporary QuotaExceededError');
        map.set(key, String(value));
      },
      removeItem(key: string) {
        map.delete(key);
      },
    };
    const restoreStorage = withLocalStorage(storage);
    const events = withWindowEvents();
    try {
      let refreshes = 0;
      let profileReads = 0;
      const makeSession = () => {
        const api = createIdentityApi(async (path) => {
          if (path === '/api/auth/login')
            return Response.json(access('session-a', 'initial'));
          if (path === '/api/auth/refresh') {
            refreshes++;
            return Response.json(access('session-a', 'rotated'));
          }
          if (path === '/api/auth/me') {
            profileReads++;
            return Response.json({
              id: profile.id,
              email: profile.email,
              displayName: profile.displayName,
            });
          }
          if (path === '/api/auth/workspaces') return Response.json(workspaces);
          if (path === '/api/auth/logout') {
            throw new TypeError('Synthetic network offline');
          }
          return new Response(null, { status: 200 });
        });
        return createAccountSession(api, (operation) => operation());
      };

      const first = makeSession();
      first.attachLifecycle();
      await first.login(input);
      storageWritable = false;
      await assert.rejects(first.logout(), TypeError);
      const locked = first.snapshot();
      assert.equal(locked.kind, 'logout-error');
      assert.equal(locked.persisted, false);
      assert.equal(storage.getItem(pendingLogoutKey()), null);

      // Storage recovers before reload; lifecycle events, storage sync or retry timer must persist the flag.
      storageWritable = true;
      if (trigger === 'pagehide' || trigger === 'beforeunload') {
        events.dispatchWindow(trigger);
      } else if (trigger === 'visibilitychange') {
        events.dispatchDocument('visibilitychange');
      } else if (trigger === 'storage') {
        first.otherTabChanged();
      } else {
        await new Promise((resolve) => setTimeout(resolve, 350));
      }
      assert.ok(
        storage.getItem(pendingLogoutKey()),
        `flag must persist via ${trigger} once storage recovers`,
      );
      const updated = first.snapshot();
      assert.equal(updated.kind, 'logout-error');
      assert.equal(updated.persisted, true);
      first.dispose();

      // Simulate reload with a still-valid cookie: must stay locked and never refresh.
      refreshes = 0;
      profileReads = 0;
      const reloaded = makeSession();
      await reloaded.restore();
      assert.equal(refreshes, 0);
      assert.equal(profileReads, 0);
      assert.equal(reloaded.snapshot().kind, 'logout-error');
      reloaded.dispose();
    } finally {
      events.restore();
      restoreStorage();
    }
  }
});

test('refreshWorkspaces with delayed body does not publish active when another tab writes logout flag', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  try {
    let firstWorkspaces = true;
    let releaseBody: (() => void) | undefined;
    let bodyPending: (() => void) | undefined;
    const waitBodyPending = new Promise<void>((resolve) => {
      bodyPending = resolve;
    });
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access('session-a', 'initial'));
      if (path === '/api/auth/me') {
        return Response.json({
          id: profile.id,
          email: profile.email,
          displayName: profile.displayName,
        });
      }
      if (path === '/api/auth/workspaces') {
        if (firstWorkspaces) {
          firstWorkspaces = false;
          return Response.json({
            allowedWorkspaces: ['tenant'],
            adminPermissions: [],
            requiresAdminMfa: false,
          });
        }
        const stream = new ReadableStream<Uint8Array>({
          start(controller) {
            bodyPending?.();
            releaseBody = () => {
              controller.enqueue(
                new TextEncoder().encode(
                  JSON.stringify({
                    allowedWorkspaces: ['tenant', 'landlord'],
                    adminPermissions: [],
                    requiresAdminMfa: false,
                  }),
                ),
              );
              controller.close();
            };
          },
        });
        return new Response(stream, {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      return new Response(null, { status: 200 });
    });
    const session = createAccountSession(api, (operation) => operation());
    await session.login(input);
    const active = session.snapshot();
    assert.equal(active.kind, 'active');

    let publishedActiveAfterFlag = false;
    let flagWritten = false;
    session.subscribe(() => {
      if (flagWritten && session.snapshot().kind === 'active') {
        publishedActiveAfterFlag = true;
      }
    });

    const refreshPromise = session.refreshWorkspaces(active.account.key);
    await waitBodyPending;

    // Another tab writes the pending-logout flag while the response body is still streaming
    // and before any cross-tab sync event arrives.
    writePending();
    flagWritten = true;
    releaseBody?.();

    await assert.rejects(refreshPromise, { code: 'logout_revocation_pending' });
    assert.equal(publishedActiveAfterFlag, false);
    assert.equal(session.snapshot().kind, 'logout-error');
  } finally {
    restoreStorage();
  }
});

test('stale unpersisted logout does not lock a replacement login in another tab on timer, pagehide or retry', async () => {
  for (const mode of ['pagehide', 'timer', 'retry'] as const) {
    let storageWritable = true;
    const map = new Map<string, string>();
    const storage = {
      getItem(key: string) {
        return map.get(key) ?? null;
      },
      setItem(key: string, value: string) {
        if (!storageWritable)
          throw new Error('Synthetic temporary QuotaExceededError');
        map.set(key, String(value));
      },
      removeItem(key: string) {
        map.delete(key);
      },
    };
    const restoreStorage = withLocalStorage(storage);
    const events = withWindowEvents();
    try {
      let activeSession = 'session-a';
      let logoutsAfterB = 0;
      const makeSession = (offlineLogout: boolean) => {
        const api = createIdentityApi(async (path) => {
          if (path === '/api/auth/login') {
            return Response.json(access(activeSession, 'fresh'));
          }
          if (path === '/api/auth/refresh') {
            return Response.json(access(activeSession, 'rotated'));
          }
          if (path === '/api/auth/me') {
            return Response.json({
              id: profile.id,
              email: profile.email,
              displayName: profile.displayName,
            });
          }
          if (path === '/api/auth/workspaces') return Response.json(workspaces);
          if (path === '/api/auth/logout') {
            if (activeSession === 'session-b') logoutsAfterB++;
            if (offlineLogout) throw new TypeError('Synthetic network offline');
            return new Response(null, { status: 204 });
          }
          return new Response(null, { status: 200 });
        });
        return createAccountSession(api, (operation) => operation());
      };

      const tabA = makeSession(true);
      tabA.attachLifecycle();
      await tabA.login(input);
      assert.equal(tabA.snapshot().kind, 'active');

      // Storage fails during A's offline logout.
      storageWritable = false;
      await assert.rejects(tabA.logout(), TypeError);
      assert.equal(tabA.snapshot().kind, 'logout-error');
      assert.equal(storage.getItem(pendingLogoutKey()), null);

      // Storage recovers and Tab B logs into a replacement session BEFORE any sync event reaches Tab A.
      storageWritable = true;
      activeSession = 'session-b';
      const tabB = makeSession(false);
      await tabB.login(input);
      assert.equal(tabB.snapshot().kind, 'active');
      assert.equal(storage.getItem(pendingLogoutKey()), null);

      if (mode === 'pagehide') {
        events.dispatchWindow('pagehide');
        events.dispatchWindow('focus');
        events.dispatchWindow('online');
      } else if (mode === 'timer') {
        await new Promise((resolve) => setTimeout(resolve, 350));
      } else {
        await assert.rejects(tabA.logout(), { code: 'session_invalid' });
      }

      assert.equal(
        storage.getItem(pendingLogoutKey()),
        null,
        `Tab A (${mode}) must not write pending-logout flag over Tab B's login`,
      );
      assert.equal(logoutsAfterB, 0);
      assert.equal(tabA.snapshot().kind, 'expired');
      assert.equal(tabB.snapshot().kind, 'active');

      // A new tab opening for session B must still restore cleanly.
      const tabC = makeSession(false);
      await tabC.restore();
      assert.equal(tabC.snapshot().kind, 'active');

      tabA.dispose();
      tabB.dispose();
      tabC.dispose();
    } finally {
      events.restore();
      restoreStorage();
    }
  }
});

test('unpersisted logout retries past 12 attempts with 5s capped backoff and focus/online triggers', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  let storageWritable = true;
  let markWrites = 0;
  const map = new Map<string, string>();
  const storage = {
    getItem(key: string) {
      return map.get(key) ?? null;
    },
    setItem(key: string, value: string) {
      if (key.startsWith(pendingLogoutPrefix)) markWrites++;
      if (!storageWritable)
        throw new Error('Synthetic persistent QuotaExceededError');
      map.set(key, String(value));
    },
    removeItem(key: string) {
      map.delete(key);
    },
  };
  const restoreStorage = withLocalStorage(storage);
  const events = withWindowEvents();
  try {
    let refreshes = 0;
    const makeSession = () => {
      const api = createIdentityApi(async (path) => {
        if (path === '/api/auth/login')
          return Response.json(access('session-a', 'initial'));
        if (path === '/api/auth/refresh') {
          refreshes++;
          return Response.json(access('session-a', 'rotated'));
        }
        if (path === '/api/auth/me') {
          return Response.json({
            id: profile.id,
            email: profile.email,
            displayName: profile.displayName,
          });
        }
        if (path === '/api/auth/workspaces') return Response.json(workspaces);
        if (path === '/api/auth/logout') {
          throw new TypeError('Synthetic network offline');
        }
        return new Response(null, { status: 200 });
      });
      return createAccountSession(api, (operation) => operation());
    };

    const first = makeSession();
    first.attachLifecycle();
    await first.login(input);
    storageWritable = false;
    await assert.rejects(first.logout(), TypeError);
    assert.equal(first.snapshot().kind, 'logout-error');
    assert.equal(storage.getItem(pendingLogoutKey()), null);

    // Advance fake timers through 15 retry cycles (> 12 attempts) with capped 5s backoff.
    for (const ms of [200, 400, 800, 1600, 3200]) {
      t.mock.timers.tick(ms);
    }
    for (let i = 0; i < 10; i++) {
      t.mock.timers.tick(5_000);
    }
    const attemptsBeforeRecovery = markWrites;
    assert.ok(
      attemptsBeforeRecovery > 14,
      `expected > 14 attempts before recovery, got ${attemptsBeforeRecovery}`,
    );
    assert.equal(storage.getItem(pendingLogoutKey()), null);

    // Storage recovers after > 12 retries: next 5s timer tick must persist the flag.
    storageWritable = true;
    t.mock.timers.tick(5_000);
    assert.ok(storage.getItem(pendingLogoutKey()));
    const afterPersist = first.snapshot();
    assert.equal(afterPersist.kind, 'logout-error');
    assert.equal(afterPersist.persisted, true);
    first.dispose();

    // New session with valid cookie must not refresh.
    const reloaded = makeSession();
    await reloaded.restore();
    assert.equal(refreshes, 0);
    assert.equal(reloaded.snapshot().kind, 'logout-error');
    reloaded.dispose();

    // Verify focus and online events also flush an unpersisted flag immediately.
    for (const ev of ['focus', 'online'] as const) {
      map.clear();
      storageWritable = true;
      const next = makeSession();
      next.attachLifecycle();
      await next.login(input);
      storageWritable = false;
      await assert.rejects(next.logout(), TypeError);
      assert.equal(storage.getItem(pendingLogoutKey()), null);
      storageWritable = true;
      events.dispatchWindow(ev);
      assert.ok(
        storage.getItem(pendingLogoutKey()),
        `expected ${ev} event to persist flag immediately`,
      );
      next.dispose();
    }
  } finally {
    events.restore();
    restoreStorage();
  }
});

test('constructor attaches no listeners and StrictMode mount-unmount-mount keeps exactly 1 per event and 0 after unmount', () => {
  const events = withWindowEvents();
  try {
    const api = createIdentityApi(
      async () => new Response(null, { status: 200 }),
    );
    const expectCounts = (expected: number, label: string) => {
      assert.equal(
        events.windowCount('pagehide'),
        expected,
        `${label}: pagehide`,
      );
      assert.equal(
        events.windowCount('beforeunload'),
        expected,
        `${label}: beforeunload`,
      );
      assert.equal(
        events.documentCount('visibilitychange'),
        expected,
        `${label}: visibilitychange`,
      );
      assert.equal(events.windowCount('focus'), expected, `${label}: focus`);
      assert.equal(events.windowCount('online'), expected, `${label}: online`);
    };

    // StrictMode discarded render instance: never attached, must hold 0 listeners.
    createAccountSession(api, (operation) => operation());
    expectCounts(0, 'after discarded render construction');

    // Kept render instance before useEffect: still 0 listeners.
    const session = createAccountSession(api, (operation) => operation());
    expectCounts(0, 'before mount');

    // Mount 1 -> Unmount 1 -> Remount 2 -> Final Unmount.
    session.attachLifecycle();
    expectCounts(1, 'after mount 1');
    session.dispose();
    expectCounts(0, 'after unmount 1');
    session.attachLifecycle();
    expectCounts(1, 'after remount 2');
    session.attachLifecycle();
    expectCounts(1, 'after idempotent attachLifecycle');
    session.dispose();
    expectCounts(0, 'after final unmount');
  } finally {
    events.restore();
  }
});

test('a disposed coordinator cannot publish a login response after remount', async () => {
  const storage = new Map<string, string>();
  const restoreStorage = withLocalStorage({
    getItem: (key) => storage.get(key) ?? null,
    setItem: (key, value) => storage.set(key, String(value)),
    removeItem: (key) => storage.delete(key),
  });
  try {
    let finish!: (response: Response) => void;
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return await new Promise<Response>((resolve) => (finish = resolve));
      if (path === '/api/auth/me')
        return Response.json({
          id: profile.id,
          email: profile.email,
          displayName: profile.displayName,
        });
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      return new Response(null, { status: 401 });
    });
    const session = createAccountSession(api, (operation) => operation());
    session.attachLifecycle();
    const pending = session.login(input);
    await Promise.resolve();
    session.dispose();
    session.attachLifecycle();
    finish(Response.json(access('late-login', 'old')));
    await assert.rejects(pending);
    assert.equal(storage.has(sessionEpochKey), false);
    assert.notEqual(session.snapshot().kind, 'active');
    session.dispose();
  } finally {
    restoreStorage();
  }
});

test('a failed login in a sibling tab preserves the active tab account', async () => {
  const map = new Map<string, string>();
  const restoreStorage = withLocalStorage({
    getItem: (key) => map.get(key) ?? null,
    setItem: (key, value) => map.set(key, String(value)),
    removeItem: (key) => map.delete(key),
  });
  try {
    const active = fixture(() => new Response(null, { status: 200 }));
    await active.login(input);
    const before = active.snapshot();
    assert.equal(before.kind, 'active');
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json({ code: 'invalid' }, { status: 400 });
      return new Response(null, { status: 401 });
    });
    const sibling = createAccountSession(api, (operation) => operation());
    active.otherTabChanged();
    await assert.rejects(sibling.login(input), { status: 400 });
    active.otherTabChanged();
    assert.equal(active.snapshot().kind, 'active');
    sibling.dispose();
    active.dispose();
  } finally {
    restoreStorage();
  }
});

test('a live unpersisted revocation lock blocks a new tab restore until server confirmation', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  let writable = true;
  const setItem = storage.setItem;
  storage.setItem = (key, value) => {
    if (!writable && key.startsWith(pendingLogoutPrefix))
      throw new Error('blocked');
    setItem(key, value);
  };
  const fakeLocks = createFakeLockManager();
  let refreshes = 0;
  let logoutStatus = 503;
  const make = () => {
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access('locked-session', 'initial'));
      if (path === '/api/auth/refresh') {
        refreshes++;
        return Response.json(access('locked-session', 'rotated'));
      }
      if (path === '/api/auth/me') return Response.json(profile);
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      return new Response(null, { status: logoutStatus });
    });
    return createAccountSession(
      api,
      (operation) => operation(),
      () => {},
      createSessionStorage(),
      browserRevocationLock(fakeLocks.locks),
    );
  };
  const a = make();
  const b = make();
  try {
    await a.login(input);
    writable = false;
    await assert.rejects(a.logout());
    const active = a.snapshot();
    assert.equal(active.kind, 'logout-error');
    const epoch = storage.getItem(sessionEpochKey);
    assert.ok(epoch);
    const lockName = 'tronee.revocation.' + epoch;
    assert.equal(fakeLocks.isHeld(lockName), true);
    await b.restore();
    assert.equal(b.snapshot().kind, 'waiting-other-tab');
    assert.equal(refreshes, 0);
    writable = true;
    logoutStatus = 204;
    assert.equal(await a.logout(), 'completed');
    await new Promise((r) => setTimeout(r, 10));
    assert.equal(fakeLocks.isHeld(lockName), false);
    assert.equal(b.snapshot().kind, 'guest');
  } finally {
    fakeLocks.reset();
    a.dispose();
    b.dispose();
    restoreStorage();
  }
});

test('storage write failure across any async guard boundary blocks publish in restore, login, and refreshWorkspaces', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  let writable = true;
  let probeCount = 0;
  let failAfterProbe = 0;
  const setItem = storage.setItem;
  storage.setItem = (key, value) => {
    if (!writable) throw new Error('storage write blocked');
    setItem(key, value);
    if (key.startsWith('tronee.session-probe.v1.')) {
      probeCount++;
      if (probeCount === failAfterProbe) {
        queueMicrotask(() => {
          writable = false;
        });
      }
    }
  };
  const fakeLocks = createFakeLockManager();
  const revocationLock = browserRevocationLock(fakeLocks.locks);
  let workspaceVersion = 1;
  const makeApi = () =>
    createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access('toctou-session', 'initial'));
      if (path === '/api/auth/refresh')
        return Response.json(access('toctou-session', 'rotated'));
      if (path === '/api/auth/me') return Response.json(profile);
      if (path === '/api/auth/workspaces')
        return Response.json({
          ...workspaces,
          requiresAdminMfa: workspaceVersion > 1,
        });
      return new Response(null, { status: 401 });
    });

  const checkNeverPublishesUnwritable = async (
    label: string,
    run: (session: ReturnType<typeof createAccountSession>) => Promise<void>,
    setup?: (session: ReturnType<typeof createAccountSession>) => Promise<void>,
  ) => {
    // First measure total probe count on a clean run.
    writable = true;
    probeCount = 0;
    failAfterProbe = 0;
    const probeSession = createAccountSession(
      makeApi(),
      (operation) => operation(),
      () => {},
      createSessionStorage(),
      revocationLock,
    );
    try {
      await setup?.(probeSession);
      probeCount = 0;
      await run(probeSession);
    } finally {
      probeSession.dispose();
    }
    const totalProbes = probeCount;
    assert.ok(totalProbes > 0, `${label}: expected storage probes`);

    // Inject write-fail in the microtask immediately after every single probe.
    for (let target = 1; target <= totalProbes; target++) {
      writable = true;
      probeCount = 0;
      failAfterProbe = 0;
      let violated = false;
      const session = createAccountSession(
        makeApi(),
        (operation) => operation(),
        () => {},
        createSessionStorage(),
        revocationLock,
      );
      try {
        await setup?.(session);
        session.subscribe(() => {
          if (session.snapshot().kind === 'active' && !writable) {
            violated = true;
          }
        });
        probeCount = 0;
        failAfterProbe = target;
        await run(session).catch(() => {});
        assert.equal(
          violated,
          false,
          `${label}: published active after storage became unwritable (probe ${target}/${totalProbes})`,
        );
      } finally {
        session.dispose();
      }
    }
  };

  const seedSession = createAccountSession(
    makeApi(),
    (operation) => operation(),
    () => {},
    createSessionStorage(),
    revocationLock,
  );
  try {
    await seedSession.login(input);
    assert.equal(seedSession.snapshot().kind, 'active');

    await checkNeverPublishesUnwritable('restore', async (session) => {
      await session.restore();
    });

    await checkNeverPublishesUnwritable('login', async (session) => {
      await session.login(input);
    });

    await checkNeverPublishesUnwritable(
      'refreshWorkspaces',
      async (session) => {
        const current = session.snapshot();
        assert.equal(current.kind, 'active');
        workspaceVersion++;
        await session.refreshWorkspaces(current.account.key);
      },
      async (session) => {
        workspaceVersion = 1;
        await session.restore();
        assert.equal(session.snapshot().kind, 'active');
      },
    );
  } finally {
    seedSession.dispose();
    restoreStorage();
  }
});

test('stale login, guardUsable, and logout callbacks emit zero publishes and preserve state after remount', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  try {
    // Subcase 1: Stale login resolves after dispose + remount -> revokes orphaned cookie
    // under lock, emits 0 listener notifications, and does not alter remounted state.
    let finishLogin!: (response: Response) => void;
    let logoutCalls = 0;
    const loginApi = createIdentityApi(async (path) => {
      if (path === '/api/auth/login') {
        return await new Promise<Response>((resolve) => {
          finishLogin = resolve;
        });
      }
      if (path === '/api/auth/logout') {
        logoutCalls++;
        return new Response(null, { status: 204 });
      }
      if (path === '/api/auth/me') return Response.json(profile);
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      return new Response(null, { status: 401 });
    });
    const loginSession = createAccountSession(loginApi, (operation) =>
      operation(),
    );
    loginSession.attachLifecycle();
    const staleLogin = loginSession.login(input);
    await Promise.resolve();
    loginSession.dispose();
    loginSession.attachLifecycle();
    const stateAfterRemount = loginSession.snapshot();
    let loginPublishes = 0;
    loginSession.subscribe(() => {
      loginPublishes++;
    });
    finishLogin(Response.json(access('stale-remount-sid', 'old')));
    await assert.rejects(staleLogin, { code: 'session_invalid' });
    assert.equal(
      logoutCalls,
      1,
      'stale login must still revoke the orphaned cookie under the cookie lock',
    );
    assert.equal(
      loginPublishes,
      0,
      'stale login catch must emit zero publishes after remount',
    );
    assert.deepEqual(loginSession.snapshot(), stateAfterRemount);
    assert.equal(storage.getItem(sessionEpochKey), null);
    loginSession.dispose();

    // Subcase 2: Stale guardUsable lock-held branch after dispose + remount emits 0 publishes
    // and must not call adopt() on the remounted coordinator.
    storage.map.clear();
    let resolveHeld!: (held: boolean) => void;
    let holdQuery = false;
    const heldLock = {
      available: true,
      async held() {
        if (!holdQuery) return false;
        return await new Promise<boolean>((resolve) => {
          resolveHeld = resolve;
        });
      },
      async acquire() {
        return true;
      },
      release() {},
      async waitForRelease() {
        return false;
      },
    };
    const guardApi = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access('guard-remount-sid', 'initial'));
      if (path === '/api/auth/refresh')
        return Response.json(access('guard-remount-sid', 'rotated'));
      if (path === '/api/auth/me') return Response.json(profile);
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      return new Response(null, { status: 401 });
    });
    const guardSession = createAccountSession(
      guardApi,
      (operation) => operation(),
      () => {},
      createSessionStorage(),
      heldLock,
    );
    guardSession.attachLifecycle();
    await guardSession.login(input);
    assert.equal(guardSession.snapshot().kind, 'active');

    holdQuery = true;
    const staleNotify = guardSession.otherTabChanged();
    await Promise.resolve();
    guardSession.dispose();
    guardSession.attachLifecycle();
    holdQuery = false;
    await guardSession.restore();
    const remountedActive = guardSession.snapshot();
    assert.equal(remountedActive.kind, 'active');

    let guardPublishes = 0;
    guardSession.subscribe(() => {
      guardPublishes++;
    });
    resolveHeld(true);
    await staleNotify;
    assert.equal(
      guardPublishes,
      0,
      'stale guardUsable lock-held callback must emit zero publishes after remount',
    );
    assert.deepEqual(guardSession.snapshot(), remountedActive);
    guardSession.dispose();

    // Subcase 3: Stale logout acquire/catch after dispose + remount emits 0 publishes.
    storage.map.clear();
    let resolveAcquire!: (ok: boolean) => void;
    const acquireLock = {
      available: true,
      async held() {
        return false;
      },
      async acquire() {
        return await new Promise<boolean>((resolve) => {
          resolveAcquire = resolve;
        });
      },
      release() {},
      async waitForRelease() {
        return false;
      },
    };
    const logoutSession = createAccountSession(
      guardApi,
      (operation) => operation(),
      () => {},
      createSessionStorage(),
      acquireLock,
    );
    logoutSession.attachLifecycle();
    await logoutSession.login(input);
    const staleLogout = logoutSession.logout();
    await Promise.resolve();
    logoutSession.dispose();
    logoutSession.attachLifecycle();
    await logoutSession.restore();
    const remountedAfterLogout = logoutSession.snapshot();
    assert.equal(remountedAfterLogout.kind, 'active');

    let logoutPublishes = 0;
    logoutSession.subscribe(() => {
      logoutPublishes++;
    });
    resolveAcquire(false);
    await staleLogout;
    assert.equal(
      logoutPublishes,
      0,
      'stale logout acquire callback must emit zero publishes after remount',
    );
    assert.deepEqual(logoutSession.snapshot(), remountedAfterLogout);
    logoutSession.dispose();

    // Subcase 4: Permanently disposed owner logout emits zero publishes when API settles.
    storage.map.clear();
    let resolveDisposedLogout!: (response: Response) => void;
    let markDisposedLogoutEntered!: () => void;
    const disposedLogoutEntered = new Promise<void>((resolve) => {
      markDisposedLogoutEntered = resolve;
    });
    const disposedLocks = createFakeLockManager();
    const disposedApi = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access('disposed-owner-sid', 'initial'));
      if (path === '/api/auth/me') return Response.json(profile);
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      if (path === '/api/auth/logout') {
        markDisposedLogoutEntered();
        return await new Promise<Response>((resolve) => {
          resolveDisposedLogout = resolve;
        });
      }
      return new Response(null, { status: 401 });
    });
    const disposedSession = createAccountSession(
      disposedApi,
      (operation) => operation(),
      () => {},
      createSessionStorage(),
      browserRevocationLock(disposedLocks.locks),
    );
    disposedSession.attachLifecycle();
    await disposedSession.login(input);
    const disposedEpoch = storage.getItem(sessionEpochKey);
    assert.ok(disposedEpoch);
    const pendingDisposedLogout = disposedSession.logout();
    await disposedLogoutEntered;
    disposedSession.dispose();
    let disposedPublishes = 0;
    disposedSession.subscribe(() => {
      disposedPublishes++;
    });
    resolveDisposedLogout(new Response(null, { status: 204 }));
    assert.equal(await pendingDisposedLogout, 'completed');
    assert.equal(
      disposedPublishes,
      0,
      'permanently disposed owner logout must emit zero publishes',
    );
    await new Promise((r) => setTimeout(r, 10));
    assert.equal(
      disposedLocks.isHeld('tronee.revocation.' + disposedEpoch),
      false,
    );
    disposedLocks.reset();
  } finally {
    restoreStorage();
  }
});

test('observer aborts shared lock wait on dispose and re-attaches on remount to exit when owner releases', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  const fakeLocks = createFakeLockManager();
  let resolveOwnerLogout!: (response: Response) => void;
  let markOwnerLogoutEntered!: () => void;
  const ownerLogoutEntered = new Promise<void>((resolve) => {
    markOwnerLogoutEntered = resolve;
  });
  const make = () => {
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access('observer-abort-sid', 'initial'));
      if (path === '/api/auth/refresh')
        return Response.json(access('observer-abort-sid', 'rotated'));
      if (path === '/api/auth/me') return Response.json(profile);
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      if (path === '/api/auth/logout') {
        markOwnerLogoutEntered();
        return await new Promise<Response>((resolve) => {
          resolveOwnerLogout = resolve;
        });
      }
      return new Response(null, { status: 401 });
    });
    return createAccountSession(
      api,
      (operation) => operation(),
      () => {},
      createSessionStorage(),
      browserRevocationLock(fakeLocks.locks),
    );
  };
  const owner = make();
  const observer = make();
  try {
    owner.attachLifecycle();
    observer.attachLifecycle();
    await owner.login(input);
    await observer.restore();
    const epoch = storage.getItem(sessionEpochKey);
    assert.ok(epoch);
    const lockName = 'tronee.revocation.' + epoch;

    const ownerLogout = owner.logout();
    await ownerLogoutEntered;
    await observer.otherTabChanged();
    assert.equal(observer.snapshot().kind, 'waiting-other-tab');
    assert.equal(fakeLocks.pendingCount(lockName), 1);

    // Dispose aborts the pending shared lock waiter cleanly.
    observer.dispose();
    assert.equal(fakeLocks.pendingCount(lockName), 0);

    // Remount on the same coordinator re-attaches the shared lock waiter.
    observer.attachLifecycle();
    assert.equal(fakeLocks.pendingCount(lockName), 1);

    // Owner confirms 204 and releases lock -> remounted observer exits automatically to guest.
    resolveOwnerLogout(new Response(null, { status: 204 }));
    assert.equal(await ownerLogout, 'completed');
    await new Promise((r) => setTimeout(r, 15));
    assert.equal(observer.snapshot().kind, 'guest');
    assert.equal(fakeLocks.pendingCount(lockName), 0);
    assert.equal(fakeLocks.isHeld(lockName), false);
  } finally {
    fakeLocks.reset();
    owner.dispose();
    observer.dispose();
    restoreStorage();
  }
});
