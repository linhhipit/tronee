import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { createElement, type ReactNode } from 'react';
import type { AccountRequest } from '../../src/features/identity/accountRequest.ts';
import { loadUi, mount, propertyId } from './support.ts';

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
  request: AccountRequest;
  propertyId: string;
  byRoom: boolean;
  wholeRent: number | null;
  mode: 'ByRentMonths' | 'FixedAmount';
  months: string;
  amount: string;
};

async function preview(
  t: TestContext,
  props: Partial<Props>,
  rooms: () => Response = () => Response.json([room]),
) {
  await loadUi();
  const { DepositPreview } =
    (await import('../../src/features/properties/DepositPreview.tsx')) as unknown as {
      DepositPreview: (props: Props) => ReactNode;
    };
  let reads = 0;
  const { container } = await mount(
    t,
    '/x',
    '/x',
    (request) =>
      createElement(DepositPreview, {
        request,
        propertyId,
        byRoom: true,
        wholeRent: null,
        mode: 'ByRentMonths',
        months: '2',
        amount: '',
        ...props,
      }),
    () => {
      reads++;
      return rooms();
    },
  );
  return { text: container.textContent, reads };
}

test('CFG-01: two months of a rent of 4 million is a deposit of 8 million', async (t) => {
  const { text } = await preview(t, {});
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
  const { text } = await preview(t, {}, () => Response.json([room, tiers]));
  assert.match(
    text,
    /từ 5\.600\.000 ₫ \(2 tháng × 2\.800\.000 ₫\) đến 8\.000\.000 ₫/,
  );
});

test('a whole property uses its own rent and reads no rooms', async (t) => {
  const { text, reads } = await preview(t, {
    byRoom: false,
    wholeRent: 9_000_000,
    months: '1',
  });
  assert.match(text, /9\.000\.000 ₫ \(1 tháng/);
  assert.equal(reads, 0);
});

test('a fixed amount does not depend on the rent', async (t) => {
  const { text, reads } = await preview(t, {
    mode: 'FixedAmount',
    amount: '5000000',
  });
  assert.match(text, /5\.000\.000 ₫ cho mỗi phòng, không đổi theo giá thuê/);
  assert.equal(reads, 0);
});

for (const [name, props, rooms, expected] of [
  ['no rent', {}, () => Response.json([]), /Chưa có giá phòng/],
  [
    'a failed read',
    {},
    () => new Response(null, { status: 503 }),
    /Chưa đọc được giá phòng/,
  ],
  [
    'half a month',
    { months: '1.5' },
    () => Response.json([room]),
    /Nhập số tháng đặt cọc/,
  ],
  [
    'an empty amount',
    { mode: 'FixedAmount' },
    () => Response.json([room]),
    /Nhập số tiền cọc/,
  ],
] as const)
  test(`${name} shows no figure`, async (t) => {
    const { text } = await preview(t, props, rooms);
    assert.match(text, expected);
    assert.doesNotMatch(text, /₫/);
  });
