import type { RouteObject } from 'react-router';
import {
  AccountPage,
  LoginPage,
  RegisterPage,
  VerifyEmailPage,
} from '../features/identity/AccountPages';
import {
  signInPath,
  switchAccountPath,
  type DestinationPaths,
  type ShellFeature,
} from '../shell/navigation';
import { SessionCover } from '../shell/WebShell';
import { NoticeRoutes } from './NoticeRoutes';

const noticeFeature: ShellFeature = {
  routes: [],
  accountRoutes: [
    { path: '/thong-bao', element: <NoticeRoutes contract={false} /> },
    { path: '/hop-dong/:id', element: <NoticeRoutes contract /> },
  ],
  paths: { notifications: '/thong-bao' },
};

const accountFeature: ShellFeature = {
  routes: [
    { path: signInPath, element: <LoginPage /> },
    { path: '/dang-ky', element: <RegisterPage /> },
    { path: '/xac-minh-email', element: <VerifyEmailPage /> },
    { path: '/tai-khoan', element: <AccountPage /> },
    { path: switchAccountPath, element: <AccountPage switching /> },
  ],
  paths: { 'sign-in': signInPath, account: '/tai-khoan' },
};

// Add a feature here. Its routes and menu items need no other change.
const features: readonly ShellFeature[] = [noticeFeature, accountFeature];

export const featureRoutes: RouteObject[] = [
  ...features.flatMap(({ routes }) => routes),
  {
    element: <SessionCover />,
    children: features.flatMap(({ accountRoutes = [] }) => accountRoutes),
  },
];
export const featurePaths: DestinationPaths = Object.assign(
  {},
  ...features.map(({ paths }) => paths),
);
