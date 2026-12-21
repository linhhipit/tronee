import { parseContractId } from "./contractDestination.ts";
import type { CustomerMode } from "./navigation.ts";

type NoticeContext = {
  readonly accountId: string;
  readonly sessionEpoch: number;
  readonly workspace: CustomerMode;
};

type NoticeSummary = {
  readonly title: string;
  readonly body: string;
};

const contextLabels = {
  account: "Tài khoản",
  "landlord-approved": "Đăng ký chủ trọ đã được duyệt",
  "landlord-registration": "Đăng ký chủ trọ",
  property: "Khu trọ",
  rental: "Yêu cầu thuê",
  contract: "Hợp đồng",
  finance: "Thu chi",
  billing: "Hóa đơn",
  payment: "Thanh toán",
  handover: "Bàn giao",
  occupancy: "Cư trú",
  viewing: "Lịch xem",
  support: "Hỗ trợ",
  other: "Thông báo",
} as const;

export type NoticeBusinessContext = keyof typeof contextLabels;

type InboxNotice = {
  readonly id: string;
  readonly workspace?: CustomerMode | null;
  readonly context?: NoticeBusinessContext;
  readonly readAt?: string | null;
  readonly read?: boolean;
  readonly target?: unknown;
  // Plain text approved by the server for this recipient's inbox.
  readonly summary?: NoticeSummary;
};

export type NoticeLookup = {
  readonly scope: NoticeContext;
  readonly contractId: string;
  readonly workspace: CustomerMode;
};

export type NoticeInbox = {
  readonly scope: NoticeContext;
  readonly items: readonly InboxNotice[];
};

export type ContractRead = {
  readonly scope: NoticeContext;
  readonly contractId: string;
} & (
  | { readonly status: 200; readonly relationship: CustomerMode }
  | {
      readonly status:
        401 | 403 | 404 | "offline" | "unavailable" | "expired" | "deleted";
    }
);

type Failure = "blocked" | "offline" | "unavailable" | "expired" | "deleted";
type SelectedNotice = {
  readonly noticeId: string;
  readonly notice: NoticeSummary;
  readonly contractId: string | null;
  readonly workspace: CustomerMode | null;
  readonly contextLabel: string | undefined;
};
type Selection = SelectedNotice &
  (
    | { readonly status: "checking"; readonly check: NoticeLookup }
    | {
        readonly status: "open";
        readonly contractId: string;
        readonly check: NoticeLookup;
        readonly destinationWorkspace: CustomerMode;
        readonly read: boolean;
      }
    | { readonly status: Failure }
  );

export type NoticeReadRequest = {
  readonly scope: NoticeContext;
  readonly noticeId: string;
};

export type NoticeNavigation = {
  readonly scope: NoticeContext | null;
  readonly selection: Selection | null;
  readonly allowedWorkspaces: readonly CustomerMode[];
  readonly pendingReads: readonly NoticeReadRequest[];
  readonly readIds: readonly string[];
};

const labels = {
  inbox: "Thông báo",
  "sign-in": "Đăng nhập lại để xem thông báo",
  checking: "Đang kiểm tra quyền truy cập",
  open: "Hợp đồng",
  blocked: "Không thể mở mục này",
  offline: "Mất kết nối. Hãy kết nối lại và thử lại.",
  unavailable: "Chưa thể xác minh quyền truy cập",
  expired: "Mục này đã hết hạn",
  deleted: "Mục này đã bị xóa",
} as const;

const filterLabels = {
  all: "Tất cả",
  tenant: "Người thuê",
  landlord: "Chủ trọ",
};
const filterIds = ["all", "tenant", "landlord"] as const;
export type NoticeFilter = (typeof filterIds)[number];

export function createNoticeNavigation(
  context: NoticeContext | null,
  allowedWorkspaces: readonly CustomerMode[] = context
    ? [context.workspace]
    : [],
): NoticeNavigation {
  return {
    scope: context && Object.freeze({ ...context }),
    selection: null,
    allowedWorkspaces: [...allowedWorkspaces],
    pendingReads: [],
    readIds: [],
  };
}

