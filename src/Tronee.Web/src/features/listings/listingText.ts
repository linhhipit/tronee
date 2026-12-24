import type { RoomStatus, RoomSummary } from './listingsApi.ts';

const money = new Intl.NumberFormat('vi-VN', { maximumFractionDigits: 0 });
const area = new Intl.NumberFormat('vi-VN', { maximumFractionDigits: 2 });

export const formatVnd = (value: number) => `${money.format(value)} ₫`;
export const formatArea = (value: number) => `${area.format(value)} m²`;

export const roomStatusLabels: Record<RoomStatus, string> = {
  Available: 'Còn trống',
  Reserved: 'Đã giữ chỗ',
  Occupied: 'Đang có người thuê',
  Maintenance: 'Đang bảo trì',
};

export function rentText(monthlyRent: number | null) {
  return monthlyRent ? `${formatVnd(monthlyRent)} mỗi tháng` : 'Chưa có giá';
}

export function roomRentText({
  pricingMode,
  monthlyRent,
  priceTiers,
}: Pick<RoomSummary, 'pricingMode' | 'monthlyRent' | 'priceTiers'>) {
  if (pricingMode === 'Fixed') return rentText(monthlyRent);
  const rents = priceTiers.map((tier) => tier.monthlyRent);
  if (rents.length === 0) return rentText(null);
  const low = Math.min(...rents);
  const high = Math.max(...rents);
  return low === high
    ? rentText(low)
    : `${formatVnd(low)} đến ${formatVnd(high)} mỗi tháng`;
}
