import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { act, createElement, type ComponentType } from 'react';
import { IdentityError } from '../../src/features/identity/identityApi.ts';
import { useRentalData } from '../../src/features/rentals/useRentalData.ts';
import { loadTsx } from '../identity/dom.ts';
import {
  change,
  deferred,
  findButton,
  mount,
  press,
  propertyId,
  roomId,
  valueOf,
  type FakeElement,
} from '../properties/support.ts';
import {
  addMonths,
  periodError,
} from '../../src/features/rentals/rentalText.ts';

const requestId = 'aaaaaaaa-1111-2222-3333-444444444444';
const place = {
  propertyId,
  roomId,
  propertyName: 'Nhà trọ Hoa Sữa',
  roomNumber: '101',
  addressLine: '12 Đường Mẫu',
  wardName: 'Xã Mẫu',
  provinceName: 'Tỉnh Mẫu',
};
const offer = {
  place,
  maxOccupants: 2,
  minimumMonths: 1,
  maximumMonths: 12,
  paymentDay: 5,
  rulesText: 'Giữ yên tĩnh.',
  earliestStartDate: '2026-12-24',
  prices: [
    { occupants: 1, monthlyRent: 3_000_000, depositAmount: 6_000_000 },
    { occupants: 2, monthlyRent: 4_000_000, depositAmount: 8_000_000 },
  ],
  acceptsRequests: true,
  isOwner: false,
  hasCurrentKyc: true,
};
const base = {
  id: requestId,
  status: 'Pending',
  place,
  terms: {
    startDate: '2027-01-05',
    endDate: '2027-04-05',
    occupants: 2,
    monthlyRent: 4_000_000,
    depositAmount: 8_000_000,
    paymentDay: 5,
    rulesText: 'Giữ yên tĩnh.',
  },
  rejectedReason: null,
  deposit: null,
  createdAt: '2026-12-24T03:00:00Z',
  updatedAt: '2026-12-24T03:00:00Z',
};
const mine = { ...base, canWithdraw: true };
const received = {
  ...base,
  applicantDisplayName: 'Mèo Xanh',
  canDecide: true,
};
const held = {
  status: 'Accepted',
  deposit: {
    status: 'PendingPayment',
    paymentDeadlineAt: '2026-12-25T03:00:00Z',
  },
};
const page = (items: object[], total = items.length, offset = 0) => ({
  items,
  total,
  offset,
  limit: 20,
});
const problem = (status: number, code: string) =>
  Response.json({ code }, { status });

type Side = 'tenant' | 'landlord';
async function open(
  t: TestContext,
  kind: 'send' | 'list' | 'detail',
  answer: (path: string, init?: RequestInit) => Response | Promise<Response>,
  side: Side = 'tenant',
) {
  loadTsx();
  const [send, list, detail, shell] = await Promise.all([
    import('../../src/features/rentals/SendRentalRequestPage.tsx'),
    import('../../src/features/rentals/RentalRequestsPage.tsx'),
    import('../../src/features/rentals/RentalRequestPage.tsx'),
    import('../../src/shell/WebShell.tsx'),
  ]);
  const pages = {
    send: [
      `/yeu-cau-thue/gui/${propertyId}/phong/${roomId}`,
      '/yeu-cau-thue/gui/:propertyId/phong/:roomId',
      send.SendRentalRequestPage,
    ],
    list: ['/list', '/list', list.RentalRequestsPage],
    detail: [
      `/detail/${requestId}`,
      '/detail/:requestId',
      detail.RentalRequestPage,
    ],
  } as const;
  const [path, route, component] = pages[kind];
  const sent: { path: string; method: string; body: unknown }[] = [];
  const { container } = await mount(
    t,
    path,
    route,
    createElement(shell.WebShellProvider, {
      client: null,
      auth: undefined,
      children: createElement(
        component as unknown as ComponentType<{ side: Side }>,
        { side },
      ),
    }),
    (to, init) => {
      sent.push({
        path: to,
        method: init?.method ?? 'GET',
        body: init?.body ? JSON.parse(String(init.body)) : null,
      });
      return answer(to, init);
    },
  );
  const writes = () => sent.filter(({ method }) => method === 'POST');
  return { container, sent, writes };
}

async function fill(container: FakeElement) {
  await change(container, 'rental-start', '2027-01-05');
  await change(container, 'rental-end', '2027-04-05');
  await change(container, 'rental-occupants', '2');
}

