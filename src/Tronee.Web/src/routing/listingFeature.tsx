import { PropertyPage } from '../features/listings/PropertyPage';
import { RoomPage } from '../features/listings/RoomPage';
import type { ShellFeature } from '../shell/navigation';

// Public pages: the state of the session never hides or blocks them.
export const listingFeature: ShellFeature = {
  routes: [
    { path: '/tin-dang/:propertyId', element: <PropertyPage /> },
    { path: '/tin-dang/:propertyId/phong/:roomId', element: <RoomPage /> },
  ],
  paths: {},
};
