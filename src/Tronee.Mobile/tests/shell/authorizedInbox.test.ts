import assert from "node:assert/strict";
import test from "node:test";

import { createIdentityApi } from "../../src/features/auth/api/identityApi.ts";
import {
  createAccountSession,
  type AccountSession,
} from "../../src/features/auth/session/accountSession.ts";
import { createDeepLinkIntentStore } from "../../src/shell/deepLink.ts";
import * as navigation from "../../src/shell/navigation.ts";
import * as notices from "../../src/shell/noticeNavigation.ts";
import * as destinations from "../../src/shell/runtimeDestinations.ts";
import type { InboxPage } from "../../src/shell/runtimeDestinations.ts";
import { readRuntimeLink } from "../../src/shell/runtimeLinkCheck.ts";
import { subscribeRuntimeLinks } from "../../src/shell/runtimeLinks.ts";
import { createWorkspaceMemory } from "../../src/shell/workspaceMemory.ts";
import { loadShellFixture } from "./loadShellFixture.ts";

type Rendered =
  | string
  | Rendered[]
  | {
      type: string;
      props: {
        children?: Rendered;
        label?: string;
        onPress?: () => void;
        session?: AccountSession;
      };
    }
  | null
  | undefined
  | boolean;

function find(
  rendered: Rendered,
  match: (node: Rendered) => boolean,
): Rendered {
  if (match(rendered)) return rendered;
  if (Array.isArray(rendered)) {
    for (const child of rendered) {
      const found = find(child, match);
      if (found) return found;
    }
  } else if (rendered && typeof rendered === "object") {
    return find(rendered.props.children, match);
  }
  return undefined;
}

type Component = (props: object) => Rendered;
type Element = { type: Component; props: object; key?: string };
type Effect = { deps: unknown[]; cleanup?: () => void };
type Frame = {
  type: Component;
  key?: string;
  slots: unknown[];
  effects: Map<number, Effect>;
};

