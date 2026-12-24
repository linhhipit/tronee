import type { RouteObject } from 'react-router';
import { adminMfaPath } from '../features/access/adminMfaApi';
import { PropertyReviewPage } from '../features/administration/PropertyReviewPage';
import { PropertyReviewQueuePage } from '../features/administration/PropertyReviewQueuePage';
import {
  AccountPage,
  LoginPage,
  RegisterPage,
  VerifyEmailPage,
} from '../features/identity/AccountPages';
import { KycPage } from '../features/kyc/KycPage';
import { OwnedPropertiesPage } from '../features/properties/OwnedPropertiesPage';
import { PropertyDetailPage } from '../features/properties/PropertyDetailPage';
import { PropertySubmissionPage } from '../features/properties/PropertySubmissionPage';
import { RoomManagementPage } from '../features/properties/RoomManagementPage';
import {
  signInPath,
  switchAccountPath,
  type DestinationPaths,
  type ShellFeature,
} from '../shell/navigation';
import { SessionCover } from '../shell/WebShell';
import { AdminMfaRoute } from './AdminMfaRoute';
import { listingFeature } from './listingFeature';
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
  accountRoutes: [{ path: adminMfaPath, element: <AdminMfaRoute /> }],
  paths: {},
};

const propertyReviewFeature: ShellFeature = {
  routes: [],
  accountRoutes: [
    {
      path: '/quan-tri/duyet-tai-san',
      element: <PropertyReviewQueuePage mfaPath={adminMfaPath} />,
    },
    {
      path: '/quan-tri/duyet-tai-san/:propertyId',
      element: <PropertyReviewPage mfaPath={adminMfaPath} />,
    },
  ],
  paths: { 'property-review': '/quan-tri/duyet-tai-san' },
};

const kycFeature: ShellFeature = {
  routes: [],
  accountRoutes: [{ path: '/kyc', element: <KycPage /> }],
  paths: {},
};

const propertyFeature: ShellFeature = {
  routes: [],
  accountRoutes: [
    { path: '/tai-san', element: <OwnedPropertiesPage /> },
    { path: '/tai-san/nop-ho-so', element: <PropertySubmissionPage /> },
    { path: '/tai-san/:propertyId', element: <PropertyDetailPage /> },
    {
      path: '/tai-san/:propertyId/nop-lai',
      element: <PropertySubmissionPage mode="resubmit" />,
    },
    {
      path: '/tai-san/:propertyId/phong/tao',
      element: <RoomManagementPage />,
    },
    {
      path: '/tai-san/:propertyId/phong/:roomId',
      element: <RoomManagementPage />,
    },
  ],
  paths: { properties: '/tai-san', 'post-listing': '/tai-san' },
};

// Add a feature here. Its routes and menu items need no other change.
const features: readonly ShellFeature[] = [
  noticeFeature,
  accountFeature,
  listingFeature,
  accessFeature,
  propertyReviewFeature,
  kycFeature,
  propertyFeature,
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
