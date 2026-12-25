import assert from 'node:assert/strict';
import { test } from 'node:test';
import { act, createElement } from 'react';
import { createRoot } from 'react-dom/client';
import { MemoryRouter, Route, Routes, useNavigate } from 'react-router';
import {
  createIdentityApi,
  IdentityError,
} from '../../src/features/identity/identityApi.ts';
import { createAccountSession } from '../../src/features/identity/session.ts';
import {
  getContractTemplates,
  getPropertyTypes,
  getProvinces,
  getWardsByProvince,
  listOwnedProperties,
  MAX_UPLOAD_BYTES,
  propertyLoadErrorMessage,
  uploadListingMedia,
  uploadPropertyDocument,
} from '../../src/features/properties/propertyApi.ts';
import {
  access,
  change,
  chooseFile,
  credentials,
  deferred,
  findButton,
  flushUi,
  imageFile,
  installDom,
  landlordProfile,
  landlordWorkspaces,
  loadUi,
  mount,
  press,
  propertyId,
  signedInSession,
  uploadId,
  valueOf,
} from './support.ts';

test('propertyApi: blocks oversized file (> 10 MB) on client before calling network, and handles non-JSON Nginx 413', async () => {
  let networkCalls = 0;
  const { session, request } = await signedInSession(() => {
    networkCalls++;
    return new Response('<html>413 Request Entity Too Large</html>', {
      status: 413,
      headers: { 'Content-Type': 'text/html' },
    });
  });
  try {
    const oversized = new File(
      [new Uint8Array(MAX_UPLOAD_BYTES + 1)],
      'huge.pdf',
      { type: 'application/pdf' },
    );
    await assert.rejects(
      () => uploadPropertyDocument(request, oversized),
      (err: unknown) =>
        err instanceof IdentityError &&
        err.status === 413 &&
        err.code === 'file_too_large',
    );
    assert.equal(networkCalls, 0, 'Oversized file must never hit the network');

    const smallImg = new File([new Uint8Array(128)], 'room.jpg', {
      type: 'image/jpeg',
    });
    await assert.rejects(
      () => uploadListingMedia(request, smallImg, propertyId),
      (err: unknown) =>
        err instanceof IdentityError &&
        err.status === 413 &&
        err.code === 'file_too_large',
    );
    assert.equal(networkCalls, 1);
  } finally {
    session.dispose();
  }
});

test('propertyApi: uploads raw file body with exact query params and rejects malformed responses with 502', async () => {
  const seen: { path: string; bodyType: string }[] = [];
  const { session, request } = await signedInSession((path, init) => {
    seen.push({
      path,
      bodyType: init?.body instanceof Blob ? 'blob' : typeof init?.body,
    });
    if (path.startsWith('/api/files/uploads/property-documents')) {
      return Response.json(
        {
          uploadId,
          contentType: 'application/pdf',
          size: 100,
          expiresAt: '2026-12-24T10:00:00Z',
        },
        { status: 201 },
      );
    }
    if (path.startsWith('/api/properties')) {
      return Response.json({ invalid: true });
    }
    return new Response(null, { status: 404 });
  });
  try {
    const doc = new File([new Uint8Array(100)], 'so-do.pdf', {
      type: 'application/pdf',
    });
    const receipt = await uploadPropertyDocument(request, doc);
    assert.equal(receipt.uploadId, uploadId);
    assert.deepEqual(seen[0], {
      path: '/api/files/uploads/property-documents',
      bodyType: 'blob',
    });

    await uploadPropertyDocument(request, doc, propertyId);
    assert.equal(
      seen[1]?.path,
      `/api/files/uploads/property-documents?propertyId=${propertyId}`,
    );

    await assert.rejects(
      () => listOwnedProperties(request),
      (err: unknown) =>
        err instanceof IdentityError &&
        err.status === 502 &&
        err.code === 'response_invalid',
    );
  } finally {
    session.dispose();
  }
});