test('a rental period follows calendar months and the limits of the landlord', () => {
  assert.equal(addMonths('2027-01-31', 1), '2027-02-28');
  assert.equal(addMonths('2026-12-05', 1), '2027-01-05');
  const field = (start: string, end: string) =>
    periodError(offer as never, start, end)?.field ?? null;
  assert.equal(field('2026-12-23', '2027-03-01'), 'start');
  assert.equal(field('', '2027-03-01'), 'start');
  assert.equal(field('2027-01-05', '2027-02-04'), 'end');
  assert.equal(field('2027-01-05', '2027-02-05'), null);
  assert.equal(field('2027-01-05', '2028-01-05'), null);
  assert.equal(field('2027-01-05', '2028-01-06'), 'end');
});

test('a request is sent with the terms on the page and then opens', async (t) => {
  const { container, sent, writes } = await open(t, 'send', (_path, init) =>
    init?.method === 'POST'
      ? Response.json(mine, { status: 201 })
      : Response.json(offer),
  );
  assert.equal(sent[0]?.path, `/api/rental-requests/terms?roomId=${roomId}`);
  assert.match(container.textContent, /Phòng 101, Nhà trọ Hoa Sữa/);
  await press(container, 'Gửi yêu cầu');
  assert.match(container.textContent, /Chọn ngày bắt đầu từ 24\/12\/2026/);
  assert.deepEqual(writes(), []);
  await fill(container);
  assert.match(container.textContent, /4\.000\.000 ₫ mỗi tháng/);
  assert.match(container.textContent, /8\.000\.000 ₫/);
  await press(container, 'Gửi yêu cầu');
  assert.deepEqual(writes(), [
    {
      path: '/api/rental-requests',
      method: 'POST',
      body: {
        roomId,
        startDate: '2027-01-05',
        endDate: '2027-04-05',
        occupants: 2,
        seenTerms: {
          monthlyRent: 4_000_000,
          depositAmount: 8_000_000,
          paymentDay: 5,
          rulesText: 'Giữ yên tĩnh.',
        },
      },
    },
  ]);
  assert.match(
    container.textContent,
    new RegExp(`AT /yeu-cau-thue/${requestId}`),
  );
});

test('changed terms are shown again and the dates stay', async (t) => {
  let current = offer;
  const { container, writes } = await open(t, 'send', (_path, init) => {
    if (init?.method !== 'POST') return Response.json(current);
    current = {
      ...offer,
      prices: offer.prices.map((price) => ({
        ...price,
        monthlyRent: 4_500_000,
      })),
    };
    return problem(409, 'rental_terms_changed');
  });
  await fill(container);
  await press(container, 'Gửi yêu cầu');
  assert.match(container.textContent, /Điều khoản cho thuê vừa thay đổi/);
  assert.match(container.textContent, /4\.500\.000 ₫ mỗi tháng/);
  assert.equal(valueOf(container, 'rental-start'), '2027-01-05');
  assert.equal(writes().length, 1);
  await press(container, 'Gửi yêu cầu');
  assert.equal(
    (writes()[1]?.body as { seenTerms: { monthlyRent: number } }).seenTerms
      .monthlyRent,
    4_500_000,
  );
});

test('terms refused by the server are read again and the dates stay', async (t) => {
  let current: object = offer;
  const { container, writes } = await open(t, 'send', (_path, init) => {
    if (init?.method !== 'POST') return Response.json(current);
    current = { ...offer, minimumMonths: 6 };
    return problem(400, 'rental_invalid_terms');
  });
  await fill(container);
  await press(container, 'Gửi yêu cầu');
  assert.match(container.textContent, /chưa phù hợp với điều kiện cho thuê/);
  assert.equal(valueOf(container, 'rental-start'), '2027-01-05');
  assert.equal(valueOf(container, 'rental-end'), '2027-04-05');
  assert.equal(writes().length, 1);
  // The new shortest period is on the page, so the same dates are not sent again.
  await press(container, 'Gửi yêu cầu');
  assert.equal(writes().length, 1);
  await change(container, 'rental-end', '2027-07-05');
  await press(container, 'Gửi yêu cầu');
  assert.equal(writes().length, 2);
});

