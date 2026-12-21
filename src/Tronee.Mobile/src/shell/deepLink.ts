import { parseContractId } from "./contractDestination.ts";
import type {
  CustomerMode,
  MobileShellState,
  ShellAccessRequest,
} from "./navigation.ts";
import type { NoticeInbox } from "./noticeNavigation.ts";

const retentionMs = 30 * 60 * 1000;
const contractPrefix = "/contracts/";
const nativePrefix = "tronee-dev://";

type ContractTarget = { readonly contractId: string; readonly screen?: never };
type NotificationsTarget = {
  readonly screen: "notifications";
  readonly contractId?: never;
};
type DeepLinkTarget = ContractTarget | NotificationsTarget;

export type DeepLinkIntent = DeepLinkTarget & {
  readonly capturedAt: number;
  readonly expectedAccountId: string | null;
};

export interface DeepLinkIntentStorage {
  read(): Promise<unknown>;
  write(intent: DeepLinkIntent | null): Promise<void>;
}

type DeepLinkOptions = {
  readonly now: () => number;
  readonly storage: DeepLinkIntentStorage;
  // Exact HTTPS origin controlled by the application, supplied by the adapter.
  readonly webOrigin?: string;
};

export type DeepLinkCheck = DeepLinkTarget & {
  readonly accountId: string;
};

export type DeepLinkRead = { readonly accountId: string } & (
  | ({
      readonly status: 200;
      readonly relationship: CustomerMode;
    } & ContractTarget)
  | ({
      readonly status: 200;
      readonly scope: NoticeInbox["scope"];
    } & NotificationsTarget)
  | ({
      readonly status: 401 | 403 | 404 | "expired" | "offline" | "unavailable";
    } & DeepLinkTarget)
);

type Pending = {
  readonly check: DeepLinkCheck;
  readonly session: ShellAccessRequest;
  readonly navigationEpoch: number;
};

const switchAccount = { id: "switch-account", label: "Đổi tài khoản" } as const;

function home(state: MobileShellState) {
  const workspace =
    state.mode === "tenant" || state.mode === "landlord" ? state.mode : null;
  return {
    id: "workspace-home",
    workspace,
    label: "Về màn hình chính",
  } as const;
}

function parseLink(
  input: unknown,
  origin: string | undefined,
): DeepLinkTarget | null {
  if (typeof input !== "string") return null;
  let path = input;
  let prefix = contractPrefix;
  if (input.startsWith(nativePrefix)) {
    path = `/${input.slice(nativePrefix.length)}`;
  } else if (origin && input.startsWith(`${origin}/`)) {
    path = input.slice(origin.length);
    if (path === "/thong-bao") return { screen: "notifications" };
    if (path.startsWith("/hop-dong/")) prefix = "/hop-dong/";
  }
  const contractId = path.startsWith(prefix)
    ? parseContractId(path.slice(prefix.length))
    : null;
  return contractId ? { contractId } : null;
}

function readStoredIntent(value: unknown): DeepLinkIntent | null {
  if (
    !value ||
    typeof value !== "object" ||
    !("capturedAt" in value) ||
    typeof value.capturedAt !== "number" ||
    !Number.isFinite(value.capturedAt) ||
    !("expectedAccountId" in value) ||
    (value.expectedAccountId !== null &&
      typeof value.expectedAccountId !== "string")
  ) {
    return null;
  }
  const metadata = {
    capturedAt: value.capturedAt,
    expectedAccountId: value.expectedAccountId,
  };
  if ("screen" in value) {
    return value.screen === "notifications" && !("contractId" in value)
      ? { ...metadata, screen: "notifications" }
      : null;
  }
  const contractId = parseContractId("contractId" in value && value.contractId);
  return contractId ? { ...metadata, contractId } : null;
}

function isCurrent(shell: MobileShellState, pending: Pending) {
  return (
    shell.access.status === "ready" &&
    shell.access.request === pending.session &&
    shell.navigationEpoch === pending.navigationEpoch
  );
}