test('OwnedPropertiesPage: redirects to /dang-nhap when session expires', async (t) => {
  const { container } = installDom(t);
  const { OwnedPropertiesPage, AccountSessionScope } = await loadUi();

  const api = createIdentityApi(async (input) => {
    const path = typeof input === 'string' ? input : input.toString();
    if (path === '/api/auth/login') {
      return Response.json(access('sid-exp', 'tok-1', landlordProfile.id));
    }
    if (path === '/api/auth/me') return Response.json(landlordProfile);
    if (path === '/api/auth/workspaces')
      return Response.json(landlordWorkspaces);
    return Response.json({ code: 'session_invalid' }, { status: 401 });
  });
  const session = createAccountSession(api, (op) => op());
  await session.login(credentials);

  function LoginSpy() {
    return createElement('p', null, 'LOGIN-PAGE');
  }

  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionScope,
          { session },
          createElement(
            MemoryRouter,
            { initialEntries: ['/tai-san'] },
            createElement(
              Routes,
              null,
              createElement(Route, {
                path: '/tai-san',
                element: createElement(OwnedPropertiesPage),
              }),
              createElement(Route, {
                path: '/dang-nhap',
                element: createElement(LoginSpy),
              }),
            ),
          ),
        ),
      );
    });
    await flushUi();
    assert.ok(container.textContent.includes('LOGIN-PAGE'));
  } finally {
    await act(async () => {
      root.unmount();
    });
    session.dispose();
  }
});

test('PropertySubmissionPage: never calls geolocation until user clicks, handles empty province catalog', async (t) => {
  const { container } = installDom(t);
  const { PropertySubmissionPage, AccountSessionScope } = await loadUi();
  let geoCalls = 0;

  const savedNav = Object.getOwnPropertyDescriptor(globalThis, 'navigator');
  Object.defineProperty(globalThis, 'navigator', {
    configurable: true,
    value: {
      geolocation: {
        getCurrentPosition(
          success: (pos: {
            coords: { latitude: number; longitude: number };
          }) => void,
        ) {
          geoCalls++;
          success({ coords: { latitude: 21.028511, longitude: 105.804817 } });
        },
      },
    },
  });
  t.after(() => {
    if (savedNav) Object.defineProperty(globalThis, 'navigator', savedNav);
  });

  const { session } = await signedInSession(
    () => new Response(null, { status: 404 }),
  );

  const catalogFetcher: typeof fetch = async (input) => {
    const url = typeof input === 'string' ? input : input.toString();
    if (url === '/api/catalog/property-types') {
      return Response.json([
        { code: 'ROOMING_HOUSE', name: 'Khu trọ', rentalMode: 'ByRoom' },
      ]);
    }
    if (url === '/api/catalog/provinces') {
      return Response.json([]);
    }
    return new Response(null, { status: 404 });
  };

  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionScope,
          { session },
          createElement(
            MemoryRouter,
            { initialEntries: ['/tai-san/nop-ho-so'] },
            createElement(PropertySubmissionPage, { catalogFetcher }),
          ),
        ),
      );
    });
    await flushUi();

    assert.equal(
      geoCalls,
      0,
      'Geolocation must not run automatically on mount',
    );
    assert.ok(container.textContent.includes('chưa có danh mục tỉnh'));

    const geoBtn = findButton(container, 'Lấy vị trí hiện tại');
    assert.ok(geoBtn, 'Geolocation button must render');
    await act(async () => {
      geoBtn.click();
    });
    await flushUi();
    assert.equal(geoCalls, 1);
  } finally {
    await act(async () => {
      root.unmount();
    });
    session.dispose();
  }
});

test('PropertyDetailPage: opens document via Bearer blob URL, revokes object URL on close, and shows simulated screening notice', async (t) => {
  const { container } = installDom(t);
  const { PropertyDetailPage, AccountSessionScope } = await loadUi();
  const docId = 'ffffffff-1111-2222-3333-444444444444';
  const createdUrls: string[] = [];
  const revokedUrls: string[] = [];

  const origCreate = URL.createObjectURL;
  const origRevoke = URL.revokeObjectURL;
  URL.createObjectURL = () => {
    const next = `blob:tronee-test/${createdUrls.length + 1}`;
    createdUrls.push(next);
    return next;
  };
  URL.revokeObjectURL = (url: string) => {
    revokedUrls.push(url);
  };
  t.after(() => {
    URL.createObjectURL = origCreate;
    URL.revokeObjectURL = origRevoke;
  });

  const { session } = await signedInSession((path) => {
    if (path === `/api/properties/${propertyId}`) {
      return Response.json({
        property: {
          id: propertyId,
          name: 'Khu trọ Bình Minh',
          description: 'Khu trọ gần trường học',
          propertyTypeCode: 'ROOMING_HOUSE',
          addressLine: '45 Đường Lê Lợi',
          wardCode: '00004',
          latitude: 21.03,
          longitude: 105.81,
          status: 'Pending',
          monthlyRent: null,
          rejectedReason: null,
          reviewedAt: null,
          version: 1,
          evidenceId: '11111111-2222-3333-4444-555555555555',
          submission: 'FirstProperty',
        },
        applicantCapacity: 'Owner',
        documents: [
          {
            id: docId,
            documentType: 'OwnershipCertificate',
            uploadedAt: '2026-12-23T12:00:00Z',
          },
        ],
        screening: 'Checked',
        screeningSimulated: true,
        screeningNotice: 'Mô phỏng, không phải sàng lọc giấy tờ thật',
      });
    }
    if (path === `/api/properties/${propertyId}/documents/${docId}`) {
      return new Response(new Uint8Array([0xff, 0xd8, 0xff]), {
        status: 200,
        headers: { 'Content-Type': 'image/jpeg' },
      });
    }
    return new Response(null, { status: 404 });
  });

  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionScope,
          { session },
          createElement(
            MemoryRouter,
            { initialEntries: [`/tai-san/${propertyId}`] },
            createElement(
              Routes,
              null,
              createElement(Route, {
                path: '/tai-san/:propertyId',
                element: createElement(PropertyDetailPage),
              }),
            ),
          ),
        ),
      );
    });
    await flushUi();

    assert.ok(container.textContent.includes('Sàng lọc mô phỏng'));
    const viewBtn = findButton(container, 'Xem giấy tờ');
    assert.ok(viewBtn, 'View document button must render');

    await act(async () => {
      viewBtn.click();
    });
    await flushUi();
    assert.equal(createdUrls.length, 1);

    const closeBtn = findButton(container, 'Đóng bản xem');
    assert.ok(closeBtn, 'Close preview button must render');
    await act(async () => {
      closeBtn.click();
    });
    await flushUi();
    assert.deepEqual(revokedUrls, createdUrls);
  } finally {
    await act(async () => {
      root.unmount();
    });
    session.dispose();
  }
});

