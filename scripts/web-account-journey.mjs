// Account journey of the Web release bundle behind Nginx, with the real API and PostgreSQL.
// Use only an isolated database: it creates synthetic accounts and changes them with psql.
//
//   TRONEE_WEB_ORIGIN           http://localhost:PORT of Nginx (the session cookie needs a secure origin)
//   TRONEE_JOURNEY_OUTPUT       an existing directory for the screenshots
//   TRONEE_JOURNEY_DISPOSABLE   1, confirms that the database may be changed
//   TRONEE_CHROMIUM_EXECUTABLE  optional, otherwise the installed Chrome
//   PGHOST, PGDATABASE, PGUSER  and other libpq settings for psql
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { createHash, randomBytes, randomUUID } from "node:crypto";
import { createRequire } from "node:module";
import path from "node:path";

const e2e = createRequire(path.resolve("tests/Tronee.E2E/package.json"));
const { chromium, expect } = e2e("@playwright/test");
const { AxeBuilder } = e2e("@axe-core/playwright");

const origin = process.env.TRONEE_WEB_ORIGIN;
const output = process.env.TRONEE_JOURNEY_OUTPUT;
assert.equal(process.env.TRONEE_JOURNEY_DISPOSABLE, "1");
assert.equal(new URL(origin).hostname, "localhost");
assert.ok(path.isAbsolute(output));

const password = randomBytes(18).toString("base64url");
const uuid = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/;

function sql(statement) {
  return execFileSync(
    "psql",
    ["-XAtqw", "-v", "ON_ERROR_STOP=1", "-c", statement],
    { encoding: "utf8" },
  ).trim();
}

const newEmail = (name) =>
  `${name}-${randomBytes(4).toString("hex")}@example.invalid`;

function accountId(email) {
  assert.match(email, /^[a-z0-9-]+@example\.invalid$/);
  const id = sql(`SELECT "Id" FROM "AuthUsers" WHERE "Email" = '${email}'`);
  assert.match(id, uuid);
  return id;
}

// The local mail sink never shows a link, and the database holds only the hash of
// its token. So the journey puts the hash of a token that it knows in its place.
function knownVerificationToken(email) {
  const token = randomBytes(32).toString("base64url");
  const hash = createHash("sha256").update(token).digest("hex").toUpperCase();
  const id = accountId(email);
  assert.equal(
    sql(`UPDATE "AuthUsers" SET "VerificationHash" = '${hash}'
         WHERE "Id" = '${id}' AND "VerifiedAt" IS NULL AND "VerificationHash" IS NOT NULL
         RETURNING 1`),
    "1",
  );
  return token;
}

function addNotice(email, type, workspace, title, body) {
  sql(`INSERT INTO "Notifications"
         ("Id", "RecipientUserId", "Workspace", "Type", "Title", "Body", "TargetId", "CreatedAt")
       VALUES ('${randomUUID()}', '${accountId(email)}', '${workspace}', '${type}',
         '${title}', '${body}', '${randomUUID()}', now())`);
}

const browser = await chromium.launch({
  ...(process.env.TRONEE_CHROMIUM_EXECUTABLE
    ? { executablePath: process.env.TRONEE_CHROMIUM_EXECUTABLE }
    : { channel: "chrome" }),
  // Only for a run that is already inside its own sandbox.
  chromiumSandbox: process.env.TRONEE_JOURNEY_OUTER_SANDBOX !== "1",
});

async function newContext(errors) {
  const context = await browser.newContext({
    baseURL: origin,
    locale: "vi-VN",
    viewport: { width: 1366, height: 850 },
    serviceWorkers: "block",
  });
  context.setDefaultTimeout(10_000);
  context.on("weberror", (error) => errors.push(String(error.error())));
  context.on("request", (request) => {
    if (new URL(request.url()).origin !== origin) errors.push("other origin");
  });
  return context;
}

const heading = (page, name) =>
  page.getByRole("heading", { name, exact: true, level: 1 });
const button = (page, name) => page.getByRole("button", { name, exact: true });
const mainLink = (page, name) =>
  page.getByRole("main").getByRole("link", { name, exact: true });
const nav = (page) =>
  page.getByRole("navigation", { name: "Điều hướng chính" });

const looks = [
  { name: "360-light", width: 360, colorScheme: "light" },
  { name: "360-dark", width: 360, colorScheme: "dark" },
  { name: "1366-light", width: 1366, colorScheme: "light" },
  { name: "1366-dark", width: 1366, colorScheme: "dark" },
];

