import type { RouteObject } from 'react-router';
import { AdminMfaPage } from '../features/access/AdminMfaPage';
import { adminMfaPath } from '../features/access/adminMfaApi';
import { PropertyReviewPage } from '../features/administration/PropertyReviewPage';
import { PropertyReviewQueuePage } from '../features/administration/PropertyReviewQueuePage';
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

const accessFeature: ShellFeature = {
  routes: [],
  accountRoutes: [{ path: adminMfaPath, element: <AdminMfaPage /> }],
  paths: {},
};

const propertyReviewFeature: ShellFeature = {
  routes: [],
  accountRoutes: [
    { path: '/quan-tri/duyet-tai-san', element: <PropertyReviewQueuePage /> },
    {
      path: '/quan-tri/duyet-tai-san/:propertyId',
      element: <PropertyReviewPage />,
    },
  ],
  paths: { 'property-review': '/quan-tri/duyet-tai-san' },
};

// Add a feature here. Its routes and menu items need no other change.
const features: readonly ShellFeature[] = [
  noticeFeature,
  accountFeature,
  accessFeature,
  propertyReviewFeature,
];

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
