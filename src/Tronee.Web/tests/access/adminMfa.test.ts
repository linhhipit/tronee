import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { act, createElement, type ComponentType, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router';
import {
  adminMfaErrorMessage,
  adminMfaPath,
  createAdminMfaApi,
  groupSecret,
  normalizeCode,
  safeReturnTo,
} from '../../src/features/access/adminMfaApi.ts';
import {
  createIdentityApi,
  IdentityError,
} from '../../src/features/identity/identityApi.ts';
import {
  createAccountSession,
  type AccountSession,
} from '../../src/features/identity/session.ts';
import {
  FakeElement,
  findButton,
  installDom,
  loadTsx,
} from '../identity/dom.ts';

loadTsx();
Object.assign(FakeElement.prototype, {
  select(this: FakeElement) {
    this.focus();
  },
});
const secret = 'GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ';

function problem(status: number, code: string, retryAfter?: string) {
  return Response.json(
    { code },
    { status, headers: retryAfter ? { 'Retry-After': retryAfter } : {} },
  );
}

// A small in-memory server for one Admin account.
async function mountPage(
  t: TestContext,
  initialStatus: string,
  { verified = false, path = '/dang-nhap' } = {},
) {
  // Hooks run in order: unmount while the DOM still exists.
  let unmount = async () => {};
  t.after(() => unmount());
  const { doc, container } = installDom(t);
  const server = {
    status: initialStatus,
    verified,
    signedIn: true,
    rejectOnce: false,
    failRights: false,
    begun: 0,
    logins: 0,
    tokens: 0,
    codes: [] as string[],
    nextFailure: null as Response | null,
  };
  const api = createIdentityApi(async (input, init) => {
    const path = String(input);
    if (path === '/api/auth/login' || path === '/api/auth/refresh') {
      if (!server.signedIn) return problem(401, 'session_invalid');
      if (path === '/api/auth/login') server.logins++;
      const claims = Buffer.from(
        JSON.stringify({
          sid: `sid-${server.logins}`,
          sub: 'admin-1',
          jti: ++server.tokens,
        }),
      ).toString('base64url');
      return Response.json({
        accessToken: `fixture.${claims}.signature`,
        expiresAt: new Date(Date.now() + 300_000).toISOString(),
      });
    }
    if (!server.signedIn) return problem(401, 'session_invalid');
    if (server.rejectOnce) {
      server.rejectOnce = false;
      return problem(401, 'session_invalid');
    }
    if (path === '/api/auth/me')
      return Response.json({
        id: 'admin-1',
        email: 'admin@example.invalid',
        displayName: 'Quản trị mẫu',
        role: 'Admin',
        verifiedAt: '2026-12-21T00:00:00Z',
      });
    if (path === '/api/auth/workspaces' && server.failRights) {
      server.failRights = false;
      return problem(503, 'unavailable');
    }
    if (path === '/api/auth/workspaces')
      return Response.json({
        allowedWorkspaces: server.verified ? ['admin'] : [],
        adminPermissions: server.verified ? ['property-review'] : [],
        requiresAdminMfa: !server.verified,
      });
    if (path === '/api/auth/admin-mfa')
      return Response.json({
        status: server.status,
        sessionVerified: server.verified,
      });
    if (path === '/api/auth/admin-mfa/enrollment') {
      if (server.status === 'Active')
        return problem(409, 'admin_mfa_already_active');
      server.begun++;
      server.status = 'Pending';
      return Response.json({ secret, otpauthUri: 'otpauth://totp/x' });
    }
    const failure = server.nextFailure;
    server.nextFailure = null;
    if (failure) return failure;
    server.codes.push(
      path.split('/').at(-1) + ' ' + JSON.parse(String(init?.body)).code,
    );
    server.status = 'Active';
    server.verified = true;
    return new Response(null, { status: 204 });
  });
  const session = createAccountSession(api, (operation) => operation());
  await session.login({ email: 'admin@example.invalid', password: 'fixture' });

  const { AdminMfaPage } =
    await import('../../src/features/access/AdminMfaPage.tsx');
  const { LoginPage } =
    await import('../../src/features/identity/AccountPages.tsx');
  const { AccountSessionScope } =
    await import('../../src/features/identity/AccountSession.tsx');
  const root = createRoot(container as unknown as HTMLElement);
  await act(async () => {
    root.render(
      createElement(
        AccountSessionScope as ComponentType<{
          session: AccountSession;
          children?: ReactNode;
        }>,
        { session },
        createElement(
          MemoryRouter,
          { initialEntries: [path] },
          createElement(
            Routes,
            null,
            createElement(Route, {
              path: '/dang-nhap',
              element: createElement(LoginPage),
            }),
            createElement(Route, {
              path: adminMfaPath,
              element: createElement(AdminMfaPage),
            }),
            createElement(Route, { path: '/', element: 'HOME' }),
            createElement(Route, {
              path: '/quan-tri/duyet',
              element: createElement(ReviewStub),
            }),
          ),
        ),
      ),
    );
  });
  await settle();
  unmount = () => act(async () => root.unmount());
  return {
    doc,
    container,
    server,
    session,
    text: () => container.textContent,
    input: () => container.querySelectorAll('input')[0]!,
    async click(label: string) {
      const button = findButton(container, label);
      assert.ok(button, `Missing button: ${label}`);
      await act(async () => button.click());
      await settle();
    },
    async submit(code?: string) {
      const input = container.querySelectorAll('input')[0]!;
      if (code !== undefined) input.value = code;
      const form = container.querySelectorAll('form')[0]!;
      await act(
        async () =>
          void form.dispatchEvent(
            new Event('submit', { bubbles: true, cancelable: true }),
          ),
      );
      await settle();
    },
  };
}

function ReviewStub() {
  const { search } = useLocation();
  return 'REVIEW' + search;
}

function assertVerified(session: AccountSession) {
  const state = session.snapshot();
  assert.ok(state.kind === 'active');
  assert.deepEqual(state.account.workspaces.allowedWorkspaces, ['admin']);
}

async function settle() {
  await act(async () => {
    for (let turn = 0; turn < 40; turn++) await Promise.resolve();
    await new Promise((resolve) => setTimeout(resolve, 0));
  });
}

test('enrollment shows the typed key, confirms the code and reloads the workspaces', async (t) => {
  const page = await mountPage(t, 'NotEnrolled');
  await page.click('Tạo khóa thiết lập');
  assert.ok(page.text().includes(groupSecret(secret)));
  // The key is only on screen, never in an address.
  for (const link of page.container.querySelectorAll('a'))
    assert.equal(link.getAttribute('href')!.includes(secret), false);

  await page.submit('123 456');
  assert.deepEqual(page.server.codes, ['confirm 123456']);
  assertVerified(page.session);
  assert.equal(page.text().includes(groupSecret(secret)), false);
  assert.ok(page.text().includes('Phiên này đã được xác thực.'));
});

test('the key and the typed code survive a check and a renewal of the session', async (t) => {
  const page = await mountPage(t, 'NotEnrolled');
  await page.click('Tạo khóa thiết lập');
  const input = page.input();
  input.value = '123 456';
  const issued = page.server.tokens;
  page.server.rejectOnce = true;
  await act(() => page.session.recheck());
  await settle();
  assert.ok(page.server.tokens > issued, 'The token was not renewed.');
  assert.equal(page.input(), input);
  assert.ok(page.text().includes(groupSecret(secret)));
  await page.submit();
  assert.equal(page.server.begun, 1);
  assert.deepEqual(page.server.codes, ['confirm 123456']);
});

test('MFA that another tab activated can be loaded after the refusal', async (t) => {
  const page = await mountPage(t, 'NotEnrolled', { path: adminMfaPath });
  page.server.status = 'Active';
  await page.click('Tạo khóa thiết lập');
  assert.match(page.text(), /Trạng thái xác thực vừa thay đổi/);
  await page.click('Tải lại trạng thái');
  assert.match(page.text(), /Nhập mã xác thực/);
});

test('the key is dropped when the session ends', async (t) => {
  const page = await mountPage(t, 'NotEnrolled');
  await page.click('Tạo khóa thiết lập');
  page.server.signedIn = false;
  await act(() => page.session.recheck());
  await settle();
  assert.equal(page.text().includes(groupSecret(secret)), false);
  page.server.signedIn = true;
  await act(() =>
    page.session.login({ email: 'admin@example.invalid', password: 'fixture' }),
  );
  await settle();
  assert.equal(page.text().includes(groupSecret(secret)), false);
  assert.ok(page.text().includes('Khóa mới sẽ thay khóa cũ.'));
});

test('an enrolled Admin only enters a code and can retry after an error', async (t) => {
  const page = await mountPage(t, 'Active');
  assert.equal(page.text().includes('Tạo khóa'), false);

  await page.submit('12345');
  assert.deepEqual(page.server.codes, []);
  assert.ok(page.text().includes('Hãy nhập đủ 6 chữ số'));
  assert.equal(page.doc.activeElement, page.input());

  page.server.nextFailure = problem(429, 'admin_mfa_locked', '900');
  await page.submit('123456');
  assert.ok(page.text().includes('thử lại sau 15 phút'));
  const input = page.input();
  assert.equal(input.getAttribute('aria-describedby'), 'admin-mfa-error');

  await page.submit('654321');
  assert.deepEqual(page.server.codes, ['verify 654321']);
  assertVerified(page.session);
});

test('a session that has passed MFA goes home after sign-in', async (t) => {
  const page = await mountPage(t, 'Active', { verified: true });
  assert.equal(page.text(), 'HOME');
});

test('verification reads the new rights before it returns to the page that asked', async (t) => {
  const page = await mountPage(t, 'Active', {
    path: `${adminMfaPath}?returnTo=${encodeURIComponent('/quan-tri/duyet?trang=2')}`,
  });
  page.server.failRights = true;
  await page.submit('123456');
  assert.ok(page.text().includes('Phiên này đã được xác thực.'));
  assert.ok(page.text().includes('kết nối'));

  await page.click('Tiếp tục');
  assert.equal(page.text(), 'REVIEW?trang=2');
  assertVerified(page.session);
  assert.deepEqual(page.server.codes, ['verify 123456']);
});

test('only an address of this site is a return address', () => {
  assert.equal(safeReturnTo('/quan-tri/duyet?a=1#b'), '/quan-tri/duyet?a=1#b');
  for (const value of [
    null,
    '',
    'quan-tri',
    'https://evil.invalid/',
    '//evil.invalid',
    '/\\evil.invalid',
    '/\t/evil.invalid',
    '/.//evil.invalid',
    'javascript:alert(1)',
    adminMfaPath,
    `${adminMfaPath}?returnTo=/`,
  ])
    assert.equal(safeReturnTo(value), null, String(value));
});

test('codes accept grouped digits and nothing else', () => {
  assert.equal(normalizeCode(' 123 456 '), '123456');
  for (const value of ['', '12345', '1234567', '12345a', '١٢٣٤٥٦'])
    assert.equal(normalizeCode(value), null);
});

test('malformed responses are rejected', async () => {
  const signal = new AbortController().signal;
  const reply = (body: unknown) =>
    createAdminMfaApi(async () => Response.json(body));
  await assert.rejects(
    reply({ status: 'Other' }).read(signal),
    /response_invalid/,
  );
  await assert.rejects(reply({ secret: 'short' }).begin(), /response_invalid/);
  await assert.rejects(reply({}).verify('123456'), /response_invalid/);
});

test('each server error has its own instruction', () => {
  const codes = [
    'admin_mfa_code_invalid',
    'admin_mfa_locked',
    'admin_mfa_not_active',
    'admin_mfa_credential_unavailable',
  ];
  const messages = codes.map((code) =>
    adminMfaErrorMessage(new IdentityError(400, code)),
  );
  assert.equal(new Set(messages).size, codes.length);
  assert.ok(adminMfaErrorMessage(new Error('offline')).includes('kết nối'));
});
