import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { createElement, type ReactNode } from 'react';
import type { AccountRequest } from '../../src/features/identity/accountRequest.ts';
import {
  groupServicePrices,
  parseUnitPrice,
  vietnamDays,
} from '../../src/features/properties/servicePriceApi.ts';
import {
  change,
  findButton,
  loadUi,
  mount,
  press,
  propertyId,
  valueOf,
} from './support.ts';

const types = [
  { id: 'power', name: 'Điện', meterUnit: 'kWh' },
  { id: 'net', name: 'Internet', meterUnit: null },
  { id: 'water', name: 'Nước', meterUnit: 'm3' },
];
const price = (
  serviceTypeId: string,
  unitPrice: number,
  effectiveFrom: string,
  effectiveTo: string | null = null,
  pricingUnit = 'MeterReading',
) => ({ serviceTypeId, pricingUnit, unitPrice, effectiveFrom, effectiveTo });
type Price = ReturnType<typeof price>;
const root = `/api/properties/${propertyId}/service-prices`;

async function show(
  t: TestContext,
  prices: Price[],
  post: (path: string, body: unknown) => Response = () => Response.json({}),
  catalog: () => Response = () => Response.json(types),
) {
  // Half past midnight on the first of January in Vietnam, still December in UTC.
  t.mock.timers.enable({
    apis: ['Date'],
    now: Date.parse('2026-12-31T17:30:00Z'),
  });
  await loadUi();
  const { PropertyServicePrices } =
    (await import('../../src/features/properties/PropertyServicePrices.tsx')) as unknown as {
      PropertyServicePrices: (props: {
        request: AccountRequest;
        propertyId: string;
        catalogFetcher: typeof fetch;
      }) => ReactNode;
    };
  const sent: { path: string; body: unknown }[] = [];
  const catalogFetcher = (async () => catalog()) as typeof fetch;
  const { container } = await mount(
    t,
    '/x',
    '/x',
    (request) =>
      createElement(PropertyServicePrices, {
        request,
        propertyId,
        catalogFetcher,
      }),
    (path, init) => {
      if (init?.method !== 'POST') return Response.json(prices);
      const body: unknown = JSON.parse(String(init.body));
      sent.push({ path, body });
      return post(path, body);
    },
  );
  return { container, sent };
}

test('days follow the calendar of Vietnam and cross the year', () => {
  assert.deepEqual(vietnamDays(Date.parse('2026-12-31T16:59:59Z')), {
    today: '2026-12-31',
    nextMonth: '2027-01-01',
  });
  assert.deepEqual(vietnamDays(Date.parse('2026-12-31T17:00:00Z')), {
    today: '2027-01-01',
    nextMonth: '2027-02-01',
  });
});

test('a unit price is read in Vietnamese notation and zero is refused', () => {
  for (const [text, value] of [
    ['4.000', 4000],
    ['4000', 4000],
    ['1.250.000', 1_250_000],
    ['2.927,5', 2927.5],
  ] as const)
    assert.equal(parseUnitPrice(text), value, text);
  for (const text of ['', '0', '0,00', '-1', '4.00', '4,000', '4000.5', 'abc'])
    assert.equal(parseUnitPrice(text), null, text);
});

test('a price ends on the day before its end day', () => {
  const rows = [
    price('power', 3500, '2026-10-01', '2027-01-01'),
    price('power', 4000, '2027-01-01', '2027-02-01'),
    price('power', 4500, '2027-02-01'),
  ] as Parameters<typeof groupServicePrices>[0];
  const [group] = groupServicePrices(rows, '2027-01-01');
  assert.equal(group?.current?.unitPrice, 4000);
  assert.deepEqual(
    group?.upcoming.map((item) => item.unitPrice),
    [4500],
  );
  assert.deepEqual(
    group?.past.map((item) => item.unitPrice),
    [3500],
  );
});

// The text of the element with the keyboard focus, null when it left the page.
function focused(container: Awaited<ReturnType<typeof show>>['container']) {
  const active = container.ownerDocument.activeElement;
  let node: { parentNode: unknown } | null = active;
  while (node && node !== container) node = node.parentNode as typeof node;
  return node && active ? active.textContent : null;
}

test('the keyboard focus stays with the prices when a button goes away', async (t) => {
  const { container } = await show(t, [price('power', 4000, '2026-10-01')]);
  await press(container, 'Thêm giá dịch vụ');
  assert.equal(focused(container), 'Thêm giá dịch vụ');
  await press(container, 'Hủy');
  assert.equal(focused(container), 'Giá dịch vụ');
  await press(container, 'Ngừng thu Điện');
  assert.equal(focused(container), 'Xác nhận ngừng thu Điện');
  await press(container, 'Tiếp tục thu');
  assert.equal(focused(container), 'Giá dịch vụ');
  await press(container, 'Ngừng thu Điện');
  await press(container, 'Xác nhận ngừng thu');
  assert.match(container.textContent, /Đã lưu/);
  assert.equal(focused(container), 'Giá dịch vụ');
});

