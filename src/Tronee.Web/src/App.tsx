import { useEffect } from 'react';
import {
  createBrowserRouter,
  Link,
  NavLink,
  Outlet,
  RouterProvider,
  useLocation,
} from 'react-router';
import { featurePaths, featureRoutes } from './routing/features';
import { HomePage } from './routing/HomePage';
import { brandHomeAriaLabel, formatPageTitle } from './shell/pageTitle';
import {
  ResumeNavigation,
  WebShellProvider,
  WorkspaceNavigation,
  shellScope,
  useWebShell,
  type NoticeClient,
  type ShellAuthentication,
} from './shell/WebShell';

function Layout() {
  const { key, pathname } = useLocation();
  const { client, navigation, paths } = useWebShell();
  const notice = navigation.items.find((item) => item.id === 'notifications');
  // WorkspaceNavigation lists the admin items next to the workspace choice.
  const items = navigation.workspace === 'admin' ? [] : navigation.items;
  // An admin signs out there too, also without any permission.
  const hasAccountItem = items.some(({ id }) => id === 'account');
  useEffect(() => {
    const heading = document.querySelector('main h1');
    document.title = formatPageTitle(pathname, heading?.textContent);
    document.querySelector<HTMLElement>('main')?.focus();
  }, [key, pathname]);
  return (
    <>
      <header className="mast">
        <Link to="/" aria-label={brandHomeAriaLabel} className="brand">
          <svg viewBox="0 0 32 32" width="32" height="32" aria-hidden="true">
            <path
              fill="currentColor"
              d="M2 13 16 2l14 11v15a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2Z"
            />
            <path fill="white" d="M9 13h14v4h-5v9h-4v-9H9z" />
          </svg>
          Tronee
        </Link>
        <nav aria-label="Điều hướng chính">
          <NavLink to="/" end>
            Trang chủ
          </NavLink>
          {navigation.workspace !== 'admin' && (
            <NavLink to="/thong-bao">{notice?.label ?? 'Thông báo'}</NavLink>
          )}
          {items.map(({ id, label }) =>
            paths[id] && id !== 'notifications' ? (
              <NavLink key={id} to={paths[id]}>
                {label}
              </NavLink>
            ) : null,
          )}
          {client && paths.account && !hasAccountItem && (
            <NavLink to={paths.account}>Tài khoản</NavLink>
          )}
          <WorkspaceNavigation />
        </nav>
      </header>
      <main className="shell" tabIndex={-1}>
        <ResumeNavigation key={shellScope(client)} />
        <Outlet />
      </main>
    </>
  );
}

export const router = createBrowserRouter([
  {
    path: '/',
    element: <Layout />,
    errorElement: (
      <main className="shell">
        <h1>Không thể hiển thị trang</h1>
        <a href="/">Về trang chủ</a>
      </main>
    ),
    children: [
      { index: true, element: <HomePage /> },
      ...featureRoutes,
      {
        path: '*',
        element: (
          <>
            <h1>Không tìm thấy trang</h1>
            <Link to="/">Về trang chủ</Link>
          </>
        ),
      },
    ],
  },
]);

export function App({
  client = null,
  auth,
}: {
  client?: NoticeClient | null;
  auth?: ShellAuthentication;
}) {
  return (
    <WebShellProvider client={client} auth={auth} paths={featurePaths}>
      <RouterProvider router={router} />
    </WebShellProvider>
  );
}