function currentItems(state: NoticeNavigation, inbox: NoticeInbox | null) {
  // The current recipient's inbox determines notice visibility. The workspace
  // allowlist governs opening a destination.
  return state.scope && inbox?.scope === state.scope ? inbox.items : [];
}

function noticeIsRead(state: NoticeNavigation, item: InboxNotice): boolean {
  const read =
    item.readAt === undefined
      ? item.read === true
      : typeof item.readAt === "string" && item.readAt.trim().length > 0;
  return read || state.readIds.includes(item.id);
}

function businessLabel(item: InboxNotice) {
  return item.context && Object.hasOwn(contextLabels, item.context)
    ? contextLabels[item.context]
    : contextLabels.other;
}

function readWorkspace(value: unknown): CustomerMode | null {
  return value === "tenant" || value === "landlord" ? value : null;
}

export function getNoticeCenterView(
  state: NoticeNavigation,
  inbox: NoticeInbox | null,
  filter: NoticeFilter = "all",
) {
  const { scope } = state;
  const items = scope
    ? currentItems(state, inbox).map((item) => {
        const workspace = readWorkspace(item.workspace);
        return {
          id: item.id,
          workspace,
          workspaceLabel: workspace ? filterLabels[workspace] : null,
          contextLabel: businessLabel(item),
          summary: summarizeNotice(item),
          unread: !noticeIsRead(state, item),
          workspaceSwitch:
            item.context === "landlord-approved" &&
            workspace === "tenant" &&
            state.allowedWorkspaces.includes("landlord")
              ? {
                  label: "Chuyển sang Chủ trọ",
                  action: { type: "switch-mode", mode: "landlord" } as const,
                }
              : null,
        };
      })
    : [];
  return {
    filter,
    filters: filterIds.map((id) => ({
      id,
      label: filterLabels[id],
      unread: items.filter(
        (item) => item.unread && (id === "all" || item.workspace === id),
      ).length,
    })),
    items:
      filter === "all"
        ? items
        : items.filter((item) => item.workspace === filter),
  };
}

function readContractId(target: unknown): string | null {
  if (
    !target ||
    typeof target !== "object" ||
    !("type" in target) ||
    target.type !== "contract" ||
    !("id" in target)
  ) {
    return null;
  }
  return parseContractId(target.id);
}

function summarizeNotice(item: InboxNotice): NoticeSummary {
  const title =
    typeof item.summary?.title === "string" && item.summary.title.trim()
      ? item.summary.title
      : businessLabel(item);
  const body = typeof item.summary?.body === "string" ? item.summary.body : "";
  return { title, body };
}

function checkSelectedNotice(
  state: NoticeNavigation,
  selected: SelectedNotice,
): NoticeNavigation {
  const { scope } = state;
  const { noticeId, notice, contractId, workspace, contextLabel } = selected;
  const details = { noticeId, notice, workspace, contextLabel };
  const selection: Selection =
    scope &&
    contractId &&
    workspace !== null &&
    state.allowedWorkspaces.includes(workspace)
      ? {
          ...details,
          status: "checking",
          contractId,
          check: Object.freeze({
            scope,
            contractId,
            workspace,
          }),
        }
      : { ...details, status: "blocked", contractId: null };
  return { ...state, selection };
}

export function beginNoticeNavigation(
  state: NoticeNavigation,
  inbox: NoticeInbox,
  noticeId: string,
): NoticeNavigation {
  const item = currentItems(state, inbox).find(({ id }) => id === noticeId);
  if (!item) return state;
  return checkSelectedNotice(state, {
    noticeId,
    notice: summarizeNotice(item),
    contractId: readContractId(item.target),
    workspace: readWorkspace(item.workspace),
    contextLabel: item.context ? businessLabel(item) : undefined,
  });
}

export function getPendingNoticeCheck(state: NoticeNavigation) {
  return state.selection?.status === "checking" ? state.selection.check : null;
}

export function getOpenNoticeCheck(state: NoticeNavigation) {
  return state.selection?.status === "open" ? state.selection.check : null;
}