test('current, upcoming and past prices are shown, and an upcoming one is locked', async (t) => {
  const { container } = await show(t, [
    price('power', 3500, '2026-10-01', '2027-01-01'),
    price('power', 4000, '2027-01-01', '2027-02-01'),
    price('power', 4500.5, '2027-02-01'),
  ]);
  const text = container.textContent;
  assert.match(
    text,
    /Đang áp dụng4\.000 ₫ mỗi kWh, theo đồng hồĐến hết 31\/01\/2027/,
  );
  assert.match(text, /Sắp áp dụng, từ 01\/02\/20274\.500,5 ₫ mỗi kWh/);
  assert.match(text, /3\.500 ₫.*từ 01\/10\/2026 đến hết 31\/12\/2026/);
  assert.match(text, /Chưa sửa hay rút được giá sắp áp dụng/);
  assert.equal(findButton(container, 'Đổi giá Điện'), null);
  assert.equal(findButton(container, 'Ngừng thu Điện'), null);
  // Services without a price are not charges and are not listed as such.
  assert.doesNotMatch(text, /Nước|Internet/);
});

test('a first price is reviewed before it is sent, without closing another', async (t) => {
  const { container, sent } = await show(t, []);
  assert.match(container.textContent, /Chưa thu dịch vụ nào/);
  await press(container, 'Thêm giá dịch vụ');
  assert.equal(valueOf(container, 'service-price-unit'), 'MeterReading');
  await change(container, 'service-price-type', 'net');
  assert.equal(valueOf(container, 'service-price-unit'), 'PerMonth');
  assert.doesNotMatch(container.textContent, /Theo chỉ số đồng hồ/);

  await change(container, 'service-price-amount', '0');
  await press(container, 'Xem lại giá');
  assert.match(container.textContent, /Nhập đơn giá lớn hơn 0/);

  await change(container, 'service-price-amount', '100.000');
  await press(container, 'Xem lại giá');
  assert.match(
    container.textContent,
    /Dịch vụInternetĐơn giá và cách tính100\.000 ₫ mỗi thángBắt đầu áp dụng01\/02\/2027/,
  );
  assert.match(container.textContent, /chưa sửa hay rút được giá này/);
  assert.deepEqual(sent, []);

  await press(container, 'Sửa lại');
  assert.equal(valueOf(container, 'service-price-amount'), '100.000');
  await press(container, 'Xem lại giá');
  await press(container, 'Lưu giá dịch vụ');
  assert.deepEqual(sent, [
    {
      path: `${root}/net`,
      body: {
        pricingUnit: 'PerMonth',
        unitPrice: 100_000,
        effectiveFrom: '2027-02-01',
        closePreviousPrice: false,
      },
    },
  ]);
  assert.match(
    container.textContent,
    /Đã lưu giá Internet, áp dụng từ 01\/02\/2027/,
  );
});

test('a changed price closes the one before it', async (t) => {
  const { container, sent } = await show(t, [
    price('power', 4000, '2026-10-01'),
  ]);
  await press(container, 'Đổi giá Điện');
  await change(container, 'service-price-amount', '4.500');
  await press(container, 'Xem lại giá');
  assert.match(
    container.textContent,
    /Giá cũ, đến hết 31\/01\/20274\.000 ₫ mỗi kWh/,
  );
  await press(container, 'Lưu giá dịch vụ');
  assert.deepEqual(sent, [
    {
      path: `${root}/power`,
      body: {
        pricingUnit: 'MeterReading',
        unitPrice: 4500,
        effectiveFrom: '2027-02-01',
        closePreviousPrice: true,
      },
    },
  ]);
});

test('ending a charge asks first and sends the first day without it', async (t) => {
  const { container, sent } = await show(t, [
    price('power', 4000, '2026-10-01'),
  ]);
  await press(container, 'Ngừng thu Điện');
  assert.match(
    container.textContent,
    /áp dụng đến hết 31\/01\/2027.*hóa đơn\. Muốn thu lại, bạn thêm giá mới\./,
  );
  await press(container, 'Tiếp tục thu');
  assert.deepEqual(sent, []);
  await press(container, 'Ngừng thu Điện');
  await press(container, 'Xác nhận ngừng thu');
  assert.deepEqual(sent, [
    { path: `${root}/power/end`, body: { effectiveTo: '2027-02-01' } },
  ]);
  assert.match(container.textContent, /Ngừng thu Điện từ 01\/02\/2027/);
});