function fixture(throughAccount = false, unavailableBeforeReady = false) {
  const frames: Frame[] = [];
  let frame: Frame;
  let hook = 0;
  const runEffects: (() => void)[] = [];
  let dirty = true;
  const appListeners = new Set<(next: string) => void>();
  let rendered: Rendered;
  let titles = ["Thông báo đầu tiên"];
  let pending: Promise<void> | undefined;
  let failNextRead = false;
  let linkRevision = 0;
  const webOrigin = "https://app.example.invalid";
  const link = createDeepLinkIntentStore({
    now: () => 1000,
    webOrigin,
    storage: { read: async () => null, write: async () => {} },
  });
  const requests: { filter: string; signal: AbortSignal; cursor?: string }[] =
    [];
  const jsx = (type: string | Component, props: object, key?: string) => ({
    type,
    props,
    key,
  });
  function compare(a: unknown[], b: unknown[]) {
    return (
      a.length === b.length && a.every((value, at) => Object.is(value, b[at]))
    );
  }
  function useState<T>(initial: T | (() => T)) {
    const { slots } = frame;
    const index = hook++;
    if (!(index in slots))
      slots[index] =
        typeof initial === "function" ? (initial as () => T)() : initial;
    return [
      slots[index] as T,
      (update: T | ((previous: T) => T)) => {
        const value =
          typeof update === "function"
            ? (update as (previous: T) => T)(slots[index] as T)
            : update;
        if (Object.is(slots[index], value)) return;
        slots[index] = value;
        dirty = true;
      },
    ] as const;
  }
  function useEffect(effect: () => (() => void) | undefined, deps: unknown[]) {
    const { effects } = frame;
    const index = hook++;
    const previous = effects.get(index);
    if (previous && compare(previous.deps, deps)) return;
    runEffects.push(() => {
      previous?.cleanup?.();
      effects.set(index, { deps, cleanup: effect() });
    });
  }
  function memoize<T>(read: () => T, deps: unknown[]) {
    const { slots } = frame;
    const index = hook++;
    const previous = slots[index] as { deps: unknown[]; value: T } | undefined;
    if (previous && compare(previous.deps, deps)) return previous.value;
    const value = read();
    slots[index] = { deps, value };
    return value;
  }
  const react = {
    useState,
    useEffect,
    useMemo: memoize,
    useRef: <T>(value: T) => useState(() => ({ current: value }))[0],
    useCallback: <T>(callback: T, deps: unknown[]) =>
      memoize(() => callback, deps),
    useSyncExternalStore<T>(
      subscribe: (notify: () => void) => () => void,
      read: () => T,
    ) {
      useEffect(
        () =>
          subscribe(() => {
            dirty = true;
          }),
        [subscribe],
      );
      return read();
    },
  };
  const jsxRuntime = { jsx, jsxs: jsx };
  const native = {
    AppState: {
      currentState: "active",
      addEventListener(_event: string, listener: (next: string) => void) {
        appListeners.add(listener);
        return {
          remove() {
            appListeners.delete(listener);
          },
        };
      },
    },
    BackHandler: { addEventListener: () => ({ remove() {} }) },
    Linking: {
      getInitialURL: async () => null,
      addEventListener: () => ({ remove() {} }),
    },
    View: "View",
  };
  const accountUi = {
    AccountAction: "AccountAction",
    AccountPage: "AccountPage",
    AccountText: "AccountText",
  };
  const authorizedMobile = loadShellFixture<
    typeof import("../../src/shell/AuthorizedMobile.tsx")
  >("AuthorizedMobile.tsx", {
    react,
    "react/jsx-runtime": jsxRuntime,
    "react-native": native,
    "../features/auth/ui/AccountPage": accountUi,
    "../theme": {
      useTroneeTheme: () => ({
        space: [0, 4, 8, 12],
        colors: { card: "cream" },
        radius: { lg: 20 },
      }),
    },
    "./navigation": navigation,
    "./noticeNavigation": notices,
    "./runtimeDestinations": { destinationFailure: () => "unavailable" },
    "./runtimeLinkCheck": { readRuntimeLink },
  });
  const { AuthorizedMobile } = authorizedMobile;

  const accountIds = {
    a: "00000000-0000-4000-8000-000000000001",
    b: "00000000-0000-4000-8000-000000000002",
  };
  let person: keyof typeof accountIds = "a";
  let connection: "online" | "offline" | "expired" = "online";
  let profileGate: Promise<void> | undefined;
  let inboxGate: Promise<void> | undefined;
  const apiOrigin = "https://api.example.invalid";
  const fetch: Parameters<typeof createIdentityApi>[1] = async (url, init) => {
    const { pathname, searchParams } = new URL(url);
    switch (pathname) {
      case "/api/auth/login":
        person = String(init.body).includes("other@example.invalid")
          ? "b"
          : "a";
        connection = "online";
        return Response.json({
          accessToken: ["runtime", person].join("-"),
          expiresAt: new Date(Date.now() + 60_000).toISOString(),
        });
      case "/api/auth/me":
        await profileGate;
        if (connection === "offline") throw new Error("Mất kết nối thử");
        if (connection === "expired")
          return new Response(null, { status: 401 });
        return Response.json({
          id: accountIds[person],
          displayName: "Tài khoản " + person,
          email: person + "@example.invalid",
        });
      case "/api/auth/workspaces":
        return Response.json({ allowedWorkspaces: ["tenant"] });
      case "/api/auth/refresh":
        return new Response(null, { status: 401 });
      case "/api/auth/logout":
        return new Response(null, { status: 204 });
      case "/api/notifications": {
        const filter = searchParams.get("workspace") ?? "all";
        const cursor = searchParams.get("cursor") ?? undefined;
        assert.equal(
          new Headers(init.headers).get("Authorization"),
          "Bearer runtime-" + person,
        );
        requests.push({ filter, cursor, signal: init.signal! });
        await inboxGate;
        return Response.json({
          items: [
            {
              id: accountIds[person],
              workspace: "tenant",
              kind: "fixture",
              context: "account",
              title:
                "Thông báo " + person + (cursor ? " trang hai" : " trang đầu"),
              body: "",
              readAt: null,
            },
          ],
          unread: { all: 1, tenant: 1, landlord: 0 },
          nextCursor: cursor ? null : "fixture-cursor",
        });
      }
      default:
        throw new Error("Unexpected route " + pathname);
    }
  };
  const accountRuntime =
    throughAccount &&
    loadShellFixture<typeof import("../../src/shell/AccountRuntime.tsx")>(
      "AccountRuntime.tsx",
      {
        "expo/fetch": { fetch },
        react,
        "react/jsx-runtime": jsxRuntime,
        "react-native": native,
        "../config": {
          readApiConfiguration: () => ({
            status: "configured",
            origin: apiOrigin,
          }),
        },
        "../features/auth/api/identityApi": { createIdentityApi },
        "../features/auth/session/accountSession": {
          createAccountSession: unavailableBeforeReady
            ? () => {
                let state: any = { status: "unavailable" };
                const listeners = new Set<() => void>();
                return {
                  getSnapshot: () => state,
                  subscribe: (listener: () => void) => {
                    listeners.add(listener);
                    return () => listeners.delete(listener);
                  },
                  refresh: async () => {
                    state = {
                      status: "ready",
                      id: 1,
                      account: {
                        profile: {
                          id: accountIds.a,
                          email: "a@example.invalid",
                          displayName: "Tài khoản a",
                        },
                        workspaces: ["tenant"],
                      },
                      expiresAt: Date.now() + 60_000,
                    };
                    listeners.forEach((listener) => listener());
                  },
                  logout: async () => {
                    state = { status: "guest", expired: false };
                    listeners.forEach((listener) => listener());
                  },
                };
              }
            : createAccountSession,
        },
        "../features/auth/ui/AccountForm": { AccountForm: "AccountForm" },
        "../features/auth/ui/AccountPage": accountUi,
        "./AuthorizedMobile": authorizedMobile,
        "./deepLink": { createDeepLinkIntentStore },
        "./devicePreferences": {
          createDevicePreferences: () => ({
            clearLegacyRestoreFlag: async () => {},
            links: { read: async () => null, write: async () => {} },
            workspaces: { read: async () => null, write: async () => {} },
          }),
        },
        "./runtimeDestinations": destinations,
        "./runtimeLinks": { subscribeRuntimeLinks },
        "./workspaceMemory": { createWorkspaceMemory },
      },
    );

  const props = {
    account: {
      profile: {
        id: "fixture-account",
        email: "mobile@example.invalid",
        displayName: "Người dùng thử",
      },
      workspaces: ["tenant"] as const,
    },
    sessionId: 1,
    link,
    workspaceMemory: createWorkspaceMemory(
      { read: async () => null, write: async () => {} },
      "device",
    ),
    inboxReader: {
      async page(
        _id: number,
        scope: InboxPage["inbox"]["scope"],
        filter: string,
        signal: AbortSignal,
      ): Promise<InboxPage> {
        requests.push({ filter, signal });
        if (failNextRead) {
          failNextRead = false;
          throw new Error("Máy chủ thử chưa phản hồi");
        }
        await pending;
        return {
          inbox: {
            scope,
            items: titles.map((title, index) => ({
              id: String(index),
              workspace: "tenant",
              context: "account",
              summary: { title, body: "" },
              readAt: null,
            })),
          },
          unread: { all: titles.length, tenant: titles.length, landlord: 0 },
          nextCursor: null,
        };
      },
    },
    contracts: {},
    logout: async () => {},
  };

  function cleanupFrom(depth: number) {
    for (const dropped of frames.splice(depth)) {
      for (const effect of dropped.effects.values()) effect.cleanup?.();
    }
  }

  function renderTree() {
    let node = accountRuntime
      ? jsx(accountRuntime.AccountRuntime, {})
      : jsx(AuthorizedMobile as unknown as Component, {
          ...props,
          appActive: native.AppState.currentState === "active",
          linkRevision,
        });
    let depth = 0;
    while (typeof node.type === "function") {
      const { type, props, key } = node as Element;
      const previous = frames[depth];
      if (previous?.type !== type || previous.key !== key) {
        cleanupFrom(depth);
        frames[depth] = { type, key, slots: [], effects: new Map() };
      }
      frame = frames[depth++]!;
      hook = 0;
      node = type(props) as unknown as typeof node;
    }
    cleanupFrom(depth);
    rendered = node as unknown as Rendered;
    for (const effect of runEffects.splice(0)) effect();
  }

  async function flush() {
    for (let turn = 0; turn < 12; turn++) {
      if (dirty) {
        dirty = false;
        renderTree();
      }
      await new Promise<void>((resolve) => setImmediate(resolve));
      if (!dirty) return;
    }
    assert.fail("Inbox state updates kept triggering renders");
  }

  function findButton(label: string) {
    return find(
      rendered,
      (node) =>
        !!node &&
        typeof node === "object" &&
        !Array.isArray(node) &&
        node.type === "AccountAction" &&
        node.props.label === label,
    );
  }

  return {
    requests,
    flush,
    dispose: () => cleanupFrom(0),
    setConnection: (value: typeof connection) => {
      connection = value;
    },
    holdProfile: (promise: Promise<void>) => {
      profileGate = promise;
    },
    holdInbox: (promise: Promise<void>) => {
      inboxGate = promise;
    },
    async login(email = "mobile@example.invalid") {
      const form = find(
        rendered,
        (item) =>
          !!item &&
          typeof item === "object" &&
          !Array.isArray(item) &&
          item.type === "AccountForm",
      );
      assert.ok(
        form &&
          typeof form === "object" &&
          !Array.isArray(form) &&
          form.props.session,
      );
      await form.props.session.login(email, "Mật khẩu tổng hợp");
      await flush();
    },
    async openInboxLink() {
      assert.equal(link.capture(webOrigin + "/thong-bao").accepted, true);
      linkRevision++;
      dirty = true;
      await flush();
    },
    failNextRead: () => {
      failNextRead = true;
    },
    addNotice: (title: string) => {
      titles = [...titles, title];
    },
    holdRead: (gate: Promise<void>) => {
      pending = gate;
    },
    foreground: (value: boolean) => {
      native.AppState.currentState = value ? "active" : "background";
      for (const listener of appListeners)
        listener(native.AppState.currentState);
      dirty = true;
    },
    visible: (text: string) => Boolean(find(rendered, (node) => node === text)),
    buttonVisible: (label: string) => Boolean(findButton(label)),
    press: async (label: string) => {
      const button = findButton(label);
      assert.ok(button && typeof button === "object" && !Array.isArray(button));
      assert.ok(button.props.onPress);
      button.props.onPress();
      await flush();
    },
  };
}