// The adapter supplies fresh, resource-level evidence for the exact check.
export function completeNoticeNavigation(
  state: NoticeNavigation,
  inbox: NoticeInbox | null,
  check: NoticeLookup,
  result: ContractRead | null,
): NoticeNavigation {
  const { scope, selection } = state;
  if (!scope || selection?.status !== "checking" || selection.check !== check) {
    return state;
  }

  const { contractId } = check;
  const evidence =
    result?.scope === scope && result.contractId === contractId ? result : null;
  if (evidence?.status === 401) return createNoticeNavigation(null);

  const { noticeId } = selection;
  const item = currentItems(state, inbox).find(({ id }) => id === noticeId);
  if (!item) return enterNoticeInbox(state);
  const itemWorkspace = readWorkspace(item.workspace);
  const details = {
    noticeId,
    notice: summarizeNotice(item),
    workspace: itemWorkspace,
    contextLabel: item.context ? businessLabel(item) : undefined,
  };
  if (
    readContractId(item.target) !== contractId ||
    itemWorkspace !== check.workspace
  ) {
    return {
      ...state,
      selection: { ...details, status: "unavailable", contractId: null },
    };
  }

  const workspace = check.workspace;
  if (!state.allowedWorkspaces.includes(workspace)) {
    return {
      ...state,
      selection: { ...details, status: "blocked", contractId: null },
    };
  }
  if (evidence?.status === 200 && evidence.relationship === workspace) {
    return {
      ...state,
      selection: {
        ...details,
        status: "open",
        contractId,
        destinationWorkspace: workspace,
        check,
        read: noticeIsRead(state, item),
      },
    };
  }
  let status: Failure = "unavailable";
  switch (evidence?.status) {
    case 403:
    case 404:
      status = "blocked";
      break;
    case "offline":
    case "expired":
    case "deleted":
      status = evidence.status;
      break;
  }

  return {
    ...state,
    selection: { ...details, status, contractId },
  };
}

export function confirmNoticeDestinationOpened(
  state: NoticeNavigation,
  check: NoticeLookup,
): NoticeNavigation {
  const { scope, selection, pendingReads, readIds } = state;
  if (
    !scope ||
    selection?.status !== "open" ||
    selection.check !== check ||
    selection.read ||
    readIds.includes(selection.noticeId) ||
    pendingReads.some(({ noticeId }) => noticeId === selection.noticeId)
  ) {
    return state;
  }
  return {
    ...state,
    pendingReads: [
      ...pendingReads,
      Object.freeze({ scope, noticeId: selection.noticeId }),
    ],
  };
}

export function acknowledgeNoticeRead(
  state: NoticeNavigation,
  request: NoticeReadRequest,
  saved: boolean,
): NoticeNavigation {
  if (!state.pendingReads.includes(request)) return state;
  return {
    ...state,
    pendingReads: state.pendingReads.filter((pending) => pending !== request),
    readIds: saved ? [...state.readIds, request.noticeId] : state.readIds,
  };
}

export function recheckNoticeDestination(
  state: NoticeNavigation,
): NoticeNavigation {
  return state.selection?.contractId
    ? checkSelectedNotice(state, state.selection)
    : state;
}

export function enterNoticeInbox(state: NoticeNavigation): NoticeNavigation {
  return state.selection ? { ...state, selection: null } : state;
}

export function getNoticeNavigationView(state: NoticeNavigation) {
  const { scope, selection } = state;
  if (!scope) {
    return {
      status: "sign-in",
      label: labels["sign-in"],
      canGoBack: false,
    } as const;
  }
  if (!selection) {
    return {
      status: "inbox",
      screen: "S17",
      label: labels.inbox,
      canGoBack: false,
    } as const;
  }
  if (selection.status === "open") {
    return {
      status: "open",
      screen: "S12",
      label: labels.open,
      destination: {
        contractId: selection.contractId,
        workspace: selection.destinationWorkspace,
      },
      canGoBack: true,
    } as const;
  }
  return {
    status: selection.status,
    screen: "S17",
    label: labels[selection.status],
    notice: { ...selection.notice },
    ...(selection.workspace && {
      workspace: selection.workspace,
      workspaceLabel: filterLabels[selection.workspace],
    }),
    ...(selection.contextLabel && {
      contextLabel: selection.contextLabel,
    }),
    canGoBack: true,
    canRetry:
      selection.contractId !== null &&
      (selection.status === "offline" || selection.status === "unavailable"),
  } as const;
}