const catalog: typeof fetch = async (input) => {
  const url = String(input);
  if (url.endsWith('/property-types'))
    return Response.json([
      { code: 'ROOMING_HOUSE', name: 'Khu trọ', rentalMode: 'ByRoom' },
      { code: 'VILLA', name: 'Biệt thự', rentalMode: 'WholeProperty' },
    ]);
  if (url.endsWith('/wards'))
    return Response.json([{ code: '00004', name: 'Phường Ba Đình' }]);
  if (url.endsWith('/provinces'))
    return Response.json([{ code: '01', name: 'Hà Nội' }]);
  if (url.endsWith('/contract-templates'))
    return Response.json([{ id: 'tpl-1', name: 'Mẫu cơ bản' }]);
  if (url.endsWith('/billing-service-types')) return Response.json([]);
  return new Response(null, { status: 404 });
};

const detail = (overrides: object = {}) => ({
  property: {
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
    version: 2,
    evidenceId: 'evidence-1',
    submission: 'FirstProperty',
    ...overrides,
  },
  applicantCapacity: 'Owner',
  provinceCode: '01',
  documents: [],
  screening: 'Checked',
  screeningSimulated: false,
  screeningNotice: null,
});
const receipt = () =>
  Response.json(
    {
      uploadId,
      contentType: 'application/pdf',
      size: 64,
      expiresAt: '2026-12-25T10:00:00Z',
    },
    { status: 201 },
  );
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

type Handler = Parameters<typeof mount>[4];

async function openForm(t: Parameters<typeof mount>[0], handler: Handler) {
  const { PropertySubmissionPage } = await loadUi();
  const view = await mount(
    t,
    '/tai-san/nop-ho-so',
    '/tai-san/nop-ho-so',
    createElement(PropertySubmissionPage, { catalogFetcher: catalog }),
    handler,
  );
  const { container } = view;
  await change(container, 'prop-name', 'Khu trọ Bình Minh');
  await change(container, 'prop-description', 'Gần trường học');
  await change(container, 'prop-province', '01');
  await change(container, 'prop-ward', '00004');
  await change(container, 'prop-address', '45 Lê Lợi');
  await change(container, 'prop-lat', '21.03');
  await change(container, 'prop-lng', '105.81');
  await chooseFile(container, 'prop-doc-file');
  return view;
}

for (const [name, answer, shown] of [
  [
    'an existing first application',
    () =>
      Response.json(
        { code: 'property_first_application_exists' },
        { status: 409 },
      ),
    /đã có hồ sơ đăng ký chủ trọ đầu tiên/,
  ],
  [
    'a storage outage',
    () => Response.json({ code: 'file_storage_unavailable' }, { status: 503 }),
    /Kho lưu trữ tệp đang tạm gián đoạn/,
  ],
  [
    'a lost reply',
    () => {
      throw new TypeError('network');
    },
    /Chưa rõ máy chủ đã nhận hồ sơ hay chưa/,
  ],
] as const) {
  test(`PropertySubmissionPage: ${name} keeps every entered value and document`, async (t) => {
    let posts = 0;
    const { container } = await openForm(t, (path) => {
      if (path.startsWith('/api/files/')) return receipt();
      posts++;
      return answer();
    });
    await press(container, 'Nộp hồ sơ tài sản');
    assert.equal(posts, 1);
    assert.match(container.textContent, shown);
    assert.equal(valueOf(container, 'prop-name'), 'Khu trọ Bình Minh');
    assert.equal(valueOf(container, 'prop-address'), '45 Lê Lợi');
    assert.match(container.textContent, /giay-to\.pdf/);
    await press(container, 'Nộp hồ sơ tài sản');
    assert.equal(posts, 2, 'the same data can be sent again');
  });
}