// Checks one screen in every look without loading it again.
async function look(page, name) {
  for (const { name: suffix, width, colorScheme } of looks) {
    await page.setViewportSize({ width, height: 850 });
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    const label = `${name}-${suffix}`;
    assert.ok(
      await page.evaluate(
        () => document.documentElement.scrollWidth <= window.innerWidth,
      ),
      label + " is wider than the screen",
    );
    const { violations } = await new AxeBuilder({ page })
      .withTags(["wcag2a", "wcag2aa", "wcag21aa"])
      .analyze();
    assert.deepEqual(
      violations.map(({ id, nodes }) => [id, nodes[0]?.html]),
      [],
      label,
    );
    await page.screenshot({
      path: path.join(output, label + ".png"),
      fullPage: true,
    });
  }
  await page.setViewportSize({ width: 1366, height: 850 });
}

async function register(page, email, name) {
  await page.getByLabel("Tên hiển thị").fill(name);
  await page.getByLabel("Địa chỉ email").fill(email);
  await page.getByLabel("Mật khẩu").fill(password);
  await button(page, "Tạo tài khoản").click();
  await expect(heading(page, "Xác minh email")).toBeVisible();
}

async function fillLogin(page, email) {
  await page.getByLabel("Địa chỉ email").fill(email);
  await page.getByLabel("Mật khẩu").fill(password);
}

// From a guest who opens a protected page to a signed-in account on that page.
async function accountJourney(email) {
  const errors = [];
  const context = await newContext(errors);
  const page = await context.newPage();

  await page.goto("/");
  await expect(mainLink(page, "Tạo tài khoản")).toBeVisible();
  await look(page, "guest-home");

  await nav(page).getByRole("link", { name: "Thông báo" }).click();
  await expect(
    page.getByRole("status", { name: "Trạng thái xác thực" }),
  ).toHaveText("Đăng nhập lại để tiếp tục");
  await button(page, "Đăng nhập").click();
  await expect(heading(page, "Đăng nhập")).toBeVisible();
  await look(page, "sign-in");
  await mainLink(page, "Đăng ký tài khoản").click();
  await look(page, "register");
  await register(page, email, "Nguyễn Minh Thử");
  await look(page, "verify-email");

  await mainLink(page, "Về đăng nhập").click();
  await fillLogin(page, email);
  await page.keyboard.press("Enter");
  await expect(page.getByRole("alert")).toContainText("xác minh email");

  const token = knownVerificationToken(email);
  await page.goto("/xac-minh-email#token=" + token);
  await expect(page).toHaveURL(origin + "/xac-minh-email");
  await button(page, "Xác minh email").click();
  await expect(page.getByText("Email đã được xác minh.")).toBeVisible();
  console.log("PASS guest, register, unverified sign-in, email verification");

  // Keyboard only. The protected page from before opens after signing in.
  await mainLink(page, "Đăng nhập").focus();
  await page.keyboard.press("Enter");
  await page.getByLabel("Địa chỉ email").focus();
  await page.keyboard.type(email);
  await page.keyboard.press("Tab");
  await page.keyboard.type(password);
  await page.keyboard.press("Enter");
  await expect(heading(page, "Thông báo")).toBeVisible();
  await expect(page.getByText("Bạn chưa có thông báo.")).toBeVisible();
  await look(page, "inbox-empty");

  await page.reload();
  await expect(page.getByText("Bạn chưa có thông báo.")).toBeVisible();
  await nav(page).getByRole("link", { name: "Tài khoản" }).click();
  await expect(page.getByText("Nguyễn Minh Thử")).toBeVisible();
  await look(page, "account");
  console.log("PASS sign-in by keyboard, return to the page, reload");

  // AUTH-04: an approval gives the right without a reload or a new sign-in.
  await expect(button(page, "Chủ trọ")).toHaveCount(0);
  sql(
    `UPDATE "AuthUsers" SET "Role" = 'Landlord' WHERE "Id" = '${accountId(email)}'`,
  );
  addNotice(
    email,
    "LandlordApproved",
    "Tenant",
    "Hồ sơ chủ trọ đã được duyệt",
    "Mở kết quả đăng ký rồi chọn Chuyển sang Chủ trọ.",
  );
  addNotice(
    email,
    "ContractReady",
    "Tenant",
    "Hợp đồng đã sẵn sàng ký",
    "Mở Tronee để xem hạn ký và thực hiện ký.",
  );
  await nav(page).getByRole("link", { name: "Thông báo" }).click();
  await expect(page.getByText("2 thông báo chưa đọc")).toBeVisible();
  await expect(
    nav(page).getByRole("button", { name: "Người thuê" }),
  ).toHaveAttribute("aria-pressed", "true");
  await expect(
    page.getByText("Chưa mở được nội dung này trên Web."),
  ).toBeVisible();
  await expect(button(page, "Chuyển sang Chủ trọ")).toBeVisible();
  await look(page, "inbox");
  await button(page, "Chuyển sang Chủ trọ").click();
  const landlord = nav(page).getByRole("button", { name: "Chủ trọ" });
  await expect(landlord).toHaveAttribute("aria-pressed", "true");
  await page.reload();
  await expect(landlord).toHaveAttribute("aria-pressed", "true");
  await expect(page.getByText("2 thông báo chưa đọc")).toBeVisible();
  console.log("PASS notices, new landlord right, workspace kept after reload");

  await page.goto("/hop-dong/" + randomUUID());
  await expect(
    page.getByRole("status", { name: "Trạng thái hợp đồng" }),
  ).toContainText("chưa khả dụng");
  await look(page, "contract-unavailable");

  await nav(page).getByRole("link", { name: "Tài khoản" }).click();
  await button(page, "Đăng xuất").click();
  await expect(page.getByText("Bạn đã đăng xuất.")).toBeVisible();
  assert.deepEqual(await context.cookies(), []);
  await page.goto("/tai-khoan");
  await expect(heading(page, "Đăng nhập")).toBeVisible();
  console.log("PASS contract page without data, sign-out");

  assert.deepEqual(errors, []);
  await context.close();
}