test('a service that ends this month can be charged again from the next', async (t) => {
  const { container, sent } = await show(t, [
    price('power', 4000, '2026-10-01', '2027-02-01'),
  ]);
  assert.equal(findButton(container, 'Đổi giá Điện'), null);
  await press(container, 'Thêm giá dịch vụ');
  assert.equal(valueOf(container, 'service-price-type'), 'power');
  await change(container, 'service-price-amount', '4500');
  await press(container, 'Xem lại giá');
  await press(container, 'Lưu giá dịch vụ');
  assert.equal(
    (sent[0]?.body as { closePreviousPrice: boolean }).closePreviousPrice,
    false,
  );
});

test('an overlap is explained beside the reloaded prices', async (t) => {
  const prices: Price[] = [];
  const { container } = await show(t, prices, () => {
    // Another tab saved a price for the same service first.
    prices.push(price('power', 3900, '2027-02-01'));
    return Response.json(
      { code: 'property_service_price_overlap' },
      { status: 409 },
    );
  });
  await press(container, 'Thêm giá dịch vụ');
  await change(container, 'service-price-amount', '4.000');
  await press(container, 'Xem lại giá');
  await press(container, 'Lưu giá dịch vụ');
  // The focus is on the heading, so the message comes before the prices.
  assert.equal(focused(container), 'Giá dịch vụ');
  assert.match(
    container.textContent,
    /đã có một mức giá trong khoảng thời gian đó.*Sắp áp dụng, từ 01\/02\/20273\.900 ₫/s,
  );
  assert.equal(findButton(container, 'Lưu giá dịch vụ'), null);
});

test('a lost reply is not called a failure and the prices are read again', async (t) => {
  const prices: Price[] = [];
  const { container } = await show(t, prices, () => {
    prices.push(price('power', 4000, '2027-02-01'));
    return new Response(null, { status: 502 });
  });
  await press(container, 'Thêm giá dịch vụ');
  await change(container, 'service-price-amount', '4.000');
  await press(container, 'Xem lại giá');
  await press(container, 'Lưu giá dịch vụ');
  assert.match(container.textContent, /Chưa rõ thay đổi đã được lưu hay chưa/);
  assert.match(container.textContent, /Sắp áp dụng, từ 01\/02\/20274\.000 ₫/);
});

test('a saved price is still reported when the prices cannot be read again', async (t) => {
  let saved = false;
  const { container } = await show(
    t,
    [],
    () => {
      saved = true;
      return Response.json({});
    },
    () => (saved ? new Response(null, { status: 503 }) : Response.json(types)),
  );
  await press(container, 'Thêm giá dịch vụ');
  await change(container, 'service-price-amount', '4.000');
  await press(container, 'Xem lại giá');
  await press(container, 'Lưu giá dịch vụ');
  assert.ok(findButton(container, 'Tải lại giá dịch vụ'));
  assert.match(
    container.textContent,
    /Đã lưu giá Điện, áp dụng từ 01\/02\/2027/,
  );
  // Nothing is left to type or to send again: only the prices were not read.
  assert.match(container.textContent, /Chưa tải được dữ liệu/);
  assert.doesNotMatch(container.textContent, /Dữ liệu bạn nhập/);
});

test('a refused price keeps what was typed', async (t) => {
  const { container } = await show(t, [], () =>
    Response.json({ code: 'property_invalid_service_price' }, { status: 400 }),
  );
  await press(container, 'Thêm giá dịch vụ');
  await change(container, 'service-price-amount', '4.000');
  await press(container, 'Xem lại giá');
  await press(container, 'Lưu giá dịch vụ');
  assert.match(container.textContent, /Giá dịch vụ chưa được lưu/);
  await press(container, 'Sửa lại');
  assert.equal(valueOf(container, 'service-price-amount'), '4.000');
});

test('an empty catalogue and a failed load each say so', async (t) => {
  let answer = () => new Response(null, { status: 503 });
  const { container } = await show(
    t,
    [price('old', 5000, '2026-10-01')],
    undefined,
    () => answer(),
  );
  assert.doesNotMatch(container.textContent, /Chưa thu dịch vụ nào/);
  assert.match(container.textContent, /Chưa tải được dữ liệu/);
  answer = () => Response.json([]);
  await press(container, 'Tải lại giá dịch vụ');
  assert.match(container.textContent, /Chưa có loại dịch vụ nào để chọn/);
  // A retired service keeps its price. It can end but cannot get a new one.
  assert.match(
    container.textContent,
    /Dịch vụ đã ngừng cung cấp.*5\.000 ₫ theo chỉ số đồng hồ/,
  );
  assert.ok(findButton(container, 'Ngừng thu Dịch vụ đã ngừng cung cấp'));
  assert.equal(
    findButton(container, 'Đổi giá Dịch vụ đã ngừng cung cấp'),
    null,
  );
  await press(container, 'Ngừng thu Dịch vụ đã ngừng cung cấp');
  assert.match(container.textContent, /không còn tính vào hóa đơn\./);
  assert.doesNotMatch(container.textContent, /Muốn thu lại/);
});
