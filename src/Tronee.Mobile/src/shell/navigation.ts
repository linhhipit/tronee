import {
  acknowledgeNoticeRead,
  beginNoticeNavigation,
  confirmNoticeDestinationOpened,
  completeNoticeNavigation,
  createNoticeNavigation,
  enterNoticeInbox,
  recheckNoticeDestination,
  type ContractRead,
  type NoticeInbox,
  type NoticeLookup,
  type NoticeNavigation,
  type NoticeReadRequest,
} from "./noticeNavigation.ts";

export type CustomerMode = "tenant" | "landlord";
type ShellMode = "guest" | CustomerMode;

const explore = { id: "find", label: "Khám phá", reads: [] } as const;
const messages = {
  id: "chat",
  label: "Tin nhắn",
  reads: ["chat.read"],
} as const;
const account = {
  id: "account",
  label: "Tài khoản",
  reads: ["profile.read"],
} as const;
const rentalReads = ["rental.read", "viewing.read"] as const;
const notifications = { id: "notifications", label: "Thông báo" } as const;
const assistantCapabilities = ["read", "draft"] as const;
type AssistantCapability = (typeof assistantCapabilities)[number];

const tenantTabs = [
  explore,
  { id: "rental-work", label: "Việc thuê", reads: rentalReads },
  messages,
  account,
] as const;

const landlordTabs = [
  { id: "overview", label: "Tổng quan", reads: rentalReads },
  { id: "property", label: "Khu trọ", reads: ["property.read"] },
  { id: "contracts", label: "Hợp đồng", reads: ["contract.read"] },
  { id: "finance", label: "Thu chi", reads: ["invoice.read", "payment.read"] },
  account,
] as const;

type TabId = (typeof tenantTabs | typeof landlordTabs)[number]["id"];
type Destination = TabId | "sign-in";
type Tab = { readonly id: TabId; readonly label: string };

type Workspace = {
  readonly mode: ShellMode;
  readonly label: string;
  readonly tabs: readonly Tab[];
  readonly awaitingPermissions: boolean;
  readonly chat: boolean;
  readonly assistant: readonly AssistantCapability[];
};

export type MobileShellProjection = {
  readonly capabilities: readonly string[];
  readonly allowedModes?: readonly CustomerMode[];
  // The caller projects read permissions into the corresponding workspace.
  // An omitted workspace is unresolved. These permissions only shape navigation.
  readonly permissions?: Readonly<
    Partial<Record<CustomerMode, readonly string[]>>
  >;
};

export type ShellAccessRequest = { readonly accountId: string };

type Access =
  | { readonly status: "waiting-session" | "guest" }
  | {
      readonly status: "checking";
      readonly request: ShellAccessRequest;
      readonly preferredMode: CustomerMode | null;
    }
  | {
      readonly status: "unavailable";
      readonly accountId: string;
      readonly preferredMode: CustomerMode | null;
    }
  | {
      readonly status: "ready";
      readonly accountId: string;
      readonly request: ShellAccessRequest;
    };

export type MobileShellState = {
  readonly access: Access;
  readonly workspaces: readonly Workspace[];
  readonly mode: ShellMode | null;
  readonly history: readonly Destination[];
  readonly notices: NoticeNavigation;
  readonly landlordApproved: boolean;
  // Key the consumer's navigation subtree by this value.
  readonly navigationEpoch: number;
};

export type MobileShellAction =
  | { readonly type: "session-changed"; readonly accountId: string | null }
  | { readonly type: "refresh-access" }
  | {
      readonly type: "access-resolved";
      readonly request: ShellAccessRequest;
      readonly projection: MobileShellProjection;
      readonly rememberedMode?: CustomerMode | null;
    }
  | {
      readonly type: "landlord-approval-received";
      readonly request: ShellAccessRequest;
      readonly projection: MobileShellProjection;
    }
  | {
      readonly type: "access-unavailable";
      readonly request: ShellAccessRequest;
    }
  | { readonly type: "switch-mode"; readonly mode: CustomerMode }
  | { readonly type: "select-tab"; readonly tab: TabId }
  | { readonly type: "open-sign-in" }
  | {
      readonly type: "open-notice";
      readonly inbox: NoticeInbox;
      readonly noticeId: string;
    }
  | {
      readonly type: "notice-resolved";
      readonly inbox: NoticeInbox | null;
      readonly check: NoticeLookup;
      readonly result: ContractRead | null;
    }
  | { readonly type: "notice-destination-opened"; readonly check: NoticeLookup }
  | {
      readonly type: "notice-read-saved" | "notice-read-failed";
      readonly request: NoticeReadRequest;
    }
  | { readonly type: "recheck-notice" }
  | { readonly type: "enter-notice-inbox" }
  | { readonly type: "back" };

