import { useEffect, useRef, useState } from "react";
import { AppState, BackHandler, View } from "react-native";

import type { AccountAccess } from "../features/auth/api/identityApi";
import {
  AccountAction,
  AccountPage,
  AccountText,
} from "../features/auth/ui/AccountPage";
import { useTroneeTheme } from "../theme";
import type { createDeepLinkIntentStore } from "./deepLink";
import {
  createMobileShell,
  updateMobileShell,
  type CustomerMode,
  type MobileShellProjection,
} from "./navigation";
import { getNoticeCenterView, type NoticeFilter } from "./noticeNavigation";
import {
  destinationFailure,
  type ContractDestinationPort,
  type DestinationFailure,
  type InboxPage,
  type createInboxReader,
} from "./runtimeDestinations";
import { readRuntimeLink } from "./runtimeLinkCheck";
import type { createWorkspaceMemory } from "./workspaceMemory";

type Link = ReturnType<typeof createDeepLinkIntentStore>;
type Reader = ReturnType<typeof createInboxReader>;
type Destination = {
  title: string;
  workspace: CustomerMode;
  openedFrom?: { noticeId: string; hint: { type: "contract"; id: string } };
};
type Screen =
  | { type: "account" }
  | { type: "notifications" }
  | { type: "contract"; destination: Destination };
type LinkFeedback = { text: string; retry?: boolean; switchAccount?: boolean };
type InboxScope = InboxPage["inbox"]["scope"];
type InboxPages = { scope: InboxScope; pages: ReadonlyMap<string, InboxPage> };
type InboxError = { scope: InboxScope; key: string; message: string };

const workspaceLabels = { tenant: "Người thuê", landlord: "Chủ trọ" } as const;
const home = { type: "account" } as const;
const notifications = { type: "notifications" } as const;
const initialInboxKey = "all/";

function saveInboxPage(
  current: InboxPages | undefined,
  key: string,
  page: InboxPage,
): InboxPages {
  const scope = page.inbox.scope;
  const pages = new Map(current?.scope === scope ? current.pages : undefined);
  pages.set(key, page);
  return { scope, pages };
}

const failureLabels: Record<DestinationFailure, string> = {
  401: "Bạn cần đăng nhập lại.",
  403: "Bạn không thể truy cập mục này.",
  404: "Mục này hiện chưa khả dụng.",
  offline: "Chưa thể kết nối. Hãy thử lại.",
  unavailable: "Mục này hiện chưa khả dụng.",
  deleted: "Mục này đã bị xóa.",
  expired: "Mục này đã hết hạn.",
};

function project(modes: readonly CustomerMode[]): MobileShellProjection {
  return {
    allowedModes: modes,
    capabilities: modes.map((mode) => mode.toUpperCase()),
    permissions: { tenant: ["profile.read"], landlord: ["profile.read"] },
  };
}

export function SessionVerificationPage({
  checking,
  retry,
  logout,
}: {
  checking: boolean;
  retry: () => void;
  logout: () => void;
}) {
  return (
    <AccountPage title="Tài khoản">
      <AccountText status>
        {checking
          ? "Đang xác nhận phiên."
          : "Chưa thể xác nhận phiên. Hãy kiểm tra kết nối."}
      </AccountText>
      <AccountAction
        primary
        label="Thử lại kết nối"
        disabled={checking}
        onPress={retry}
      />
      <AccountAction label="Đăng xuất" onPress={logout} />
    </AccountPage>
  );
}

