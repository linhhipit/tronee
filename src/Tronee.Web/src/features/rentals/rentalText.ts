import { formatVnd } from '../listings/listingText.ts';
import type {
  RentalOffer,
  RentalRequest,
  RentalSide,
  RentalStatus,
} from './rentalsApi.ts';

export const rentalListPaths: Record<RentalSide, string> = {
  tenant: '/yeu-cau-thue',
  landlord: '/chu-tro/yeu-cau-thue',
};

export const rentalStatusLabels: Record<RentalStatus, string> = {
  Pending: 'Chờ chủ trọ trả lời',
  Accepted: 'Đã chấp nhận, đang giữ chỗ',
  Rejected: 'Đã từ chối',
  Cancelled: 'Đã rút',
  Expired: 'Đã hết hạn',
};

export const rentText = (amount: number) => `${formatVnd(amount)} mỗi tháng`;

export function formatDate(value: string) {
  const [year, month, day] = value.split('-');
  return `${day}/${month}/${year}`;
}

const time = new Intl.DateTimeFormat('vi-VN', {
  dateStyle: 'short',
  timeStyle: 'short',
  timeZone: 'Asia/Ho_Chi_Minh',
});
export const formatTime = (value: string) => time.format(new Date(value));

export function placeName({ propertyName, roomNumber }: RentalOffer['place']) {
  return roomNumber === null
    ? propertyName
    : `Phòng ${roomNumber}, ${propertyName}`;
}

export function placeAddress(place: RentalOffer['place']) {
  return [place.addressLine, place.wardName, place.provinceName]
    .filter(Boolean)
    .join(', ');
}

export const applicantName = (request: RentalRequest) =>
  request.applicantDisplayName?.trim() || 'Người thuê';

// The same day of a later month, or the last day of a shorter month.
export function addMonths(date: string, months: number) {
  const [year = 0, month = 1, day = 1] = date.split('-').map(Number);
  const last = new Date(Date.UTC(year, month + months, 0)).getUTCDate();
  return new Date(Date.UTC(year, month - 1 + months, Math.min(day, last)))
    .toISOString()
    .slice(0, 10);
}

export function periodError(
  offer: RentalOffer,
  startDate: string,
  endDate: string,
): { readonly field: 'start' | 'end'; readonly message: string } | null {
  if (!startDate || startDate < offer.earliestStartDate)
    return {
      field: 'start',
      message: `Chọn ngày bắt đầu từ ${formatDate(offer.earliestStartDate)}.`,
    };
  const first = addMonths(startDate, offer.minimumMonths);
  const last =
    offer.maximumMonths === null
      ? null
      : addMonths(startDate, offer.maximumMonths);
  if (endDate && endDate >= first && (last === null || endDate <= last))
    return null;
  return {
    field: 'end',
    message:
      last === null
        ? `Chọn ngày trả phòng từ ${formatDate(first)}.`
        : `Chọn ngày trả phòng từ ${formatDate(first)} đến ${formatDate(last)}.`,
  };
}