export function createMobileShell(): MobileShellState {
  return {
    access: { status: "waiting-session" },
    workspaces: [],
    mode: null,
    history: [],
    notices: createNoticeNavigation(null),
    landlordApproved: false,
    navigationEpoch: 0,
  };
}

function customerWorkspace(
  mode: CustomerMode,
  permissions: readonly string[] | undefined,
): Workspace {
  const landlord = mode === "landlord";
  const entries = landlord ? landlordTabs : tenantTabs;
  return {
    mode,
    label: landlord ? "Chủ trọ" : "Người thuê",
    tabs: entries
      .filter(
        ({ reads }) =>
          reads.length === 0 ||
          reads.some((permission) => permissions?.includes(permission)),
      )
      .map(({ id, label }) => ({ id, label })),
    awaitingPermissions: permissions === undefined,
    chat: messages.reads.some((permission) =>
      permissions?.includes(permission),
    ),
    assistant: landlord
      ? assistantCapabilities.filter((capability) =>
          permissions?.includes(`assistant.${capability}`),
        )
      : [],
  };
}

function customerWorkspaces(projection: MobileShellProjection): Workspace[] {
  const landlord = projection.capabilities.includes("LANDLORD");
  const workspaces: Workspace[] = [];
  if (landlord) {
    workspaces.push(
      customerWorkspace("landlord", projection.permissions?.landlord),
    );
  }
  if (landlord || projection.capabilities.includes("TENANT")) {
    workspaces.push(
      customerWorkspace("tenant", projection.permissions?.tenant),
    );
  }
  return projection.allowedModes
    ? workspaces.filter(
        ({ mode }) =>
          mode !== "guest" && projection.allowedModes?.includes(mode),
      )
    : workspaces;
}

function atWorkspaceRoot(
  workspace: Workspace | undefined,
): Pick<MobileShellState, "mode" | "history"> {
  const root = workspace?.tabs[0];
  return { mode: workspace?.mode ?? null, history: root ? [root.id] : [] };
}

function resolvedCustomerModes(
  workspaces: readonly Workspace[],
): CustomerMode[] {
  return workspaces.flatMap(({ mode, awaitingPermissions }) =>
    mode !== "guest" && !awaitingPermissions ? [mode] : [],
  );
}

function enterCustomerWorkspace(
  state: MobileShellState,
  workspace: Workspace | undefined,
): MobileShellState {
  const { access, navigationEpoch } = state;
  const context =
    access.status === "ready" &&
    workspace &&
    workspace.mode !== "guest" &&
    !workspace.awaitingPermissions
      ? {
          accountId: access.accountId,
          sessionEpoch: navigationEpoch,
          workspace: workspace.mode,
        }
      : null;
  const notices = createNoticeNavigation(
    context,
    resolvedCustomerModes(state.workspaces),
  );
  const sameAccount =
    context && state.notices.scope?.accountId === context.accountId;
  return {
    ...state,
    ...atWorkspaceRoot(workspace),
    notices: sameAccount
      ? {
          ...notices,
          pendingReads: state.notices.pendingReads,
          readIds: state.notices.readIds,
        }
      : notices,
  };
}

function enterGuest(state: MobileShellState): MobileShellState {
  const guest: Workspace = {
    mode: "guest",
    label: "Khách",
    tabs: [{ id: explore.id, label: explore.label }],
    awaitingPermissions: false,
    chat: false,
    assistant: [],
  };
  return {
    access: { status: "guest" },
    workspaces: [guest],
    ...atWorkspaceRoot(guest),
    notices: createNoticeNavigation(null),
    landlordApproved: false,
    navigationEpoch: state.navigationEpoch + 1,
  };
}

