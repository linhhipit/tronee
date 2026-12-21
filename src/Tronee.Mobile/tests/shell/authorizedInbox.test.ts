import assert from "node:assert/strict";
import test from "node:test";

import * as navigation from "../../src/shell/navigation.ts";
import * as notices from "../../src/shell/noticeNavigation.ts";
import type { InboxPage } from "../../src/shell/runtimeDestinations.ts";
import { createWorkspaceMemory } from "../../src/shell/workspaceMemory.ts";
import { loadShellFixture } from "./loadShellFixture.ts";

type Rendered =
  | string
  | Rendered[]
  | {
      type: string;
      props: { children?: Rendered; label?: string; onPress?: () => void };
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

function fixture() {
  type Effect = () => (() => void) | undefined;
  const state: unknown[] = [];
  const refs: unknown[] = [];
  const effects: { deps: unknown[]; cleanup?: () => void }[] = [];
  let stateIndex = 0;
  let refIndex = 0;
  let effectIndex = 0;
  let dirty = true;
  let active = true;
  let appStateListener: ((next: string) => void) | undefined;
  let rendered: Rendered;
  let titles = ["Thông báo đầu tiên"];
  let pending: Promise<void> | undefined;
  const requests: { filter: string; signal: AbortSignal }[] = [];
  const jsx = (type: string, props: object) => ({ type, props });
  const { AuthorizedMobile } = loadShellFixture<
    typeof import("../../src/shell/AuthorizedMobile.tsx")
  >("AuthorizedMobile.tsx", {
    react: {
      useState<T>(initial: T | (() => T)) {
        const index = stateIndex++;
        if (!(index in state)) {
          state[index] =
            typeof initial === "function" ? (initial as () => T)() : initial;
        }
        return [
          state[index],
          (update: T | ((previous: T) => T)) => {
            const value =
              typeof update === "function"
                ? (update as (previous: T) => T)(state[index] as T)
                : update;
            if (Object.is(state[index], value)) return;
            state[index] = value;
            dirty = true;
          },
        ];
      },
      useRef<T>(value: T) {
        const index = refIndex++;
        return (refs[index] ??= { current: value });
      },
      useEffect(effect: Effect, deps: unknown[] = []) {
        const index = effectIndex++;
        const previous = effects[index];
        if (
          previous &&
          deps.every((dependency, at) =>
            Object.is(dependency, previous.deps[at]),
          )
        )
          return;
        previous?.cleanup?.();
        effects[index] = { deps, cleanup: effect() };
      },
    },
    "react/jsx-runtime": { jsx, jsxs: jsx },
    "react-native": {
      AppState: {
        addEventListener(_event: string, listener: (next: string) => void) {
          appStateListener = listener;
          return {
            remove() {
              appStateListener = undefined;
            },
          };
        },
      },
      BackHandler: { addEventListener: () => ({ remove() {} }) },
      View: "View",
    },
    "../features/auth/ui/AccountPage": {
      AccountAction: "AccountAction",
      AccountPage: "AccountPage",
      AccountText: "AccountText",
    },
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
    "./runtimeLinkCheck": {},
  });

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
    link: { resume: () => ({ status: "idle" }), cancel: async () => {} },
    linkRevision: 0,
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

  async function flush() {
    for (let turn = 0; turn < 12; turn++) {
      if (dirty) {
        dirty = false;
        stateIndex = refIndex = effectIndex = 0;
        rendered = AuthorizedMobile({
          ...props,
          appActive: active,
        } as unknown as Parameters<
          typeof AuthorizedMobile
        >[0]) as unknown as Rendered;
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
    addNotice: (title: string) => {
      titles = [...titles, title];
    },
    holdRead: (gate: Promise<void>) => {
      pending = gate;
    },
    foreground: (value: boolean) => {
      active = value;
      appStateListener?.(value ? "active" : "background");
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
