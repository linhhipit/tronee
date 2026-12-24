import { Fragment, type ReactNode } from 'react';
import { Link, Navigate } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import type { Account } from '../identity/session';
import { useSessionAccount } from '../identity/sessionAccount';

// Shows a page to the signed-in account. The page stays mounted through token
// renewals and starts empty for another session or another account.
export function PropertyAccess({
  title,
  children,
}: {
  readonly title: string;
  readonly children: (account: Account, request: AccountRequest) => ReactNode;
}) {
  const { session, state, account, request } = useSessionAccount();

  if (account && request) {
    return (
      <Fragment key={`${account.session}:${account.profile.id}`}>
        {children(account, request)}
      </Fragment>
    );
  }
  if (state.kind === 'guest' || state.kind === 'expired') {
    // The shell keeps the way back here.
    return <Navigate to="/dang-nhap" replace />;
  }
  return (
    <section className="prop-page">
      <h1>{title}</h1>
      {state.kind === 'error' ? (
        <>
          <p role="alert">Không thể xác định phiên đăng nhập hiện tại.</p>
          <div className="prop-actions">
            <button
              type="button"
              className="btn-secondary"
              onClick={() => void session.restore()}
            >
              Thử lại
            </button>
            <Link to="/dang-nhap">Đăng nhập</Link>
          </div>
        </>
      ) : (
        <p role="status">Đang kiểm tra phiên đăng nhập…</p>
      )}
    </section>
  );
}