function startAccessCheck(
  state: MobileShellState,
  accountId: string,
  preferredMode: CustomerMode | null,
): MobileShellState {
  return {
    access: {
      status: "checking",
      request: Object.freeze({ accountId }),
      preferredMode,
    },
    workspaces: [],
    ...atWorkspaceRoot(undefined),
    notices: createNoticeNavigation(null),
    landlordApproved: false,
    navigationEpoch: state.navigationEpoch + 1,
  };
}

const notices = {
  pending: { status: "pending", label: "Đang xác định quyền truy cập" },
  unavailable: {
    status: "unavailable",
    label: "Chưa xác định được chế độ sử dụng",
  },
  empty: { status: "empty", label: "Chưa có mục nào để hiển thị" },
} as const;

function currentWorkspace(state: MobileShellState) {
  return state.workspaces.find(({ mode }) => mode === state.mode);
}

function shellNotice(access: Access, workspace: Workspace | undefined) {
  if (
    access.status === "waiting-session" ||
    access.status === "checking" ||
    workspace?.awaitingPermissions
  ) {
    return { ...notices.pending };
  }
  if (!workspace) return { ...notices.unavailable };
  return workspace.tabs.length === 0 ? { ...notices.empty } : null;
}

export function getMobileShellView(state: MobileShellState) {
  const workspace = currentWorkspace(state);
  const active = state.history.at(-1) ?? null;
  const persistentEntries: { id: "chat" | "notifications"; label: string }[] =
    [];
  if (workspace?.chat) {
    persistentEntries.push({ id: messages.id, label: messages.label });
  }
  if (state.notices.scope) persistentEntries.push({ ...notifications });
  return {
    tabs: workspace?.tabs.map((tab) => ({ ...tab })) ?? [],
    active,
    canGoBack: state.history.length > 1 || state.notices.selection !== null,
    notice: shellNotice(state.access, workspace),
    persistentEntries,
    assistant:
      workspace?.assistant.length &&
      (active === "overview" ||
        active === "property" ||
        active === "finance" ||
        active === "contracts")
        ? {
            id: "assistant" as const,
            label: "Trợ lý AI",
            context: active,
            capabilities: [...workspace.assistant],
          }
        : null,
    landlordApproval:
      state.landlordApproved &&
      state.mode === "tenant" &&
      state.workspaces.some(
        ({ mode, awaitingPermissions }) =>
          mode === "landlord" && !awaitingPermissions,
      )
        ? {
            label: "Chuyển sang Chủ trọ",
            action: { type: "switch-mode", mode: "landlord" } as const,
          }
        : null,
  };
}

function withNoticeNavigation(
  state: MobileShellState,
  notices: NoticeNavigation,
) {
  return notices === state.notices ? state : { ...state, notices };
}