test("NOTIF-03 reopening the inbox fetches new notices and replaces unread counts", async () => {
  const app = fixture();
  await app.flush();
  await app.press("Xem thông báo");
  assert.equal(app.requests.length, 1);
  assert.ok(app.buttonVisible("Tất cả, 1 chưa đọc"));
  await app.press("Về màn hình chính");
  app.addNotice("Thông báo mới từ máy chủ");

  const gate = Promise.withResolvers<void>();
  app.holdRead(gate.promise);
  await app.press("Xem thông báo");
  assert.equal(app.requests.length, 2);
  assert.ok(app.visible("Thông báo đầu tiên"));
  gate.resolve();
  await app.flush();
  assert.ok(app.visible("Thông báo mới từ máy chủ"));
  assert.ok(app.buttonVisible("Tất cả, 2 chưa đọc"));
  assert.equal(app.requests.length, 2);
});

test("NOTIF-03 returning to foreground refreshes the active filter and cancels obsolete reads", async () => {
  const app = fixture();
  await app.flush();
  await app.press("Xem thông báo");
  await app.press("Người thuê, 1 chưa đọc");
  app.foreground(false);
  await app.flush();
  app.addNotice("Thông báo đến khi chạy nền");
  app.foreground(true);
  await app.flush();
  assert.deepEqual(
    app.requests.map(({ filter }) => filter),
    ["all", "tenant", "tenant"],
  );
  assert.ok(app.requests[1]?.signal.aborted);
  assert.ok(app.visible("Thông báo đến khi chạy nền"));
  assert.ok(app.buttonVisible("Người thuê, 2 chưa đọc"));
});