test('PropertySubmissionPage: a storage outage during upload keeps the form', async (t) => {
  const { container } = await openForm(t, () =>
    Response.json({ code: 'file_storage_unavailable' }, { status: 503 }),
  );
  assert.match(container.textContent, /Kho lưu trữ tệp đang tạm gián đoạn/);
  assert.equal(valueOf(container, 'prop-name'), 'Khu trọ Bình Minh');
});

test('PropertySubmissionPage: leaving the page aborts a running upload', async (t) => {
  let signal: AbortSignal | null | undefined;
  const { unmount } = await openForm(t, (_path, init) => {
    signal = init?.signal;
    return new Promise<Response>(() => {});
  });
  assert.equal(signal?.aborted, false);
  await unmount();
  assert.equal(signal?.aborted, true);
});

test('PropertySubmissionPage: a stale resubmission takes the new version and keeps the edits', async (t) => {
  const { PropertySubmissionPage } = await loadUi();
  const versions: number[] = [];
  const { container } = await mount(
    t,
    `/tai-san/${propertyId}/nop-lai`,
    '/tai-san/:propertyId/nop-lai',
    createElement(PropertySubmissionPage, {
      mode: 'resubmit',
      catalogFetcher: catalog,
    }),
    (path, init) => {
      if (path.startsWith('/api/files/')) return receipt();
      if (path.endsWith('/resubmit')) {
        versions.push(JSON.parse(String(init?.body)).expectedVersion);
        return Response.json(
          { code: 'property_stale_application' },
          { status: 409 },
        );
      }
      return Response.json(
        detail({ status: 'Rejected', version: 2 + versions.length }),
      );
    },
  );
  await change(container, 'prop-name', 'Tên đã sửa');
  await chooseFile(container, 'prop-doc-file');
  await press(container, 'Gửi lại hồ sơ');
  assert.match(container.textContent, /Đã lấy phiên bản mới nhất/);
  assert.equal(valueOf(container, 'prop-name'), 'Tên đã sửa');
  await press(container, 'Gửi lại hồ sơ');
  assert.deepEqual(versions, [2, 3]);
});

test('PropertySubmissionPage: a failed ward list can be loaded again', async (t) => {
  const { PropertySubmissionPage } = await loadUi();
  let broken = true;
  const { container } = await mount(
    t,
    '/x',
    '/x',
    createElement(PropertySubmissionPage, {
      catalogFetcher: (async (input, init) =>
        broken && String(input).endsWith('/wards')
          ? new Response(null, { status: 500 })
          : catalog(input, init)) as typeof fetch,
    }),
    () => new Response(null, { status: 404 }),
  );
  await change(container, 'prop-province', '01');
  broken = false;
  await press(container, 'Tải lại xã, phường');
  assert.match(container.textContent, /Phường Ba Đình/);
});

async function openDetail(
  t: Parameters<typeof mount>[0],
  handler: Handler,
  workspaces?: () => object,
) {
  const { PropertyDetailPage } = await loadUi();
  return mount(
    t,
    `/tai-san/${propertyId}`,
    '/tai-san/:propertyId',
    createElement(PropertyDetailPage, { catalogFetcher: catalog }),
    handler,
    workspaces,
  );
}

test('PropertyDetailPage: a policy that did not load cannot be overwritten', async (t) => {
  let broken = true;
  const { container } = await openDetail(t, (path) => {
    if (path.endsWith('/media'))
      return broken
        ? new Response(null, { status: 500 })
        : Response.json({ coverMediaId: null, items: [] });
    if (path.endsWith('/rental-policy'))
      return broken
        ? new Response(null, { status: 500 })
        : Response.json(policy);
    return Response.json(detail());
  });
  assert.ok(!findButton(container, 'Lưu chính sách cho thuê'));
  assert.doesNotMatch(container.textContent, /Chưa có ảnh tài sản nào/);
  broken = false;
  await press(container, 'Tải lại chính sách');
  assert.equal(valueOf(container, 'policy-min-months'), '12');
  assert.equal(valueOf(container, 'policy-template-id'), 'tpl-1');
  assert.match(container.textContent, /Mẫu cơ bản/);
  assert.match(container.textContent, /Khu trọ/);
});

