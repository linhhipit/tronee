import {
  accountResponse,
  IdentityError,
  responseError,
} from '../identity/identityApi.ts';
import type { AccountRequest } from '../identity/accountRequest.ts';

export const reviewPageSize = 25;
export const maxReasonLength = 2000;

export type ReviewStatus = 'Pending' | 'Hidden' | 'Published' | 'Rejected';

export type ReviewedProperty = {
  readonly id: string;
  readonly name: string;
  readonly description: string;
  readonly propertyTypeCode: string;
  readonly addressLine: string;
  readonly wardCode: string;
  readonly latitude: number;
  readonly longitude: number;
  readonly status: ReviewStatus;
  readonly monthlyRent: number | null;
  readonly rejectedReason: string | null;
  readonly reviewedAt: string | null;
  readonly version: number;
  readonly evidenceId: string;
  readonly submission: string;
};

type Screening = {
  readonly screening: string;
  readonly screeningSimulated: boolean;
  readonly screeningNotice: string | null;
};

export type ReviewQueueItem = Screening & {
  readonly property: ReviewedProperty;
};

type ApplicantIdentity = {
  // Null when the applicant has no current identity verification.
  readonly applicantVerifiedName: string | null;
  readonly applicantIdentitySimulated: boolean;
  readonly applicantIdentityNotice: string | null;
};

type AreaNames = {
  readonly wardName: string | null;
  readonly provinceName: string | null;
};

export type ReviewApplication = ReviewQueueItem &
  ApplicantIdentity &
  AreaNames & {
    readonly applicantCapacity: string;
    readonly documents: readonly {
      readonly id: string;
      readonly documentType: string;
      readonly uploadedAt: string;
    }[];
  };

export type ReviewDecision = {
  readonly expectedVersion: number;
  readonly evidenceId: string;
  readonly approve: boolean;
  readonly reason: string;
  readonly rentalAuthorityConfirmed: boolean;
  readonly exceptionReason: string | null;
};

const statuses = new Set(['Pending', 'Hidden', 'Published', 'Rejected']);
const documentTypes = new Set([
  'image/jpeg',
  'image/png',
  'image/webp',
  'application/pdf',
]);

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value);
const isText = (value: unknown): value is string =>
  typeof value === 'string' && value.trim().length > 0;
const isNumber = (value: unknown): value is number =>
  typeof value === 'number' && Number.isFinite(value);
const isTime = (value: unknown): value is string =>
  typeof value === 'string' && Number.isFinite(Date.parse(value));

function isProperty(value: unknown): value is ReviewedProperty {
  return (
    isRecord(value) &&
    isText(value.id) &&
    isText(value.name) &&
    typeof value.description === 'string' &&
    isText(value.propertyTypeCode) &&
    isText(value.addressLine) &&
    isText(value.wardCode) &&
    isNumber(value.latitude) &&
    isNumber(value.longitude) &&
    typeof value.status === 'string' &&
    statuses.has(value.status) &&
    (value.monthlyRent === null || isNumber(value.monthlyRent)) &&
    (value.rejectedReason === null ||
      typeof value.rejectedReason === 'string') &&
    (value.reviewedAt === null || isTime(value.reviewedAt)) &&
    Number.isSafeInteger(value.version) &&
    isText(value.evidenceId) &&
    isText(value.submission)
  );
}

// An API without the simulated KYC mode sends neither screening label.
function readScreening(value: Record<string, unknown>): Screening | null {
  const {
    screening,
    screeningSimulated = false,
    screeningNotice = null,
  } = value;
  return isText(screening) &&
    typeof screeningSimulated === 'boolean' &&
    (screeningNotice === null || typeof screeningNotice === 'string')
    ? { screening, screeningSimulated, screeningNotice }
    : null;
}

const isOptionalText = (value: unknown): value is string | null =>
  value === null || typeof value === 'string';

