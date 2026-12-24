import { accountResponse, IdentityError } from '../identity/identityApi.ts';
import type { AccountRequest } from '../identity/accountRequest.ts';
import {
  isValidKycCompleteResponse,
  isValidKycSessionDetailResponse,
  isValidKycStartResponse,
  isValidKycStatusResponse,
  type KycCompleteSessionResponse,
  type KycScenario,
  type KycSessionDetailResponse,
  type KycStartSessionResponse,
  type KycStatusRead,
} from './kycTypes.ts';

function invalidResponse(): never {
  throw new IdentityError(502, 'response_invalid');
}

function encodeSegment(id: string) {
  const trimmed = id.trim();
  if (!trimmed || trimmed.includes('/') || trimmed.includes('\\')) {
    throw new IdentityError(400, 'kyc_invalid_request');
  }
  return encodeURIComponent(trimmed);
}

export async function getKycStatus(
  request: AccountRequest,
  signal?: AbortSignal,
): Promise<KycStatusRead> {
  const response = await request('/api/kyc/status', {
    method: 'GET',
    ...(signal ? { signal } : {}),
  });
  if (response.status === 404) {
    return { kind: 'unavailable' };
  }
  const data = await accountResponse<unknown>(response);
  if (!isValidKycStatusResponse(data)) invalidResponse();
  return { kind: 'available', data };
}

export async function startKycSession(
  request: AccountRequest,
  signal?: AbortSignal,
): Promise<KycStartSessionResponse> {
  const response = await request('/api/kyc/sessions', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: '{}',
    ...(signal ? { signal } : {}),
  });
  const data = await accountResponse<unknown>(response);
  if (!isValidKycStartResponse(data)) invalidResponse();
  return data;
}

export async function getKycSession(
  request: AccountRequest,
  sessionId: string,
  signal?: AbortSignal,
): Promise<KycSessionDetailResponse> {
  const response = await request(
    `/api/kyc/sessions/${encodeSegment(sessionId)}`,
    {
      method: 'GET',
      ...(signal ? { signal } : {}),
    },
  );
  const data = await accountResponse<unknown>(response);
  if (!isValidKycSessionDetailResponse(data)) invalidResponse();
  return data;
}

export async function completeKycSession(
  request: AccountRequest,
  sessionId: string,
  scenario: KycScenario,
  signal?: AbortSignal,
): Promise<KycCompleteSessionResponse> {
  const response = await request(
    `/api/kyc/sessions/${encodeSegment(sessionId)}/complete`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ scenario }),
      ...(signal ? { signal } : {}),
    },
  );
  const data = await accountResponse<unknown>(response);
  if (!isValidKycCompleteResponse(data)) invalidResponse();
  return data;
}

export function kycErrorMessage(error: unknown): string {
  if (error instanceof IdentityError) {
    switch (error.code) {
      case 'kyc_invalid_request':
        return 'Yêu cầu xác minh chưa hợp lệ. Hãy kiểm tra kịch bản đã chọn rồi thử lại.';
      case 'kyc_session_not_found':
        return 'Không tìm thấy phiên xác minh mô phỏng. Hãy bắt đầu phiên mới.';
      case 'kyc_session_expired':
        return 'Phiên xác minh mô phỏng đã hết hạn. Hãy bắt đầu phiên mới.';
      case 'kyc_session_already_completed':
        return 'Phiên này đã hoàn tất với một kịch bản khác. Hãy tải lại trạng thái.';
      case 'kyc_session_conflict':
        return 'Tài khoản đang có một phiên xác minh khác chưa hoàn tất.';
      case 'kyc_provider_conflict':
        return 'Tài khoản đã có kết quả xác minh từ nhà cung cấp khác nên không thể ghi đè bằng mô phỏng.';
      case 'response_invalid':
        return 'Máy chủ trả về dữ liệu KYC không đúng định dạng. Hãy thử lại sau.';
      case 'session_check_interrupted':
        return 'Yêu cầu chưa được gửi vì phiên đang được kiểm tra lại. Hãy gửi lại.';
      case 'write_completed_session_changed':
        return 'Thao tác đã hoàn tất nhưng phiên đăng nhập đã thay đổi. Hãy kiểm tra lại trạng thái.';
    }
    if (error.status === 404) {
      return 'Tính năng xác minh danh tính mô phỏng hiện chưa khả dụng.';
    }
    if (error.status === 429) {
      return 'Bạn đã gửi quá nhiều yêu cầu. Hãy chờ rồi thử lại.';
    }
    if (error.status === 401) {
      return 'Phiên đăng nhập đã hết hạn. Hãy đăng nhập lại để tiếp tục.';
    }
  }
  return 'Chưa thể kết nối tới dịch vụ xác minh danh tính. Hãy kiểm tra kết nối rồi thử lại.';
}
