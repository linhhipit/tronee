import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import test from "node:test";
import { createIdentityApi } from "../../../src/features/auth/api/identityApi.ts";

const origin = "https://api.example.invalid";

test("Identity login delegates the refresh cookie to the native HTTPS transport", async () => {
  const calls: [unknown, RequestInit | undefined][] = [];
  const exampleAccess = randomUUID();
  const examplePassphrase = randomUUID();
  const api = createIdentityApi(origin, async (url, init) => {
    calls.push([url, init]);
    return Response.json({
      accessToken: exampleAccess,
      expiresAt: "2027-01-01T01:00:00Z",
    });
  });
  await api.login("mobile@example.invalid", examplePassphrase);
  const [url, request] = calls[0]!;
  assert.equal(url, origin + "/api/auth/login");
  assert.equal(request?.credentials, "include");
  assert.equal(request?.redirect, "error");
  assert.equal(new Headers(request?.headers).get("X-Tronee-Session"), "1");
  assert.equal(new Headers(request?.headers).has("Cookie"), false);
  assert.deepEqual(JSON.parse(String(request?.body)), {
    email: "mobile@example.invalid",
    password: examplePassphrase,
  });
});
