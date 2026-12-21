import assert from "node:assert/strict";
import test from "node:test";
import {
  subscribeRuntimeLinks,
  type RuntimeLinking,
} from "../../src/shell/runtimeLinks.ts";

function fixture() {
  let listener: ((event: { url: string }) => void) | undefined;
  const initial = Promise.withResolvers<string | null>();
  const linking: RuntimeLinking = {
    getInitialURL: () => initial.promise,
    addEventListener(_type, receive) {
      listener = receive;
      return { remove: () => (listener = undefined) };
    },
  };
  return { linking, initial, deliver: (url: string) => listener?.({ url }) };
}

test("D57-148 cold-start link waits for persisted intent restoration", async () => {
  const { linking, initial } = fixture();
  const events: string[] = [];
  const subscription = subscribeRuntimeLinks(
    linking,
    (url) => !!events.push(url),
    async () => {
      events.push("restored");
    },
  );
  initial.resolve("cold");
  await subscription.ready;
  assert.deepEqual(events, ["restored", "cold"]);
  subscription.remove();
});

test("D57-148 accepted foreground link wins when initial URL resolves late", async () => {
  const { linking, initial, deliver } = fixture();
  const events: string[] = [];
  const subscription = subscribeRuntimeLinks(
    linking,
    (url) => !!events.push(url),
    async () => {},
  );
  deliver("foreground");
  initial.resolve("cold");
  await subscription.ready;
  subscription.remove();
  deliver("after-unsubscribe");
  assert.deepEqual(events, ["foreground"]);
});