test('PropertyDetailPage: a maximum term below the minimum is not sent', async (t) => {
  let posts = 0;
  const { container } = await openDetail(t, (path, init) => {
    if (init?.method === 'POST') posts++;
    if (path.endsWith('/media'))
      return Response.json({ coverMediaId: null, items: [] });
    if (path.endsWith('/service-prices')) return Response.json([]);
    if (path.endsWith('/rental-policy')) return Response.json(policy);
    return Response.json(detail());
  });
  await change(container, 'policy-max-months', '6');
  await press(container, 'Lưu chính sách cho thuê');
  assert.equal(posts, 0);
  assert.match(container.textContent, /bằng hoặc dài hơn/);
  await change(container, 'policy-max-months', '24');
  await press(container, 'Lưu chính sách cho thuê');
  assert.equal(posts, 1);
});

test('PropertyDetailPage: whole-property rent is sent once and the page stays while it reloads', async (t) => {
  let posts = 0;
  let reads = 0;
  const gate = deferred<Response>();
  const { container } = await openDetail(t, (path, init) => {
    if (path.endsWith('/monthly-rent') && init?.method === 'POST') {
      posts++;
      return gate.promise;
    }
    if (path.endsWith('/media'))
      return Response.json({ coverMediaId: null, items: [] });
    if (path.endsWith('/service-prices')) return Response.json([]);
    if (path.endsWith('/rental-policy')) return Response.json(policy);
    return ++reads > 1
      ? new Promise<Response>(() => {})
      : Response.json(detail({ propertyTypeCode: 'VILLA' }));
  });
  await change(container, 'whole-rent-amount', '9000000');
  const save = findButton(container, 'Lưu giá thuê nguyên căn');
  await act(async () => {
    save?.click();
    save?.click();
  });
  assert.equal(posts, 1);
  await act(async () =>
    gate.resolve(Response.json({ id: propertyId, monthlyRent: 9_000_000 })),
  );
  await flushUi();
  assert.equal(reads, 2);
  assert.match(container.textContent, /Đã cập nhật giá thuê tháng/);
  assert.match(container.textContent, /Khu trọ Bình Minh/);
});

test('PropertyDetailPage: after approval the applicant can take the new landlord rights', async (t) => {
  let approved = false;
  const { container } = await openDetail(
    t,
    (path) => {
      if (path.endsWith('/media'))
        return Response.json({ coverMediaId: null, items: [] });
      if (path.endsWith('/service-prices')) return Response.json([]);
      if (path.endsWith('/rental-policy')) return Response.json(policy);
      return Response.json(detail());
    },
    () =>
      approved
        ? landlordWorkspaces
        : { ...landlordWorkspaces, allowedWorkspaces: ['tenant'] },
  );
  assert.ok(!findButton(container, 'Công khai tài sản'));
  approved = true;
  await press(container, 'Cập nhật quyền Chủ trọ');
  assert.ok(findButton(container, 'Công khai tài sản'));
});

test('propertyApi: the catalogue is read with the site cookie and without a token', async () => {
  const sent: RequestInit[] = [];
  const fetcher: typeof fetch = (input, init) => {
    sent.push(init ?? {});
    return catalog(input, init);
  };
  await getPropertyTypes(undefined, fetcher);
  await getProvinces(undefined, fetcher);
  await getWardsByProvince('01', undefined, fetcher);
  await getContractTemplates(undefined, fetcher);
  assert.equal(sent.length, 4);
  for (const init of sent) {
    // Cloudflare Access on Development needs its cookie on these requests.
    assert.equal(init.credentials, 'same-origin');
    assert.equal(new Headers(init.headers).has('Authorization'), false);
  }
});

async function openResubmission(
  t: Parameters<typeof mount>[0],
  application: object,
  sent: { provinceCode: string; wardCode: string }[] = [],
) {
  const { PropertySubmissionPage } = await loadUi();
  return mount(
    t,
    `/tai-san/${propertyId}/nop-lai`,
    '/tai-san/:propertyId/nop-lai',
    createElement(PropertySubmissionPage, {
      mode: 'resubmit',
      catalogFetcher: catalog,
    }),
    (path, init) => {
      if (path.startsWith('/api/files/')) return receipt();
      if (path.endsWith('/resubmit')) sent.push(JSON.parse(String(init?.body)));
      return Response.json(application);
    },
  );
}
const areaLost = /Chưa lấy lại được tỉnh và xã đã nộp/;