test("NOTIF-07 an inbox deep link displays the loaded page with a single GET", async () => {
  const app = fixture();
  await app.openInboxLink();
  assert.ok(app.visible("Thông báo đầu tiên"));
  assert.ok(app.buttonVisible("Tất cả, 1 chưa đọc"));
  assert.equal(app.requests.length, 1);
  assert.equal(app.requests[0]?.filter, "all");
});

test("NOTIF-07 a failed foreground refresh preserves the deep-link page and can be retried", async () => {
  const app = fixture();
  await app.openInboxLink();
  assert.ok(app.visible("Thông báo đầu tiên"));
  const previousReads = app.requests.length;
  app.foreground(false);
  await app.flush();
  app.failNextRead();
  app.foreground(true);
  await app.flush();
  assert.equal(app.requests.length, previousReads + 1);
  assert.ok(app.visible("Thông báo đầu tiên"));
  assert.ok(app.buttonVisible("Tất cả, 1 chưa đọc"));
  assert.ok(app.visible("Chưa cập nhật được thông báo."));
  app.addNotice("Thông báo mới sau khi thử lại");
  await app.press("Thử tải lại");
  assert.equal(app.requests.length, previousReads + 2);
  assert.ok(app.visible("Thông báo mới sau khi thử lại"));
  assert.ok(app.buttonVisible("Tất cả, 2 chưa đọc"));
  assert.equal(app.visible("Chưa cập nhật được thông báo."), false);
});

test("NOTIF-03 a failed filter refresh keeps only its own last successful page", async () => {
  const app = fixture();
  await app.openInboxLink();
  await app.press("Người thuê, 1 chưa đọc");
  app.failNextRead();
  await app.press("Tất cả, 1 chưa đọc");
  assert.ok(app.visible("Thông báo đầu tiên"));
  assert.ok(app.visible("Chưa cập nhật được thông báo."));

  app.failNextRead();
  await app.press("Chủ trọ, 0 chưa đọc");
  assert.equal(app.visible("Thông báo đầu tiên"), false);
  assert.ok(app.visible("Mục này hiện chưa khả dụng."));
  assert.ok(app.buttonVisible("Thử tải lại"));
});

