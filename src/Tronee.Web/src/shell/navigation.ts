import type { RouteObject } from 'react-router';

export const signInPath = '/dang-nhap';
export const switchAccountPath = '/doi-tai-khoan';

export type ShellWorkspace = 'public' | 'landlord' | 'tenant' | 'admin';

type CustomerWorkspace = 'landlord' | 'tenant';
type Destinations = readonly string[] | null;

// The session adapter projects displayable destinations for each workspace.
// A missing or null list means unresolved. An empty list means resolved.
export type ShellSession =
  | { readonly kind: 'unknown' }
  | { readonly kind: 'guest' }
  | {
      readonly kind: 'customer';
      readonly capabilities: readonly string[];
      readonly adminPermissions?: readonly string[] | null;
      readonly destinations: Readonly<
        Partial<Record<CustomerWorkspace, Destinations>>
      >;
    }
  | {
      readonly kind: 'admin';
      readonly permissions?: readonly string[] | null;
      readonly destinations?: Destinations;
    };

const workspaceLabels = {
  public: 'Khám phá',
  landlord: 'Chủ trọ',
  tenant: 'Người thuê',
  admin: 'Vận hành',
} as const satisfies Record<ShellWorkspace, string>;

const menu = {
  public: [
    { id: 'search', label: 'Tìm chỗ thuê' },
    { id: 'saved-listings', label: 'Chỗ thuê đã lưu', requiresSignIn: true },
    { id: 'post-listing', label: 'Cho thuê trên Tronee', requiresSignIn: true },
    { id: 'sign-in', label: 'Đăng nhập' },
  ],
  landlord: [
    { id: 'landlord-tasks', label: 'Việc cần làm' },
    { id: 'properties', label: 'Tài sản' },
    { id: 'rental-requests', label: 'Yêu cầu' },
    { id: 'landlord-contracts', label: 'Hợp đồng' },
    { id: 'landlord-finances', label: 'Thu chi' },
    { id: 'chat', label: 'Tin nhắn' },
    { id: 'notifications', label: 'Thông báo' },
    { id: 'account', label: 'Tài khoản' },
    { id: 'support', label: 'Hỗ trợ' },
  ],
  tenant: [
    { id: 'search', label: 'Tìm chỗ thuê' },
    { id: 'rental-journey', label: 'Việc thuê' },
    { id: 'tenant-rent', label: 'Tiền thuê' },
    { id: 'chat', label: 'Tin nhắn' },
    { id: 'notifications', label: 'Thông báo' },
    { id: 'account', label: 'Tài khoản' },
    { id: 'post-listing', label: 'Cho thuê trên Tronee' },
  ],
  admin: [
    { id: 'account-management', label: 'Quản lý tài khoản' },
    { id: 'landlord-verification', label: 'Xác minh chủ trọ' },
    { id: 'property-review', label: 'Duyệt tài sản' },
    { id: 'catalog', label: 'Danh mục' },
    { id: 'review-moderation', label: 'Kiểm duyệt đánh giá' },
    { id: 'support', label: 'Hỗ trợ' },
    { id: 'disputes', label: 'Tranh chấp' },
    { id: 'reconciliation', label: 'Đối soát' },
    { id: 'deposit-exceptions', label: 'Ngoại lệ tài chính và lệnh chi' },
  ],
} as const;

export type DestinationId = (typeof menu)[ShellWorkspace][number]['id'];

// A feature names the menu items that it serves and the path of each. An item
// without a path stays out of the menu.
export type DestinationPaths = Readonly<Partial<Record<DestinationId, string>>>;

// What a feature adds to the Web app. src/routing/features.tsx lists them all.
export type ShellFeature = {
  readonly routes: readonly RouteObject[];
  // Pages with data of the account. They are hidden, but stay mounted, while the
  // session is being checked.
  readonly accountRoutes?: readonly RouteObject[];
  readonly paths: DestinationPaths;
};