test('a failed reload keeps the form and says so', async (t) => {
  let broken = false;
  const { container } = await open(t, 'send', (_path, init) => {
    if (init?.method === 'POST') {
      broken = true;
      return problem(409, 'rental_terms_changed');
    }
    return broken ? new Response(null, { status: 503 }) : Response.json(offer);
  });
  await fill(container);
  await press(container, 'Gửi yêu cầu');
  assert.match(container.textContent, /Chưa tải được dữ liệu/);
  assert.equal(valueOf(container, 'rental-start'), '2027-01-05');
  broken = false;
  await press(container, 'Thử lại');
  assert.doesNotMatch(container.textContent, /Chưa tải được dữ liệu/);
  assert.equal(valueOf(container, 'rental-end'), '2027-04-05');
});

test('a lost answer says that sending again is safe', async (t) => {
  const { container } = await open(t, 'send', (_path, init) => {
    if (init?.method === 'POST') throw new TypeError('offline');
    return Response.json(offer);
  });
  await fill(container);
  await press(container, 'Gửi yêu cầu');
  assert.match(container.textContent, /không tạo yêu cầu trùng/);
  assert.ok(findButton(container, 'Gửi yêu cầu'));
});

for (const [name, change, text] of [
  ['no KYC', { hasCurrentKyc: false }, /Cần xác minh danh tính/],
  ['the own place', { isOwner: true }, /tài sản của bạn/],
  ['a closed place', { acceptsRequests: false }, /chưa nhận yêu cầu thuê/],
] as const)
  test(`the form is closed for ${name}`, async (t) => {
    const { container } = await open(t, 'send', () =>
      Response.json({ ...offer, ...change }),
    );
    assert.match(container.textContent, text);
    assert.equal(findButton(container, 'Gửi yêu cầu'), null);
  });

test('a place that is not public and a failed load are explained', async (t) => {
  let broken = false;
  const { container } = await open(t, 'send', () =>
    broken ? Response.json(offer) : problem(404, 'rental_place_not_found'),
  );
  assert.match(container.textContent, /Không tìm thấy chỗ thuê này/);
  broken = true;
  await press(container, 'Thử lại');
  assert.ok(findButton(container, 'Gửi yêu cầu'));
});

test('lists show the empty, error, filter and next page states', async (t) => {
  let result = () => Response.json(page([]));
  const { container, sent } = await open(t, 'list', () => result());
  assert.match(container.textContent, /Bạn chưa gửi yêu cầu thuê nào/);
  result = () => new Response(null, { status: 500 });
  await change(container, 'rental-status', 'Pending');
  assert.equal(
    sent.at(-1)?.path,
    '/api/rental-requests?offset=0&status=Pending',
  );
  assert.match(container.textContent, /Chưa tải được dữ liệu/);
  result = () => Response.json(page([mine], 21));
  await press(container, 'Thử lại');
  assert.match(
    container.textContent,
    /Từ 05\/01\/2027 đến 05\/04\/2027, 2 người/,
  );
  assert.doesNotMatch(container.textContent, /Tên hiển thị/);
  await press(container, 'Trang sau');
  assert.equal(
    sent.at(-1)?.path,
    '/api/rental-requests?offset=20&status=Pending',
  );
});

test('the landlord sees the display name or a neutral word', async (t) => {
  const { container, sent } = await open(
    t,
    'list',
    () =>
      Response.json(
        page([received, { ...received, applicantDisplayName: null }]),
      ),
    'landlord',
  );
  assert.equal(sent[0]?.path, '/api/landlord/rental-requests?offset=0');
  assert.match(container.textContent, /Tên hiển thị: Mèo Xanh/);
  assert.match(container.textContent, /Tên hiển thị: Người thuê/);
  assert.doesNotMatch(container.textContent, /xác minh danh tính/i);
});

test('accepting asks first, holds the place and offers no payment', async (t) => {
  const { container, writes } = await open(
    t,
    'detail',
    (_path, init) =>
      Response.json(
        init?.method === 'POST'
          ? { ...received, ...held, canDecide: false }
          : received,
      ),
    'landlord',
  );
  await press(container, 'Chấp nhận');
  assert.deepEqual(writes(), []);
  assert.match(
    container.textContent,
    /giữ chỗ này cho người thuê trong 24 giờ/,
  );
  await press(container, 'Xác nhận chấp nhận');
  assert.deepEqual(writes(), [
    {
      path: `/api/landlord/rental-requests/${requestId}/accept`,
      method: 'POST',
      body: {},
    },
  ]);
  assert.match(container.textContent, /Đã chấp nhận, đang giữ chỗ/);
  assert.match(container.textContent, /Thanh toán cọc chưa mở trên Tronee\./);
  // Writing to the tenant is the only thing left to do here.
  assert.deepEqual(
    container.querySelectorAll('button').map((b) => b.textContent.trim()),
    ['Nhắn khách'],
  );
});

