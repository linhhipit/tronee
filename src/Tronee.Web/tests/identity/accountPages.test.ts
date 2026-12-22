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

type CapturedButtons = Map<string, () => void>;

const capturedButtonsKey = '__troneeCapturedButtons__';
type GlobalWithButtons = typeof globalThis & {
  [capturedButtonsKey]?: CapturedButtons;
};

let uiModule:
  | Promise<{
      AccountPage: (props: {
        switching?: boolean;
        onSignedOut?: () => void;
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
          onSignedOut?: () => void;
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

async function renderAccountPage(
  session: AccountSession,
  props: { switching?: boolean; onSignedOut?: () => void } = {},
) {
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
          children: createElement(AccountPage, props),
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

const credentials = {
  email: 'synth-ui@example.invalid',
  password: ['synthetic', 'session'].join('-'),
};

const workspaces = {
  allowedWorkspaces: ['tenant'],
  adminPermissions: [],
  requiresAdminMfa: false,
};

function access(sid: string, revision: string, sub = sid) {
  const claims = Buffer.from(JSON.stringify({ sid, sub })).toString(
    'base64url',
  );
  return {
    accessToken: ['fixture', claims, revision].join('.'),
    expiresAt: new Date(Date.now() + 60_000).toISOString(),
  };
}

test('AccountPage hides profile in signing-out and logout-error, refuses unexpected 2xx without calling onSignedOut, and supports retry or resume', async () => {
  const synthProfile = {
    id: 'synth-user-1',
    email: 'synth-ui@example.invalid',
    displayName: 'Nguyễn Minh Thử',
  };
  let logoutMode: 'pending' | '200' | '202' | '503' | '204' = 'pending';
  let resolvePendingLogout!: (response: Response) => void;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('sid-ui-1', 't1', 'synth-user-1'));
    if (path === '/api/auth/refresh')
      return Response.json(access('sid-ui-1', 't2', 'synth-user-1'));
    if (path === '/api/auth/me') return Response.json(synthProfile);
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/logout') {
      if (logoutMode === 'pending') {
        return await new Promise<Response>((resolve) => {
          resolvePendingLogout = resolve;
        });
      }
      return new Response(null, { status: Number(logoutMode) });
    }
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op());
  try {
    await session.login(credentials);
    assert.equal(session.snapshot().kind, 'active');

    let signedOutCalls = 0;
    const activeView = await renderAccountPage(session, {
      onSignedOut: () => {
        signedOutCalls++;
      },
    });
    assert.match(activeView.html, /Nguyễn Minh Thử/);
    assert.match(activeView.html, /synth-ui@example\.invalid/);

    // Click "Đăng xuất" while API is pending -> signing-out hides profile.
    const logoutBtn = activeView.buttons.get('Đăng xuất');
    assert.ok(logoutBtn);
    logoutBtn();
    await waitForSnapshot(session, (s) => s.kind === 'signing-out');

    const signingOutView = await renderAccountPage(session);
    assert.equal(signingOutView.html.includes(synthProfile.displayName), false);
    assert.equal(signingOutView.html.includes(synthProfile.email), false);
    assert.match(signingOutView.html, /Đang đăng xuất và thu hồi phiên/);
    assert.ok(signingOutView.buttons.has('Thử lại thu hồi'));

    // Server returns unexpected HTTP 200 (not 204/401) -> logout-error, onSignedOut NOT called!
    resolvePendingLogout(new Response(null, { status: 200 }));
    await waitForSnapshot(session, (s) => s.kind === 'logout-error');
    assert.equal(signedOutCalls, 0);

    const errorView = await renderAccountPage(session);
    assert.equal(errorView.html.includes(synthProfile.displayName), false);
    assert.equal(errorView.html.includes(synthProfile.email), false);
    const retryBtn = errorView.buttons.get('Thử lại thu hồi');
    const resumeBtn = errorView.buttons.get('Tiếp tục phiên');
    assert.ok(retryBtn, 'logout-error UI must show retry button');
    assert.ok(resumeBtn, 'logout-error UI must show explicit resume button');

    // Retry with unexpected HTTP 202 also stays in logout-error and never completes.
    logoutMode = '202';
    retryBtn();
    await waitForSnapshot(session, (s) => s.kind === 'signing-out');
    await waitForSnapshot(session, (s) => s.kind === 'logout-error');
    assert.equal(signedOutCalls, 0);

    // Explicit "Tiếp tục phiên" button checks with server and restores active.
    const errorView2 = await renderAccountPage(session);
    errorView2.buttons.get('Tiếp tục phiên')!();
    await waitForSnapshot(session, (s) => s.kind === 'active');

    // Now click "Đăng xuất" with HTTP 204 -> completes and triggers onSignedOut.
    logoutMode = '204';
    const activeView2 = await renderAccountPage(session, {
      onSignedOut: () => {
        signedOutCalls++;
      },
    });
    activeView2.buttons.get('Đăng xuất')!();
    await waitForSnapshot(session, (s) => s.kind === 'guest');
    for (let turn = 0; turn < 8; turn++) await Promise.resolve();
    assert.equal(signedOutCalls, 1);
  } finally {
    session.dispose();
  }
});

test('AccountPage hides old profile in expired state and resumes current server session via UI button', async () => {
  const userA = {
    id: 'user-a',
    email: 'a@example.invalid',
    displayName: 'Tài khoản A',
  };
  const userB = {
    id: 'user-b',
    email: 'b@example.invalid',
    displayName: 'Tài khoản B',
  };
  let serverState: 'a' | 'revoked' | 'b' = 'a';
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('sid-a', 't1', 'user-a'));
    if (path === '/api/auth/refresh') {
      if (serverState === 'revoked')
        return Response.json({ code: 'session_invalid' }, { status: 401 });
      if (serverState === 'b')
        return Response.json(access('sid-b', 't2', 'user-b'));
      return Response.json(access('sid-a', 't1r', 'user-a'));
    }
    if (serverState === 'revoked') return new Response(null, { status: 401 });
    if (path === '/api/auth/me')
      return Response.json(serverState === 'b' ? userB : userA);
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, (op) => op());
  try {
    await session.login(credentials);
    assert.equal(session.snapshot().kind, 'active');

    // Session revoked on server -> recheck transitions to expired and hides profile A.
    serverState = 'revoked';
    await session.recheck();
    assert.equal(session.snapshot().kind, 'expired');

    const expiredView = await renderAccountPage(session);
    assert.equal(expiredView.html.includes(userA.displayName), false);
    assert.equal(expiredView.html.includes(userA.email), false);
    const continueBtn = expiredView.buttons.get('Tiếp tục với phiên hiện tại');
    assert.ok(continueBtn, 'expired UI must render resume button');

    // Server now has session B; clicking UI button restores B without mixing A.
    serverState = 'b';
    continueBtn();
    await waitForSnapshot(session, (s) => s.kind === 'active');

    const activeBView = await renderAccountPage(session);
    assert.match(activeBView.html, /Tài khoản B/);
    assert.match(activeBView.html, /b@example\.invalid/);
    assert.equal(activeBView.html.includes(userA.displayName), false);
  } finally {
    session.dispose();
  }
});
