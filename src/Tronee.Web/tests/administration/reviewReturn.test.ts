import assert from 'node:assert/strict';
import { test } from 'node:test';
import { openApp } from '../identity/app.ts';
import { installDom } from './support.ts';

const path = '/quan-tri/duyet-tai-san/cccccccc-1111-2222-3333-444444444444';

test('an application opened before sign-in opens again after it, once', async (t) => {
  const app = await openApp(t, {
    installDom,
    path,
    signedIn: false,
    workspaces: {
      allowedWorkspaces: ['admin'],
      adminPermissions: ['property-review'],
      requiresAdminMfa: false,
    },
    answer: () =>
      Response.json({ code: 'property_not_found' }, { status: 404 }),
  });
  assert.equal(app.url.pathname, '/dang-nhap');
  // The account signs in, here through the same browser session.
  app.server.user = 'admin';
  await app.focusWindow();
  await app.see(
    () => app.container.textContent.includes('Không tìm thấy hồ sơ'),
    'the application page',
  );
  assert.equal(app.url.pathname, path);
  assert.equal(sessionStorage.getItem('tronee.navigation-intent.v1'), null);
});
