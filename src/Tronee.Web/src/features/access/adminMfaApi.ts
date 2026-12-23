import type { AccountRequest } from '../identity/accountRequest.ts';
import {
  accountResponse,
  IdentityError,
  responseError,
} from '../identity/identityApi.ts';

export const adminMfaPath = '/quan-tri/xac-thuc-hai-lop';

// Only a page of this site may follow the MFA page. Anything else gives null.
export function safeReturnTo(value: string | null) {
  if (!value?.startsWith('/')) return null;
  const site = 'https://tronee.invalid';
  if (!URL.canParse(value, site)) return null;
  const url = new URL(value, site);
  const path = url.pathname + url.search + url.hash;
  return url.origin === site &&
    !path.startsWith('//') &&
    url.pathname !== adminMfaPath
    ? path
    : null;
}

export type AdminMfaStatus = 'NotEnrolled' | 'Pending' | 'Active' | 'Disabled';
export type AdminMfaState = {
  status: AdminMfaStatus;
  sessionVerified: boolean;
};

const base = '/api/auth/admin-mfa';
const statuses: readonly string[] = [
  'NotEnrolled',
  'Pending',
  'Active',
  'Disabled',
];

export function createAdminMfaApi(request: AccountRequest) {
  async function sendCode(path: string, code: string) {
    const response = await request(base + path, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ code }),
    });
    if (!response.ok) throw await responseError(response);
    if (response.status !== 204)
      throw new IdentityError(502, 'response_invalid');
  }

  return {
    async read(signal: AbortSignal): Promise<AdminMfaState> {
      const value = await accountResponse<AdminMfaState>(
        await request(base, { signal }),
      );
      if (
        !statuses.includes(value?.status) ||
        typeof value.sessionVerified !== 'boolean'
      )
        throw new IdentityError(502, 'response_invalid');
      return value;
    },
    // Gives the key that the Admin types into the authenticator app.
    async begin(): Promise<string> {
      const value = await accountResponse<{ secret: string }>(
        await request(base + '/enrollment', { method: 'POST' }),
      );
      if (
        typeof value?.secret !== 'string' ||
        !/^[A-Z2-7]{32}$/.test(value.secret)
      )
        throw new IdentityError(502, 'response_invalid');
      return value.secret;
    },
    confirm: (code: string) => sendCode('/enrollment/confirm', code),
    verify: (code: string) => sendCode('/verify', code),
  };
}

// Six digits as typed or pasted from an authenticator, which often shows "123 456".
export function normalizeCode(value: string) {
  const code = value.replace(/\s/g, '');
  return /^[0-9]{6}$/.test(code) ? code : null;
}

export function groupSecret(secret: string) {
  return secret.match(/.{1,4}/g)?.join(' ') ?? secret;
}

export function adminMfaErrorMessage(error: unknown) {
  if (error instanceof IdentityError) {
    switch (error.code) {
      case 'session_check_interrupted':
        return 'Phiên đang được kiểm tra. Hãy thử lại sau giây lát.';
      case 'admin_mfa_code_invalid':
        return 'Mã không đúng hoặc đã được dùng. Hãy chờ ứng dụng hiện mã mới rồi nhập lại.';
      case 'admin_mfa_locked': {
        const minutes = Math.max(1, Math.ceil(error.retryAfter / 60));
        return `Bạn đã nhập sai quá nhiều lần. Hãy thử lại sau ${minutes} phút.`;
      }
      case 'admin_mfa_already_active':
      case 'admin_mfa_not_pending':
      case 'admin_mfa_not_active':
        return 'Trạng thái xác thực vừa thay đổi. Hãy tải lại trạng thái rồi tiếp tục.';
      case 'admin_mfa_credential_unavailable':
        return 'Máy chủ chưa đọc được đăng ký xác thực của bạn. Hãy liên hệ người vận hành để đặt lại.';
    }
    if (error.status === 429)
      return 'Bạn đã gửi quá nhiều yêu cầu. Hãy chờ rồi thử lại.';
    if (error.status === 401)
      return 'Phiên đã hết hạn. Hãy đăng nhập lại để tiếp tục.';
    if (error.status === 403) return 'Tài khoản này không có quyền quản trị.';
  }
  return 'Chưa thể kết nối với Tronee. Hãy kiểm tra kết nối rồi thử lại.';
}