test('PropertySubmissionPage: a resubmission keeps the submitted province and ward', async (t) => {
  const { container } = await openResubmission(
    t,
    detail({ status: 'Rejected' }),
  );
  assert.equal(valueOf(container, 'prop-province'), '01');
  assert.equal(valueOf(container, 'prop-ward'), '00004');
  assert.doesNotMatch(container.textContent, areaLost);
});

for (const [name, provinceCode] of [
  ['no province', undefined],
  ['a province that left the catalogue', '99'],
] as const)
  test(`PropertySubmissionPage: a resubmission with ${name} asks for the area again`, async (t) => {
    const { container } = await openResubmission(t, {
      ...detail({ status: 'Rejected' }),
      provinceCode,
    });
    assert.match(container.textContent, areaLost);
    await change(container, 'prop-province', '01');
    assert.doesNotMatch(container.textContent, areaLost);
    assert.equal(valueOf(container, 'prop-ward'), '');
  });

for (const [name, application, field, message] of [
  [
    'ward',
    detail({ status: 'Rejected', wardCode: '00999' }),
    'prop-ward',
    /Xã, phường đã nộp không còn trong danh mục/,
  ],
  [
    'province',
    { ...detail({ status: 'Rejected' }), provinceCode: '99' },
    'prop-province',
    areaLost,
  ],
] as const)
  test(`PropertySubmissionPage: a ${name} no longer in use is left empty and never sent`, async (t) => {
    const sent: { provinceCode: string; wardCode: string }[] = [];
    const { container } = await openResubmission(t, application, sent);
    assert.match(container.textContent, message);
    await chooseFile(container, 'prop-doc-file');
    assert.equal(valueOf(container, field), '');
    await press(container, 'Gửi lại hồ sơ');
    assert.match(
      container.textContent,
      name === 'ward' ? /Hãy chọn xã hoặc phường/ : /Hãy chọn tỉnh/,
    );
    assert.equal(sent.length, 0);
    if (name === 'province') await change(container, 'prop-province', '01');
    await change(container, 'prop-ward', '00004');
    assert.doesNotMatch(container.textContent, message);
    await press(container, 'Gửi lại hồ sơ');
    assert.deepEqual(
      sent.map(({ provinceCode, wardCode }) => [provinceCode, wardCode]),
      [['01', '00004']],
    );
  });

test('PropertySubmissionPage: the identity check opens beside the form', async (t) => {
  const { container } = await openForm(t, (path) =>
    path.startsWith('/api/files/')
      ? receipt()
      : Response.json({ code: 'property_kyc_required' }, { status: 409 }),
  );
  await press(container, 'Nộp hồ sơ tài sản');
  const link = container
    .querySelectorAll('a')
    .find((item) => item.getAttribute('href') === '/kyc');
  assert.equal(link?.getAttribute('target'), '_blank');
});

const publishLabel = 'Công khai tài sản';
const hideLabel = 'Gỡ công khai tài sản';

// Opens a property whose status the server changes, or not, on a write.
async function openPublication(
  t: Parameters<typeof mount>[0],
  before: string,
  write: (server: { status: string }) => Response,
  read: () => Response | null = () => null,
) {
  const server = { status: before, reads: 0, writes: 0 };
  const { container } = await openDetail(t, (path, init) => {
    if (init?.method && init.method !== 'GET') {
      server.writes++;
      return write(server);
    }
    if (path.endsWith('/media'))
      return Response.json({ coverMediaId: null, items: [] });
    if (path.endsWith('/service-prices')) return Response.json([]);
    if (path.endsWith('/rental-policy')) return Response.json(policy);
    if (path.endsWith('/rooms')) return Response.json([]);
    server.reads++;
    return (
      (server.writes > 0 && read()) ||
      Response.json(detail({ status: server.status }))
    );
  });
  return { container, server };
}

for (const [before, after, button, next, shown] of [
  ['Hidden', 'Published', publishLabel, hideLabel, /hiện đang công khai/],
  ['Published', 'Hidden', hideLabel, publishLabel, /hiện đang ẩn/],
] as const) {
  test(`PropertyDetailPage: ${after} with a lost reply shows the recorded status`, async (t) => {
    const { container, server } = await openPublication(t, before, (state) => {
      state.status = after;
      throw new TypeError('network');
    });
    await press(container, button);
    assert.equal(server.reads, 2);
    assert.match(container.textContent, shown);
    assert.ok(findButton(container, next));
    assert.ok(!findButton(container, button));
    assert.doesNotMatch(container.textContent, /Không thể kết nối/);
  });

  test(`PropertyDetailPage: ${after} done elsewhere shows the recorded status`, async (t) => {
    const { container } = await openPublication(t, before, (state) => {
      state.status = after;
      return Response.json(
        { code: 'property_state_conflict' },
        { status: 409 },
      );
    });
    await press(container, button);
    assert.match(container.textContent, shown);
    assert.ok(findButton(container, next));
  });

  test(`PropertyDetailPage: ${after} that never arrived can be sent again`, async (t) => {
    const { container, server } = await openPublication(t, before, () => {
      throw new TypeError('network');
    });
    await press(container, button);
    assert.match(container.textContent, /chưa được ghi nhận/);
    await press(container, button);
    assert.equal(server.writes, 2);
  });
}

