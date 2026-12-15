import {
  createBrowserRouter,
  Link,
  Outlet,
  RouterProvider,
} from 'react-router';
import { WelcomePage } from './features/foundation/WelcomePage';

const router = createBrowserRouter([
  {
    path: '/',
    element: (
      <main className="shell">
        <Outlet />
      </main>
    ),
    errorElement: (
      <main className="shell">
        <h1>Không thể hiển thị trang</h1>
        <p className="intro">Vui lòng tải lại trang để thử lại.</p>
        <a href="/">Về trang chủ</a>
      </main>
    ),
    children: [
      { index: true, element: <WelcomePage /> },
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

export function App() {
  return <RouterProvider router={router} />;
}