// The session can end, or stay unknown, while a protected page is open.
async function endedSession(email) {
  const errors = [];
  const context = await newContext(errors);
  const page = await context.newPage();
  await page.goto("/dang-nhap");
  await fillLogin(page, email);
  await button(page, "Đăng nhập").click();
  await expect(page.getByText("Nguyễn Minh Thử")).toBeVisible();
  await nav(page).getByRole("link", { name: "Thông báo" }).click();
  await expect(page.getByText("2 thông báo chưa đọc")).toBeVisible();

  let release;
  const held = new Promise((resolve) => (release = resolve));
  await page.route("**/api/auth/refresh", async (route) => {
    await held;
    await route.fulfill({ status: 503, json: { status: 503 } });
  });
  await page.reload();
  await expect(page.getByText("Đang kiểm tra phiên…")).toBeVisible();
  await look(page, "session-checking");
  release();
  await expect(page.getByRole("alert")).toBeVisible();
  await expect(button(page, "Đăng nhập")).toHaveCount(0);
  await look(page, "session-unknown");
  await page.unroute("**/api/auth/refresh");
  await button(page, "Thử lại phiên").click();
  await expect(page.getByText("2 thông báo chưa đọc")).toBeVisible();

  sql(`UPDATE "AuthSessions" SET "RevokedAt" = now()
       WHERE "UserId" = '${accountId(email)}' AND "RevokedAt" IS NULL`);
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await expect(page.getByText("Phiên của bạn đã kết thúc.")).toBeVisible();
  await expect(page.getByText("thông báo chưa đọc")).toHaveCount(0);
  await expect(page.getByText("Hợp đồng đã sẵn sàng ký")).toHaveCount(0);
  await look(page, "session-ended");
  await mainLink(page, "Đăng nhập lại").click();
  await fillLogin(page, email);
  await button(page, "Đăng nhập").click();
  await expect(heading(page, "Thông báo")).toBeVisible();
  await expect(page.getByText("2 thông báo chưa đọc")).toBeVisible();
  console.log("PASS session check, temporary failure, ended session, return");
  assert.deepEqual(errors, []);
  await context.close();
}

// The token on screen has expired when the user opens a page with account data.
async function expiredToken(email) {
  const errors = [];
  const context = await newContext(errors);
  // The first renewal of a page says that its real token lasts three seconds.
  await context.addInitScript(() => {
    const send = window.fetch;
    let first = true;
    window.fetch = async (input, init) => {
      const response = await send(input, init);
      if (
        !first ||
        !String(input).endsWith("/api/auth/refresh") ||
        !response.ok
      )
        return response;
      first = false;
      const expiresAt = new Date(Date.now() + 3_000).toISOString();
      return Response.json({ ...(await response.json()), expiresAt });
    };
    // Keeps every error text, also one that shows only for a moment.
    window.alerts = [];
    new MutationObserver(() => {
      for (const alert of document.querySelectorAll('[role="alert"]'))
        window.alerts.push(alert.textContent);
    }).observe(document, { childList: true, subtree: true });
  });
  const page = await context.newPage();
  await page.goto("/dang-nhap");
  await fillLogin(page, email);
  await button(page, "Đăng nhập").click();
  await expect(page.getByText("Nguyễn Minh Thử")).toBeVisible();
  await page.reload();
  await expect(page.getByText("Nguyễn Minh Thử")).toBeVisible();
  await page.waitForTimeout(3_200);

  let release;
  const held = new Promise((resolve) => (release = resolve));
  let renewals = 0;
  await page.route("**/api/auth/refresh", async (route) => {
    renewals++;
    await held;
    await route.continue();
  });
  await nav(page).getByRole("link", { name: "Thông báo" }).click();
  await expect(page.getByText("Đang kiểm tra phiên…")).toBeVisible();
  await expect(page.getByText("Nguyễn Minh Thử")).toHaveCount(0);
  await expect(
    nav(page).getByRole("link", { name: "Tài khoản" }),
  ).toBeVisible();
  await look(page, "session-renewing");
  release();
  await expect(page.getByText("2 thông báo chưa đọc")).toBeVisible();
  await expect(page.getByText("Đang kiểm tra phiên…")).toHaveCount(0);
  assert.equal(renewals, 1);
  assert.deepEqual(await page.evaluate(() => window.alerts), []);
  console.log("PASS a page opened with an expired token");
  assert.deepEqual(errors, []);
  await context.close();
}

