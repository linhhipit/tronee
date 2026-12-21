import {
  beginNoticeNavigation,
  completeNoticeNavigation,
  createNoticeNavigation,
  enterNoticeInbox,
  recheckNoticeDestination,
  type ContractRead,
  type NoticeInbox,
  type NoticeLookup,
  type NoticeNavigation,
} from "./noticeNavigation.ts";

type CustomerMode = "tenant" | "landlord";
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

const tenantTabs = [
  explore,
  { id: "rental-work", label: "Việc thuê", reads: rentalReads },
  messages,
  account,
] as const;

const landlordTabs = [
  { id: "landlord-work", label: "Việc cần làm", reads: rentalReads },
  { id: "property", label: "Tài sản", reads: ["property.read"] },
  { id: "contracts", label: "Hợp đồng", reads: ["contract.read"] },
  messages,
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
};

export type MobileShellProjection = {
  readonly capabilities: readonly string[];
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
  | { readonly status: "ready"; readonly accountId: string };

export type MobileShellState = {
  readonly access: Access;
  readonly workspaces: readonly Workspace[];
  readonly mode: ShellMode | null;
  readonly history: readonly Destination[];
  readonly notices: NoticeNavigation;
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
  return workspaces;
}

function atWorkspaceRoot(
  workspace: Workspace | undefined,
): Pick<MobileShellState, "mode" | "history"> {
  const root = workspace?.tabs[0];
  return { mode: workspace?.mode ?? null, history: root ? [root.id] : [] };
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
  return {
    ...state,
    ...atWorkspaceRoot(workspace),
    notices: createNoticeNavigation(context),
  };
}

function enterGuest(state: MobileShellState): MobileShellState {
  const guest: Workspace = {
    mode: "guest",
    label: "Khách",
    tabs: [{ id: explore.id, label: explore.label }],
    awaitingPermissions: false,
  };
  return {
    access: { status: "guest" },
    workspaces: [guest],
    ...atWorkspaceRoot(guest),
    notices: createNoticeNavigation(null),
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
  return {
    tabs: workspace?.tabs.map((tab) => ({ ...tab })) ?? [],
    active: state.history.at(-1) ?? null,
    canGoBack: state.history.length > 1,
    notice: shellNotice(state.access, workspace),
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
        ({ mode }) => mode === access.preferredMode,
      );
      return enterCustomerWorkspace(
        { ...state, access: { status: "ready", accountId }, workspaces },
        preferred ?? workspaces[0],
      );
    }
    case "switch-mode": {
      const workspace = state.workspaces.find(
        ({ mode }) => mode === action.mode,
      );
      if (!workspace || workspace.mode === state.mode) return state;
      return enterCustomerWorkspace(
        { ...state, navigationEpoch: state.navigationEpoch + 1 },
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
      return withNoticeNavigation(state, notices);
    }
    case "recheck-notice":
      return withNoticeNavigation(
        state,
        recheckNoticeDestination(state.notices),
      );
    case "enter-notice-inbox":
      return withNoticeNavigation(state, enterNoticeInbox(state.notices));
    case "back":
      return state.history.length > 1
        ? { ...state, history: state.history.slice(0, -1) }
        : state;
  }
}
