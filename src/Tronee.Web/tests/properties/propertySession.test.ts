import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { openApp } from '../identity/app.ts';
import {
  change,
  chooseFile,
  installDom,
  landlordWorkspaces,
  press,
  propertyId,
  uploadId,
  valueOf,
} from './support.ts';

const property = {
  id: propertyId,
  name: 'Khu trọ Bình Minh',
  description: 'Gần trường học',
  propertyTypeCode: 'ROOMING_HOUSE',
  addressLine: '45 Lê Lợi',
  wardCode: '00004',
  latitude: 21.03,
  longitude: 105.81,
  status: 'Hidden',
  monthlyRent: null,
  rejectedReason: null,
  reviewedAt: null,
  version: 3,
  evidenceId: 'evidence-1',
  submission: 'FirstProperty',
};
const policy = {
  minRentalMonths: 12,
  maxRentalMonths: null,
  paymentDay: 10,
  contractTemplateId: 'tpl-1',
  rulesText: null,
  depositMode: 'ByRentMonths',
  depositMonths: 2,
  depositAmount: null,
};

function answer(path: string, init?: RequestInit) {
  if (path.startsWith('/api/catalog/property-types'))
    return Response.json([
      { code: 'ROOMING_HOUSE', name: 'Khu trọ', rentalMode: 'ByRoom' },
    ]);
  if (path.startsWith('/api/catalog/provinces/'))
    return Response.json([{ code: '00004', name: 'Phường Thử' }]);
  if (path.startsWith('/api/catalog/provinces'))
    return Response.json([{ code: '01', name: 'Hà Nội' }]);
  if (path.startsWith('/api/catalog/contract-templates'))
    return Response.json([{ id: 'tpl-1', name: 'Mẫu thử' }]);
  if (path.startsWith('/api/files/'))
    return Response.json(
      {
        uploadId,
        contentType: 'application/pdf',
        size: 64,
        expiresAt: '2026-12-25T10:00:00Z',
      },
      { status: 201 },
    );
  if (path.endsWith('/rental-policy')) return Response.json(policy);
  if (path.endsWith('/media'))
    return Response.json({ coverMediaId: null, items: [] });
  if (path.endsWith('/rooms')) return Response.json([]);
  if (path.endsWith('/service-prices')) return Response.json([]);
  if (path.startsWith('/api/catalog/billing-service-types'))
    return Response.json([]);
  if (path === '/api/properties' && init?.method === 'POST')
    return Response.json({ code: 'property_kyc_required' }, { status: 409 });
  return Response.json({
    property,
    applicantCapacity: 'Owner',
    documents: [],
    screening: 'Checked',
  });
}

const open = (t: TestContext, path: string) =>
  openApp(t, { installDom, path, workspaces: landlordWorkspaces, answer });

async function openSubmission(t: TestContext) {
  const app = await open(t, '/tai-san/nop-ho-so');
  const { container } = app;
  await app.see(() => container.textContent.includes('Hà Nội'), 'the form');
  await change(container, 'prop-name', 'Khu trọ Bình Minh');
  await change(container, 'prop-description', 'Gần trường học');
  await change(container, 'prop-province', '01');
  await app.see(() => container.textContent.includes('Phường Thử'), 'wards');
  await change(container, 'prop-ward', '00004');
  await change(container, 'prop-address', '45 Lê Lợi');
  await change(container, 'prop-lat', '21.03');
  await change(container, 'prop-lng', '105.81');
  await chooseFile(container, 'prop-doc-file');
  assert.match(container.textContent, /giay-to\.pdf/);
  return app;
}
const posts = (sent: string[]) =>
  sent.filter((item) => item === 'POST /api/properties').length;