test('rejecting needs a reason', async (t) => {
  const { container, writes } = await open(
    t,
    'detail',
    (_path, init) =>
      Response.json(
        init?.method === 'POST'
          ? {
              ...received,
              status: 'Rejected',
              rejectedReason: 'Phòng cần sửa.',
              canDecide: false,
            }
          : received,
      ),
    'landlord',
  );
  await press(container, 'Từ chối');
  await press(container, 'Xác nhận từ chối');
  assert.match(container.textContent, /Hãy nhập lý do từ chối/);
  assert.deepEqual(writes(), []);
  await change(container, 'rental-reason', ' Phòng cần sửa. ');
  await press(container, 'Xác nhận từ chối');
  assert.deepEqual(writes()[0]?.body, { reason: 'Phòng cần sửa.' });
  assert.match(container.textContent, /Lý do từ chối: Phòng cần sửa\./);
});

test('a typed reason survives a failed answer and a failed reload', async (t) => {
  let broken = false;
  const { container, writes } = await open(
    t,
    'detail',
    (_path, init) => {
      if (init?.method === 'POST') broken = true;
      return broken
        ? new Response(null, { status: 503 })
        : Response.json(received);
    },
    'landlord',
  );
  await press(container, 'Từ chối');
  await change(container, 'rental-reason', 'Phòng cần sửa.');
  await press(container, 'Xác nhận từ chối');
  assert.match(container.textContent, /Chưa nhận được kết quả/);
  assert.match(container.textContent, /Chưa tải được dữ liệu/);
  assert.match(container.textContent, /Phòng 101, Nhà trọ Hoa Sữa/);
  assert.equal(valueOf(container, 'rental-reason'), 'Phòng cần sửa.');
  broken = false;
  await press(container, 'Thử lại');
  assert.equal(valueOf(container, 'rental-reason'), 'Phòng cần sửa.');
  await press(container, 'Xác nhận từ chối');
  assert.equal(writes().length, 2);
});

// The text of the element with the keyboard focus, null when it left the page.
function focused(container: FakeElement) {
  const active = container.ownerDocument.activeElement;
  let node: { parentNode: unknown } | null = active;
  while (node && node !== container) node = node.parentNode as typeof node;
  return node && active ? active.textContent : null;
}

for (const [side, action, question, confirm] of [
  ['tenant', 'Rút yêu cầu', 'Rút yêu cầu này?', 'Xác nhận rút'],
  ['landlord', 'Chấp nhận', 'Chấp nhận yêu cầu này?', 'Xác nhận chấp nhận'],
  ['landlord', 'Từ chối', 'Từ chối yêu cầu này?', 'Xác nhận từ chối'],
] as const)
  test(`the keyboard focus follows the question: ${action}`, async (t) => {
    const item = side === 'tenant' ? mine : received;
    let answer = () => problem(409, 'rental_state_conflict');
    const { container } = await open(
      t,
      'detail',
      (_path, init) =>
        init?.method === 'POST' ? answer() : Response.json(item),
      side,
    );
    await press(container, action);
    assert.equal(focused(container), question);
    await press(container, 'Quay lại');
    assert.equal(focused(container), action);
    await press(container, action);
    if (action === 'Từ chối')
      await change(container, 'rental-reason', 'Phòng cần sửa.');
    await press(container, confirm);
    // The heading stands above the message about the refused action.
    assert.equal(focused(container), 'Chi tiết yêu cầu thuê');
    assert.match(container.textContent, /Yêu cầu đã đổi trạng thái/);
    answer = () =>
      Response.json({
        ...item,
        status: 'Cancelled',
        canWithdraw: false,
        canDecide: false,
      });
    await press(container, confirm);
    assert.equal(focused(container), 'Chi tiết yêu cầu thuê');
    assert.equal(findButton(container, confirm), null);
  });

