import type { AccountRequest } from '../identity/accountRequest.ts';
import { accountResponse, IdentityError } from '../identity/identityApi.ts';

export const rentalStatuses = [
  'Pending',
  'Accepted',
  'Rejected',
  'Cancelled',
  'Expired',
] as const;
export type RentalStatus = (typeof rentalStatuses)[number];
export type RentalSide = 'tenant' | 'landlord';

type RentalPlace = {
  readonly propertyId: string;
  readonly roomId: string | null;
  readonly propertyName: string;
  readonly roomNumber: string | null;
  readonly addressLine: string;
  readonly wardName: string | null;
  readonly provinceName: string | null;
};

export type RentalPrice = {
  // Null when the rent does not depend on the number of occupants.
  readonly occupants: number | null;
  readonly monthlyRent: number;
  readonly depositAmount: number;
};

export type RentalOffer = {
  readonly place: RentalPlace;
  readonly maxOccupants: number | null;
  readonly minimumMonths: number;
  readonly maximumMonths: number | null;
  readonly paymentDay: number;
  readonly rulesText: string | null;
  readonly earliestStartDate: string;
  readonly prices: readonly RentalPrice[];
  readonly acceptsRequests: boolean;
  readonly isOwner: boolean;
  readonly hasCurrentKyc: boolean;
};

export type RentalRequest = {
  readonly id: string;
  readonly status: RentalStatus;
  readonly place: RentalPlace;
  readonly terms: {
    readonly startDate: string;
    readonly endDate: string;
    readonly occupants: number;
    readonly monthlyRent: number;
    readonly depositAmount: number;
    readonly paymentDay: number;
    readonly rulesText: string | null;
  };
  readonly rejectedReason: string | null;
  readonly deposit: {
    readonly status: string;
    readonly paymentDeadlineAt: string;
  } | null;
  readonly createdAt: string;
  // Only the landlord gets a name, and only the applicant can withdraw.
  readonly applicantDisplayName?: string | null;
  readonly canWithdraw?: boolean;
  readonly canDecide?: boolean;
};

export type RentalPage = {
  readonly items: readonly RentalRequest[];
  readonly total: number;
  readonly offset: number;
  readonly limit: number;
};

type Fields = Record<string, unknown>;
const isObject = (value: unknown): value is Fields =>
  typeof value === 'object' && value !== null && !Array.isArray(value);
const isText = (value: unknown): value is string => typeof value === 'string';
const isTextOrNull = (value: unknown) => value === null || isText(value);
const isDate = (value: unknown) =>
  isText(value) && /^\d{4}-\d{2}-\d{2}$/.test(value);
const isTime = (value: unknown) =>
  isText(value) && Number.isFinite(Date.parse(value));
const isCount = (value: unknown, least = 1): value is number =>
  Number.isSafeInteger(value) && (value as number) >= least;
const isMoney = (value: unknown) =>
  typeof value === 'number' && Number.isFinite(value) && value > 0;

const isPlace = (value: unknown) =>
  isObject(value) &&
  isText(value.propertyId) &&
  isTextOrNull(value.roomId) &&
  isText(value.propertyName) &&
  isTextOrNull(value.roomNumber) &&
  isText(value.addressLine) &&
  isTextOrNull(value.wardName) &&
  isTextOrNull(value.provinceName);

function isOffer(value: unknown): value is RentalOffer {
  return (
    isObject(value) &&
    isPlace(value.place) &&
    (value.maxOccupants === null || isCount(value.maxOccupants)) &&
    isCount(value.minimumMonths) &&
    (value.maximumMonths === null || isCount(value.maximumMonths)) &&
    isCount(value.paymentDay) &&
    isTextOrNull(value.rulesText) &&
    isDate(value.earliestStartDate) &&
    Array.isArray(value.prices) &&
    value.prices.length > 0 &&
    value.prices.every(
      (price: unknown) =>
        isObject(price) &&
        (price.occupants === null || isCount(price.occupants)) &&
        isMoney(price.monthlyRent) &&
        isMoney(price.depositAmount),
    ) &&
    typeof value.acceptsRequests === 'boolean' &&
    typeof value.isOwner === 'boolean' &&
    typeof value.hasCurrentKyc === 'boolean'
  );
}

function isRequest(value: unknown, side: RentalSide): value is RentalRequest {
  return (
    isObject(value) &&
    isText(value.id) &&
    rentalStatuses.some((status) => status === value.status) &&
    isPlace(value.place) &&
    isObject(value.terms) &&
    isDate(value.terms.startDate) &&
    isDate(value.terms.endDate) &&
    isCount(value.terms.occupants) &&
    isMoney(value.terms.monthlyRent) &&
    isMoney(value.terms.depositAmount) &&
    isCount(value.terms.paymentDay) &&
    isTextOrNull(value.terms.rulesText) &&
    isTextOrNull(value.rejectedReason) &&
    (value.deposit === null ||
      (isObject(value.deposit) &&
        isText(value.deposit.status) &&
        isTime(value.deposit.paymentDeadlineAt))) &&
    isTime(value.createdAt) &&
    (side === 'tenant'
      ? typeof value.canWithdraw === 'boolean'
      : typeof value.canDecide === 'boolean' &&
        isTextOrNull(value.applicantDisplayName))
  );
}

const roots: Record<RentalSide, string> = {
  tenant: '/api/rental-requests',
  landlord: '/api/landlord/rental-requests',
};