// A name must say whether it is simulated: it is compared with real papers.
function readIdentity(
  value: Record<string, unknown>,
): ApplicantIdentity | null {
  const {
    applicantVerifiedName: name = null,
    applicantIdentitySimulated: simulated,
    applicantIdentityNotice: notice = null,
  } = value;
  if (!isOptionalText(name) || !isOptionalText(notice)) return null;
  if (!name?.trim())
    return {
      applicantVerifiedName: null,
      applicantIdentitySimulated: false,
      applicantIdentityNotice: null,
    };
  return typeof simulated === 'boolean'
    ? {
        applicantVerifiedName: name,
        applicantIdentitySimulated: simulated,
        applicantIdentityNotice: notice,
      }
    : null;
}

function readAreaNames(value: Record<string, unknown>): AreaNames | null {
  const { wardName = null, provinceName = null } = value;
  return isOptionalText(wardName) && isOptionalText(provinceName)
    ? { wardName, provinceName }
    : null;
}

function invalidResponse(): never {
  throw new IdentityError(502, 'response_invalid');
}

function readQueueItem(value: unknown): ReviewQueueItem {
  const screening = isRecord(value) ? readScreening(value) : null;
  if (!isRecord(value) || !screening || !isProperty(value.property))
    invalidResponse();
  return { ...screening, property: value.property };
}

function readApplication(value: unknown): ReviewApplication {
  const item = readQueueItem(value);
  const record = value as Record<string, unknown>;
  const { applicantCapacity, documents } = record;
  const identity = readIdentity(record);
  const area = readAreaNames(record);
  if (
    !identity ||
    !area ||
    !isText(applicantCapacity) ||
    !Array.isArray(documents) ||
    !documents.every(
      (doc: unknown): doc is ReviewApplication['documents'][number] =>
        isRecord(doc) &&
        isText(doc.id) &&
        isText(doc.documentType) &&
        isTime(doc.uploadedAt),
    )
  ) {
    invalidResponse();
  }
  return { ...item, ...identity, ...area, applicantCapacity, documents };
}

const applicationPath = (id: string) =>
  `/api/admin/property-applications/${encodeURIComponent(id)}`;

export async function listReviewQueue(
  request: AccountRequest,
  offset: number,
  signal: AbortSignal,
): Promise<readonly ReviewQueueItem[]> {
  const value = await accountResponse<unknown>(
    await request(`/api/admin/property-applications?offset=${offset}`, {
      signal,
    }),
  );
  if (!Array.isArray(value)) invalidResponse();
  return value.map(readQueueItem);
}

export async function getReviewApplication(
  request: AccountRequest,
  propertyId: string,
  signal: AbortSignal,
): Promise<ReviewApplication> {
  return readApplication(
    await accountResponse<unknown>(
      await request(applicationPath(propertyId), {
        signal,
      }),
    ),
  );
}

export async function getReviewDocument(
  request: AccountRequest,
  propertyId: string,
  documentId: string,
  signal: AbortSignal,
): Promise<Blob> {
  const response = await request(
    `${applicationPath(propertyId)}/documents/${encodeURIComponent(documentId)}`,
    // A file of 10 MB still opens at about 1 Mbps.
    { signal, timeoutMs: 120_000 },
  );
  if (!response.ok) throw await responseError(response);
  const type = response.headers.get('Content-Type')?.split(';')[0]?.trim();
  if (!type || !documentTypes.has(type)) invalidResponse();
  return new Blob([await response.arrayBuffer()], { type });
}

export async function decideApplication(
  request: AccountRequest,
  propertyId: string,
  decision: ReviewDecision,
): Promise<ReviewedProperty> {
  const value = await accountResponse<unknown>(
    await request(`${applicationPath(propertyId)}/decision`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(decision),
    }),
  );
  if (!isProperty(value)) invalidResponse();
  return value;
}

