type Workspace = 'tenant' | 'landlord';

type Context =
  | { readonly kind: 'unresolved' | 'signed-out' }
  | {
      readonly kind: 'active';
      readonly accountId: string;
      readonly workspace: Workspace;
    };

type Scope = { readonly accountId: string; readonly workspace: Workspace };

export type NoticeInbox = {
  readonly scope: Scope;
  readonly items: readonly { readonly id: string; readonly target: unknown }[];
};

type ContractCheck = {
  readonly scope: Scope;
  readonly noticeId: string;
  readonly contractId: string;
};

// The adapter binds the fresh Contracts response to the original check and
// the scope that produced it. The authorized workspace comes from the actor's
// relationship to this record as verified by the server.
export type ContractCheckResult = {
  readonly check: ContractCheck;
  readonly scope: Scope;
} & (
  | {
      readonly kind: 'authorized';
      readonly contractId: unknown;
      readonly workspace: Workspace;
    }
  | {
      readonly kind: 'denied' | 'missing' | 'signed-out' | 'failed' | 'unknown';
    }
);

const labels = {
  idle: 'Thông báo',
  checking: 'Đang kiểm tra quyền truy cập',
  unverified: 'Chưa xác minh được quyền truy cập',
  'sign-in': 'Đăng nhập lại để tiếp tục',
  unsupported: 'Liên kết này không khả dụng',
  unavailable: 'Không thể mở nội dung này',
  retry: 'Chưa tải được nội dung. Vui lòng thử lại.',
  ready: 'Mở hợp đồng',
} as const;

type Status = keyof typeof labels;

type NoticeNavigation = {
  readonly scope: Scope | null;
  readonly check: ContractCheck | null;
  readonly view: {
    readonly status: Status;
    readonly label: (typeof labels)[Status];
    readonly noticeVisible: boolean;
  };
};

type ContractDestination = {
  readonly screen: 'contract';
  readonly workspace: Workspace;
  readonly contractId: string;
};

function navigation(
  scope: Scope | null,
  status: Status,
  noticeVisible = false,
  check: ContractCheck | null = null,
): NoticeNavigation {
  return {
    scope,
    check,
    view: { status, label: labels[status], noticeVisible },
  };
}

// Call for every session or workspace transition, including A → B → A.
export function createNoticeNavigation(context: Context): NoticeNavigation {
  if (context.kind === 'active') {
    const scope = Object.freeze({
      accountId: context.accountId,
      workspace: context.workspace,
    });
    return navigation(scope, 'idle');
  }
  return navigation(
    null,
    context.kind === 'signed-out' ? 'sign-in' : 'unverified',
  );
}

function uuid(value: unknown): string | null {
  if (
    typeof value === 'string' &&
    value.length === 36 &&
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(
      value,
    )
  ) {
    return value.toLowerCase();
  }
  return null;
}

function contractTarget(target: unknown): string | null {
  // "contract" is the shell projection for S12. Wire TargetHint.type is open.
  if (
    typeof target === 'object' &&
    target !== null &&
    'type' in target &&
    target.type === 'contract' &&
    'id' in target
  ) {
    return uuid(target.id);
  }
  return null;
}

// Accept the selected inbox row ID. The inbox adapter supplies a projection
// from its authorized read in this scope.
export function beginNoticeNavigation(
  state: NoticeNavigation,
  inbox: NoticeInbox | null,
  selectedNoticeId: string,
): NoticeNavigation {
  const { scope } = state;
  if (!scope) return state;
  if (!inbox) return navigation(scope, 'unverified');
  if (inbox.scope !== scope) return state;

  const noticeId = uuid(selectedNoticeId);
  if (!noticeId) return navigation(scope, 'unavailable');

  const notice = inbox.items.find((item) => uuid(item.id) === noticeId);
  if (!notice) return navigation(scope, 'unavailable');

  const contractId = contractTarget(notice.target);
  if (!contractId) return navigation(scope, 'unsupported', true);

  const check = Object.freeze({ scope, noticeId, contractId });
  return navigation(scope, 'checking', true, check);
}

export function cancelNoticeNavigation(
  state: NoticeNavigation,
): NoticeNavigation {
  return state.scope ? navigation(state.scope, 'idle') : state;
}

// Supply the latest state and inbox. The destination is an immediate
// navigation instruction for this completion, separate from the stored view.
export function completeNoticeNavigation(
  state: NoticeNavigation,
  inbox: NoticeInbox | null,
  result: ContractCheckResult,
): {
  readonly state: NoticeNavigation;
  readonly destination: ContractDestination | null;
} {
  const { scope, check } = state;
  if (!scope || !check || result.check !== check) {
    return { state, destination: null };
  }
  if (result.scope === scope && result.kind === 'signed-out') {
    return { state: navigation(null, 'sign-in'), destination: null };
  }
  if (inbox?.scope !== scope) {
    return { state: navigation(scope, 'unverified'), destination: null };
  }

  const notice = inbox.items.find((item) => uuid(item.id) === check.noticeId);
  if (!notice)
    return { state: navigation(scope, 'unavailable'), destination: null };

  if (
    result.scope === scope &&
    contractTarget(notice.target) === check.contractId
  ) {
    switch (result.kind) {
      case 'authorized':
        if (
          uuid(result.contractId) === check.contractId &&
          result.workspace === scope.workspace
        ) {
          return {
            state: navigation(scope, 'ready', true),
            destination: {
              screen: 'contract',
              workspace: scope.workspace,
              contractId: check.contractId,
            },
          };
        }
        break;
      case 'denied':
      case 'missing':
        return {
          state: navigation(scope, 'unavailable', true),
          destination: null,
        };
      case 'failed':
        return { state: navigation(scope, 'retry', true), destination: null };
    }
  }
  return { state: navigation(scope, 'unverified', true), destination: null };
}
