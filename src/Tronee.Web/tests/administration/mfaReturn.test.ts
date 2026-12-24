import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { act } from 'react';
import { adminMfaPath } from '../../src/features/access/adminMfaApi.ts';
import { openApp } from '../identity/app.ts';
import { installDom } from './support.ts';

const path = '/quan-tri/duyet-tai-san/cccccccc-1111-2222-3333-444444444444';
const intentKey = 'tronee.navigation-intent.v1';

// The real app for one Admin who must pass MFA before the review pages open.
async function openAdmin(t: TestContext, start: string, signedIn: boolean) {
  sessionStorage.removeItem(intentKey);
  const workspaces = {
    allowedWorkspaces: [] as string[],
    adminPermissions: [] as string[],
    requiresAdminMfa: true,
  };
  const server = { hold: null as Promise<void> | null };
  const app = await openApp(t, {
    installDom,
    path: start,
    signedIn,
    role: 'Admin',
    workspaces,
    answer: async (to) => {
      if (to === '/api/auth/admin-mfa')
        return Response.json({ status: 'Active', sessionVerified: false });
      if (to === '/api/auth/admin-mfa/verify') {
        await server.hold;
        workspaces.allowedWorkspaces = ['admin'];
        workspaces.adminPermissions = ['property-review'];
        workspaces.requiresAdminMfa = false;
        return new Response(null, { status: 204 });
      }
      return Response.json({ code: 'property_not_found' }, { status: 404 });
    },
  });
  return {
    app,
    server,
    async signIn() {
      assert.equal(app.url.pathname, '/dang-nhap');
      app.server.user = 'admin';
      await app.focusWindow();
    },
    async sendCode() {
      await app.see(
        () =>
          app.url.pathname === adminMfaPath &&
          app.container.querySelectorAll('input').length === 1,
        'the code field',
      );
      app.container.querySelectorAll('input')[0]!.value = '123456';
      await act(
        async () =>
          void app.container
            .querySelectorAll('form')[0]!
            .dispatchEvent(
              new Event('submit', { bubbles: true, cancelable: true }),
            ),
      );
    },
    async seeApplication() {
      await app.see(
        () => app.container.textContent.includes('Không tìm thấy hồ sơ'),
        'the application page',
      );
      assert.equal(app.url.pathname, path);
      assert.equal(sessionStorage.getItem(intentKey), null);
    },
  };
}

async function open(to: string) {
  const { router } = await import('../../src/App.tsx');
  await act(async () => router.navigate(to));
}

const mfaPage = `${adminMfaPath}?returnTo=${encodeURIComponent(path)}`;

test('an application opened before sign-in opens after MFA', async (t) => {
  const admin = await openAdmin(t, path, false);
  await admin.signIn();
  await admin.sendCode();
  await admin.seeApplication();
});

test('the MFA page keeps its return address through a sign-in', async (t) => {
  const admin = await openAdmin(t, mfaPage, false);
  assert.equal(admin.app.url.pathname, adminMfaPath);
  await open('/dang-nhap');
  await admin.signIn();
  await admin.sendCode();
  await admin.seeApplication();
});

test('an Admin who left during the check is not moved', async (t) => {
  const admin = await openAdmin(t, mfaPage, true);
  let release = () => {};
  admin.server.hold = new Promise((resolve) => (release = resolve));
  await admin.sendCode();
  await open('/tai-khoan');
  release();
  await admin.app.settle();
  assert.equal(admin.app.url.pathname, '/tai-khoan');
});