async function read<T>(
  response: Response,
  isValid: (value: unknown) => value is T,
): Promise<T> {
  const value = await accountResponse<unknown>(response);
  if (!isValid(value)) throw new IdentityError(502, 'response_invalid');
  return value;
}

const post = (request: AccountRequest, path: string, body: object) =>
  request(path, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });

export type RentalTarget = {
  readonly propertyId: string;
  readonly roomId: string | null;
};
// The API takes the room alone, or the property when it is let as a whole.
const targetFields = ({ propertyId, roomId }: RentalTarget) =>
  roomId === null ? { propertyId } : { roomId };

export async function getRentalOffer(
  request: AccountRequest,
  target: RentalTarget,
  signal: AbortSignal,
) {
  const query = new URLSearchParams(targetFields(target));
  return read(
    await request(`${roots.tenant}/terms?${query}`, { signal }),
    isOffer,
  );
}

export async function sendRentalRequest(
  request: AccountRequest,
  target: RentalTarget,
  offer: RentalOffer,
  choice: {
    readonly startDate: string;
    readonly endDate: string;
    readonly occupants: number;
    readonly price: RentalPrice;
  },
) {
  const { price, ...period } = choice;
  return read(
    await post(request, roots.tenant, {
      ...targetFields(target),
      ...period,
      seenTerms: {
        monthlyRent: price.monthlyRent,
        depositAmount: price.depositAmount,
        paymentDay: offer.paymentDay,
        rulesText: offer.rulesText,
      },
    }),
    (value) => isRequest(value, 'tenant'),
  );
}

export async function listRentalRequests(
  request: AccountRequest,
  side: RentalSide,
  status: RentalStatus | '',
  offset: number,
  signal: AbortSignal,
) {
  const query = new URLSearchParams({ offset: String(offset) });
  if (status) query.set('status', status);
  return read(
    await request(`${roots[side]}?${query}`, { signal }),
    (value): value is RentalPage =>
      isObject(value) &&
      isCount(value.total, 0) &&
      isCount(value.offset, 0) &&
      isCount(value.limit) &&
      Array.isArray(value.items) &&
      value.items.every((item) => isRequest(item, side)),
  );
}

const requestPath = (side: RentalSide, id: string) =>
  `${roots[side]}/${encodeURIComponent(id)}`;

export async function getRentalRequest(
  request: AccountRequest,
  side: RentalSide,
  id: string,
  signal: AbortSignal,
) {
  return read(await request(requestPath(side, id), { signal }), (value) =>
    isRequest(value, side),
  );
}

export type RentalAction =
  | { readonly kind: 'withdraw' }
  | { readonly kind: 'accept' }
  | { readonly kind: 'reject'; readonly reason: string };

export async function changeRentalRequest(
  request: AccountRequest,
  id: string,
  action: RentalAction,
) {
  const side = action.kind === 'withdraw' ? 'tenant' : 'landlord';
  return read(
    await post(
      request,
      `${requestPath(side, id)}/${action.kind}`,
      action.kind === 'reject' ? { reason: action.reason } : {},
    ),
    (value) => isRequest(value, side),
  );
}

export function rentalErrorCode(error: unknown) {
  return error instanceof IdentityError ? error.code : null;
}

const messages: Readonly<Record<string, string>> = {
  rental_place_not_found:
    'Không tìm thấy chỗ thuê này. Tin đăng có thể đã được ẩn.',
  rental_request_not_found: 'Không tìm thấy yêu cầu thuê này.',
  rental_action_forbidden:
    'Tài khoản này chưa có quyền xem yêu cầu gửi tới chủ trọ.',
  rental_invalid_terms:
    'Ngày thuê hoặc số người chưa phù hợp với điều kiện cho thuê.',
  rental_unavailable:
    'Chỗ này không nhận yêu cầu cho khoảng ngày đã chọn. Hãy chọn ngày khác hoặc tìm chỗ khác.',
  rental_kyc_required: 'Bạn cần xác minh danh tính trước khi gửi yêu cầu thuê.',
  rental_period_unavailable:
    'Chưa thể chấp nhận. Chỗ này đang ẩn, đang được giữ hoặc chưa sẵn sàng cho khoảng ngày của yêu cầu.',
  rental_contract_data_missing:
    'Chưa thể chấp nhận vì còn thiếu dữ liệu bắt buộc để lập hợp đồng.',
  rental_reason_required: 'Hãy nhập lý do từ chối, tối đa 1000 ký tự.',
  rental_request_expired: 'Yêu cầu thuê này đã hết hạn.',
  rental_state_conflict:
    'Yêu cầu đã đổi trạng thái nên thao tác chưa được thực hiện. Hãy xem trạng thái hiện tại trước khi thử lại.',
  rental_withdrawal_blocked: 'Chưa thể rút yêu cầu ở bước hiện tại.',
  session_check_interrupted:
    'Yêu cầu chưa được gửi vì phiên đang được kiểm tra lại. Hãy thử lại.',
  response_invalid: 'Máy chủ trả về dữ liệu chưa đúng. Hãy thử lại sau.',
};

export function rentalErrorMessage(error: unknown, fallback: string) {
  if (error instanceof IdentityError) {
    const known = messages[error.code];
    if (known) return known;
    if (error.status === 429)
      return 'Bạn thao tác quá nhanh. Hãy chờ một phút rồi thử lại.';
    if (error.status === 401)
      return 'Phiên đăng nhập đã kết thúc. Hãy đăng nhập lại.';
  }
  return fallback;
}