test('PropertyDetailPage: an unknown publication stays unknown until the property can be read', async (t) => {
  let broken = true;
  const { container } = await openPublication(
    t,
    'Hidden',
    (state) => {
      state.status = 'Published';
      throw new TypeError('network');
    },
    () => (broken ? new Response(null, { status: 500 }) : null),
  );
  await press(container, publishLabel);
  assert.match(container.textContent, /Chưa rõ yêu cầu/);
  broken = false;
  await press(container, 'Thử lại');
  assert.match(container.textContent, /hiện đang công khai/);
  assert.ok(findButton(container, hideLabel));
});

test('PropertyDetailPage: a missing requirement is still shown without another read', async (t) => {
  const { container, server } = await openPublication(t, 'Hidden', () =>
    Response.json({ code: 'property_cover_required' }, { status: 409 }),
  );
  await press(container, publishLabel);
  assert.match(container.textContent, /cần thêm ít nhất một ảnh bìa/);
  assert.equal(server.reads, 1);
});

for (const [status, offered] of [
  ['Pending', true],
  ['Hidden', false],
  ['Published', false],
] as const)
  test(`PropertyDetailPage: replacing documents of a ${status} property is ${offered ? '' : 'not '}offered`, async (t) => {
    const { container } = await openDetail(t, (path) => {
      if (path.endsWith('/media'))
        return Response.json({ coverMediaId: null, items: [] });
      if (path.endsWith('/service-prices')) return Response.json([]);
      if (path.endsWith('/rental-policy')) return Response.json(policy);
      return Response.json({
        ...detail({ status }),
        screening: 'RequiresReplacement',
      });
    });
    assert.equal(
      container.textContent.includes('Sửa và nộp lại hồ sơ'),
      offered,
    );
  });

test('a failed read says nothing about typed data', async (t) => {
  const { OwnedPropertiesPage } = await loadUi();
  const { container } = await mount(
    t,
    '/tai-san',
    '/tai-san',
    createElement(OwnedPropertiesPage),
    () => new Response(null, { status: 503 }),
  );
  assert.match(container.textContent, /Chưa tải được dữ liệu/);
  assert.doesNotMatch(container.textContent, /Dữ liệu bạn nhập/);
  for (const [status, code] of [
    [503, 'session_check_interrupted'],
    [429, 'request_failed'],
  ] as const)
    assert.match(
      propertyLoadErrorMessage(new IdentityError(status, code)),
      /^Chưa tải được dữ liệu/,
      code,
    );
  // A reason that the server names stays.
  assert.equal(
    propertyLoadErrorMessage(
      new IdentityError(503, 'file_storage_unavailable'),
    ),
    'Kho lưu trữ tệp đang tạm gián đoạn. Hãy thử lại sau.',
  );
  assert.match(
    propertyLoadErrorMessage(new IdentityError(404, 'property_not_found')),
    /Không tìm thấy tài sản/,
  );
});

test('OwnedPropertiesPage: the page after exactly 25 properties says so and leads back', async (t) => {
  const { OwnedPropertiesPage } = await loadUi();
  const { container } = await mount(
    t,
    '/tai-san',
    '/tai-san',
    createElement(OwnedPropertiesPage),
    (path) =>
      Response.json(
        path.includes('offset=25')
          ? []
          : Array.from({ length: 25 }, (_, index) => ({
              id: `p-${index}`,
              name: `Khu trọ ${index}`,
              status: 'Hidden',
              version: 1,
            })),
      ),
  );
  await press(container, 'Trang sau');
  assert.match(container.textContent, /Không còn hồ sơ nào/);
  assert.doesNotMatch(container.textContent, /Chưa có hồ sơ tài sản nào/);
  await press(container, 'Trang trước');
  assert.match(container.textContent, /Khu trọ 24/);
});