test('a request that changed meanwhile is loaded again', async (t) => {
  let changed = false;
  const { container } = await open(t, 'detail', (_path, init) => {
    if (init?.method === 'POST') {
      changed = true;
      return problem(409, 'rental_state_conflict');
    }
    return Response.json(
      changed
        ? {
            ...mine,
            status: 'Rejected',
            rejectedReason: 'Đã có người thuê.',
            canWithdraw: false,
          }
        : mine,
    );
  });
  await press(container, 'Rút yêu cầu');
  await press(container, 'Quay lại');
  await press(container, 'Rút yêu cầu');
  await press(container, 'Xác nhận rút');
  assert.match(container.textContent, /Yêu cầu đã đổi trạng thái/);
  assert.match(container.textContent, /Lý do từ chối: Đã có người thuê\./);
  assert.equal(findButton(container, 'Rút yêu cầu'), null);
});

test('a refused action is not said to show the newest state when the reload fails', async (t) => {
  let broken = false;
  const { container } = await open(t, 'detail', (_path, init) => {
    if (init?.method === 'POST') {
      broken = true;
      return problem(409, 'rental_state_conflict');
    }
    return broken ? new Response(null, { status: 503 }) : Response.json(mine);
  });
  await press(container, 'Rút yêu cầu');
  await press(container, 'Xác nhận rút');
  assert.match(container.textContent, /Yêu cầu đã đổi trạng thái/);
  assert.match(container.textContent, /Chưa tải được dữ liệu/);
  // The page still shows the state from before.
  assert.match(container.textContent, /Phòng 101, Nhà trọ Hoa Sữa/);
  assert.doesNotMatch(container.textContent, /mới nhất/);
});

for (const [status, code] of [
  [403, 'rental_action_forbidden'],
  [404, 'rental_request_not_found'],
] as const)
  test(`a reload refused with ${status} takes the request off the page`, async (t) => {
    let refused = false;
    const { container } = await open(
      t,
      'detail',
      (_path, init) => {
        if (init?.method === 'POST') {
          refused = true;
          return problem(409, 'rental_state_conflict');
        }
        return refused ? problem(status, code) : Response.json(received);
      },
      'landlord',
    );
    await press(container, 'Chấp nhận');
    await press(container, 'Xác nhận chấp nhận');
    assert.doesNotMatch(container.textContent, /Hoa Sữa|Mèo Xanh/);
    assert.deepEqual(
      container.querySelectorAll('button').map((b) => b.textContent.trim()),
      ['Thử lại'],
    );
  });

for (const late of ['an older state', 'an error'] as const)
  test(`a recorded action is not replaced by ${late} that arrives later`, async (t) => {
    const reading = deferred<Response>();
    let reads = 0;
    let writes = 0;
    const { container } = await open(
      t,
      'detail',
      (_path, init) => {
        if (init?.method === 'POST')
          return writes++ === 0
            ? new Response(null, { status: 503 })
            : Response.json({ ...received, ...held, canDecide: false });
        reads++;
        if (reads === 1) return Response.json(received);
        return reads === 2
          ? new Response(null, { status: 503 })
          : reading.promise;
      },
      'landlord',
    );
    await press(container, 'Chấp nhận');
    await press(container, 'Xác nhận chấp nhận');
    await press(container, 'Thử lại');
    await press(container, 'Xác nhận chấp nhận');
    assert.match(container.textContent, /Đã chấp nhận, đang giữ chỗ/);
    await act(async () =>
      reading.resolve(
        late === 'an error'
          ? new Response(null, { status: 503 })
          : Response.json(received),
      ),
    );
    await act(async () => new Promise((done) => setTimeout(done, 20)));
    assert.equal(reads, 3);
    assert.match(container.textContent, /Đã chấp nhận, đang giữ chỗ/);
    assert.equal(findButton(container, 'Chấp nhận'), null);
    assert.doesNotMatch(container.textContent, /Chưa tải được dữ liệu/);
  });

// The hook alone. Each read waits until the test answers it.
async function openData(t: TestContext) {
  const reads: {
    resolve: (value: string) => void;
    reject: (error: unknown) => void;
  }[] = [];
  const load = () =>
    new Promise<string>((resolve, reject) => reads.push({ resolve, reject }));
  let hook!: ReturnType<typeof useRentalData<string>>;
  const Probe = () => {
    hook = useRentalData(load);
    return null;
  };
  await mount(t, '/x', '/x', createElement(Probe), () => Response.json({}));
  return {
    reads,
    hook: () => hook,
    step: (run: () => void) => act(async () => run()),
  };
}

