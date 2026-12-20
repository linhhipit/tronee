import { createContext, useContext, useEffect } from 'react';
import {
  createBrowserRouter,
  Link,
  NavLink,
  Outlet,
  RouterProvider,
  useLocation,
} from 'react-router';
import { WelcomePage } from './features/foundation/WelcomePage';
import { buildShellNavigation } from './shell/navigation';
import { NoticeRoutes, type NoticeClient } from './routing/NoticeRoutes';

const Client = createContext<NoticeClient | null>(null);

function Layout() {
  const { key, pathname } = useLocation();
  const client = useContext(Client);
  const navigation = buildShellNavigation(
    client
      ? {
          kind: 'customer',
          capabilities: [client.workspace === 'tenant' ? 'TENANT' : 'LANDLORD'],
          destinations: { [client.workspace]: ['notifications'] },
        }
      : { kind: 'guest' },
    client?.workspace,
  );
  const notice = navigation.items.find((item) => item.id === 'notifications');
  useEffect(() => {
    const heading = document.querySelector('main h1');
    document.title =
      pathname === '/'
        ? 'Tronee'
        : (heading?.textContent ?? 'Trang') + ' · Tronee';
    document.querySelector<HTMLElement>('main')?.focus();
  }, [key, pathname]);
  return (
    <>
      <header className="mast">
        <Link to="/" aria-label="Tronee · Trang chủ" className="brand">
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
          <NavLink to="/thong-bao">{notice?.label ?? 'Thông báo'}</NavLink>
        </nav>
      </header>
      <main className="shell" tabIndex={-1}>
        <Outlet />
      </main>
    </>
  );
}

function ProtectedPage({ contract = false }: { contract?: boolean }) {
  const client = useContext(Client);
  const location = useLocation();
  return (
    <NoticeRoutes
      key={JSON.stringify([
        location.key,
        client?.sessionKey,
        client?.accountId,
        client?.workspace,
      ])}
      client={client}
      contract={contract}
    />
  );
}

const router = createBrowserRouter([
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
      { index: true, element: <WelcomePage /> },
      { path: 'thong-bao', element: <ProtectedPage /> },
      { path: 'hop-dong/:id', element: <ProtectedPage contract /> },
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

export function App({ client = null }: { client?: NoticeClient | null }) {
  return (
    <Client.Provider value={client}>
      <RouterProvider router={router} />
    </Client.Provider>
  );
}
