import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { registerHooks } from 'node:module';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { createElement } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { MemoryRouter } from 'react-router';
import ts from 'typescript';
import { createIdentityApi } from '../../src/features/identity/identityApi.ts';
import {
  createAccountSession,
  type AccountSession,
} from '../../src/features/identity/session.ts';
import {
  pendingLogoutPrefix,
  sessionEpochKey,
  sessionLoginKey,
  sessionStorage as createSessionStorage,
} from '../../src/features/identity/sessionStorage.ts';

let uiModule:
  | Promise<{
      AccountPage: (props: {
        switching?: boolean;
      }) => ReturnType<typeof createElement>;
      AccountSessionScope: (props: {
        session: AccountSession;
        children: ReturnType<typeof createElement>;
      }) => ReturnType<typeof createElement>;
    }>
  | undefined;

function loadUi() {
  if (!uiModule) {
    const hook = registerHooks({
      resolve(specifier, context, nextResolve) {
        if (specifier.endsWith('.css')) {
          return { url: 'data:text/javascript,', shortCircuit: true };
        }
        for (const ext of ['', '.tsx', '.ts']) {
          try {
            return nextResolve(specifier + ext, context);
          } catch {
            /* try next extension */
          }
        }
        return nextResolve(specifier, context);
      },
      load(url, context, nextLoad) {
        if (url.endsWith('.tsx')) {
          const source = readFileSync(fileURLToPath(url), 'utf8');
          const out = ts.transpileModule(source, {
            compilerOptions: {
              module: ts.ModuleKind.ESNext,
              jsx: ts.JsxEmit.ReactJSX,
              target: ts.ScriptTarget.ES2022,
            },
          });
          return {
            format: 'module',
            source: out.outputText,
            shortCircuit: true,
          };
        }
        return nextLoad(url, context);
      },
    });
    uiModule = Promise.all([
      import('../../src/features/identity/AccountPages.tsx'),
      import('../../src/features/identity/AccountSession.tsx'),
    ]).then(([pages, sessionUi]) => {
      hook.deregister();
      return {
        AccountPage: pages.AccountPage as unknown as (props: {
          switching?: boolean;
        }) => ReturnType<typeof createElement>,
        AccountSessionScope:
          sessionUi.AccountSessionScope as unknown as (props: {
            session: AccountSession;
            children: ReturnType<typeof createElement>;
          }) => ReturnType<typeof createElement>,
      };
    });
  }
  return uiModule;
}

async function renderAccountPage(session: AccountSession) {
  const { AccountPage, AccountSessionScope } = await loadUi();
  return renderToStaticMarkup(
    createElement(
      MemoryRouter,
      { initialEntries: ['/tai-khoan'] },
      createElement(AccountSessionScope, {
        session,
        children: createElement(AccountPage, {}),
      }),
    ),
  );
}

const workspaces = {
  allowedWorkspaces: ['tenant'],
  adminPermissions: [],
  requiresAdminMfa: false,
};

const credentials = {
  email: 'synth-open@example.invalid',
  password: '<unused>',
};

function access(sid: string, revision: string) {
  const claims = Buffer.from(JSON.stringify({ sid })).toString('base64url');
  return {
    accessToken: ['fixture', claims, revision].join('.'),
    expiresAt: new Date(Date.now() + 60_000).toISOString(),
  };
}

function syntheticStorage() {
  const map = new Map<string, string>();
  return {
    map,
    getItem: (key: string) => map.get(key) ?? null,
    setItem: (key: string, value: string) => {
      map.set(key, String(value));
    },
    removeItem: (key: string) => {
      map.delete(key);
    },
  };
}

function withLocalStorage(
  storage: Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>,
) {
  const previous = Object.getOwnPropertyDescriptor(globalThis, 'localStorage');
  Object.defineProperty(globalThis, 'localStorage', {
    configurable: true,
    value: storage,
  });
  return () => {
    if (previous) Object.defineProperty(globalThis, 'localStorage', previous);
    else Reflect.deleteProperty(globalThis, 'localStorage');
  };
}

