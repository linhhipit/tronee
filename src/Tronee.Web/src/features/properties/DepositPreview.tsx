import { useEffect, useState } from 'react';
import type { AccountRequest } from '../identity/accountRequest';
import { formatMoneyVnd } from './propertyApi';
import type { DepositMode, RoomDetail } from './propertyTypes';
import { listOwnedRooms } from './roomApi';

const roomRents = (room: RoomDetail) =>
  room.pricingMode === 'Fixed'
    ? room.monthlyRent === null
      ? []
      : [room.monthlyRent]
    : room.priceTiers.map((tier) => tier.monthlyRent);

// An estimate from the saved rents. The server fixes the real deposit when a
// tenant sends a request, so nothing here is sent.
export function DepositPreview({
  request,
  propertyId,
  byRoom,
  wholeRent,
  mode,
  months,
  amount,
}: {
  readonly request: AccountRequest;
  readonly propertyId: string;
  readonly byRoom: boolean;
  readonly wholeRent: number | null;
  readonly mode: DepositMode;
  readonly months: string;
  readonly amount: string;
}) {
  const [loaded, setLoaded] = useState<readonly number[] | 'failed' | null>(
    null,
  );
  const needsRooms = byRoom && mode === 'ByRentMonths';
  useEffect(() => {
    if (!needsRooms) return;
    const controller = new AbortController();
    const { signal } = controller;
    listOwnedRooms(request, propertyId, signal).then(
      (rooms) => {
        if (!signal.aborted) setLoaded(rooms.flatMap(roomRents));
      },
      () => {
        if (!signal.aborted) setLoaded('failed');
      },
    );
    return () => controller.abort();
  }, [needsRooms, propertyId, request]);

  const rents = byRoom ? loaded : wholeRent === null ? [] : [wholeRent];
  return (
    <p className="prop-muted so-tien" id="policy-deposit-preview">
      {describe(mode, Number(months), Number(amount), rents, byRoom)}
    </p>
  );
}

function describe(
  mode: DepositMode,
  months: number,
  amount: number,
  rents: readonly number[] | 'failed' | null,
  byRoom: boolean,
) {
  if (mode === 'FixedAmount')
    return amount > 0
      ? `Cọc dự tính: ${formatMoneyVnd(amount)}${byRoom ? ' cho mỗi phòng' : ''}, không đổi theo giá thuê.`
      : 'Nhập số tiền cọc để xem dự tính.';
  if (!Number.isInteger(months) || months <= 0)
    return 'Nhập số tháng đặt cọc để xem dự tính.';
  if (rents === null) return 'Đang tính cọc theo giá phòng…';
  if (rents === 'failed')
    return 'Chưa đọc được giá phòng nên chưa dự tính được tiền cọc.';
  if (rents.length === 0)
    return `Chưa có ${byRoom ? 'giá phòng' : 'giá thuê'} để dự tính tiền cọc.`;
  const lowest = Math.min(...rents);
  const highest = Math.max(...rents);
  const sum = (rent: number) =>
    `${formatMoneyVnd(rent * months)} (${months} tháng × ${formatMoneyVnd(rent)})`;
  return lowest === highest
    ? `Cọc dự tính: ${sum(lowest)}.`
    : `Cọc dự tính theo giá phòng và số người: từ ${sum(lowest)} đến ${sum(highest)}.`;
}