export type ShellNavigationItem = {
  readonly id: DestinationId;
  readonly label: string;
  readonly requiresSignIn?: true;
};

export type ShellNavigation = {
  readonly state: 'unknown' | 'empty' | 'forbidden' | 'ready';
  readonly workspace: ShellWorkspace | null;
  readonly workspaces: readonly {
    readonly id: ShellWorkspace;
    readonly label: string;
  }[];
  readonly items: readonly ShellNavigationItem[];
};

type WorkspaceOption =
  | { readonly id: 'public' }
  | {
      readonly id: Exclude<ShellWorkspace, 'public'>;
      readonly destinations: Destinations;
    };

function adminOption(permissions: Destinations | undefined): WorkspaceOption[] {
  return permissions && menu.admin.some(({ id }) => permissions.includes(id))
    ? [{ id: 'admin', destinations: permissions }]
    : [];
}

function workspaceOptions(session: ShellSession): readonly WorkspaceOption[] {
  switch (session.kind) {
    case 'unknown':
      return [];
    case 'guest':
      return [{ id: 'public' }];
    case 'admin':
      return adminOption(session.permissions);
    case 'customer': {
      const options: WorkspaceOption[] = [];
      const canLet = session.capabilities.includes('LANDLORD');
      if (canLet || session.capabilities.includes('TENANT')) {
        options.push({
          id: 'tenant',
          destinations: session.destinations.tenant ?? null,
        });
      }
      if (canLet) {
        options.push({
          id: 'landlord',
          destinations: session.destinations.landlord ?? null,
        });
      }
      return [...options, ...adminOption(session.adminPermissions)];
    }
  }
}

// Match the current projection against the local menu catalog for display.
// The API checks access to each resource independently of menu visibility.
export function buildShellNavigation(
  session: ShellSession,
  requestedWorkspace?: string,
): ShellNavigation {
  const options = workspaceOptions(session);
  const workspaces = options.map(({ id }) => ({
    id,
    label: workspaceLabels[id],
  }));

  if (
    session.kind === 'unknown' ||
    (session.kind === 'admin' && session.permissions === null)
  ) {
    return { state: 'unknown', workspace: null, workspaces, items: [] };
  }

  const selected =
    requestedWorkspace === undefined
      ? options[0]
      : options.find(({ id }) => id === requestedWorkspace);
  if (!selected) {
    return {
      state: requestedWorkspace === undefined ? 'empty' : 'forbidden',
      workspace: null,
      workspaces,
      items: [],
    };
  }

  const workspace = selected.id;
  if (workspace === 'public') {
    const items = menu.public.map((item) => ({ ...item }));
    return { state: 'ready', workspace, workspaces, items };
  }

  if (selected.destinations === null) {
    return { state: 'unknown', workspace, workspaces, items: [] };
  }

  const destinations = new Set(selected.destinations);
  const items = menu[workspace]
    .filter(({ id }) => destinations.has(id))
    .map((item) => ({ ...item }));
  const state = items.length === 0 ? 'empty' : 'ready';
  return { state, workspace, workspaces, items };
}

// Projects the rights that the API reports for this account onto the menu.
export function sessionFromAccess(
  access: {
    readonly allowedWorkspaces: readonly string[];
    readonly adminPermissions: readonly string[];
  },
  paths: DestinationPaths,
): Exclude<ShellSession, { kind: 'guest' | 'unknown' }> {
  const capabilities = access.allowedWorkspaces
    .filter((workspace) => workspace === 'tenant' || workspace === 'landlord')
    .map((workspace) => workspace.toUpperCase());
  if (capabilities.length === 0)
    return { kind: 'admin', permissions: access.adminPermissions };
  const served = Object.keys(paths);
  return {
    kind: 'customer',
    capabilities,
    adminPermissions: access.adminPermissions,
    destinations: { tenant: served, landlord: served },
  };
}
