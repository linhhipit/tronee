import {
  accountResponse,
  IdentityError,
  responseError,
} from '../identity/identityApi.ts';
import type { AccountRequest } from '../identity/accountRequest.ts';
import {
  MAX_UPLOAD_BYTES,
  parseListingGallery,
  parseListingMediaItem,
  parseOwnedPropertySummaries,
  parsePropertyApplicationDetail,
  parsePropertyDetail,
  parsePropertyPublicationResult,
  parsePropertyTypes,
  parseProvinces,
  parseRentalPolicy,
  parseContractTemplates,
  parseUploadReceipt,
  parseWards,
  type ApplicantCapacity,
  type ContractTemplateOption,
  type ListingGallery,
  type ListingMediaItem,
  type OwnedPropertySummary,
  type PropertyApplicationDetail,
  type PropertyDetail,
  type PropertyDocumentType,
  type PropertyPublicationResult,
  type PropertyStatus,
  type PropertyTypeOption,
  type ProvinceOption,
  type RentalPolicyDetail,
  type SaveRentalPolicyInput,
  type SubmitPropertyInput,
  type UploadReceipt,
  type WardOption,
} from './propertyTypes.ts';

export { MAX_UPLOAD_BYTES };

const documentMimeTypes = new Set<string>([
  'image/jpeg',
  'image/png',
  'image/webp',
  'application/pdf',
]);

const imageMimeTypes = new Set<string>([
  'image/jpeg',
  'image/png',
  'image/webp',
]);

const documentExtensions = /\.(?:jpe?g|png|webp|pdf)$/i;
const imageExtensions = /\.(?:jpe?g|png|webp)$/i;

export function invalidResponse(): never {
  throw new IdentityError(502, 'response_invalid');
}

export function encodeSegment(value: string) {
  const trimmed = value.trim();
  if (!trimmed || trimmed.includes('/') || trimmed.includes('\\')) {
    throw new IdentityError(400, 'property_invalid_request');
  }
  return encodeURIComponent(trimmed);
}

function validateFileBeforeUpload(file: File, allowPdf: boolean) {
  if (file.size <= 0) {
    throw new IdentityError(400, 'file_empty');
  }
  if (file.size > MAX_UPLOAD_BYTES) {
    throw new IdentityError(413, 'file_too_large');
  }
  const mime = file.type.toLowerCase();
  const allowedMimes = allowPdf ? documentMimeTypes : imageMimeTypes;
  const allowedExt = allowPdf ? documentExtensions : imageExtensions;
  if (mime) {
    if (!allowedMimes.has(mime)) {
      throw new IdentityError(415, 'file_type_unsupported');
    }
  } else if (!allowedExt.test(file.name)) {
    throw new IdentityError(415, 'file_type_unsupported');
  }
}

