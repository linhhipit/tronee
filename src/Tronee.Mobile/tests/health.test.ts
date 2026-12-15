import assert from "node:assert/strict";
import test from "node:test";

import { readApiConfiguration } from "../src/config.ts";
import { checkHealth } from "../src/health.ts";

const origin = "https://api.example.test";
const fetchResponse = (status: number) => ({ status, redirected: false });

test("configuration accepts only an HTTPS origin", () => {
  assert.deepEqual(readApiConfiguration(undefined), { status: "unconfigured" });
  assert.deepEqual(readApiConfiguration(""), { status: "unconfigured" });
  assert.deepEqual(readApiConfiguration("https://API.example.test:8443/"), {
    status: "configured",
    origin: "https://api.example.test:8443",
  });
  assert.deepEqual(readApiConfiguration("https://[::1]/"), {
    status: "configured",
    origin: "https://[::1]",
  });
  for (const invalid of [
    "http://api.example.test",
    "https:///api.example.test",
    "https://user:password@api.example.test",
    "https://@api.example.test",
    "https://api.example.test/path",
    "https://api.example.test/./",
    "https://api.example.test?",
    "https://api.example.test#",
    "https://api.example.test\n",
    "https://api.example.test:65536",
    "https://api.example.test\\path",
  ]) {
    assert.deepEqual(
      readApiConfiguration(invalid),
      { status: "invalid" },
      invalid,
    );
  }
});

test("health checks use the two allowed routes and interpret availability independently", async () => {
  const urls: string[] = [];
  const results = await checkHealth(
    origin,
    async (url, options) => {
      urls.push(url);
      assert.equal(options.method, "GET");
      assert.equal(options.credentials, "omit");
      assert.equal(options.redirect, "error");
      assert.equal(options.signal.aborted, false);
      return fetchResponse(url.endsWith("/ready") ? 503 : 200);
    },
    new AbortController().signal,
  );

  assert.deepEqual(urls, [`${origin}/health/live`, `${origin}/health/ready`]);
  assert.deepEqual(results, { live: "healthy", ready: "unavailable" });
});

test("redirects, unexpected status codes and transport failures cannot report healthy", async () => {
  const results = await checkHealth(
    origin,
    async (url) =>
      url.endsWith("/live")
        ? { status: 200, redirected: true }
        : fetchResponse(204),
    new AbortController().signal,
  );
  assert.deepEqual(results, { live: "unexpected", ready: "unexpected" });

  const failed = await checkHealth(
    origin,
    async () => {
      throw new Error("synthetic transport failure");
    },
    new AbortController().signal,
  );
  assert.deepEqual(failed, { live: "offline", ready: "offline" });
});

test("a timeout aborts the pending request without replacing a successful result", async (context) => {
  context.mock.timers.enable({ apis: ["setTimeout"] });
  const results = checkHealth(
    origin,
    (url, { signal }) =>
      url.endsWith("/live")
        ? Promise.resolve(fetchResponse(200))
        : waitForAbort(signal),
    new AbortController().signal,
  );

  await Promise.resolve();
  context.mock.timers.tick(5_000);

  assert.deepEqual(await results, { live: "healthy", ready: "timeout" });
});

test("a caller can cancel both health requests", async () => {
  const controller = new AbortController();
  const results = checkHealth(
    origin,
    (_url, { signal }) => waitForAbort(signal),
    controller.signal,
  );
  controller.abort();

  assert.deepEqual(await results, { live: "cancelled", ready: "cancelled" });
});

test("a previously cancelled check makes no requests", async () => {
  const controller = new AbortController();
  const fetchHealth = test.mock.fn(async () => fetchResponse(200));
  controller.abort();

  assert.deepEqual(await checkHealth(origin, fetchHealth, controller.signal), {
    live: "cancelled",
    ready: "cancelled",
  });
  assert.equal(fetchHealth.mock.callCount(), 0);
});

function waitForAbort(signal: AbortSignal): Promise<never> {
  return new Promise((_, reject) => {
    signal.addEventListener(
      "abort",
      () => reject(new Error("synthetic abort")),
      { once: true },
    );
  });
}
