import {
  completeNoticeNavigation,
  noticeNavigationLabel,
  type ContractCheckResult,
  type NoticeNavigation,
} from './noticeNavigation.ts';
import type { AccountWorkspace } from './workspacePreference.ts';

export const noticeFilterLabels = {
  all: 'Tất cả',
  tenant: 'Người thuê',
  landlord: 'Chủ trọ',
} as const;

type NoticeFilter = keyof typeof noticeFilterLabels;
export type CustomerWorkspace = Exclude<NoticeFilter, 'all'>;

const contexts = {
  contract: 'Hợp đồng',
  'landlord-approved': 'Hồ sơ chủ trọ đã được duyệt',
  'landlord-registration': 'Đăng ký chủ trọ',
  rental: 'Yêu cầu thuê',
  handover: 'Bàn giao',
  billing: 'Hóa đơn',
  payment: 'Thanh toán',
  support: 'Hỗ trợ',
  other: 'Thông báo nghiệp vụ',
} as const;

export type NoticeSummary = {
  readonly id: string;
  readonly workspace: CustomerWorkspace | null;
  readonly context: keyof typeof contexts;
  readonly title: string;
  readonly body: string;
  readonly readAt: string | null;
};

// The inbox service approves this text for the recipient independently of target access.
export type AccountNotice = Omit<NoticeSummary, 'workspace'> & {
  readonly workspace?: unknown;
  readonly target: unknown;
};

// The page of an opened notice, or why it cannot be opened.
export type NoticeDestination =
  | {
      readonly kind: 'open';
      readonly workspace: CustomerWorkspace;
      readonly path: string;
    }
  | {
      readonly kind:
        'blocked' | 'expired' | 'deleted' | 'unavailable' | 'retry';
    };

function classifiedWorkspace(value: unknown): CustomerWorkspace | null {
  return value === 'tenant' || value === 'landlord' ? value : null;
}

export function noticeContextLabel(notice: NoticeSummary): string {
  return Object.hasOwn(contexts, notice.context)
    ? contexts[notice.context]
    : contexts.other;
}

export function noticeMetadataLabel(notice: NoticeSummary): string {
  const context = noticeContextLabel(notice);
  const base = notice.workspace
    ? `${noticeFilterLabels[notice.workspace]}, ${context}`
    : context;
  return notice.readAt === null ? `${base}, Chưa đọc` : base;
}

// The adapter supplies the complete recipient-authorized account snapshot.
export function projectNoticeCenter(
  notices: readonly AccountNotice[],
  filter: NoticeFilter,
) {
  const unread = { all: 0, tenant: 0, landlord: 0 };
  const items: NoticeSummary[] = [];
  for (const { id, workspace, context, title, body, readAt } of notices) {
    const normalizedWorkspace = classifiedWorkspace(workspace);
    const normalizedReadAt =
      typeof readAt === 'string' && readAt.length > 0 ? readAt : null;
    if (normalizedReadAt === null) {
      unread.all++;
      if (normalizedWorkspace !== null) unread[normalizedWorkspace]++;
    }
    if (
      filter === 'all' ||
      (normalizedWorkspace !== null && filter === normalizedWorkspace)
    ) {
      items.push({
        id,
        workspace: normalizedWorkspace,
        context,
        title: typeof title === 'string' ? title : '',
        body: typeof body === 'string' ? body : '',
        readAt: normalizedReadAt,
      });
    }
  }
  return { items, unread };
}

export function landlordApprovalAction(
  notice: NoticeSummary,
  allowedWorkspaces: readonly AccountWorkspace[],
): string | null {
  return notice.workspace === 'tenant' &&
    notice.context === 'landlord-approved' &&
    allowedWorkspaces.includes('landlord')
    ? 'Chuyển sang Chủ trọ'
    : null;
}

export const unclassifiedDestinationNotice = 'Đích chưa mở được';
export const unsupportedDestinationNotice =
  'Chưa mở được nội dung này trên Web.';

export type NoticeRowActions = {
  readonly switchToLandlord: string | null;
  readonly openResult: boolean;
  readonly blockedNote: string | null;
};

export function noticeRowActions(
  notice: NoticeSummary,
  allowedWorkspaces: readonly AccountWorkspace[],
  canOpen = true,
): NoticeRowActions {
  if (notice.workspace === null) {
    return {
      switchToLandlord: null,
      openResult: false,
      blockedNote: unclassifiedDestinationNotice,
    };
  }
  const switchToLandlord = landlordApprovalAction(notice, allowedWorkspaces);
  const hasResult = notice.context !== 'landlord-approved';
  return {
    switchToLandlord,
    openResult: hasResult && canOpen,
    blockedNote: hasResult && !canOpen ? unsupportedDestinationNotice : null,
  };
}

export function switchWorkspaceFromNotice(
  notice: NoticeSummary,
  allowedWorkspaces: readonly AccountWorkspace[],
  changeWorkspace: (workspace: AccountWorkspace, explicit: boolean) => boolean,
): boolean {
  if (!landlordApprovalAction(notice, allowedWorkspaces)) return false;
  return changeWorkspace('landlord', true);
}

export function workspaceSwitchAnnouncement(
  previous: AccountWorkspace | null,
  next: AccountWorkspace | null,
): string | null {
  if (!previous || !next || previous === next) return null;
  if (next === 'tenant' || next === 'landlord') {
    return `Đã chuyển sang không gian ${noticeFilterLabels[next]}.`;
  }
  return null;
}

export type InboxLoadState = 'loading' | 'error' | 'empty' | 'ready';

export function workspaceStatusAnnouncement(
  inboxState: InboxLoadState,
  announcement: string | null,
): {
  readonly role: 'status';
  readonly visible: boolean;
  readonly text: string;
  readonly inboxState: InboxLoadState;
} {
  return {
    role: 'status',
    visible: true,
    text: announcement ?? '',
    inboxState,
  };
}

export function focusAfterWorkspaceSwitch(
  target: { focus(): void } | null,
  previous: AccountWorkspace | null,
  next: AccountWorkspace | null,
): string | null {
  const announcement = workspaceSwitchAnnouncement(previous, next);
  if (announcement) target?.focus();
  return announcement;
}

export function reconcileNoticeOpen(
  pending: NoticeNavigation,
  currentItems: readonly AccountNotice[],
  refreshedItems: readonly AccountNotice[] | null,
  result: ContractCheckResult,
  allowedWorkspaces: readonly CustomerWorkspace[],
) {
  const completed = completeNoticeNavigation(
    pending,
    refreshedItems && pending.scope
      ? { scope: pending.scope, items: refreshedItems }
      : null,
    result,
    allowedWorkspaces,
  );
  if (result.kind === 'signed-out') {
    return {
      state: completed.state,
      items: null as readonly AccountNotice[] | null,
      destination: null,
      refreshFailed: false,
    };
  }
  if (refreshedItems === null) {
    const scope = completed.state.scope;
    const retryStatus =
      result.kind === 'offline' ? ('offline' as const) : ('retry' as const);
    return {
      state: scope
        ? {
            scope,
            check: null,
            view: {
              status: retryStatus,
              label: noticeNavigationLabel(retryStatus),
              noticeVisible: true,
            },
          }
        : completed.state,
      items: currentItems,
      destination: null,
      refreshFailed: true,
    };
  }
  return {
    state: completed.state,
    items: refreshedItems,
    destination: completed.destination,
    refreshFailed: false,
  };
}