async function readUploadResponse(response: Response): Promise<UploadReceipt> {
  if (response.status === 413) {
    // Nginx may reject bodies > 11 MB with a non-JSON 413 page.
    throw new IdentityError(413, 'file_too_large');
  }
  const raw = await accountResponse<unknown>(response);
  const parsed = parseUploadReceipt(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

// The catalogue is public, so no token goes with the request. Cookies do:
// Development sits behind Cloudflare Access, which knows a visitor by a cookie.
export async function readCatalogJson(
  path: string,
  signal: AbortSignal | undefined,
  fetcher: typeof fetch,
): Promise<unknown> {
  const timeout = AbortSignal.timeout(15_000);
  const response = await fetcher(path, {
    method: 'GET',
    credentials: 'same-origin',
    cache: 'default',
    redirect: 'error',
    signal: signal ? AbortSignal.any([signal, timeout]) : timeout,
  });
  if (!response.ok) throw await responseError(response);
  if (
    !response.headers
      .get('Content-Type')
      ?.toLowerCase()
      .includes('application/json')
  ) {
    invalidResponse();
  }
  return response.json();
}

export async function getPropertyTypes(
  signal?: AbortSignal,
  fetcher: typeof fetch = fetch,
): Promise<readonly PropertyTypeOption[]> {
  const raw = await readCatalogJson(
    '/api/catalog/property-types',
    signal,
    fetcher,
  );
  const parsed = parsePropertyTypes(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function getContractTemplates(
  signal?: AbortSignal,
  fetcher: typeof fetch = fetch,
): Promise<readonly ContractTemplateOption[]> {
  const raw = await readCatalogJson(
    '/api/catalog/contract-templates',
    signal,
    fetcher,
  );
  const parsed = parseContractTemplates(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function getProvinces(
  signal?: AbortSignal,
  fetcher: typeof fetch = fetch,
): Promise<readonly ProvinceOption[]> {
  const raw = await readCatalogJson('/api/catalog/provinces', signal, fetcher);
  const parsed = parseProvinces(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function getWardsByProvince(
  provinceCode: string,
  signal?: AbortSignal,
  fetcher: typeof fetch = fetch,
): Promise<readonly WardOption[]> {
  const raw = await readCatalogJson(
    `/api/catalog/provinces/${encodeSegment(provinceCode)}/wards`,
    signal,
    fetcher,
  );
  const parsed = parseWards(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

// The API ends an upload after 60 seconds and says so. Wait for that answer.
const uploadTimeoutMs = 70_000;

export async function uploadPropertyDocument(
  request: AccountRequest,
  file: File,
  propertyId?: string,
  signal?: AbortSignal,
): Promise<UploadReceipt> {
  validateFileBeforeUpload(file, true);
  const path = propertyId
    ? `/api/files/uploads/property-documents?propertyId=${encodeSegment(propertyId)}`
    : '/api/files/uploads/property-documents';
  const response = await request(path, {
    method: 'POST',
    body: file,
    timeoutMs: uploadTimeoutMs,
    ...(signal ? { signal } : {}),
  });
  return readUploadResponse(response);
}

export async function uploadListingMedia(
  request: AccountRequest,
  file: File,
  propertyId: string,
  roomId?: string,
  signal?: AbortSignal,
): Promise<UploadReceipt> {
  validateFileBeforeUpload(file, false);
  const query = roomId
    ? `propertyId=${encodeSegment(propertyId)}&roomId=${encodeSegment(roomId)}`
    : `propertyId=${encodeSegment(propertyId)}`;
  const response = await request(`/api/files/uploads/listing-media?${query}`, {
    method: 'POST',
    body: file,
    timeoutMs: uploadTimeoutMs,
    ...(signal ? { signal } : {}),
  });
  return readUploadResponse(response);
}

export async function listOwnedProperties(
  request: AccountRequest,
  offset = 0,
  signal?: AbortSignal,
): Promise<readonly OwnedPropertySummary[]> {
  const response = await request(
    `/api/properties?offset=${Math.max(0, Math.trunc(offset))}`,
    {
      method: 'GET',
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseOwnedPropertySummaries(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function getOwnedProperty(
  request: AccountRequest,
  propertyId: string,
  signal?: AbortSignal,
): Promise<PropertyApplicationDetail> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}`,
    {
      method: 'GET',
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parsePropertyApplicationDetail(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function fetchOwnedDocumentBlob(
  request: AccountRequest,
  propertyId: string,
  documentId: string,
  signal?: AbortSignal,
): Promise<{ readonly blob: Blob; readonly contentType: string }> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/documents/${encodeSegment(documentId)}`,
    {
      method: 'GET',
      // A file of 10 MB still opens at about 1 Mbps.
      timeoutMs: 120_000,
      ...(signal ? { signal } : {}),
    },
  );
  if (!response.ok) throw await responseError(response);
  const contentType =
    response.headers.get('Content-Type')?.split(';')[0]?.trim().toLowerCase() ??
    '';
  if (!documentMimeTypes.has(contentType)) {
    invalidResponse();
  }
  const blob = await response.blob();
  return { blob, contentType };
}

export async function submitProperty(
  request: AccountRequest,
  input: SubmitPropertyInput,
  signal?: AbortSignal,
): Promise<PropertyDetail> {
  const response = await request('/api/properties', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(input),
    ...(signal ? { signal } : {}),
  });
  const raw = await accountResponse<unknown>(response);
  const parsed = parsePropertyDetail(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function resubmitProperty(
  request: AccountRequest,
  propertyId: string,
  input: SubmitPropertyInput,
  signal?: AbortSignal,
): Promise<PropertyDetail> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/resubmit`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(input),
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parsePropertyDetail(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function getRentalPolicy(
  request: AccountRequest,
  propertyId: string,
  signal?: AbortSignal,
): Promise<RentalPolicyDetail | null> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/rental-policy`,
    {
      method: 'GET',
      ...(signal ? { signal } : {}),
    },
  );
  if (response.status === 404) return null;
  const raw = await accountResponse<unknown>(response);
  const parsed = parseRentalPolicy(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function saveRentalPolicy(
  request: AccountRequest,
  propertyId: string,
  input: SaveRentalPolicyInput,
  signal?: AbortSignal,
): Promise<RentalPolicyDetail> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/rental-policy`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(input),
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseRentalPolicy(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function saveWholePropertyRent(
  request: AccountRequest,
  propertyId: string,
  monthlyRent: number,
  signal?: AbortSignal,
): Promise<{ readonly id: string; readonly monthlyRent: number }> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/monthly-rent`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ monthlyRent }),
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  if (
    !raw ||
    typeof raw !== 'object' ||
    !('id' in raw) ||
    typeof raw.id !== 'string' ||
    !('monthlyRent' in raw) ||
    typeof raw.monthlyRent !== 'number'
  ) {
    invalidResponse();
  }
  return { id: raw.id, monthlyRent: raw.monthlyRent };
}

export async function listPropertyMedia(
  request: AccountRequest,
  propertyId: string,
  signal?: AbortSignal,
): Promise<ListingGallery> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/media`,
    {
      method: 'GET',
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseListingGallery(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function registerPropertyMedia(
  request: AccountRequest,
  propertyId: string,
  uploadId: string,
  makeCover = false,
  signal?: AbortSignal,
): Promise<ListingMediaItem> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/media`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ uploadId, mediaType: 'Image', makeCover }),
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseListingMediaItem(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function selectPropertyCover(
  request: AccountRequest,
  propertyId: string,
  mediaId: string,
  signal?: AbortSignal,
): Promise<ListingGallery> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/media/${encodeSegment(mediaId)}/cover`,
    {
      method: 'POST',
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseListingGallery(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function deletePropertyMedia(
  request: AccountRequest,
  propertyId: string,
  mediaId: string,
  signal?: AbortSignal,
): Promise<ListingGallery> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/media/${encodeSegment(mediaId)}`,
    {
      method: 'DELETE',
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parseListingGallery(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export async function setPropertyPublication(
  request: AccountRequest,
  propertyId: string,
  published: boolean,
  signal?: AbortSignal,
): Promise<PropertyPublicationResult> {
  const response = await request(
    `/api/properties/${encodeSegment(propertyId)}/publication`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ published }),
      ...(signal ? { signal } : {}),
    },
  );
  const raw = await accountResponse<unknown>(response);
  const parsed = parsePropertyPublicationResult(raw);
  if (!parsed) invalidResponse();
  return parsed;
}

export function hasRequiredDocumentsForCapacity(
  capacity: ApplicantCapacity,
  documentTypes: readonly PropertyDocumentType[],
): boolean {
  const present = new Set(documentTypes);
  switch (capacity) {
    case 'Owner':
      return (
        present.has('OwnershipCertificate') ||
        present.has('OtherOwnershipEvidence')
      );
    case 'AuthorizedRepresentative':
      return (
        present.has('OwnershipCertificate') &&
        present.has('RentalAuthorization')
      );
    case 'Sublessor':
      return (
        present.has('OriginalLease') &&
        (present.has('SubleaseClause') || present.has('SubleaseAuthorization'))
      );
  }
}

export const propertyStatusLabels: Record<PropertyStatus, string> = {
  Pending: 'Chờ duyệt',
  Hidden: 'Đã duyệt (đang ẩn)',
  Published: 'Đang công khai',
  Rejected: 'Bị từ chối',
};

export const capacityLabels: Record<ApplicantCapacity, string> = {
  Owner: 'Chủ sở hữu',
  AuthorizedRepresentative: 'Người được ủy quyền cho thuê',
  Sublessor: 'Người cho thuê lại',
};

export const documentTypeLabels: Record<PropertyDocumentType, string> = {
  OwnershipCertificate: 'Giấy chứng nhận quyền sở hữu (sổ đỏ, sổ hồng)',
  OtherOwnershipEvidence: 'Chứng cứ quyền sở hữu khác',
  RentalAuthorization: 'Văn bản ủy quyền cho thuê',
  OriginalLease: 'Hợp đồng thuê gốc',
  SubleaseClause: 'Điều khoản cho phép cho thuê lại',
  SubleaseAuthorization: 'Văn bản đồng ý cho thuê lại',
};

export const screeningStatusLabels: Record<string, string> = {
  Unknown: 'Chưa có kết quả sàng lọc',
  Checked: 'Đã sàng lọc',
  RequiresRescan: 'Đang chờ quét lại kỹ thuật',
  RequiresManualReview: 'Cần quản trị viên đối chiếu thủ công',
  Conflicting: 'Phát hiện xung đột chứng cứ',
  ManuallyCleared: 'Đã đối chiếu ngoại lệ đạt',
  ManuallyConfirmedAdverse: 'Đã xác nhận hồ sơ không hợp lệ',
  RequiresReplacement: 'Giấy tờ cần thay thế, vui lòng nộp lại',
};

export function formatMoneyVnd(amount: number): string {
  return `${new Intl.NumberFormat('vi-VN').format(Math.round(amount))} ₫`;
}

function knownErrorMessage(error: unknown): string | null {
  if (error instanceof IdentityError) {
    switch (error.code) {
      case 'property_kyc_required':
        return 'Bạn cần hoàn tất xác minh danh tính (KYC) còn hiệu lực trước khi nộp hồ sơ tài sản.';
      case 'property_invalid_submission':
        return 'Thông tin tài sản, địa chỉ, tọa độ hoặc bộ giấy tờ chưa đầy đủ theo tư cách người nộp.';
      case 'property_invalid_catalog':
        return 'Loại tài sản hoặc địa giới tỉnh, xã/phường đã chọn không khả dụng.';
      case 'property_invalid_rent':
        return 'Giá thuê tháng chưa hợp lệ. Hãy nhập số tiền dương hợp lệ.';
      case 'property_document_unavailable':
        return 'Một hoặc nhiều giấy tờ tải lên đã hết hạn hoặc không thuộc hồ sơ này. Hãy tải lại tệp.';
      case 'property_first_application_exists':
        return 'Bạn đã có hồ sơ đăng ký chủ trọ đầu tiên. Mở hồ sơ đó để theo dõi hoặc nộp lại. Dữ liệu vừa nhập vẫn còn trên trang này.';
      case 'property_state_conflict':
        return 'Trạng thái hiện tại của tài sản không cho phép thao tác này.';
      case 'property_stale_application':
        return 'Hồ sơ đã thay đổi trên máy chủ kể từ lúc bạn mở trang.';
      case 'property_not_approved':
        return 'Tài sản chưa được duyệt nên chưa thể thực hiện thao tác này.';
      case 'property_rental_policy_required':
        return 'Thiếu điều kiện công khai: cần cấu hình chính sách cho thuê cho tài sản trước.';
      case 'property_cover_required':
        return 'Thiếu điều kiện công khai: cần thêm ít nhất một ảnh bìa cho tài sản.';
      case 'property_rent_required':
        return 'Thiếu điều kiện công khai: nhà nguyên căn cần có giá thuê tháng hợp lệ.';
      case 'property_invalid_template':
        return 'Mẫu hợp đồng đã ngừng hoạt động. Hãy chọn mẫu khác.';
      case 'property_invalid_policy':
        return 'Chính sách cho thuê chưa hợp lệ. Hãy kiểm tra số tháng thuê, ngày thanh toán (1 đến 28) và tiền cọc.';
      case 'property_service_price_overlap':
        return 'Dịch vụ này đã có một mức giá trong khoảng thời gian đó. Bảng giá đã được tải lại, hãy xem mức giá hiện có.';
      case 'property_service_price_missing':
        return 'Dịch vụ này không còn mức giá nào để thay hoặc ngừng thu. Bảng giá đã được tải lại.';
      case 'property_invalid_service_price':
        return 'Giá dịch vụ chưa được lưu. Hãy kiểm tra dịch vụ, cách tính và đơn giá. Nếu vừa sang tháng mới, hãy tải lại trang.';
      case 'room_duplicate_number':
        return 'Số phòng đã tồn tại trong tài sản này. Hãy nhập số phòng khác.';
      case 'room_property_ineligible':
        return 'Tài sản phải ở trạng thái đã duyệt và thuộc loại cho thuê theo phòng mới tạo được phòng.';
      case 'room_invalid_draft':
        return 'Thông tin phòng chưa hợp lệ. Kiểm tra số phòng, tầng, diện tích, số người và cách tính giá.';
      case 'room_invalid_price':
        return 'Giá phòng hoặc bậc giá theo số người chưa hợp lệ.';
      case 'room_capacity_committed':
        return 'Số người tối đa không được thấp hơn số người đã chốt trong yêu cầu thuê hoặc hợp đồng của phòng. Hãy nhập số lớn hơn.';
      case 'room_state_conflict':
        return 'Chỉ có thể sửa thông tin nháp khi phòng còn trống hoặc đã giữ chỗ, và đang ẩn.';
      case 'room_parent_property_not_published':
        return 'Thiếu điều kiện công khai phòng: tài sản cha phải được công khai trước.';
      case 'room_rental_policy_required':
        return 'Thiếu điều kiện công khai phòng: tài sản cần có chính sách cho thuê trước.';
      case 'room_cover_required':
        return 'Thiếu điều kiện công khai phòng: cần thêm ảnh bìa cho phòng trước.';
      case 'room_price_required':
        return 'Thiếu điều kiện công khai phòng: cần nhập đầy đủ giá cố định hoặc đủ bậc giá từ 1 đến số người tối đa.';
      case 'listing_media_unavailable':
        return 'Ảnh tải lên không khả dụng hoặc không thuộc phạm vi tài sản, phòng này.';
      case 'listing_media_duplicate_object':
        return 'Ảnh này đã được gắn trước đó.';
      case 'listing_media_last_cover_required':
        return 'Không thể xóa ảnh bìa cuối cùng khi tin đang công khai. Hãy ẩn tin hoặc thêm ảnh khác trước.';
      case 'file_empty':
        return 'Tệp rỗng. Hãy chọn một tệp hợp lệ.';
      case 'file_too_large':
        return 'Tệp vượt quá giới hạn 10 MB. Hãy chọn tệp nhỏ hơn 10 MB.';
      case 'file_type_unsupported':
        return 'Định dạng tệp không được hỗ trợ.';
      case 'file_damaged':
        return 'Tệp bị hỏng hoặc vượt kích thước ảnh tối đa cho phép.';
      case 'file_upload_timeout':
        return 'Tải tệp quá thời gian cho phép (60 giây). Hãy thử lại.';
      case 'file_upload_rate_limited':
        return 'Bạn đang tải quá nhiều tệp cùng lúc. Hãy chờ một lát rồi thử lại.';
      case 'file_storage_unavailable':
        return 'Kho lưu trữ tệp đang tạm gián đoạn. Dữ liệu biểu mẫu vẫn được giữ, bạn có thể thử lại.';
      case 'property_not_found':
        return 'Không tìm thấy tài sản hoặc phòng, hoặc bạn không có quyền truy cập.';
      case 'property_action_forbidden':
        return 'Tài khoản hiện chưa có quyền thực hiện thao tác này.';
      case 'response_invalid':
        return 'Máy chủ trả về dữ liệu không đúng định dạng. Hãy thử lại sau.';
      case 'session_check_interrupted':
        return 'Yêu cầu chưa được gửi vì phiên đang được kiểm tra lại. Dữ liệu bạn nhập vẫn còn, hãy gửi lại.';
      case 'write_completed_session_changed':
        return 'Thao tác đã hoàn tất nhưng phiên đăng nhập đã thay đổi. Hãy tải lại để kiểm tra.';
    }
    if (error.status === 413) {
      return 'Tệp vượt quá giới hạn 10 MB. Hãy chọn tệp nhỏ hơn 10 MB.';
    }
    if (error.status === 403) {
      return 'Bạn không có quyền thực hiện thao tác này.';
    }
    if (error.status === 401) {
      return 'Phiên đăng nhập đã hết hạn. Hãy đăng nhập lại để tiếp tục.';
    }
  }
  return null;
}

export function propertyErrorMessage(error: unknown): string {
  const known = knownErrorMessage(error);
  if (known !== null) return known;
  // A 4xx reply proves that the server was reached, even when its code is new.
  return error instanceof IdentityError &&
    error.status >= 400 &&
    error.status < 500
    ? 'Tronee chưa thực hiện được thao tác này. Hãy kiểm tra lại thông tin hoặc tải lại trang.'
    : 'Không thể kết nối tới máy chủ. Dữ liệu bạn nhập vẫn được giữ nguyên để thử lại.';
}

// For a read that failed, where nothing was typed or sent.
export function propertyLoadErrorMessage(error: unknown): string {
  const code = error instanceof IdentityError ? error.code : null;
  if (code === 'file_storage_unavailable')
    return 'Kho lưu trữ tệp đang tạm gián đoạn. Hãy thử lại sau.';
  return (
    (code === 'session_check_interrupted' ? null : knownErrorMessage(error)) ??
    'Chưa tải được dữ liệu. Hãy kiểm tra kết nối rồi thử lại.'
  );
}

// The server may have stored a write whose reply was lost or unreadable.
export function isUnknownOutcome(error: unknown): boolean {
  return (
    !(error instanceof IdentityError) ||
    (error.status >= 500 &&
      error.code !== 'file_storage_unavailable' &&
      error.code !== 'session_check_interrupted')
  );
}

// An upload belongs to one gallery, so an earlier request whose reply was lost
// has already attached this image here.
export function isMediaAlreadyAttached(error: unknown): boolean {
  return (
    error instanceof IdentityError &&
    error.code === 'listing_media_duplicate_object'
  );
}

// Another tab or a lost reply may have changed the status already.
export function isPublicationUnsettled(error: unknown): boolean {
  return (
    isUnknownOutcome(error) ||
    (error instanceof IdentityError &&
      (error.code === 'property_state_conflict' ||
        error.code === 'room_state_conflict'))
  );
}

export function publicationRequirementHint(error: unknown): string | null {
  if (!(error instanceof IdentityError)) return null;
  switch (error.code) {
    case 'property_not_approved':
      return 'Cần chờ quản trị viên duyệt hồ sơ tài sản trước khi công khai.';
    case 'property_rental_policy_required':
      return 'Cần lưu chính sách cho thuê (thời hạn tối thiểu, ngày trả tiền, tiền cọc, mẫu hợp đồng).';
    case 'property_cover_required':
      return 'Cần tải lên ít nhất một ảnh tài sản và chọn làm ảnh bìa.';
    case 'property_rent_required':
      return 'Cần nhập giá thuê tháng hợp lệ cho nhà nguyên căn.';
    case 'room_parent_property_not_published':
      return 'Cần công khai tài sản cha trước khi công khai phòng.';
    case 'room_rental_policy_required':
      return 'Cần lưu chính sách cho thuê trên trang chi tiết tài sản trước.';
    case 'room_cover_required':
      return 'Cần tải lên ít nhất một ảnh phòng và đặt làm ảnh bìa.';
    case 'room_price_required':
      return 'Cần lưu giá cố định hoặc đủ mọi bậc giá từ 1 đến số người tối đa.';
    default:
      return null;
  }
}
