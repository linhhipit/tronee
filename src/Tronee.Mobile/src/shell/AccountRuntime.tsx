import { fetch } from "expo/fetch";
import {
  useCallback,
  useEffect,
  useMemo,
  useState,
  useSyncExternalStore,
} from "react";
import { AppState, Linking } from "react-native";

import { readApiConfiguration } from "../config";
import { createIdentityApi } from "../features/auth/api/identityApi";
import { createAccountSession } from "../features/auth/session/accountSession";
import { AccountForm } from "../features/auth/ui/AccountForm";
import {
  AccountAction,
  AccountPage,
  AccountText,
} from "../features/auth/ui/AccountPage";
import { AuthorizedMobile } from "./AuthorizedMobile";
import { createDeepLinkIntentStore } from "./deepLink";
import { createDevicePreferences } from "./devicePreferences";
import {
  createInboxReader,
  unavailableContractDestination,
  type ContractDestinationPort,
} from "./runtimeDestinations";
import { subscribeRuntimeLinks } from "./runtimeLinks";
import { createWorkspaceMemory } from "./workspaceMemory";

const apiConfig = readApiConfiguration(process.env.EXPO_PUBLIC_API_ORIGIN);
const webConfig = readApiConfiguration(process.env.EXPO_PUBLIC_WEB_ORIGIN);

export function AccountRuntime() {
  if (apiConfig.status !== "configured") {
    return (
      <AccountPage title="Tài khoản">
        <AccountText status>
          Kết nối Tronee chưa được cấu hình trên bản cài này.
        </AccountText>
      </AccountPage>
    );
  }
  return <ConfiguredRuntime origin={apiConfig.origin} />;
}

function ConfiguredRuntime({
  origin,
  contracts = unavailableContractDestination,
}: {
  origin: string;
  contracts?: ContractDestinationPort;
}) {
  const runtime = useMemo(() => {
    const preferences = createDevicePreferences(origin);
    const api = createIdentityApi(origin, fetch);
    const session = createAccountSession(
      api,
      preferences.clearLegacyRestoreFlag,
    );
    const link = createDeepLinkIntentStore({
      now: Date.now,
      storage: preferences.links,
      webOrigin:
        webConfig.status === "configured" ? webConfig.origin : undefined,
    });
    return {
      api,
      session,
      link,
      workspace: createWorkspaceMemory(preferences.workspaces, "installation"),
      inbox: createInboxReader(session),
    };
  }, [origin]);

  const state = useSyncExternalStore(
    runtime.session.subscribe,
    runtime.session.getSnapshot,
  );
  const [linkRevision, setLinkRevision] = useState(0);
  const [appActive, setAppActive] = useState(
    AppState.currentState !== "background",
  );
  const [signingOut, setSigningOut] = useState(false);
  const [logoutError, setLogoutError] = useState(false);
  const updateLink = useCallback(() => setLinkRevision((n) => n + 1), []);

  useEffect(() => {
    const subscription = subscribeRuntimeLinks(
      Linking,
      (url) => {
        const captured = runtime.link.capture(url);
        if (captured.saved) updateLink();
        return captured.accepted;
      },
      runtime.link.restore,
    );
    void subscription.ready.then(updateLink);
    const appState = AppState.addEventListener("change", (next) => {
      const active = next === "active";
      setAppActive(active);
      if (active) {
        void runtime.link.expireIfDue();
        updateLink();
        const current = runtime.session.getSnapshot();
        if (current.status === "ready" || current.status === "unavailable") {
          void runtime.session.refresh();
        }
      }
    });
    return () => {
      subscription.remove();
      appState.remove();
    };
  }, [runtime, updateLink]);

  useEffect(() => {
    const remaining = runtime.link.remainingMs();
    if (remaining === null || remaining === 0) return;
    const timer = setTimeout(() => {
      void runtime.link.expireIfDue();
      updateLink();
    }, remaining);
    return () => clearTimeout(timer);
  }, [runtime, linkRevision, updateLink]);

  useEffect(() => {
    if (!appActive || state.status !== "ready") return;
    const timer = setTimeout(
      () => void runtime.session.refresh(),
      Math.min(Math.max(0, state.expiresAt - Date.now()), 2_147_483_647),
    );
    return () => clearTimeout(timer);
  }, [runtime, appActive, state]);

  async function logout(keepLink: boolean) {
    if (!keepLink) {
      void runtime.link.cancel().catch(() => {});
      updateLink();
    }
    setSigningOut(true);
    setLogoutError(false);
    try {
      await runtime.session.logout();
    } catch {
      setLogoutError(true);
    } finally {
      setSigningOut(false);
    }
  }

  if (signingOut) {
    return (
      <AccountPage title="Tài khoản">
        <AccountText status>Đang đăng xuất</AccountText>
      </AccountPage>
    );
  }

  if (state.status === "unavailable") {
    return (
      <AccountPage title="Tài khoản">
        <AccountText status>
          Chưa thể xác nhận phiên. Hãy kiểm tra kết nối.
        </AccountText>
        <AccountAction
          primary
          label="Thử lại kết nối"
          onPress={() => void runtime.session.refresh()}
        />
        <AccountAction label="Đăng xuất" onPress={() => void logout(false)} />
      </AccountPage>
    );
  }

  if (state.status === "guest") {
    const remaining = runtime.link.remainingMs();
    const linkHint =
      remaining === 0
        ? "Liên kết đã hết hạn. Hãy mở lại liên kết từ email hoặc thông báo."
        : remaining
          ? "Đăng nhập để mở liên kết."
          : state.expired
            ? "Phiên đã hết hạn. Vui lòng đăng nhập lại."
            : null;
    const logoutHint =
      logoutError && !state.expired
        ? "Đã đóng phiên trên thiết bị. Chưa xác nhận đăng xuất với máy chủ."
        : null;
    const hint = [logoutHint, linkHint].filter(Boolean).join(" ") || null;
    return (
      <AccountForm api={runtime.api} session={runtime.session} hint={hint} />
    );
  }

  return (
    <AuthorizedMobile
      key={state.id}
      account={state.account}
      sessionId={state.id}
      link={runtime.link}
      linkRevision={linkRevision}
      workspaceMemory={runtime.workspace}
      inboxReader={runtime.inbox}
      contracts={contracts}
      appActive={appActive}
      logout={logout}
    />
  );
}
