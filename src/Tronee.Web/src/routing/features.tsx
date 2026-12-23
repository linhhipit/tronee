import type { RouteObject } from 'react-router';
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

// Pass mfaPath to both pages when the MFA page (/quan-tri/xac-thuc-hai-lop) is
// added. Until then they say that this step is not available.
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