test('open active tab hides synthetic profile in AccountPage when notified of live unpersisted revocation lock', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  let blockPendingWrite = false;
  const origSetItem = storage.setItem;
  storage.setItem = (key, value) => {
    if (blockPendingWrite && key.startsWith(pendingLogoutPrefix)) {
      throw new Error('pending write blocked');
    }
    origSetItem(key, value);
  };
  const heldLocks = new Set<string>();
  const revocationLock = {
    available: true,
    async held(epoch: string) {
      return heldLocks.has(epoch);
    },
    async acquire(epoch: string) {
      heldLocks.add(epoch);
      return true;
    },
    release(epoch: string) {
      heldLocks.delete(epoch);
    },
  };
  const syntheticProfile = {
    id: 'synth-user-open',
    email: 'synth-open@example.invalid',
    displayName: 'Nguyễn Minh Thử',
  };
  const peers: Array<() => Promise<void> | void> = [];
  const makeSession = () => {
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access('open-revoke-sid', 'initial'));
      if (path === '/api/auth/refresh')
        return Response.json(access('open-revoke-sid', 'rotated'));
      if (path === '/api/auth/me') return Response.json(syntheticProfile);
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      if (path === '/api/auth/logout')
        return new Response(null, { status: 503 });
      return new Response(null, { status: 401 });
    });
    return createAccountSession(
      api,
      (operation) => operation(),
      () => {
        for (const notify of peers) void notify();
      },
      createSessionStorage(),
      revocationLock,
    );
  };

  const tabA = makeSession();
  const tabB = makeSession();
  try {
    await tabA.login(credentials);
    await tabB.restore();
    assert.equal(tabB.snapshot().kind, 'active');

    const activeHtml = await renderAccountPage(tabB);
    assert.match(activeHtml, /Nguyễn Minh Thử/);
    assert.match(activeHtml, /synth-open@example\.invalid/);

    // Storage remains readable and probe-writable, while pending marker cannot be written.
    blockPendingWrite = true;
    let notifyDone: Promise<void> = Promise.resolve();
    peers.push(() => {
      notifyDone = tabB.otherTabChanged();
    });

    await assert.rejects(tabA.logout(), { status: 503 });
    await notifyDone;

    const epoch = storage.getItem(sessionEpochKey);
    assert.ok(epoch);
    assert.equal(heldLocks.has(epoch), true);
    assert.equal(
      [...storage.map.keys()].some((key) =>
        key.startsWith(pendingLogoutPrefix),
      ),
      false,
    );

    assert.notEqual(tabB.snapshot().kind, 'active');
    assert.equal(tabB.snapshot().kind, 'logout-error');

    const hiddenHtml = await renderAccountPage(tabB);
    assert.equal(hiddenHtml.includes(syntheticProfile.displayName), false);
    assert.equal(hiddenHtml.includes(syntheticProfile.email), false);
    assert.match(hiddenHtml, /Thử lại thu hồi/);
  } finally {
    tabA.dispose();
    tabB.dispose();
    restoreStorage();
  }
});

