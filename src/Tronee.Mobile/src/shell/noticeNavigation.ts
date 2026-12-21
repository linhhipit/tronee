type Workspace = "tenant" | "landlord";

type NoticeContext = {
  readonly accountId: string;
  readonly sessionEpoch: number;
  readonly workspace: Workspace;
};

type NoticeSummary = {
  readonly title: string;
  readonly body: string;
};

type InboxNotice = {
  readonly id: string;
  readonly target?: unknown;
  // Optional plain text approved for the recipient's historical inbox.
  readonly summary?: NoticeSummary;
};

export type NoticeLookup = {
  readonly scope: NoticeContext;
  readonly contractId: string;
};

export type NoticeInbox = {
  readonly scope: NoticeContext;
  readonly items: readonly InboxNotice[];
};

export type ContractRead = {
  readonly scope: NoticeContext;
  readonly contractId: string;
} & (
  | { readonly status: 200; readonly relationship: Workspace }
  | { readonly status: 401 | 403 | 404 | "offline" | "unavailable" }
);

type SelectedNotice = {
  readonly noticeId: string;
  readonly notice: NoticeSummary;
  readonly contractId: string | null;
};

type Selection = SelectedNotice &
  (
    | { readonly status: "checking"; readonly check: NoticeLookup }
    | { readonly status: "open"; readonly contractId: string }
    | { readonly status: "blocked" | "offline" | "unavailable" }
  );

export type NoticeNavigation = {
  readonly scope: NoticeContext | null;
  readonly selection: Selection | null;
};

const labels = {
  inbox: "Thông báo",
  "sign-in": "Đăng nhập lại để xem thông báo",
  checking: "Đang kiểm tra quyền truy cập",
  open: "Hợp đồng",
  blocked: "Không thể mở mục này",
  offline: "Mất kết nối. Hãy kết nối lại và thử lại.",
  unavailable: "Chưa thể xác minh quyền truy cập",
} as const;

// Replace this state when the account, session epoch or workspace changes.
export function createNoticeNavigation(
  context: NoticeContext | null,
): NoticeNavigation {
  return {
    scope: context && Object.freeze({ ...context }),
    selection: null,
  };
}

// The inbox adapter maps the open-ended TargetHint.type to this local name.
function readContractId(target: unknown): string | null {
  if (
    !target ||
    typeof target !== "object" ||
    !("type" in target) ||
    target.type !== "contract" ||
    !("id" in target) ||
    typeof target.id !== "string" ||
    target.id.length !== 36 ||
    !/^[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}$/i.test(
      target.id,
    )
  ) {
    return null;
  }
  return target.id.toLowerCase();
}

function checkSelectedNotice(
  state: NoticeNavigation,
  selected: SelectedNotice,
): NoticeNavigation {
  const { scope } = state;
  const { noticeId, notice, contractId } = selected;
  const selection: Selection =
    scope && contractId
      ? {
          status: "checking",
          noticeId,
          notice,
          contractId,
          check: Object.freeze({ scope, contractId }),
        }
      : { status: "blocked", noticeId, notice, contractId: null };
  return { scope, selection };
}

export function beginNoticeNavigation(
  state: NoticeNavigation,
  inbox: NoticeInbox,
  noticeId: string,
): NoticeNavigation {
  if (!state.scope || inbox.scope !== state.scope) return state;

  const item = inbox.items.find(({ id }) => id === noticeId);
  if (!item) return state;

  return checkSelectedNotice(state, {
    noticeId,
    notice: summarizeNotice(item),
    contractId: readContractId(item.target),
  });
}

function summarizeNotice(item: InboxNotice): NoticeSummary {
  return {
    title: item.summary?.title ?? labels.inbox,
    body: item.summary?.body ?? "",
  };
}

export function getPendingNoticeCheck(state: NoticeNavigation) {
  return state.selection?.status === "checking" ? state.selection.check : null;
}

// The adapter completes the exact outstanding check with a fresh contract read
// under its captured scope. Opening the S12 screen grants no artifact access.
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
  if (
    result?.scope === scope &&
    result.contractId === contractId &&
    result.status === 401
  ) {
    return createNoticeNavigation(null);
  }
  const { noticeId } = selection;
  const item =
    inbox?.scope === scope
      ? inbox.items.find(({ id }) => id === noticeId)
      : undefined;
  if (!item) return enterNoticeInbox(state);

  const notice = summarizeNotice(item);
  if (readContractId(item.target) !== contractId) {
    return {
      scope,
      selection: { status: "unavailable", noticeId, notice, contractId: null },
    };
  }
  let status: "blocked" | "offline" | "unavailable" = "unavailable";
  if (result?.scope === scope && result.contractId === contractId) {
    switch (result.status) {
      case 200:
        if (result.relationship === scope.workspace) {
          return {
            scope,
            selection: { status: "open", noticeId, notice, contractId },
          };
        }
        break;
      case 403:
      case 404:
        status = "blocked";
        break;
      case "offline":
        status = "offline";
        break;
    }
  }

  return { scope, selection: { status, noticeId, notice, contractId } };
}

export function recheckNoticeDestination(
  state: NoticeNavigation,
): NoticeNavigation {
  return state.selection?.contractId
    ? checkSelectedNotice(state, state.selection)
    : state;
}

// Both platforms pop to the inbox; a push can enter the inbox without a target.
export function enterNoticeInbox(state: NoticeNavigation): NoticeNavigation {
  return state.selection ? { scope: state.scope, selection: null } : state;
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
        workspace: scope.workspace,
      },
      canGoBack: true,
    } as const;
  }
  return {
    status: selection.status,
    screen: "S17",
    label: labels[selection.status],
    notice: selection.notice,
    canGoBack: true,
    canRetry:
      selection.contractId !== null &&
      (selection.status === "offline" || selection.status === "unavailable"),
  } as const;
}