for (const cause of ['expired', 'rejected'] as const) {
  test(`an application being written survives the renewal of an ${cause} token`, async (t) => {
    const { container, server, startCheck } = await openSubmission(t);
    const { length } = server.sent;
    const finish = await startCheck(cause);
    await finish();
    assert.deepEqual(server.sent.slice(length), []);
    assert.equal(valueOf(container, 'prop-name'), 'Khu trọ Bình Minh');
    assert.equal(valueOf(container, 'prop-ward'), '00004');
    assert.match(container.textContent, /giay-to\.pdf/);
    await press(container, 'Nộp hồ sơ tài sản');
    assert.equal(posts(server.sent), 1);
  });

  test(`rental terms being written survive the renewal of an ${cause} token`, async (t) => {
    const app = await open(t, `/tai-san/${propertyId}`);
    const { container, server } = app;
    await app.see(
      () => valueOf(container, 'policy-min-months') === '12',
      'the saved terms',
    );
    await change(container, 'policy-min-months', '9');
    await change(container, 'policy-rules', 'Không nuôi thú');
    const { length } = server.sent;
    const finish = await app.startCheck(cause);
    await finish();
    assert.deepEqual(server.sent.slice(length), []);
    assert.equal(valueOf(container, 'policy-min-months'), '9');
    assert.equal(valueOf(container, 'policy-rules'), 'Không nuôi thú');
  });
}

test('an application sent during the check is known not to be sent', async (t) => {
  const { container, server, startCheck } = await openSubmission(t);
  const finish = await startCheck('rejected');
  await press(container, 'Nộp hồ sơ tài sản');
  await finish();
  assert.equal(posts(server.sent), 0);
  assert.match(container.textContent, /Yêu cầu chưa được gửi/);
  assert.doesNotMatch(container.textContent, /Chưa rõ máy chủ/);
  assert.equal(valueOf(container, 'prop-name'), 'Khu trọ Bình Minh');
  await press(container, 'Nộp hồ sơ tài sản');
  assert.equal(posts(server.sent), 1);
});

test('another account found by the check starts with an empty application', async (t) => {
  const { container, server, startCheck } = await openSubmission(t);
  const finish = await startCheck('rejected');
  server.user = 'user-2';
  await finish();
  assert.equal(valueOf(container, 'prop-name'), '');
  assert.doesNotMatch(container.textContent, /giay-to\.pdf/);
});

test('the application form opened before sign-in opens again after it', async (t) => {
  const path = '/tai-san/nop-ho-so';
  const app = await openApp(t, {
    installDom,
    path,
    signedIn: false,
    workspaces: landlordWorkspaces,
    answer,
  });
  assert.equal(app.url.pathname, '/dang-nhap');
  app.server.user = 'user-1';
  await app.focusWindow();
  await app.see(
    () => valueOf(app.container, 'prop-name') === '',
    'the application form',
  );
  assert.equal(app.url.pathname, path);
});

test('another account found by the check never sees the area of the one before', async (t) => {
  let owner = 'user-1';
  const app = await openApp(t, {
    installDom,
    path: `/tai-san/${propertyId}`,
    workspaces: landlordWorkspaces,
    answer: (path, init) => {
      if (path.includes('/provinces/02/'))
        return new Promise<Response>(() => {});
      if (path !== `/api/properties/${propertyId}`) return answer(path, init);
      return Response.json({
        property:
          owner === 'user-1' ? property : { ...property, wardCode: '00777' },
        applicantCapacity: 'Owner',
        provinceCode: owner === 'user-1' ? '01' : '02',
        documents: [],
        screening: 'Checked',
      });
    },
  });
  const { container, server } = app;
  await app.see(
    () => container.textContent.includes('45 Lê Lợi, Phường Thử, Hà Nội'),
    'the named area',
  );
  const finish = await app.startCheck('rejected');
  owner = 'user-2';
  server.user = owner;
  await finish();
  await app.see(
    () => container.textContent.includes('45 Lê Lợi, mã xã, phường 00777'),
    'the other area',
  );
  assert.doesNotMatch(container.textContent, /Phường Thử/);
});
