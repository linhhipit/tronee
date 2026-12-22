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

type CapturedButtons = Map<string, () => void>;

const capturedButtonsKey = '__troneeCapturedButtons__';
type GlobalWithButtons = typeof globalThis & {
  [capturedButtonsKey]?: CapturedButtons;
};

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
    const jsxWrapperUrl = new URL(
      './__tronee_jsx_runtime_wrapper__.mjs',
      import.meta.url,
    ).href;
    const hook = registerHooks({
      resolve(specifier, context, nextResolve) {
        if (specifier.endsWith('.css')) {
          return { url: 'data:text/javascript,', shortCircuit: true };
        }
        if (
          specifier === 'react/jsx-runtime' &&
          context.parentURL?.endsWith('.tsx')
        ) {
          return { url: jsxWrapperUrl, shortCircuit: true };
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
        if (url === jsxWrapperUrl) {
          return {
            format: 'module',
            source: `
              import { Fragment, jsx as baseJsx, jsxs as baseJsxs } from 'react/jsx-runtime';
              function textOf(node) {
                if (typeof node === 'string' || typeof node === 'number') return String(node);
                if (Array.isArray(node)) return node.map(textOf).join('');
                return '';
              }
              function capture(type, props) {
                const map = globalThis['${capturedButtonsKey}'];
                if (map && type === 'button' && props && typeof props.onClick === 'function') {
                  const label = textOf(props.children).trim();
                  if (label) map.set(label, props.onClick);
                }
              }
              export { Fragment };
              export function jsx(type, props, key) {
                capture(type, props);
                return baseJsx(type, props, key);
              }
              export function jsxs(type, props, key) {
                capture(type, props);
                return baseJsxs(type, props, key);
              }
            `,
            shortCircuit: true,
          };
        }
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
  const buttons: CapturedButtons = new Map();
  (globalThis as GlobalWithButtons)[capturedButtonsKey] = buttons;
  try {
    const html = renderToStaticMarkup(
      createElement(
        MemoryRouter,
        { initialEntries: ['/tai-khoan'] },
        createElement(AccountSessionScope, {
          session,
          children: createElement(AccountPage, {}),
        }),
      ),
    );
    return { html, buttons };
  } finally {
    delete (globalThis as GlobalWithButtons)[capturedButtonsKey];
  }
}

async function waitForSnapshot(
  session: AccountSession,
  predicate: (snapshot: ReturnType<AccountSession['snapshot']>) => boolean,
) {
  if (predicate(session.snapshot())) return;
  await new Promise<void>((resolve, reject) => {
    const timer = setTimeout(() => {
      unsubscribe();
      reject(
        new Error(
          `Timed out waiting for snapshot; current=${session.snapshot().kind}`,
        ),
      );
    }, 2_000);
    const unsubscribe = session.subscribe(() => {
      if (predicate(session.snapshot())) {
        clearTimeout(timer);
        unsubscribe();
        resolve();
      }
    });
  });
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

test('open observer tab hides synthetic profile during live lock and both tabs exit without zombie marker on 204/401', async () => {
  for (const confirmStatus of [204, 401] as const) {
    const storage = syntheticStorage();
    const restoreStorage = withLocalStorage(storage);
    let blockPendingWrite = false;
    let logoutStatus: number = 503;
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
          return Response.json(
            access(`open-revoke-${confirmStatus}`, 'initial'),
          );
        if (path === '/api/auth/refresh')
          return Response.json(
            access(`open-revoke-${confirmStatus}`, 'rotated'),
          );
        if (path === '/api/auth/me') return Response.json(syntheticProfile);
        if (path === '/api/auth/workspaces') return Response.json(workspaces);
        if (path === '/api/auth/logout')
          return new Response(null, { status: logoutStatus });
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

    const ownerTab = makeSession();
    const observerTab = makeSession();
    try {
      await ownerTab.login(credentials);
      await observerTab.restore();
      assert.equal(observerTab.snapshot().kind, 'active');

      const activeView = await renderAccountPage(observerTab);
      assert.match(activeView.html, /Nguyễn Minh Thử/);
      assert.match(activeView.html, /synth-open@example\.invalid/);

      // Storage remains readable/probe-writable, while pending marker write fails.
      blockPendingWrite = true;
      const pendingNotifies: Array<Promise<void>> = [];
      peers.push(() => {
        pendingNotifies.push(observerTab.otherTabChanged());
      });

      await assert.rejects(ownerTab.logout(), { status: 503 });
      await Promise.all(pendingNotifies.splice(0));

      const epoch = storage.getItem(sessionEpochKey);
      assert.ok(epoch);
      assert.equal(heldLocks.has(epoch), true);
      assert.equal(
        [...storage.map.keys()].some((key) =>
          key.startsWith(pendingLogoutPrefix),
        ),
        false,
      );

      assert.equal(observerTab.snapshot().kind, 'logout-error');
      const hiddenView = await renderAccountPage(observerTab);
      assert.equal(
        hiddenView.html.includes(syntheticProfile.displayName),
        false,
      );
      assert.equal(hiddenView.html.includes(syntheticProfile.email), false);
      assert.match(hiddenView.html, /Thử lại thu hồi/);

      // Storage write recovers; owner confirms revocation with 204 or 401.
      // Observer must NEVER re-write the pending marker, and BOTH tabs must exit waiting state.
      blockPendingWrite = false;
      logoutStatus = confirmStatus;
      await ownerTab.logout();
      await Promise.all(pendingNotifies.splice(0));

      assert.equal(ownerTab.snapshot().kind, 'guest');
      assert.equal(observerTab.snapshot().kind, 'guest');
      assert.equal(heldLocks.has(epoch), false);
      assert.equal(
        [...storage.map.keys()].some((key) =>
          key.startsWith(pendingLogoutPrefix),
        ),
        false,
        `status=${confirmStatus}: observer must not write zombie pending marker after confirmation`,
      );
    } finally {
      ownerTab.dispose();
      observerTab.dispose();
      restoreStorage();
    }
  }
});

test('AccountPage hides active profile during sibling login fence, restores on 4xx, and follows new epoch via UI button on 200', async () => {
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
  let refreshes = 0;

  const makeOriginTab = () => {
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access(activeSid, 'login-token'));
      if (path === '/api/auth/refresh') {
        refreshes++;
        return Response.json(access(activeSid, 'refresh-token'));
      }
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

    const initialView = await renderAccountPage(tabA);
    assert.match(initialView.html, /Tài khoản gốc/);
    assert.match(initialView.html, /origin@example\.invalid/);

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

    assert.equal(tabA.snapshot().kind, 'syncing');
    const fencedView = await renderAccountPage(tabA);
    assert.equal(fencedView.html.includes(originProfile.displayName), false);
    assert.equal(fencedView.html.includes(originProfile.email), false);
    assert.match(fencedView.html, /Đang đồng bộ phiên từ tab khác/);
    assert.ok(fencedView.buttons.has('Kiểm tra lại phiên'));

    resolveSiblingLogin(Response.json({ code: 'invalid' }, { status: 400 }));
    await assert.rejects(pending4xx, { status: 400 });
    assert.equal(storage.getItem(sessionLoginKey), null);
    await Promise.all(siblingNotifications.splice(0));

    const restored = tabA.snapshot();
    assert.equal(restored.kind, 'active');
    assert.equal(restored.account.key, originalKey);
    const restoredView = await renderAccountPage(tabA);
    assert.match(restoredView.html, /Tài khoản gốc/);
    assert.match(restoredView.html, /origin@example\.invalid/);
    sibling4xx.dispose();

    // Subcase 3: Sibling login succeeds (200) -> tabA does NOT silently auto-restore.
    // AccountPage renders the expired state with an explicit UI button that invokes restore
    // through the session gate, displaying the new account after clicking it.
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

    refreshes = 0;
    activeSid = 'sid-replacement';
    activeProfile = replacementProfile;
    resolveSibling200(Response.json(access(activeSid, 'replacement-token')));
    await pending200;
    await Promise.all(siblingNotifications.splice(0));

    // Must not silently auto-restore on sibling 200.
    assert.equal(refreshes, 0);
    assert.equal(tabA.snapshot().kind, 'expired');

    const expiredView = await renderAccountPage(tabA);
    assert.equal(expiredView.html.includes(originProfile.displayName), false);
    assert.equal(expiredView.html.includes(originProfile.email), false);
    const continueButton = expiredView.buttons.get(
      'Tiếp tục với phiên hiện tại',
    );
    assert.ok(
      continueButton,
      'expired AccountPage must provide UI button to continue with current session',
    );

    // Click the actual UI button (never calling tabA.restore() directly).
    continueButton();
    await waitForSnapshot(tabA, (s) => s.kind === 'active');

    assert.equal(refreshes, 1);
    const followed = tabA.snapshot();
    assert.equal(followed.kind, 'active');
    assert.notEqual(followed.account.key, originalKey);
    assert.equal(followed.account.profile.email, replacementProfile.email);

    const replacementView = await renderAccountPage(tabA);
    assert.match(replacementView.html, /Tài khoản mới/);
    assert.match(replacementView.html, /replacement@example\.invalid/);
    assert.equal(
      replacementView.html.includes(originProfile.displayName),
      false,
    );
    sibling200.dispose();
  } finally {
    tabA.dispose();
    restoreStorage();
  }
});

test('owner revocation survives coordinator remount on 204, 401, and 5xx with UI retry button and hidden profile', async () => {
  const synthProfile = {
    id: 'remount-logout-user',
    email: 'remount-logout@example.invalid',
    displayName: 'Người dùng Remount',
  };

  for (const scenario of [
    'confirm-204',
    'confirm-401',
    'error-5xx-retry',
  ] as const) {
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
    let resolveLogout!: (response: Response) => void;
    let logoutCalls = 0;
    const api = createIdentityApi(async (path) => {
      if (path === '/api/auth/login')
        return Response.json(access(`remount-${scenario}`, 'initial'));
      if (path === '/api/auth/me') return Response.json(synthProfile);
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      if (path === '/api/auth/logout') {
        logoutCalls++;
        if (logoutCalls === 1) {
          return await new Promise<Response>((resolve) => {
            resolveLogout = resolve;
          });
        }
        return new Response(null, { status: 204 });
      }
      return new Response(null, { status: 401 });
    });

    const session = createAccountSession(
      api,
      (operation) => operation(),
      () => {},
      createSessionStorage(),
      revocationLock,
    );
    try {
      session.attachLifecycle();
      await session.login(credentials);
      assert.equal(session.snapshot().kind, 'active');

      const pendingLogout = session.logout();
      await Promise.resolve();
      assert.equal(session.snapshot().kind, 'signing-out');

      // Dispose and remount the SAME coordinator while HTTP logout is still in flight.
      session.dispose();
      session.attachLifecycle();
      assert.equal(session.snapshot().kind, 'signing-out');

      // While still waiting after remount, profile is hidden and retry button is available.
      const waitingView = await renderAccountPage(session);
      assert.equal(waitingView.html.includes(synthProfile.displayName), false);
      assert.equal(waitingView.html.includes(synthProfile.email), false);
      assert.ok(waitingView.buttons.has('Thử lại thu hồi'));

      if (scenario === 'confirm-204' || scenario === 'confirm-401') {
        const status = scenario === 'confirm-204' ? 204 : 401;
        resolveLogout(new Response(null, { status }));
        await pendingLogout;
        assert.equal(session.snapshot().kind, 'guest');
        assert.equal(heldLocks.size, 0);
        assert.equal(
          [...storage.map.keys()].some((key) =>
            key.startsWith(pendingLogoutPrefix),
          ),
          false,
        );
        const guestView = await renderAccountPage(session);
        assert.equal(guestView.html.includes(synthProfile.displayName), false);
        assert.equal(guestView.html.includes(synthProfile.email), false);
      } else {
        // API fails with 503 after remount -> must transition to logout-error (not stuck in signing-out),
        // hide profile, show retry button, and clicking retry completes logout cleanly.
        resolveLogout(new Response(null, { status: 503 }));
        await assert.rejects(pendingLogout, { status: 503 });
        assert.equal(session.snapshot().kind, 'logout-error');

        const errorView = await renderAccountPage(session);
        assert.equal(errorView.html.includes(synthProfile.displayName), false);
        assert.equal(errorView.html.includes(synthProfile.email), false);
        const retryButton = errorView.buttons.get('Thử lại thu hồi');
        assert.ok(
          retryButton,
          'remounted logout-error UI must expose retry button',
        );

        retryButton();
        await waitForSnapshot(session, (s) => s.kind === 'guest');
        assert.equal(logoutCalls, 2);
        assert.equal(session.snapshot().kind, 'guest');
        assert.equal(heldLocks.size, 0);
        assert.equal(
          [...storage.map.keys()].some((key) =>
            key.startsWith(pendingLogoutPrefix),
          ),
          false,
        );
      }
    } finally {
      session.dispose();
      restoreStorage();
    }
  }
});