test("PR #52 AccountRuntime resumes the same inbox filter and cursor after loss of session connectivity", async (t) => {
  const app = fixture(true);
  t.after(app.dispose);
  await app.flush();
  await app.login();
  await app.press("Xem thông báo");
  await app.press("Người thuê, 1 chưa đọc");
  await app.press("Xem trang tiếp theo");
  assert.ok(app.visible("Thông báo a trang hai"));
  assert.equal(app.requests.at(-1)?.cursor, "fixture-cursor");
  const readsBefore = app.requests.length;

  app.foreground(false);
  await app.flush();
  app.setConnection("offline");
  const profile = Promise.withResolvers<void>();
  app.holdProfile(profile.promise);
  app.foreground(true);
  await app.flush();
  const readsWhileVerifying = app.requests.length;
  const showedInboxWhileVerifying = app.visible("Thông báo a trang hai");
  profile.resolve();
  await app.flush();
  assert.ok(app.visible("Chưa thể xác nhận phiên. Hãy kiểm tra kết nối."));
  assert.equal(app.visible("Thông báo a trang hai"), false);
  const readsWhileUnavailable = app.requests.length;

  app.setConnection("online");
  const gate = Promise.withResolvers<void>();
  app.holdInbox(gate.promise);
  await app.press("Thử lại kết nối");
  assert.ok(app.visible("Thông báo a trang hai"));
  assert.equal(readsWhileVerifying, readsBefore);
  assert.equal(showedInboxWhileVerifying, false);
  assert.equal(readsWhileUnavailable, readsBefore);
  assert.ok(app.visible("Đang cập nhật thông báo."));
  assert.ok(app.buttonVisible("Về trang đầu"));
  assert.equal(app.requests.length, readsBefore + 1);
  assert.equal(app.requests.at(-1)?.filter, "tenant");
  assert.equal(app.requests.at(-1)?.cursor, "fixture-cursor");
  gate.resolve();
  await app.flush();
  assert.ok(app.visible("Thông báo a trang hai"));
  assert.equal(app.requests.length, readsBefore + 1);
});

test("PR #52 AccountRuntime clears inbox state when an unavailable session expires before same-account sign-in", async (t) => {
  const app = fixture(true);
  t.after(app.dispose);
  await app.flush();
  await app.login();
  await app.press("Xem thông báo");
  await app.press("Người thuê, 1 chưa đọc");
  await app.press("Xem trang tiếp theo");
  app.foreground(false);
  await app.flush();
  app.setConnection("offline");
  app.foreground(true);
  await app.flush();
  app.setConnection("expired");
  await app.press("Thử lại kết nối");
  await app.login();
  assert.ok(app.buttonVisible("Xem thông báo"));
  assert.equal(app.visible("Thông báo a trang hai"), false);
  await app.press("Xem thông báo");
  assert.equal(app.requests.at(-1)?.filter, "all");
  assert.equal(app.requests.at(-1)?.cursor, undefined);
});

test("PR #52 AccountRuntime clears inbox state after offline sign-out and account switch", async (t) => {
  const app = fixture(true);
  t.after(app.dispose);
  await app.flush();
  await app.login();
  await app.press("Xem thông báo");
  assert.ok(app.visible("Thông báo a trang đầu"));
  app.foreground(false);
  await app.flush();
  app.setConnection("offline");
  app.foreground(true);
  await app.flush();
  await app.press("Đăng xuất");
  await app.login("other@example.invalid");
  assert.ok(app.buttonVisible("Xem thông báo"));
  const gate = Promise.withResolvers<void>();
  app.holdInbox(gate.promise);
  await app.press("Xem thông báo");
  assert.equal(app.visible("Thông báo a trang đầu"), false);
  gate.resolve();
  await app.flush();
  assert.ok(app.visible("Thông báo b trang đầu"));
  assert.equal(app.visible("Thông báo a trang đầu"), false);
});

test("PR #52 AccountRuntime shows recovery controls before any ready session", async (t) => {
  const app = fixture(true, true);
  t.after(app.dispose);
  await app.flush();
  assert.ok(app.visible("Chưa thể xác nhận phiên. Hãy kiểm tra kết nối."));
  assert.ok(app.buttonVisible("Đăng xuất"));
  assert.equal(app.buttonVisible("Xem thông báo"), false);
  await app.press("Thử lại kết nối");
  assert.ok(app.buttonVisible("Xem thông báo"));
  assert.equal(app.requests.length, 0);
});
