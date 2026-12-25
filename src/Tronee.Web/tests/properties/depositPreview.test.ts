import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { createElement, type ReactNode } from 'react';
import { loadUi, mount, press, propertyId } from './support.ts';

const room = {
  id: 'r1',
  rentalPropertyId: propertyId,
  roomNumber: '101',
  floor: 1,
  areaM2: 20,
  maxOccupants: 2,
  status: 'Available',
  isPublished: false,
  pricingMode: 'Fixed',
  monthlyRent: 4_000_000 as number | null,
  priceTiers: [] as { occupantCount: number; monthlyRent: number }[],
};
type Props = {
  owned: { rooms: readonly unknown[] | null; error: unknown };
  byRoom: boolean;
  wholeRent: number | null;
  mode: 'ByRentMonths' | 'FixedAmount';
  months: string;
  amount: string;
};
const known = (...rooms: unknown[]) => ({ owned: { rooms, error: null } });

async function preview(t: TestContext, props: Partial<Props>) {
  await loadUi();
  const { DepositPreview } =
    (await import('../../src/features/properties/DepositPreview.tsx')) as unknown as {
      DepositPreview: (props: Props) => ReactNode;
    };
  const { container } = await mount(
    t,
    '/x',
    '/x',
    createElement(DepositPreview, {
      ...known(room),
      byRoom: true,
      wholeRent: null,
      mode: 'ByRentMonths',
      months: '2',
      amount: '',
      ...props,
    }),
    () => new Response(null, { status: 404 }),
  );
  return container.textContent;
}

test('CFG-01: two months of a rent of 4 million is a deposit of 8 million', async (t) => {
  const text = await preview(t, {});
  assert.equal(text, 'Cọc dự tính: 8.000.000 ₫ (2 tháng × 4.000.000 ₫).');
});

test('rooms and tiers with other rents give a range', async (t) => {
  const tiers = {
    ...room,
    pricingMode: 'ByOccupancy',
    monthlyRent: null,
    priceTiers: [
      { occupantCount: 1, monthlyRent: 2_800_000 },
      { occupantCount: 2, monthlyRent: 3_450_000 },
    ],
  };
  const text = await preview(t, known(room, tiers));
  assert.match(
    text,
    /từ 5\.600\.000 ₫ \(2 tháng × 2\.800\.000 ₫\) đến 8\.000\.000 ₫/,
  );
});