export function AuthorizedMobile({
  account,
  sessionId,
  link,
  linkRevision,
  workspaceMemory,
  inboxReader,
  contracts,
  appActive,
  sessionCheck,
  logout,
}: {
  account: AccountAccess;
  sessionId: number;
  link: Link;
  linkRevision: number;
  workspaceMemory: ReturnType<typeof createWorkspaceMemory>;
  inboxReader: Reader;
  contracts: ContractDestinationPort;
  appActive: boolean;
  sessionCheck?: { checking: boolean; retry: () => void };
  logout: (keepLink: boolean) => Promise<void>;
}) {
  const { space, colors, radius } = useTroneeTheme();
  const [shell, setShell] = useState(createMobileShell);
  const [screen, setScreen] = useState<Screen>(home);
  const [feedback, setFeedback] = useState<LinkFeedback | null>(null);
  const [retry, setRetry] = useState(0);
  const [filter, setFilter] = useState<NoticeFilter>("all");
  const [cursor, setCursor] = useState<string>();
  const [inbox, setInbox] = useState<InboxPages>();
  const [inboxError, setInboxError] = useState<InboxError>();
  const [loadingInbox, setLoadingInbox] = useState(false);
  const [noticeMessage, setNoticeMessage] = useState("");
  const [workspaceMessage, setWorkspaceMessage] = useState("");
  const [opening, setOpening] = useState(false);
  const noticeOpen = useRef<AbortController | null>(null);
  const canRead = appActive && !sessionCheck;
  const prefetchedInbox = useRef<{
    screen: Screen;
    scope: InboxScope;
    sessionId: number;
  } | null>(null);
  const accountId = account.profile.id;
  const workspaceModes = account.workspaces.join(",");
  const scope = shell.notices.scope;
  const mode = shell.mode;
  const inboxKey = filter + "/" + (cursor ?? "");
  const matchingInbox =
    inbox?.scope === scope ? inbox.pages.get(inboxKey) : undefined;
  const matchingError =
    inboxError?.scope === scope && inboxError.key === inboxKey
      ? inboxError.message
      : undefined;

  useEffect(() => {
    const projected = project(
      workspaceModes
        .split(",")
        .filter(
          (value): value is CustomerMode =>
            value === "tenant" || value === "landlord",
        ),
    );
    let live = true;
    const initial = updateMobileShell(createMobileShell(), {
      type: "session-changed",
      accountId,
    });
    if (initial.access.status !== "checking") return;
    void workspaceMemory
      .restoreAccess(initial.access.request, projected)
      .then((action) => {
        if (!live) return;
        setShell((current) => {
          if (current.access.status !== "ready")
            return updateMobileShell(initial, action);
          if (
            current.mode !== "guest" &&
            current.mode &&
            !projected.allowedModes?.includes(current.mode)
          ) {
            const next = updateMobileShell(current, { type: "refresh-access" });
            if (next.access.status !== "checking") return next;
            return updateMobileShell(next, {
              ...action,
              request: next.access.request,
            });
          }
          const previousOwner = current.workspaces.some(
            (entry) => entry.mode === "landlord",
          );
          if (!previousOwner && projected.allowedModes?.includes("landlord")) {
            return updateMobileShell(current, {
              type: "landlord-approval-received",
              request: current.access.request,
              projection: projected,
            });
          }
          if (current.workspaces.length !== projected.allowedModes?.length) {
            const next = updateMobileShell(current, { type: "refresh-access" });
            if (next.access.status !== "checking") return next;
            return updateMobileShell(next, {
              ...action,
              request: next.access.request,
            });
          }
          return current;
        });
      });
    return () => {
      live = false;
    };
  }, [accountId, workspaceModes, workspaceMemory]);

  useEffect(() => {
    if (!canRead) return;
    const controller = new AbortController();
    queueMicrotask(() => {
      if (controller.signal.aborted) return;
      const view = link.resume(shell);
      switch (view.status) {
        case "idle":
        case "sign-in":
          setFeedback(null);
          return;
        case "expired":
        case "unavailable":
        case "denied":
        case "wrong-account":
        case "waiting-access":
          setFeedback({
            text: view.label,
            switchAccount:
              view.status === "wrong-account" || view.status === "denied",
          });
          return;
      }

      noticeOpen.current?.abort();
      noticeOpen.current = null;
      setOpening(false);
      setFeedback({ text: "Đang kiểm tra quyền mở liên kết." });
      void readRuntimeLink(
        view.check,
        scope,
        sessionId,
        inboxReader,
        contracts,
        controller.signal,
      ).then(({ result, title, page }) => {
        if (controller.signal.aborted) return;
        const completed = link.complete(shell, view.check, result);
        const target = completed.view;
        if (target.status === "ignored") return;
        void completed.saved?.catch(() => {});
        if (target.status === "open") {
          setFeedback(null);
          if (target.destination.screen === "notifications") {
            // Give this deep-link opening its own screen identity.
            const opened = { type: "notifications" } as const;
            setNoticeMessage("");
            setInboxError(undefined);
            setLoadingInbox(false);
            setFilter("all");
            setCursor(undefined);
            if (page) {
              prefetchedInbox.current = {
                screen: opened,
                scope: page.inbox.scope,
                sessionId,
              };
              setInbox((current) =>
                saveInboxPage(current, initialInboxKey, page),
              );
            }
            setScreen(opened);
          } else if (title) {
            const workspace = target.destination.workspace;
            setShell((current) =>
              updateMobileShell(current, {
                type: "switch-mode",
                mode: workspace,
              }),
            );
            setScreen({ type: "contract", destination: { title, workspace } });
          }
          return;
        }
        setFeedback({
          text: target.label,
          retry: target.status === "unavailable",
          switchAccount:
            target.status === "denied" || target.status === "sign-in",
        });
      });
    });
    return () => controller.abort();
  }, [
    canRead,
    shell,
    scope,
    link,
    linkRevision,
    retry,
    sessionId,
    inboxReader,
    contracts,
  ]);

  useEffect(() => {
    if (!scope || screen.type !== "notifications" || !canRead || feedback)
      return;
    const prefetched = prefetchedInbox.current;
    prefetchedInbox.current = null;
    if (
      prefetched?.screen === screen &&
      prefetched.scope === scope &&
      prefetched.sessionId === sessionId &&
      inboxKey === initialInboxKey
    )
      return;

    const controller = new AbortController();
    queueMicrotask(() => {
      if (controller.signal.aborted) return;
      setInboxError(undefined);
      setLoadingInbox(true);
      void inboxReader
        .page(sessionId, scope, filter, controller.signal, cursor)
        .then(
          (page) => {
            if (!controller.signal.aborted) {
              setInbox((current) => saveInboxPage(current, inboxKey, page));
            }
          },
          (error: unknown) => {
            if (controller.signal.aborted) return;
            setInboxError({
              scope,
              key: inboxKey,
              message: failureLabels[destinationFailure(error)],
            });
          },
        )
        .finally(() => {
          if (!controller.signal.aborted) setLoadingInbox(false);
        });
    });
    return () => controller.abort();
  }, [
    canRead,
    scope,
    screen,
    filter,
    cursor,
    inboxKey,
    inboxReader,
    sessionId,
    retry,
    feedback,
  ]);

  useEffect(() => {
    if (!canRead || feedback || screen.type !== "contract") return;
    const { destination } = screen;
    const origin = destination.openedFrom;
    if (!origin || !workspaceModes.split(",").includes(destination.workspace))
      return;
    // This effect runs after the authorized destination has rendered.
    const controller = new AbortController();
    void inboxReader
      .confirm(sessionId, origin.noticeId, origin.hint, controller.signal)
      .then(
        () => {
          if (!controller.signal.aborted) setInbox(undefined);
        },
        (error: unknown) => {
          if (!controller.signal.aborted) {
            setNoticeMessage(failureLabels[destinationFailure(error)]);
            setInbox(undefined);
            setScreen(notifications);
          }
        },
      );
    return () => controller.abort();
  }, [canRead, feedback, inboxReader, screen, sessionId, workspaceModes]);

  useEffect(() => {
    const subscription = AppState.addEventListener("change", (next) => {
      if (next === "active") return;
      prefetchedInbox.current = null;
      noticeOpen.current?.abort();
      noticeOpen.current = null;
      setOpening(false);
      // Read the record again before showing it after a foreground transition.
      setScreen((current) =>
        current.type === "contract"
          ? current.destination.openedFrom
            ? notifications
            : home
          : current,
      );
    });
    return () => subscription.remove();
  }, []);

  useEffect(() => {
    if (canRead) return () => noticeOpen.current?.abort();
  }, [canRead]);

  function goHome() {
    noticeOpen.current?.abort();
    noticeOpen.current = null;
    setOpening(false);
    setFeedback(null);
    void link.cancel().catch(() => {});
    setScreen(home);
  }

  useEffect(() => {
    const subscription = BackHandler.addEventListener(
      "hardwareBackPress",
      () => {
        if (!canRead) return true;
        if (opening) {
          noticeOpen.current?.abort();
          setOpening(false);
          return true;
        }
        if (screen.type === "contract" && screen.destination.openedFrom) {
          setScreen(notifications);
          return true;
        }
        if (screen.type === "account" && !feedback) return false;
        void link.cancel().catch(() => {});
        setFeedback(null);
        setScreen(home);
        return true;
      },
    );
    return () => subscription.remove();
  }, [canRead, feedback, link, opening, screen]);

  function chooseWorkspace(next: CustomerMode) {
    if (!canRead || !account.workspaces.includes(next)) return;
    const changed = workspaceMemory.apply(shell, {
      type: "switch-mode",
      mode: next,
    });
    setShell(changed.state);
    setWorkspaceMessage("");
    void changed.saved?.catch(() => {
      setWorkspaceMessage(
        "Đã đổi không gian làm việc. Chưa thể lưu lựa chọn trên thiết bị.",
      );
    });
  }

  async function openNotice(noticeId: string) {
    if (!canRead || noticeOpen.current || !scope) return;
    const controller = new AbortController();
    noticeOpen.current = controller;
    setNoticeMessage("");
    setOpening(true);
    try {
      const resolved = await inboxReader.resolve(
        sessionId,
        noticeId,
        controller.signal,
      );
      if (controller.signal.aborted) return;
      if (!resolved) {
        setNoticeMessage(failureLabels.unavailable);
        return;
      }
      const result = await contracts.read({
        accountId,
        sessionId,
        contractId: resolved.hint.id,
        signal: controller.signal,
      });
      if (controller.signal.aborted) return;
      if (result.status !== 200) {
        setNoticeMessage(failureLabels[result.status]);
        return;
      }
      if (
        result.relationship !== resolved.workspace ||
        !scope ||
        !account.workspaces.includes(result.relationship)
      ) {
        setNoticeMessage(failureLabels[403]);
        return;
      }
      const workspace = result.relationship;
      setShell((current) =>
        updateMobileShell(current, { type: "switch-mode", mode: workspace }),
      );
      setScreen({
        type: "contract",
        destination: {
          title: result.title,
          workspace,
          openedFrom: { noticeId, hint: resolved.hint },
        },
      });
    } catch (error) {
      if (!controller.signal.aborted)
        setNoticeMessage(failureLabels[destinationFailure(error)]);
    } finally {
      if (noticeOpen.current === controller) {
        noticeOpen.current = null;
        setOpening(false);
      }
    }
  }

  if (!appActive) return <AccountPage title="Tronee" />;
  if (sessionCheck) {
    return (
      <SessionVerificationPage
        {...sessionCheck}
        logout={() => void logout(false)}
      />
    );
  }
  if (feedback) {
    return (
      <AccountPage title="Mở liên kết">
        <AccountText status>{feedback.text}</AccountText>
        {feedback.retry && (
          <AccountAction
            primary
            label="Thử mở lại"
            onPress={() => setRetry((value) => value + 1)}
          />
        )}
        {feedback.switchAccount && (
          <AccountAction
            label="Đổi tài khoản"
            onPress={() => void logout(true)}
          />
        )}
        <AccountAction label="Về màn hình chính" onPress={goHome} />
      </AccountPage>
    );
  }

  if (
    screen.type === "contract" &&
    account.workspaces.includes(screen.destination.workspace)
  ) {
    return (
      <AccountPage title="Hợp đồng">
        <AccountText>{screen.destination.title}</AccountText>
        {screen.destination.openedFrom ? (
          <AccountAction
            label="Về thông báo"
            onPress={() => setScreen(notifications)}
          />
        ) : (
          <AccountAction label="Về màn hình chính" onPress={goHome} />
        )}
      </AccountPage>
    );
  }

  if (
    screen.type === "notifications" &&
    scope &&
    account.workspaces.includes(scope.workspace)
  ) {
    const center = getNoticeCenterView(
      shell.notices,
      matchingInbox?.inbox ?? null,
      filter,
    );
    return (
      <AccountPage title="Thông báo">
        {center.filters.map(({ id, label }) => (
          <AccountAction
            key={id}
            selected={filter === id}
            label={
              matchingInbox
                ? label + ", " + matchingInbox.unread[id] + " chưa đọc"
                : label
            }
            disabled={opening}
            onPress={() => {
              if (filter === id && !cursor) return;
              setNoticeMessage("");
              setCursor(undefined);
              setFilter(id);
            }}
          />
        ))}
        {noticeMessage.length > 0 && (
          <AccountText status>{noticeMessage}</AccountText>
        )}
        {matchingError && (
          <>
            <AccountText status>
              {matchingInbox ? "Chưa cập nhật được thông báo." : matchingError}
            </AccountText>
            <AccountAction
              primary={!matchingInbox}
              disabled={opening}
              label="Thử tải lại"
              onPress={() => {
                setInboxError(undefined);
                setRetry((value) => value + 1);
              }}
            />
          </>
        )}
        {opening && (
          <AccountText status>Đang kiểm tra quyền truy cập.</AccountText>
        )}
        {matchingInbox && loadingInbox && (
          <AccountText status>Đang cập nhật thông báo.</AccountText>
        )}
        {!matchingInbox && !matchingError && (
          <AccountText status>Đang tải thông báo.</AccountText>
        )}
        {matchingInbox && center.items.length === 0 && (
          <AccountText>Chưa có thông báo.</AccountText>
        )}
        {center.items.map((item) => (
          <View
            key={item.id}
            style={{
              gap: space[2],
              padding: space[3],
              backgroundColor: colors.card,
              borderRadius: radius.lg,
            }}
          >
            <AccountText>
              {item.workspaceLabel
                ? item.workspaceLabel + ", " + item.contextLabel
                : item.contextLabel}
            </AccountText>
            {item.unread && <AccountText>Chưa đọc</AccountText>}
            <AccountText>{item.summary.title}</AccountText>
            {item.summary.body.length > 0 && (
              <AccountText>{item.summary.body}</AccountText>
            )}
            {item.workspaceSwitch && account.workspaces.includes("landlord") ? (
              <AccountAction
                label={item.workspaceSwitch.label}
                disabled={opening}
                onPress={() => chooseWorkspace("landlord")}
              />
            ) : (
              <AccountAction
                label="Mở thông báo"
                disabled={opening}
                onPress={() => void openNotice(item.id)}
              />
            )}
          </View>
        ))}
        {matchingInbox?.nextCursor && (
          <AccountAction
            label="Xem trang tiếp theo"
            disabled={opening}
            onPress={() => {
              setNoticeMessage("");
              setCursor(matchingInbox.nextCursor ?? undefined);
            }}
          />
        )}
        {cursor && (
          <AccountAction
            label="Về trang đầu"
            disabled={opening}
            onPress={() => {
              setNoticeMessage("");
              setCursor(undefined);
            }}
          />
        )}
        <AccountAction label="Về màn hình chính" onPress={goHome} />
      </AccountPage>
    );
  }

  return (
    <AccountPage title="Tài khoản">
      <AccountText>{account.profile.displayName}</AccountText>
      <AccountText>{account.profile.email}</AccountText>
      {mode && mode !== "guest" && account.workspaces.includes(mode) && (
        <AccountText>{workspaceLabels[mode]} đang được sử dụng.</AccountText>
      )}
      {account.workspaces.length === 0 && (
        <AccountText status>
          Ứng dụng dành cho Người thuê và Chủ trọ.
        </AccountText>
      )}
      {workspaceMessage.length > 0 && (
        <AccountText status>{workspaceMessage}</AccountText>
      )}
      {account.workspaces
        .filter((workspace) => workspace !== mode)
        .map((workspace) => (
          <AccountAction
            key={workspace}
            label={"Chuyển sang " + workspaceLabels[workspace]}
            onPress={() => chooseWorkspace(workspace)}
          />
        ))}
      {scope && account.workspaces.includes(scope.workspace) && (
        <AccountAction
          primary
          label="Xem thông báo"
          onPress={() => {
            setNoticeMessage("");
            setScreen(notifications);
          }}
        />
      )}
      <AccountAction label="Đăng xuất" onPress={() => void logout(false)} />
    </AccountPage>
  );
}
