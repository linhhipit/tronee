import { formatMoneyVnd } from './propertyApi';
import type { DepositMode, RoomDetail } from './propertyTypes';
import type { OwnedRooms } from './useOwnedRooms';

// The largest term and amount the server stores.
const maxMonths = 32_767;
const maxVnd = 999_999_999_999;

const roomRents = (room: RoomDetail) =>
  room.pricingMode === 'Fixed'
    ? room.monthlyRent === null
      ? []
      : [room.monthlyRent]
    : room.priceTiers.map((tier) => tier.monthlyRent);

// An estimate from the saved rents. The server fixes the real deposit when a
// tenant sends a request, so nothing here is sent.
export function DepositPreview({
  owned,
  byRoom,
  wholeRent,
  mode,
  months,
  amount,
}: {
  readonly owned: Pick<OwnedRooms, 'rooms' | 'error'>;
  readonly byRoom: boolean;
  readonly wholeRent: number | null;
  readonly mode: DepositMode;
  readonly months: string;
  readonly amount: string;
}) {
  const roomsRents =
    owned.error !== null
      ? 'failed'
      : owned.rooms && owned.rooms.flatMap(roomRents);
  const rents = byRoom ? roomsRents : wholeRent === null ? [] : [wholeRent];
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
  if (mode === 'FixedAmount' && amount > maxVnd)
    return 'Số tiền nhập quá lớn nên chưa dự tính được tiền cọc.';
  if (mode === 'FixedAmount')
    return amount > 0
      ? `Cọc dự tính: ${formatMoneyVnd(amount)}${byRoom ? ' cho mỗi phòng' : ''}, không đổi theo giá thuê.`
      : 'Nhập số tiền cọc để xem dự tính.';
  if (!Number.isInteger(months) || months <= 0)
    return 'Nhập số tháng đặt cọc để xem dự tính.';
  if (months > maxMonths)
    return 'Số tháng nhập quá lớn nên chưa dự tính được tiền cọc.';
  if (rents === null) return 'Đang tính cọc theo giá phòng…';
  if (rents === 'failed')
    return 'Chưa đọc được giá phòng nên chưa dự tính được tiền cọc.';
  if (rents.length === 0)
    return `Chưa có ${byRoom ? 'giá phòng' : 'giá thuê'} để dự tính tiền cọc.`;
  const lowest = Math.min(...rents);
  const highest = Math.max(...rents);
  if (highest * months > maxVnd)
    return 'Số tháng nhập quá lớn nên chưa dự tính được tiền cọc.';
  const sum = (rent: number) =>
    `${formatMoneyVnd(rent * months)} (${months} tháng × ${formatMoneyVnd(rent)})`;
  return lowest === highest
    ? `Cọc dự tính: ${sum(lowest)}.`
    : `Cọc dự tính theo giá phòng và số người: từ ${sum(lowest)} đến ${sum(highest)}.`;
}