test('a whole property uses its own rent', async (t) => {
  const text = await preview(t, {
    byRoom: false,
    wholeRent: 9_000_000,
    months: '1',
  });
  assert.match(text, /9\.000\.000 ₫ \(1 tháng/);
});

test('a fixed amount does not depend on the rent', async (t) => {
  const text = await preview(t, {
    mode: 'FixedAmount',
    amount: '5000000',
  });
  assert.match(text, /5\.000\.000 ₫ cho mỗi phòng, không đổi theo giá thuê/);
});

for (const [name, props, expected] of [
  ['no rent', known(), /Chưa có giá phòng/],
  [
    'an unfinished read',
    { owned: { rooms: null, error: null } },
    /Đang tính cọc/,
  ],
  [
    'a failed read',
    { owned: { rooms: null, error: new Error('read') } },
    /Chưa đọc được giá phòng/,
  ],
  ['half a month', { months: '1.5' }, /Nhập số tháng đặt cọc/],
  ['an empty amount', { mode: 'FixedAmount' }, /Nhập số tiền cọc/],
  ['a term too long', { months: '32768' }, /Số tháng nhập quá lớn/],
  [
    'an amount too large',
    { mode: 'FixedAmount', amount: '1000000000000' },
    /Số tiền nhập quá lớn/,
  ],
  [
    'a deposit too large',
    { byRoom: false, wholeRent: 500_000_000_000 },
    /Số tháng nhập quá lớn/,
  ],
] as const)
  test(`${name} shows no figure`, async (t) => {
    const text = await preview(t, props);
    assert.match(text, expected);
    assert.doesNotMatch(text, /₫/);
  });

test('the longest term still shows a figure', async (t) => {
  assert.match(
    await preview(t, { months: '32767' }),
    /131\.068\.000\.000 ₫ \(32767 tháng/,
  );
});

test('the largest amount still shows a figure', async (t) => {
  assert.match(
    await preview(t, { mode: 'FixedAmount', amount: '999999999999' }),
    /999\.999\.999\.999 ₫/,
  );
});

// Opens the page of a property. Every type is known, so a wrong one would show.
async function openPage(
  t: TestContext,
  property: { propertyTypeCode: string; monthlyRent: number | null },
  rooms: () => Response,
) {
  const { PropertyDetailPage } = await loadUi();
  const catalogs: Record<string, unknown> = {
    'property-types': [
      { code: 'ROOMING_HOUSE', name: 'Khu trọ', rentalMode: 'ByRoom' },
      { code: 'VILLA', name: 'Biệt thự', rentalMode: 'WholeProperty' },
    ],
    'contract-templates': [{ id: 'tpl-1', name: 'Mẫu cơ bản' }],
  };
  let reads = 0;
  const { container } = await mount(
    t,
    `/tai-san/${propertyId}`,
    '/tai-san/:propertyId',
    createElement(PropertyDetailPage, {
      catalogFetcher: (async (input) =>
        Response.json(
          catalogs[String(input).split('/').at(-1)!] ?? [],
        )) as typeof fetch,
    }),
    (path) => {
      if (path.endsWith('/rooms')) {
        reads++;
        return rooms();
      }
      if (path.endsWith('/media'))
        return Response.json({ coverMediaId: null, items: [] });
      if (path.endsWith('/service-prices')) return Response.json([]);
      if (path.endsWith('/rental-policy'))
        return Response.json({
          rentalPropertyId: propertyId,
          minRentalMonths: 6,
          maxRentalMonths: null,
          paymentDay: 5,
          contractTemplateId: 'tpl-1',
          depositMode: 'ByRentMonths',
          depositMonths: 2,
          depositAmount: null,
          rulesText: null,
        });
      return Response.json({
        property: {
          id: propertyId,
          name: 'Nhà mẫu',
          description: 'Mô tả',
          addressLine: 'Số 1',
          wardCode: '00004',
          latitude: 21,
          longitude: 105,
          status: 'Hidden',
          rejectedReason: null,
          reviewedAt: null,
          version: 1,
          evidenceId: 'evidence-1',
          submission: 'FirstProperty',
          ...property,
        },
        applicantCapacity: 'Owner',
        provinceCode: '01',
        documents: [],
        screening: 'Checked',
        screeningSimulated: false,
        screeningNotice: null,
      });
    },
  );
  return { container, reads: () => reads };
}

test('PropertyDetailPage: a whole house previews its own rent and reads no rooms', async (t) => {
  const { container, reads } = await openPage(
    t,
    { propertyTypeCode: 'VILLA', monthlyRent: 9_000_000 },
    () => Response.json([room]),
  );
  assert.match(
    container.textContent,
    /Cọc dự tính: 18\.000\.000 ₫ \(2 tháng × 9\.000\.000 ₫\)/,
  );
  assert.equal(reads(), 0);
});

test('PropertyDetailPage: a rooming house previews its rooms from the read of the room list', async (t) => {
  let answer = () => new Response(null, { status: 503 });
  const { container, reads } = await openPage(
    t,
    { propertyTypeCode: 'ROOMING_HOUSE', monthlyRent: null },
    () => answer(),
  );
  assert.equal(reads(), 1);
  assert.match(container.textContent, /Chưa đọc được giá phòng/);
  answer = () => Response.json([room]);
  await press(container, 'Tải lại danh sách phòng');
  assert.equal(reads(), 2);
  assert.match(container.textContent, /Phòng 101/);
  assert.match(
    container.textContent,
    /Cọc dự tính: 8\.000\.000 ₫ \(2 tháng × 4\.000\.000 ₫\)/,
  );
});