// AUTH-08: one browser, two tabs, one shared refresh cookie.
async function twoTabs(email, webLocks) {
  const errors = [];
  const context = await newContext(errors);
  if (!webLocks) {
    await context.addInitScript(() => {
      Object.defineProperty(Navigator.prototype, "locks", {
        configurable: true,
        value: undefined,
      });
    });
  }
  const second = await context.newPage();
  await second.goto("/dang-nhap");
  assert.deepEqual(
    await second.evaluate(() => [
      navigator.locks !== undefined,
      typeof indexedDB?.open,
    ]),
    [webLocks, "function"],
  );
  await expect(button(second, "Đăng nhập")).toBeEnabled();

  const order = [];
  const answered = (response) => {
    const { pathname } = new URL(response.url());
    if (pathname === "/api/auth/refresh" || pathname === "/api/auth/login")
      order.push(`${pathname.split("/").pop()} ${response.status()}`);
  };
  context.on("response", answered);
  const logins = [];
  second.on("request", (request) => {
    if (request.url() === origin + "/api/auth/login") logins.push(Date.now());
  });

  // The first tab holds the lock while its refresh is on the way.
  const first = await context.newPage();
  let release;
  const held = new Promise((resolve) => (release = resolve));
  let started;
  const refreshing = new Promise((resolve) => (started = resolve));
  await first.route(
    "**/api/auth/refresh",
    async (route) => {
      started();
      await held;
      await route.continue();
    },
    { times: 1 },
  );
  await first.goto("/thong-bao");
  await refreshing;

  await fillLogin(second, email);
  await button(second, "Đăng nhập").click();
  await expect(button(second, "Đang đăng nhập…")).toBeVisible();
  await second.waitForTimeout(1_500);
  assert.deepEqual(logins, [], "sign-in overtook the refresh of another tab");
  const releasedAt = Date.now();
  release();

  await expect(second.getByText("Nguyễn Minh Thử")).toBeVisible();
  assert.equal(logins.length, 1);
  assert.ok(logins[0] >= releasedAt);
  assert.deepEqual(order.slice(0, 2), ["refresh 401", "login 200"]);

  // The first tab learns about the account by itself. Both keep it after a reload.
  await expect(first.getByText("2 thông báo chưa đọc")).toBeVisible();
  await Promise.all([first.reload(), second.reload()]);
  await expect(first.getByText("2 thông báo chưa đọc")).toBeVisible();
  await expect(second.getByText("Nguyễn Minh Thử")).toBeVisible();

  // Signing out in one tab hides the account in the other.
  await nav(second).getByRole("link", { name: "Tài khoản" }).click();
  await button(second, "Đăng xuất").click();
  await expect(second.getByText("Bạn đã đăng xuất.")).toBeVisible();
  await expect(first.getByText("thông báo chưa đọc")).toHaveCount(0);
  console.log(
    `PASS AUTH-08 two tabs, ${webLocks ? "Web Locks" : "IndexedDB only"}`,
  );
  assert.deepEqual(errors, []);
  await context.close();
}

const steps = {
  account: accountJourney,
  expired: expiredToken,
  ended: endedSession,
  "tabs-indexeddb": (email) => twoTabs(email, false),
  "tabs-web-locks": (email) => twoTabs(email, true),
};
try {
  console.log("Chromium", browser.version());
  const email = newEmail("journey");
  for (const [name, step] of Object.entries(steps)) {
    const start = Date.now();
    await step(email);
    console.log(`step ${name} ${Date.now() - start} ms`);
    // The API allows 40 account writes a minute for one address.
    if (name === "account") await new Promise((r) => setTimeout(r, 5_000));
  }
  console.log("PASS all steps");
} finally {
  await browser.close();
}