test('AccountPage hides active profile during sibling login fence, restores on 4xx, and follows new epoch on 200', async () => {
  const storage = syntheticStorage();
  const restoreStorage = withLocalStorage(storage);
  const heldLocks = new Set<string>();
  const revocationLock = {
    available: true,
    async held(epoch: string) {
      return heldLocks.has(epoch);
    },
    async acquire(epoch: string) {
      heldLocks.add(epoch);
      return true;
    },
    release(epoch: string) {
      heldLocks.delete(epoch);
    },
  };

  const originProfile = {
    id: 'origin-user',
    email: 'origin@example.invalid',
    displayName: 'Tài khoản gốc',
  };
  const replacementProfile = {
    id: 'replacement-user',
    email: 'replacement@example.invalid',
    displayName: 'Tài khoản mới',
  };
  let activeSid = 'sid-origin';
  let activeProfile = originProfile;

  const makeOriginTab = () => {
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access(activeSid, 'login-token'));
      if (path === '/api/auth/refresh')
        return Response.json(access(activeSid, 'refresh-token'));
      if (path === '/api/auth/me') return Response.json(activeProfile);
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      return new Response(null, { status: 401 });
    });
    return createAccountSession(
      api,
      (operation) => operation(),
      () => {},
      createSessionStorage(),
      revocationLock,
    );
  };

  const tabA = makeOriginTab();
  try {
    await tabA.login(credentials);
    const before = tabA.snapshot();
    assert.equal(before.kind, 'active');
    const originalKey = before.account.key;

    const initialHtml = await renderAccountPage(tabA);
    assert.match(initialHtml, /Tài khoản gốc/);
    assert.match(initialHtml, /origin@example\.invalid/);

    // Subcase 1 & 2: Sibling login starts (fence exists) -> hides profile in 'syncing',
    // then confirms 4xx -> restores exact original account through guardUsable/publishActive.
    let resolveSiblingLogin!: (response: Response) => void;
    const siblingNotifications: Array<Promise<void>> = [];
    const siblingApi4xx = createIdentityApi(async (path) => {
      if (path === '/api/auth/login') {
        return await new Promise<Response>((resolve) => {
          resolveSiblingLogin = resolve;
        });
      }
      return new Response(null, { status: 401 });
    });
    const sibling4xx = createAccountSession(
      siblingApi4xx,
      (operation) => operation(),
      () => {
        siblingNotifications.push(tabA.otherTabChanged());
      },
      createSessionStorage(),
      revocationLock,
    );

    const pending4xx = sibling4xx.login(credentials);
    await Promise.resolve();
    assert.ok(
      storage.getItem(sessionLoginKey),
      'sibling login must install fence while API is pending',
    );
    await Promise.all(siblingNotifications.splice(0));

    // While fence is active, tabA must hide profile in a clear non-guest waiting state.
    assert.equal(tabA.snapshot().kind, 'syncing');
    const fencedHtml = await renderAccountPage(tabA);
    assert.equal(fencedHtml.includes(originProfile.displayName), false);
    assert.equal(fencedHtml.includes(originProfile.email), false);
    assert.match(fencedHtml, /Đang đồng bộ phiên từ tab khác/);
    assert.match(fencedHtml, /Kiểm tra lại phiên/);
    assert.match(fencedHtml, /Đăng nhập lại/);

    // Confirm 4xx on sibling: fence is removed and tabA restores the original verified account.
    resolveSiblingLogin(Response.json({ code: 'invalid' }, { status: 400 }));
    await assert.rejects(pending4xx, { status: 400 });
    assert.equal(storage.getItem(sessionLoginKey), null);
    await Promise.all(siblingNotifications.splice(0));

    const restored = tabA.snapshot();
    assert.equal(restored.kind, 'active');
    assert.equal(restored.account.key, originalKey);
    assert.equal(restored.account.profile.email, originProfile.email);
    const restoredHtml = await renderAccountPage(tabA);
    assert.match(restoredHtml, /Tài khoản gốc/);
    assert.match(restoredHtml, /origin@example\.invalid/);
    sibling4xx.dispose();

    // Subcase 3: Sibling login succeeds (200) -> commits replacement epoch -> tabA leaves
    // 'syncing' as 'expired' (never restoring originProfile) and follows the new epoch on restore.
    let resolveSibling200!: (response: Response) => void;
    const siblingApi200 = createIdentityApi(async (path) => {
      if (path === '/api/auth/login') {
        return await new Promise<Response>((resolve) => {
          resolveSibling200 = resolve;
        });
      }
      if (path === '/api/auth/me') return Response.json(replacementProfile);
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      return new Response(null, { status: 401 });
    });
    const sibling200 = createAccountSession(
      siblingApi200,
      (operation) => operation(),
      () => {
        siblingNotifications.push(tabA.otherTabChanged());
      },
      createSessionStorage(),
      revocationLock,
    );

    const pending200 = sibling200.login(credentials);
    await Promise.resolve();
    await Promise.all(siblingNotifications.splice(0));
    assert.equal(tabA.snapshot().kind, 'syncing');

    activeSid = 'sid-replacement';
    activeProfile = replacementProfile;
    resolveSibling200(Response.json(access(activeSid, 'replacement-token')));
    await pending200;
    await Promise.all(siblingNotifications.splice(0));

    assert.equal(tabA.snapshot().kind, 'expired');
    const expiredHtml = await renderAccountPage(tabA);
    assert.equal(expiredHtml.includes(originProfile.displayName), false);
    assert.equal(expiredHtml.includes(originProfile.email), false);

    await tabA.restore();
    const followed = tabA.snapshot();
    assert.equal(followed.kind, 'active');
    assert.notEqual(followed.account.key, originalKey);
    assert.equal(followed.account.profile.email, replacementProfile.email);
    const replacementHtml = await renderAccountPage(tabA);
    assert.match(replacementHtml, /Tài khoản mới/);
    assert.match(replacementHtml, /replacement@example\.invalid/);
    assert.equal(replacementHtml.includes(originProfile.displayName), false);
    sibling200.dispose();
  } finally {
    tabA.dispose();
    restoreStorage();
  }
});
