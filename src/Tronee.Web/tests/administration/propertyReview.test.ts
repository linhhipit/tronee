import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { act, createElement, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router';
import { createIdentityApi } from '../../src/features/identity/identityApi.ts';
import { createAccountSession } from '../../src/features/identity/session.ts';
import { loadTsx, type FakeElement } from '../identity/dom.ts';
import {
  fields,
  flushUi,
  installDom,
  nameOf,
  pick,
  press,
  write,
} from './support.ts';

loadTsx();

const { AccountSessionScope } =
  await import('../../src/features/identity/AccountSession.tsx');
const { PropertyReviewPage } =
  await import('../../src/features/administration/PropertyReviewPage.tsx');
const { PropertyReviewQueuePage } =
  await import('../../src/features/administration/PropertyReviewQueuePage.tsx');

const id = 'cccccccc-1111-2222-3333-444444444444';
const documentId = 'dddddddd-1111-2222-3333-444444444444';
const queuePath = '/quan-tri/duyet-tai-san';
const mfaPath = '/xac-thuc-thu';
const api = `/api/admin/property-applications/${id}`;

const property = {
  id,
  name: 'Khu trọ Bình Minh',
  description: 'Gần trường học',
  propertyTypeCode: 'ROOMING_HOUSE',
  addressLine: '45 Lê Lợi',
  wardCode: '00004',
  latitude: 21.03,
  longitude: 105.81,
  status: 'Pending',
  monthlyRent: null,
  rejectedReason: null as string | null,
  reviewedAt: null as string | null,
  version: 3,
  evidenceId: 'eeeeeeee-1111-2222-3333-444444444444',
  submission: 'FirstProperty',
};
const application = {
  property,
  applicantCapacity: 'Owner',
  documents: [
    {
      id: documentId,
      documentType: 'OwnershipCertificate',
      uploadedAt: '2026-12-23T12:00:00Z',
    },
  ],
  screening: 'Checked',
  screeningSimulated: true,
  screeningNotice: 'Mô phỏng, không phải sàng lọc giấy tờ thật',
  applicantVerifiedName: 'Nguyễn Thị Mẫu',
  applicantIdentitySimulated: true,
  applicantIdentityNotice: 'Mô phỏng, không phải xác minh danh tính thật',
  wardName: 'Xã mẫu',
  provinceName: 'Tỉnh mẫu',
};

type Handler = (
  path: string,
  init?: RequestInit,
) => Response | Promise<Response>;

const granted = {
  allowedWorkspaces: ['admin'],
  adminPermissions: ['property-review', 'landlord-verification'],
  requiresAdminMfa: false,
};

function Elsewhere() {
  const { pathname, search } = useLocation();
  return createElement('p', null, `AT ${pathname}${search}`);
}

async function open(
  t: TestContext,
  path: string,
  handler: Handler,
  workspaces: object = granted,
  mfa: { mfaPath?: string } = { mfaPath },
) {
  // Hooks run in order: the page must unmount before the DOM is removed.
  let cleanup = async () => {};
  t.after(() => cleanup());
  const { container, doc } = installDom(t);
  const claims = Buffer.from('{"sid":"s","sub":"admin"}').toString('base64url');
  const session = createAccountSession(
    createIdentityApi(async (input, init) => {
      const url = String(input);
      if (url === '/api/auth/login')
        return Response.json({
          accessToken: ['a', claims, 'b'].join('.'),
          expiresAt: new Date(Date.now() + 60_000).toISOString(),
        });
      if (url === '/api/auth/me')
        return Response.json({
          id: 'admin',
          email: 'admin@example.invalid',
          displayName: 'Admin',
          role: 'Admin',
          verifiedAt: '2026-12-20T08:00:00Z',
        });
      if (url === '/api/auth/workspaces') return Response.json(workspaces);
      if (url.startsWith('/api/auth/'))
        return Response.json({ code: 'session_invalid' }, { status: 401 });
      return handler(url, init);
    }),
    (step) => step(),
  );
  await session.login({
    email: 'admin@example.invalid',
    password: ['synthetic', 'admin', 'password'].join('-'),
  });
  const root = createRoot(container as unknown as HTMLElement);
  const page = (Page: (props: { mfaPath?: string }) => ReactNode) =>
    createElement(Page, mfa);
  await act(async () => {
    root.render(
      createElement(
        AccountSessionScope,
        { session, children: undefined },
        createElement(
          MemoryRouter,
          { initialEntries: [path] },
          createElement(
            Routes,
            null,
            createElement(Route, {
              path: queuePath,
              element: page(PropertyReviewQueuePage),
            }),
            createElement(Route, {
              path: `${queuePath}/:propertyId`,
              element: page(PropertyReviewPage),
            }),
            createElement(Route, {
              path: '*',
              element: createElement(Elsewhere),
            }),
          ),
        ),
      ),
    );
  });
  await flushUi();
  let mounted = true;
  const unmount = async () => {
    if (mounted) await act(async () => root.unmount());
    mounted = false;
  };
  cleanup = async () => {
    await unmount();
    session.dispose();
  };
  return { container, doc, unmount };
}

async function fillApproval(container: FakeElement) {
  await pick(container, 'choice', 0);
  await pick(container, 'authority');
  await write(container, 'reason', 'Giấy tờ khớp địa chỉ');
}

// The value shown beside a label in the list of facts.
function fact(container: FakeElement, label: string) {
  const term = container
    .querySelectorAll('dt')
    .find((item) => item.textContent === label);
  assert.ok(term, label);
  return term.parentElement?.querySelectorAll('dd')[0]?.textContent ?? '';
}

const conflict = (code: string) => Response.json({ code }, { status: 409 });

test('queue labels simulated screening, pages by 25 and opens an application', async (t) => {
  const seen: string[] = [];
  const { container } = await open(t, queuePath, (path) => {
    seen.push(path);
    return Response.json(
      path.endsWith('=0')
        ? Array.from({ length: 25 }, (_, index) => ({
            ...application,
            property: { ...property, id: `p-${index}` },
          }))
        : [],
    );
  });
  assert.match(container.textContent, /Khu trọ Bình Minh/);
  assert.match(container.textContent, /Mô phỏng/);
  assert.equal(
    container.querySelectorAll('a')[0]?.getAttribute('href'),
    `${queuePath}/p-0`,
  );
  await press(container, 'Trang sau');
  assert.match(seen.at(-1) ?? '', /offset=25$/);
  assert.match(container.textContent, /Không còn hồ sơ nào/);
  await press(container, 'Trang trước');
  assert.match(container.textContent, /Khu trọ Bình Minh/);
});

test('queue rejects a malformed item and can retry', async (t) => {
  let bad = true;
  const { container } = await open(t, queuePath, () =>
    Response.json(
      bad ? [{ ...application, property: { ...property, version: '3' } }] : [],
    ),
  );
  assert.match(container.textContent, /không đúng định dạng/);
  bad = false;
  await press(container, 'Tải lại hàng chờ');
  assert.match(container.textContent, /Không có hồ sơ nào đang chờ/);
});

test('a session without MFA gets the MFA link and sends no review request', async (t) => {
  let calls = 0;
  const { container } = await open(
    t,
    `${queuePath}/${id}`,
    () => {
      calls++;
      return Response.json(application);
    },
    { allowedWorkspaces: [], adminPermissions: [], requiresAdminMfa: true },
  );
  assert.equal(calls, 0);
  assert.equal(
    container.querySelectorAll('a')[0]?.getAttribute('href'),
    `${mfaPath}?returnTo=${encodeURIComponent(`${queuePath}/${id}`)}`,
  );
});

test('an account without the permission sees no application', async (t) => {
  const { container } = await open(
    t,
    queuePath,
    () => Response.json([application]),
    { ...granted, adminPermissions: ['catalog'] },
  );
  assert.match(container.textContent, /chưa có quyền duyệt/);
  assert.doesNotMatch(container.textContent, /Bình Minh/);
});

test('an ended session goes to sign-in', async (t) => {
  const { container } = await open(t, `${queuePath}/${id}`, () =>
    Response.json({ code: 'property_sign_in_required' }, { status: 401 }),
  );
  assert.equal(container.textContent, 'AT /dang-nhap');
});

test('approval needs every confirmation, is sent once and shows the server result', async (t) => {
  const sent: unknown[] = [];
  let answer!: (response: Response) => void;
  const { container, doc } = await open(
    t,
    `${queuePath}/${id}`,
    (path, init) => {
      if (path !== `${api}/decision`) return Response.json(application);
      sent.push(JSON.parse(String(init?.body)));
      return new Promise<Response>((resolve) => {
        answer = resolve;
      });
    },
  );
  await press(container, 'Gửi quyết định');
  assert.match(container.textContent, /Chọn duyệt hoặc từ chối/);
  assert.equal(nameOf(doc.activeElement), 'choice');
  await pick(container, 'choice', 0);
  await press(container, 'Duyệt hồ sơ');
  assert.match(container.textContent, /Cần đối chiếu quyền cho thuê/);
  assert.match(container.textContent, /Nhập lý do/);
  assert.equal(sent.length, 0);

  await fillApproval(container);
  await press(container, 'Duyệt hồ sơ', 2);
  assert.deepEqual(sent, [
    {
      expectedVersion: 3,
      evidenceId: property.evidenceId,
      approve: true,
      reason: 'Giấy tờ khớp địa chỉ',
      rentalAuthorityConfirmed: true,
      exceptionReason: null,
    },
  ]);
  assert.doesNotMatch(container.textContent, /Đã duyệt/);
  await act(async () =>
    answer(
      Response.json({
        ...property,
        status: 'Hidden',
        version: 4,
        reviewedAt: '2026-12-24T01:00:00Z',
      }),
    ),
  );
  await flushUi();
  assert.match(container.textContent, /Đã duyệt hồ sơ và cấp quyền Chủ trọ/);
  assert.equal(container.querySelectorAll('form').length, 0);
});

test('manual review needs an exception reason, a rejection never sends one', async (t) => {
  const sent: { exceptionReason: unknown; approve: boolean }[] = [];
  const { container } = await open(t, `${queuePath}/${id}`, (path, init) => {
    if (path !== `${api}/decision`)
      return Response.json({
        ...application,
        screening: 'RequiresManualReview',
      });
    sent.push(JSON.parse(String(init?.body)));
    return conflict('property_evidence_not_ready');
  });
  await fillApproval(container);
  await press(container, 'Duyệt hồ sơ');
  assert.equal(sent.length, 0);
  await write(container, 'exception', 'Đã gọi xác nhận');
  await press(container, 'Duyệt hồ sơ');
  assert.equal(sent[0]?.exceptionReason, 'Đã gọi xác nhận');
  assert.match(container.textContent, /chưa đủ điều kiện xử lý/);

  await pick(container, 'choice', 1);
  await press(container, 'Từ chối hồ sơ');
  assert.equal(sent[1]?.approve, false);
  assert.equal(sent[1]?.exceptionReason, null);
});

test('a second Admin sees the conflict and the recorded decision', async (t) => {
  let decided = false;
  const { container } = await open(t, `${queuePath}/${id}`, (path) => {
    if (path === `${api}/decision`) {
      decided = true;
      return conflict('property_stale_application');
    }
    return Response.json(
      decided
        ? {
            ...application,
            property: {
              ...property,
              version: 4,
              status: 'Rejected',
              rejectedReason: 'Ảnh mờ',
              reviewedAt: '2026-12-24T01:00:00Z',
            },
          }
        : application,
    );
  });
  await fillApproval(container);
  await press(container, 'Duyệt hồ sơ');
  assert.match(container.textContent, /Quyết định của bạn chưa được ghi/);
  assert.match(container.textContent, /Lý do: Ảnh mờ/);
  assert.equal(container.querySelectorAll('form').length, 0);
});

test('after a resubmission the reason stays but the confirmation is asked again', async (t) => {
  const versions: number[] = [];
  const { container } = await open(t, `${queuePath}/${id}`, (path, init) => {
    if (path === `${api}/decision`) {
      versions.push(JSON.parse(String(init?.body)).expectedVersion);
      return conflict('property_stale_application');
    }
    return Response.json({
      ...application,
      property: { ...property, version: 3 + versions.length },
    });
  });
  await fillApproval(container);
  await press(container, 'Duyệt hồ sơ');
  await press(container, 'Duyệt hồ sơ');
  assert.deepEqual(versions, [3]);
  assert.match(container.textContent, /Cần đối chiếu quyền cho thuê/);
  assert.doesNotMatch(container.textContent, /Nhập lý do/);
  await pick(container, 'authority');
  await press(container, 'Duyệt hồ sơ');
  assert.deepEqual(versions, [3, 4]);
});

test('a lost reply is reported as unknown and the application is read again', async (t) => {
  let reads = 0;
  const { container } = await open(t, `${queuePath}/${id}`, (path) => {
    if (path === `${api}/decision`) throw new TypeError('network');
    reads++;
    return Response.json(application);
  });
  await fillApproval(container);
  await press(container, 'Duyệt hồ sơ');
  assert.match(container.textContent, /Chưa rõ quyết định/);
  assert.equal(reads, 2);
});

test('a document opens from memory and its URL is revoked on close and on leaving', async (t) => {
  const revoked: string[] = [];
  let made = 0;
  t.mock.method(URL, 'createObjectURL', () => `blob:${++made}`);
  t.mock.method(URL, 'revokeObjectURL', (url: string) => revoked.push(url));
  const { container, unmount } = await open(t, `${queuePath}/${id}`, (path) =>
    path === `${api}/documents/${documentId}`
      ? new Response('x', { headers: { 'Content-Type': 'image/png' } })
      : Response.json(application),
  );
  await press(container, 'Xem giấy tờ');
  assert.equal(
    container.querySelectorAll('img')[0]?.getAttribute('src'),
    'blob:1',
  );
  await press(container, 'Đóng giấy tờ');
  assert.deepEqual(revoked, ['blob:1']);
  await press(container, 'Xem giấy tờ');
  await unmount();
  assert.deepEqual(revoked, ['blob:1', 'blob:2']);
});

test('a document of an unexpected type is refused', async (t) => {
  const { container } = await open(t, `${queuePath}/${id}`, (path) =>
    path.includes('/documents/')
      ? new Response('<p>', { headers: { 'Content-Type': 'text/html' } })
      : Response.json(application),
  );
  await press(container, 'Xem giấy tờ');
  assert.match(container.textContent, /không đúng định dạng/);
});

test('leaving the page aborts the pending read', async (t) => {
  let signal: AbortSignal | null | undefined;
  const { unmount } = await open(t, `${queuePath}/${id}`, (_path, init) => {
    signal = init?.signal;
    return new Promise<Response>(() => {});
  });
  assert.equal(signal?.aborted, false);
  await unmount();
  assert.equal(signal?.aborted, true);
});

test('without an MFA page the step is described, not linked', async (t) => {
  const { container } = await open(
    t,
    queuePath,
    () => Response.json([]),
    { allowedWorkspaces: [], adminPermissions: [], requiresAdminMfa: true },
    {},
  );
  assert.equal(container.querySelectorAll('a').length, 0);
  assert.match(container.textContent, /hai lớp chưa khả dụng/);
});

test('nothing can be confirmed or sent while a newer version is loading', async (t) => {
  const versions: number[] = [];
  let answer!: (response: Response) => void;
  let reads = 0;
  const { container } = await open(t, `${queuePath}/${id}`, (path, init) => {
    if (path === `${api}/decision`) {
      versions.push(JSON.parse(String(init?.body)).expectedVersion);
      return conflict('property_stale_application');
    }
    if (++reads === 1) return Response.json(application);
    return new Promise<Response>((resolve) => {
      answer = resolve;
    });
  });
  await fillApproval(container);
  await press(container, 'Duyệt hồ sơ');
  assert.equal(reads, 2);
  const during = container.textContent;

  const [box] = fields(container, 'authority') as (FakeElement & {
    checked?: boolean;
  })[];
  assert.ok(box);
  // Clears the box and sets it again, as an Admin would.
  for (const checked of [false, true])
    if (!box.disabled)
      await act(async () => {
        box.checked = checked;
        box.click();
      });
  await act(async () =>
    answer(
      Response.json({
        ...application,
        property: { ...property, version: 4, evidenceId: 'evidence-2' },
      }),
    ),
  );
  await flushUi();
  const after = container.textContent;
  await press(container, 'Duyệt hồ sơ');
  assert.deepEqual(versions, [3]);
  assert.doesNotMatch(during, /bản mới nhất/);
  assert.match(during, /Đang tải lại hồ sơ/);
  assert.match(after, /Dưới đây là bản mới nhất/);
  assert.match(container.textContent, /Cần đối chiếu quyền cho thuê/);
});

test('an Admin who cannot approve a manual check is told so and can only reject', async (t) => {
  const sent: { approve: boolean }[] = [];
  const { container } = await open(
    t,
    `${queuePath}/${id}`,
    (path, init) => {
      if (path === `${api}/decision`) {
        sent.push(JSON.parse(String(init?.body)));
        return Response.json({ ...property, status: 'Rejected', version: 4 });
      }
      return Response.json({
        ...application,
        property: { ...property, submission: 'AdditionalProperty' },
        screening: 'RequiresManualReview',
      });
    },
    { ...granted, adminPermissions: ['property-review'] },
  );
  assert.match(container.textContent, /chưa có quyền xác minh chủ trọ/);
  assert.equal(fields(container, 'choice').length, 1);
  assert.equal(fields(container, 'exception').length, 0);
  await pick(container, 'choice', 0);
  await write(container, 'reason', 'Ảnh mờ');
  await press(container, 'Từ chối hồ sơ');
  assert.deepEqual(
    sent.map(({ approve }) => approve),
    [false],
  );
});

for (const status of [403, 404]) {
  test(`a decision refused with ${status} takes the application off the screen`, async (t) => {
    const { container } = await open(t, `${queuePath}/${id}`, (path) =>
      path === `${api}/decision`
        ? Response.json({ code: 'property_not_found' }, { status })
        : Response.json(application),
    );
    await fillApproval(container);
    await press(container, 'Duyệt hồ sơ');
    assert.doesNotMatch(
      container.textContent,
      /Bình Minh|Lê Lợi|Giấy chứng|Thị Mẫu|Xã mẫu/,
    );
    assert.match(container.textContent, /quyền/);
    assert.equal(container.querySelectorAll('form').length, 0);
  });

  test(`a reload refused with ${status} takes the applicant name off the screen`, async (t) => {
    let reads = 0;
    const { container } = await open(t, `${queuePath}/${id}`, (path) => {
      if (path === `${api}/decision`)
        return conflict('property_stale_application');
      return ++reads === 1
        ? Response.json(application)
        : Response.json({ code: 'property_not_found' }, { status });
    });
    assert.match(container.textContent, /Thị Mẫu/);
    await fillApproval(container);
    await press(container, 'Duyệt hồ sơ');
    assert.equal(reads, 2);
    assert.doesNotMatch(container.textContent, /Thị Mẫu|Xã mẫu/);
  });
}

const nameLabel = 'Tên đã xác minh của người nộp';

test('a simulated applicant name is labelled and named in the authority check', async (t) => {
  const { container } = await open(t, `${queuePath}/${id}`, () =>
    Response.json(application),
  );
  assert.match(fact(container, nameLabel), /Nguyễn Thị Mẫu.*Mô phỏng/);
  assert.match(fact(container, nameLabel), /không phải xác minh danh tính/);
  assert.equal(fact(container, 'Địa chỉ'), '45 Lê Lợi, Xã mẫu, Tỉnh mẫu');
  await pick(container, 'choice', 0);
  const [box] = fields(container, 'authority');
  const hint = container
    .querySelectorAll('small')
    .find(
      (item) =>
        item.getAttribute('id') === box?.getAttribute('aria-describedby'),
    );
  assert.match(hint?.textContent ?? '', /So tên Nguyễn Thị Mẫu với/);
});

test('a name from a real check carries no simulated label', async (t) => {
  const { container } = await open(t, `${queuePath}/${id}`, () =>
    Response.json({
      ...application,
      applicantIdentitySimulated: false,
      applicantIdentityNotice: null,
    }),
  );
  assert.equal(fact(container, nameLabel), 'Nguyễn Thị Mẫu');
});

test('a missing applicant name is stated, also beside the authority check', async (t) => {
  const { container } = await open(t, `${queuePath}/${id}`, () =>
    Response.json({
      ...application,
      applicantVerifiedName: null,
      applicantIdentitySimulated: false,
      applicantIdentityNotice: null,
    }),
  );
  assert.equal(fact(container, nameLabel), 'Chưa có');
  await pick(container, 'choice', 0);
  assert.match(container.textContent, /Chưa có tên đã xác minh để so/);
  assert.doesNotMatch(container.textContent, /null/);
});

test('the ward code stays when the ward has no name', async (t) => {
  const { container } = await open(t, `${queuePath}/${id}`, () =>
    Response.json({ ...application, wardName: null, provinceName: null }),
  );
  assert.equal(fact(container, 'Địa chỉ'), '45 Lê Lợi, mã xã, phường 00004');
});

test('an applicant name without its simulated flag is refused', async (t) => {
  const { container } = await open(t, `${queuePath}/${id}`, () =>
    Response.json({ ...application, applicantIdentitySimulated: undefined }),
  );
  assert.match(container.textContent, /không đúng định dạng/);
  assert.doesNotMatch(container.textContent, /Thị Mẫu/);
});

test('another applicant name on the same version asks for the confirmation again', async (t) => {
  let reads = 0;
  let sent = 0;
  const { container } = await open(t, `${queuePath}/${id}`, (path) => {
    if (path === `${api}/decision`) {
      sent++;
      return conflict('property_state_conflict');
    }
    return Response.json(
      ++reads === 1
        ? application
        : { ...application, applicantVerifiedName: 'Trần Văn Thử' },
    );
  });
  await fillApproval(container);
  await press(container, 'Duyệt hồ sơ');
  assert.match(fact(container, nameLabel), /Trần Văn Thử/);
  await press(container, 'Duyệt hồ sơ');
  assert.equal(sent, 1);
  assert.match(container.textContent, /Cần đối chiếu quyền cho thuê/);
});