// Keep one store across the authentication flow. Its adapter binds each check
// to the active credentials and supplies the current shell after the read.
export function createDeepLinkIntentStore({
  now,
  storage,
  webOrigin,
}: DeepLinkOptions) {
  const origin =
    webOrigin &&
    webOrigin.trim() === webOrigin &&
    /^https:\/\/[a-z0-9]+(?:[.-][a-z0-9]+)*(?::[1-9]\d{0,4})?$/.test(webOrigin)
      ? webOrigin
      : undefined;
  let intent: DeepLinkIntent | null = null;
  let pending: Pending | null = null;
  let expired = false;
  let revision = 0;
  let write = Promise.resolve();

  function save() {
    const snapshot = intent;
    const next = write
      .catch(() => {})
      .then(() => storage.write(snapshot && { ...snapshot }));
    write = next;
    void next.catch(() => {}); // The caller may observe the individual save failure.
    return next;
  }

  function clear(wasExpired = false) {
    revision += 1;
    intent = null;
    pending = null;
    expired = wasExpired;
    return save();
  }

  function hasExpired(value: DeepLinkIntent) {
    const age = now() - value.capturedAt;
    return !Number.isFinite(age) || age < 0 || age >= retentionMs;
  }

  function expireIfDue() {
    return intent && hasExpired(intent) ? clear(true) : null;
  }

  function expiredView(shell: MobileShellState) {
    return {
      status: "expired",
      label: "Liên kết đã hết hạn",
      home: home(shell),
    } as const;
  }

  function unavailable(shell: MobileShellState) {
    return {
      status: "unavailable",
      label: "Mục này hiện không khả dụng",
      home: home(shell),
    } as const;
  }

  function denied(shell: MobileShellState) {
    return {
      status: "denied",
      label: "Bạn không thể truy cập mục này",
      home: home(shell),
      action: switchAccount,
    } as const;
  }

  const signIn = {
    status: "sign-in",
    label: "Đăng nhập để mở liên kết",
  } as const;

  return {
    async restore() {
      if (revision !== 0) return;
      const stored = readStoredIntent(await storage.read());
      if (revision !== 0) return;
      revision += 1;
      intent = stored;
      if (stored && hasExpired(stored)) await clear(true);
    },

    // An account hint may come from trusted application metadata. URLs never
    // carry an account hint, arbitrary redirect or business action.
    capture(input: unknown, expectedAccountId: string | null = null) {
      const target = parseLink(input, origin);
      const capturedAt = now();
      if (!target || !Number.isFinite(capturedAt)) {
        return { accepted: false, saved: null };
      }
      if (
        intent &&
        intent.contractId === target.contractId &&
        intent.screen === target.screen &&
        intent.expectedAccountId === expectedAccountId &&
        !hasExpired(intent)
      ) {
        return { accepted: true, saved: null };
      }
      revision += 1;
      intent = { ...target, capturedAt, expectedAccountId };
      pending = null;
      expired = false;
      return { accepted: true, saved: save() };
    },

    cancel() {
      return clear();
    },

    remainingMs() {
      if (!intent) return expired ? 0 : null;
      return hasExpired(intent) ? 0 : retentionMs - (now() - intent.capturedAt);
    },

    expireIfDue,

    resume(shell: MobileShellState) {
      void expireIfDue();
      if (!intent)
        return expired ? expiredView(shell) : ({ status: "idle" } as const);
      if (shell.access.status === "unavailable") return unavailable(shell);
      if (shell.access.status === "checking") {
        return {
          status: "waiting-access",
          label: "Đang xác định quyền truy cập",
        } as const;
      }
      if (shell.access.status !== "ready") return signIn;
      const { accountId, request } = shell.access;
      if (
        intent.expectedAccountId !== null &&
        intent.expectedAccountId !== accountId
      ) {
        return {
          status: "wrong-account",
          label: "Hãy đổi tài khoản để mở liên kết",
          action: switchAccount,
        } as const;
      }
      if (
        !shell.workspaces.some(
          ({ mode, awaitingPermissions }) =>
            mode !== "guest" && !awaitingPermissions,
        )
      )
        return denied(shell);
      if (!pending || !isCurrent(shell, pending)) {
        const check: DeepLinkCheck = intent.screen
          ? { accountId, screen: intent.screen }
          : { accountId, contractId: intent.contractId };
        pending = {
          check: Object.freeze(check),
          session: request,
          navigationEpoch: shell.navigationEpoch,
        };
      }
      return { status: "checking", check: pending.check } as const;
    },

    complete(
      shell: MobileShellState,
      check: DeepLinkCheck,
      result: DeepLinkRead | null,
    ) {
      if (
        !intent ||
        !pending ||
        pending.check !== check ||
        !isCurrent(shell, pending)
      ) {
        return { view: { status: "ignored" } as const, saved: null };
      }
      pending = null;
      if (hasExpired(intent)) {
        return { view: expiredView(shell), saved: clear(true) };
      }
      if (
        result?.accountId !== check.accountId ||
        result.contractId !== check.contractId ||
        result.screen !== check.screen
      ) {
        return { view: unavailable(shell), saved: null };
      }
      switch (result.status) {
        case 200:
          if (result.screen === "notifications") {
            if (!shell.notices.scope || result.scope !== shell.notices.scope) {
              return { view: unavailable(shell), saved: null };
            }
            return {
              view: {
                status: "open",
                destination: { screen: "notifications" },
              } as const,
              saved: clear(),
            };
          }
          if (
            !shell.workspaces.some(
              ({ mode, awaitingPermissions }) =>
                mode === result.relationship && !awaitingPermissions,
            )
          )
            return { view: denied(shell), saved: null };
          return {
            view: {
              status: "open",
              destination: {
                screen: "S12",
                contractId: result.contractId,
                workspace: result.relationship,
              },
            } as const,
            saved: clear(),
          };
        case 401:
          return { view: signIn, saved: null };
        case 403:
          return { view: denied(shell), saved: null };
        case "expired":
          return { view: expiredView(shell), saved: clear(true) };
        default:
          return { view: unavailable(shell), saved: null };
      }
    },
  };
}