test('PropertyDetailPage: an image attached by a request with a lost reply joins the gallery', async (t) => {
  let attached = false;
  const { container } = await openDetail(t, (path, init) => {
    if (path.startsWith('/api/files/')) return receipt();
    if (path.endsWith('/media') && init?.method === 'POST') {
      if (attached)
        return Response.json(
          { code: 'listing_media_duplicate_object' },
          { status: 409 },
        );
      attached = true;
      throw new TypeError('network');
    }
    if (path.endsWith('/media'))
      return Response.json(
        attached
          ? {
              coverMediaId: 'm1',
              items: [
                { id: 'm1', mediaType: 'Image', isCover: true, url: '/a.png' },
              ],
            }
          : { coverMediaId: null, items: [] },
      );
    if (path.endsWith('/service-prices')) return Response.json([]);
    if (path.endsWith('/rental-policy')) return Response.json(policy);
    if (path.endsWith('/rooms')) return Response.json([]);
    return Response.json(detail());
  });
  await chooseFile(container, 'prop-media-upload', imageFile());
  await press(container, 'Thử gắn lại ảnh vừa tải');
  assert.ok(findButton(container, 'Xóa ảnh'));
  assert.ok(!findButton(container, 'Thử gắn lại ảnh vừa tải'));
  assert.doesNotMatch(container.textContent, /đã được gắn trước đó/);
});

const otherId = 'cccccccc-1111-2222-3333-555555555555';

// Opens the detail page with a button that leads to another property.
async function openAddress(
  t: Parameters<typeof mount>[0],
  catalogFetcher: typeof fetch,
  overrides: object = {},
) {
  const { PropertyDetailPage } = await loadUi();
  function Page() {
    const navigate = useNavigate();
    return createElement(
      'div',
      null,
      createElement(
        'button',
        { type: 'button', onClick: () => void navigate(`/tai-san/${otherId}`) },
        'Hồ sơ khác',
      ),
      createElement(PropertyDetailPage, { catalogFetcher }),
    );
  }
  const { container } = await mount(
    t,
    `/tai-san/${propertyId}`,
    '/tai-san/:propertyId',
    createElement(Page),
    (path) => {
      if (path.endsWith('/media'))
        return Response.json({ coverMediaId: null, items: [] });
      if (path.endsWith('/service-prices')) return Response.json([]);
      if (path.endsWith('/rental-policy')) return Response.json(policy);
      if (path.endsWith('/rooms')) return Response.json([]);
      return Response.json(
        path.endsWith(otherId)
          ? {
              ...detail({ id: otherId, wardCode: '00777' }),
              provinceCode: '02',
            }
          : detail(overrides),
      );
    },
  );
  const address = () =>
    container
      .querySelectorAll('dd')
      .find((item) => item.textContent.startsWith('45 Lê Lợi'))?.textContent;
  return { container, address };
}

test('PropertyDetailPage: the address names the ward and the province', async (t) => {
  const { address } = await openAddress(t, catalog);
  assert.equal(address(), '45 Lê Lợi, Phường Ba Đình, Hà Nội');
});

test('PropertyDetailPage: a ward out of use keeps its code in the address', async (t) => {
  const { address } = await openAddress(t, catalog, { wardCode: '00999' });
  assert.equal(address(), '45 Lê Lợi, mã xã, phường 00999');
});

for (const [name, list] of [
  ['is still loading', () => new Promise<Response>(() => {})],
  ['cannot be read', async () => new Response(null, { status: 500 })],
] as const) {
  test(`PropertyDetailPage: the page works while the ward list ${name}`, async (t) => {
    const { container, address } = await openAddress(t, (input, init) =>
      String(input).endsWith('/wards') ? list() : catalog(input, init),
    );
    assert.equal(address(), '45 Lê Lợi, mã xã, phường 00004');
    assert.ok(findButton(container, 'Công khai tài sản'));
    assert.doesNotMatch(container.textContent, /Không thể kết nối/);
  });

  test(`PropertyDetailPage: the ward is named when the province list ${name}`, async (t) => {
    const { address } = await openAddress(t, (input, init) =>
      String(input).endsWith('/provinces') ? list() : catalog(input, init),
    );
    assert.equal(address(), '45 Lê Lợi, Phường Ba Đình');
  });
}

test('PropertyDetailPage: another property never shows the area of the one before', async (t) => {
  const { container, address } = await openAddress(t, (input, init) =>
    String(input).endsWith('/02/wards')
      ? new Promise<Response>(() => {})
      : catalog(input, init),
  );
  assert.match(address() ?? '', /Phường Ba Đình/);
  await press(container, 'Hồ sơ khác');
  assert.equal(address(), '45 Lê Lợi, mã xã, phường 00777');
});