export function isDecisionConflict(error: unknown) {
  return (
    error instanceof IdentityError &&
    ['property_stale_application', 'property_state_conflict'].includes(
      error.code,
    )
  );
}

export function reviewErrorMessage(error: unknown): string {
  if (error instanceof IdentityError) {
    switch (error.code) {
      case 'session_check_interrupted':
        return 'Yêu cầu chưa được gửi vì phiên đang được kiểm tra lại. Nội dung bạn nhập vẫn còn, hãy gửi lại.';
      case 'write_completed_session_changed':
        return 'Quyết định đã được ghi, nhưng phiên đăng nhập đã thay đổi.';
      case 'property_evidence_not_ready':
        return 'Hồ sơ chưa đủ điều kiện xử lý: giấy tờ chưa qua sàng lọc, hoặc người nộp không còn xác minh danh tính hợp lệ.';
      case 'property_invalid_decision':
        return 'Quyết định chưa hợp lệ. Kiểm tra lại lý do rồi gửi lại.';
      case 'property_role_unavailable':
        return 'Không thể cấp quyền Chủ trọ cho tài khoản này. Hồ sơ chưa được duyệt.';
      case 'file_storage_unavailable':
        return 'Kho giấy tờ đang gián đoạn. Hãy thử mở lại sau ít phút.';
      case 'response_invalid':
        return 'Máy chủ trả về dữ liệu không đúng định dạng. Hãy thử lại sau.';
    }
    if (error.status === 404)
      return 'Không tìm thấy hồ sơ, hoặc bạn không có quyền xem hồ sơ này.';
    if (error.status === 403)
      return 'Tài khoản chưa có quyền duyệt tài sản, hoặc phiên này chưa xác thực hai lớp.';
  }
  return 'Không kết nối được máy chủ. Kiểm tra mạng rồi thử lại.';
}

export const screeningLabels: Readonly<Record<string, string>> = {
  Checked: 'Đã sàng lọc, không có cảnh báo',
  RequiresManualReview: 'Cần đối chiếu thủ công',
  ManuallyCleared: 'Đã đối chiếu, đạt',
  ManuallyConfirmedAdverse: 'Đã xác nhận không hợp lệ',
  RequiresReplacement: 'Cần nộp lại giấy tờ',
  RequiresRescan: 'Đang chờ quét lại',
  Conflicting: 'Giấy tờ mâu thuẫn',
  Unknown: 'Chưa có kết quả',
};
export const statusLabels: Readonly<Record<ReviewStatus, string>> = {
  Pending: 'Chờ duyệt',
  Hidden: 'Đã duyệt, đang ẩn',
  Published: 'Đã duyệt, đang công khai',
  Rejected: 'Đã từ chối',
};
export const capacityLabels: Readonly<Record<string, string>> = {
  Owner: 'Chủ sở hữu',
  AuthorizedRepresentative: 'Người được ủy quyền cho thuê',
  Sublessor: 'Người cho thuê lại',
};
export const documentLabels: Readonly<Record<string, string>> = {
  OwnershipCertificate: 'Giấy chứng nhận quyền sở hữu',
  OtherOwnershipEvidence: 'Chứng cứ quyền sở hữu khác',
  RentalAuthorization: 'Văn bản ủy quyền cho thuê',
  OriginalLease: 'Hợp đồng thuê gốc',
  SubleaseClause: 'Điều khoản cho phép cho thuê lại',
  SubleaseAuthorization: 'Văn bản đồng ý cho thuê lại',
};
export const typeLabels: Readonly<Record<string, string>> = {
  ROOMING_HOUSE: 'Khu trọ',
  ENTIRE_HOUSE: 'Nhà nguyên căn',
};

export const formatTime = (value: string) =>
  new Intl.DateTimeFormat('vi-VN', {
    dateStyle: 'short',
    timeStyle: 'short',
    timeZone: 'Asia/Ho_Chi_Minh',
  }).format(new Date(value));