export function updateMobileShell(
  state: MobileShellState,
  action: MobileShellAction,
): MobileShellState {
  const access = state.access;
  switch (action.type) {
    case "session-changed":
      return action.accountId === null
        ? enterGuest(state)
        : startAccessCheck(state, action.accountId, null);
    case "refresh-access":
      if (access.status === "checking") {
        return startAccessCheck(
          state,
          access.request.accountId,
          access.preferredMode,
        );
      }
      if (access.status === "unavailable") {
        return startAccessCheck(state, access.accountId, access.preferredMode);
      }
      if (access.status === "ready") {
        const preferredMode = state.mode === "guest" ? null : state.mode;
        return startAccessCheck(state, access.accountId, preferredMode);
      }
      return state;
    case "access-resolved":
    case "access-unavailable": {
      // Complete only the exact request issued for the current session.
      if (access.status !== "checking" || action.request !== access.request) {
        return state;
      }
      const accountId = access.request.accountId;
      if (action.type === "access-unavailable") {
        return {
          ...state,
          access: {
            status: "unavailable",
            accountId,
            preferredMode: access.preferredMode,
          },
        };
      }
      const workspaces = customerWorkspaces(action.projection);
      const preferred = workspaces.find(
        ({ mode }) => mode === (access.preferredMode ?? action.rememberedMode),
      );
      return enterCustomerWorkspace(
        {
          ...state,
          access: { status: "ready", accountId, request: access.request },
          workspaces,
        },
        preferred ??
          workspaces.find(({ mode }) => mode === "tenant") ??
          workspaces[0],
      );
    }
    case "landlord-approval-received": {
      if (
        access.status !== "ready" ||
        action.request !== access.request ||
        state.mode !== "tenant" ||
        !action.projection.capabilities.includes("LANDLORD")
      )
        return state;
      const permissions = action.projection.permissions?.landlord;
      if (permissions === undefined) {
        const owner = state.workspaces.find(({ mode }) => mode === "landlord");
        return owner && !owner.awaitingPermissions
          ? { ...state, landlordApproved: true }
          : state;
      }
      const workspaces = [
        customerWorkspace("landlord", permissions),
        ...state.workspaces.filter(({ mode }) => mode !== "landlord"),
      ];
      return {
        ...state,
        workspaces,
        landlordApproved: true,
        notices: {
          ...state.notices,
          allowedWorkspaces: resolvedCustomerModes(workspaces),
        },
      };
    }
    case "switch-mode": {
      const workspace = state.workspaces.find(
        ({ mode }) => mode === action.mode,
      );
      if (!workspace || workspace.mode === state.mode) return state;
      return enterCustomerWorkspace(
        {
          ...state,
          landlordApproved:
            action.mode === "landlord" ? false : state.landlordApproved,
          navigationEpoch: state.navigationEpoch + 1,
        },
        workspace,
      );
    }
    case "select-tab": {
      if (
        state.history.at(-1) === action.tab ||
        !currentWorkspace(state)?.tabs.some(({ id }) => id === action.tab)
      ) {
        return state;
      }
      const previous = state.history.indexOf(action.tab);
      return {
        ...state,
        history:
          previous === -1
            ? [...state.history, action.tab]
            : state.history.slice(0, previous + 1),
      };
    }
    case "open-sign-in":
      if (state.mode !== "guest" || state.history.at(-1) === "sign-in") {
        return state;
      }
      return { ...state, history: [...state.history, "sign-in"] };
    case "open-notice":
      return withNoticeNavigation(
        state,
        beginNoticeNavigation(state.notices, action.inbox, action.noticeId),
      );
    case "notice-resolved": {
      const notices = completeNoticeNavigation(
        state.notices,
        action.inbox,
        action.check,
        action.result,
      );
      if (state.notices.scope && !notices.scope) return enterGuest(state);
      const destination =
        notices.selection?.status === "open"
          ? notices.selection.destinationWorkspace
          : null;
      if (
        notices !== state.notices &&
        destination &&
        destination !== state.mode
      ) {
        const workspace = state.workspaces.find(
          ({ mode, awaitingPermissions }) =>
            mode === destination && !awaitingPermissions,
        );
        if (!workspace) return state;
        return {
          ...state,
          ...atWorkspaceRoot(workspace),
          notices,
          navigationEpoch: state.navigationEpoch + 1,
        };
      }
      return withNoticeNavigation(state, notices);
    }
    case "notice-destination-opened":
      return withNoticeNavigation(
        state,
        confirmNoticeDestinationOpened(state.notices, action.check),
      );
    case "notice-read-saved":
    case "notice-read-failed":
      return withNoticeNavigation(
        state,
        acknowledgeNoticeRead(
          state.notices,
          action.request,
          action.type === "notice-read-saved",
        ),
      );
    case "recheck-notice":
      return withNoticeNavigation(
        state,
        recheckNoticeDestination(state.notices),
      );
    case "enter-notice-inbox":
      return withNoticeNavigation(state, enterNoticeInbox(state.notices));
    case "back":
      if (state.notices.selection) {
        return withNoticeNavigation(state, enterNoticeInbox(state.notices));
      }
      return state.history.length > 1
        ? { ...state, history: state.history.slice(0, -1) }
        : state;
  }
}
