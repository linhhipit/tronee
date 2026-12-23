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
import { NoticeRoutes } from './NoticeRoutes';

const noticeFeature: ShellFeature = {
  routes: [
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

export const featureRoutes = features.flatMap(({ routes }) => routes);
export const featurePaths: DestinationPaths = Object.assign(
  {},
  ...features.map(({ paths }) => paths),
);
