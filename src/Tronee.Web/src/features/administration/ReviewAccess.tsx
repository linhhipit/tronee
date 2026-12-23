import type { ReactNode } from 'react';
import { Link, Navigate, useLocation } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import type { Account } from '../identity/session';
import { useSessionAccount } from '../identity/sessionAccount';

// Menu-level guidance only. The API decides access to every application.
export function ReviewAccess({
  title,
  mfaPath,
  children,
}: {
  readonly title: string;
  // Without it, the MFA page is not part of this version yet.
  readonly mfaPath: string | undefined;
  readonly children: (account: Account, request: AccountRequest) => ReactNode;
}) {
  const { session, state, account, request } = useSessionAccount();
  const { pathname, search } = useLocation();
  const returnTo = pathname + search;

  if (account && request) {
    const { requiresAdminMfa, adminPermissions } = account.workspaces;
    if (adminPermissions.includes('property-review'))
      return children(account, request);
    return (
      <section className="review-page">
        <h1>{title}</h1>
        {requiresAdminMfa ? (
          <>
            <p>Phiên này cần xác thực hai lớp trước khi duyệt hồ sơ.</p>
            {mfaPath ? (
              <Link
                className="btn-primary"
                to={`${mfaPath}?returnTo=${encodeURIComponent(returnTo)}`}
                state={{ returnTo }}
              >
                Xác thực hai lớp
              </Link>
            ) : (
              <p role="status">Bước xác thực hai lớp chưa khả dụng.</p>
            )}
          </>
        ) : (
          <p role="alert">Tài khoản này chưa có quyền duyệt tài sản.</p>
        )}
      </section>
    );
  }
  if (state.kind === 'guest' || state.kind === 'expired') {
    return (
      <Navigate
        to={`/dang-nhap?returnTo=${encodeURIComponent(returnTo)}`}
        state={{ returnTo }}
        replace
      />
    );
  }
  return (
    <section className="review-page">
      <h1>{title}</h1>
      {state.kind === 'error' ? (
        <>
          <p role="alert">Chưa kiểm tra được phiên đăng nhập.</p>
          <button type="button" onClick={() => void session.restore()}>
            Thử lại
          </button>
        </>
      ) : state.kind === 'logout-error' ? (
        <p role="alert">Đăng xuất chưa hoàn tất.</p>
      ) : (
        <p role="status">Đang kiểm tra phiên đăng nhập…</p>
      )}
    </section>
  );
}
