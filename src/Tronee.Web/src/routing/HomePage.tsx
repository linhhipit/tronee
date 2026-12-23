import { Link, useLocation } from 'react-router';
import { WelcomePage } from '../features/foundation/WelcomePage';
import { signInPath } from '../shell/navigation';
import { useWebShell } from '../shell/WebShell';

function HomeAccount() {
  const { client, auth } = useWebShell();
  const { state } = useLocation();
  // The name is hidden while the session is being checked.
  if (auth?.recovery) return auth.recovery;
  if (client) {
    return client.displayName ? (
      <p>Bạn đang dùng tài khoản {client.displayName}.</p>
    ) : null;
  }
  return (
    <>
      {state?.signedOut === true && <p role="status">Bạn đã đăng xuất.</p>}
      <div className="home-actions">
        <Link className="btn-primary" to="/dang-ky">
          Tạo tài khoản
        </Link>
        <Link className="btn-secondary" to={signInPath}>
          Đăng nhập
        </Link>
      </div>
    </>
  );
}

export function HomePage() {
  return (
    <WelcomePage>
      <HomeAccount />
    </WelcomePage>
  );
}