test('an answer from before a recorded result is dropped, also after a reload', async (t) => {
  const { reads, hook, step } = await openData(t);
  await step(() => hook().replace('written'));
  await step(() => reads[0]!.resolve('old'));
  assert.equal(hook().data, 'written');
  await step(() => hook().reload());
  await step(() => hook().replace('written again'));
  await step(() => hook().reload());
  await step(() => reads[1]!.resolve('old'));
  assert.equal(hook().data, 'written again');
  // The read that began after the result is newer than the result.
  await step(() => reads[2]!.resolve('newest'));
  assert.equal(hook().data, 'newest');
  assert.equal(reads.length, 3);
});

for (const [name, error, kept] of [
  ['a lost connection', new TypeError('offline'), true],
  ['an answer that is not JSON', new SyntaxError('json'), true],
  ['an invalid answer', new IdentityError(502, 'response_invalid'), true],
  ['a server failure', new IdentityError(503, 'request_failed'), true],
  ['too many requests', new IdentityError(429, 'request_failed'), true],
  ['an ended session', new IdentityError(401, 'session_invalid'), false],
  ['a missing right', new IdentityError(403, 'request_failed'), false],
  ['a missing request', new IdentityError(404, 'request_failed'), false],
] as const)
  test(`a reload that ends in ${name} ${kept ? 'keeps' : 'drops'} the data`, async (t) => {
    const { reads, hook, step } = await openData(t);
    await step(() => reads[0]!.resolve('shown'));
    await step(() => hook().reload());
    await step(() => reads[1]!.reject(error));
    assert.equal(hook().data, kept ? 'shown' : undefined);
    assert.equal(hook().error, error);
  });

test('an unknown request and an invalid answer are not shown as a request', async (t) => {
  let result = () => problem(404, 'rental_request_not_found');
  const { container } = await open(t, 'detail', () => result());
  assert.match(container.textContent, /Không tìm thấy yêu cầu thuê này/);
  result = () => Response.json({ ...mine, status: 'Paid' });
  await press(container, 'Thử lại');
  assert.match(container.textContent, /Máy chủ trả về dữ liệu chưa đúng/);
});

for (const [side, action, item, label] of [
  ['landlord', 'Nhắn khách', received, 'Nhắn cho Mèo Xanh'],
  ['tenant', 'Nhắn chủ trọ', mine, 'Nhắn cho chủ trọ'],
] as const)
  test(`the ${side} writes from the request, also after a refusal`, async (t) => {
    const chat = 'bbbbbbbb-1111-2222-3333-444444444444';
    let refusal: string | null = 'chat_message_characters_invalid';
    const { container, writes } = await open(
      t,
      'detail',
      (path, init) => {
        if (init?.method !== 'POST') return Response.json(item);
        if (path.endsWith('/from-rental-request'))
          return Response.json({
            id: chat,
            title: 'Mèo Xanh',
            lastMessage: null,
            unreadCount: 0,
            activityAt: '2026-12-24T03:00:00Z',
          });
        if (refusal) return problem(400, refusal);
        const { id, body } = JSON.parse(String(init.body)) as Record<
          string,
          string
        >;
        return Response.json({
          id,
          body,
          isMine: true,
          sentAt: '2026-12-24T03:00:00Z',
          listing: null,
        });
      },
      side,
    );
    await press(container, action);
    // Opening the form writes nothing, so the other side gets no empty conversation.
    assert.equal(writes().length, 0);
    assert.ok(container.textContent.includes(label));
    await press(container, 'Đóng');
    await press(container, action);
    await change(container, 'chat-message', 'Mời bạn xem phòng');
    await press(container, 'Gửi tin nhắn');
    assert.match(container.textContent, /ký tự ẩn/);
    assert.equal(valueOf(container, 'chat-message'), 'Mời bạn xem phòng');
    refusal = null;
    await press(container, 'Gửi tin nhắn');
    const [opened, , , sent] = writes();
    assert.deepEqual(opened, {
      path: '/api/conversations/from-rental-request',
      method: 'POST',
      body: { rentalRequestId: requestId },
    });
    assert.equal(sent?.path, `/api/conversations/${chat}/messages`);
    // No place card: the place may be hidden by now.
    assert.deepEqual(Object.keys(sent?.body as object).sort(), ['body', 'id']);
    assert.ok(!container.textContent.includes(action));
  });
