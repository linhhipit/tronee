// CI-only component journey on a disposable runner. No Testing/DEV data or credentials.
import assert from "node:assert/strict";
import { mkdir, mkdtemp } from "node:fs/promises";
import { createRequire } from "node:module";
import path from "node:path";

const root = path.resolve("src/Tronee.Web");
const web = createRequire(path.join(root, "package.json"));
const e2e = createRequire(path.resolve("tests/Tronee.E2E/package.json"));
const { build, preview } = web("vite");
const { chromium, expect } = e2e("@playwright/test");
const { AxeBuilder } = e2e("@axe-core/playwright");
const contractId = "11111111-1111-4111-8111-111111111111";
const readContractId = "11111111-1111-4111-8111-111111111112";
const contractPath = "/hop-dong/" + contractId;
const contractNoticeId = "22222222-2222-4222-8222-222222222222";
const readNoticeId = "33333333-3333-4333-8333-333333333333";
const approvalNoticeId = "44444444-4444-4444-8444-444444444444";
const legacyUnreadNoticeId = "55555555-5555-4555-8555-555555555555";
const legacyReadNoticeId = "66666666-6666-4666-8666-666666666666";
const storedReadAt = "2026-12-21T00:00:00Z";
const title = "Hợp đồng thuê phòng 302";
const notice = "Đã cập nhật hợp đồng thuê phòng 302";
const noticeBody =
  "Hợp đồng thuê phòng 302 đã có bản cập nhật mới trong hộp thư của bạn.";
const readNoticeTitle = "Hợp đồng thuê phòng 305 đã sẵn sàng";
const readNoticeBody =
  "Bạn có thể xem lại thông báo hợp đồng phòng 305 bất cứ lúc nào.";
const approvalTitle = "Hồ sơ chủ trọ đã được duyệt";
const approvalBody =
  "Tài khoản của bạn đã có quyền Chủ trọ và vẫn giữ không gian đang dùng.";
const legacyUnreadTitle = "Thông báo hợp đồng kế thừa chưa đọc";
const legacyUnreadBody =
  "Nội dung đã duyệt của thông báo chưa phân loại chưa đọc.";
const legacyReadTitle = "Thông báo hợp đồng kế thừa đã đọc";
const legacyReadBody =
  "Nội dung đã duyệt của thông báo chưa phân loại đã đọc.";
const host = "127.0.0.1";

// Replace only the entry in a second build outside the release directory.
// The actual Web bundle has no test session or runtime switch.
const entry = `
import {createRoot} from 'react-dom/client';
import {App} from './App';
import './styles.css';
const client={
 sessionKey:'test-session',
 accountId:'test-account',
 workspace:'tenant',
 session:{
   kind:'customer',
   capabilities:['TENANT','LANDLORD'],
   destinations:{tenant:['notifications'],landlord:['notifications']}
 },
 async inbox(signal) {
   const res=await fetch('/fixture/inbox',{signal});
   if(!res.ok) throw Error('Inbox unavailable');
   return res.json();
 },
 async contract(id,signal) {
   const res=await fetch('/fixture/contracts/'+id,{signal});
   if(res.status===403)return {kind:'denied'};
   if(res.status===404)return {kind:'missing'};
   if(res.status===401)return {kind:'signed-out'};
   if(!res.ok)return {kind:'failed'};
   return res.json();
 },
 async markRead(id,signal) {
   const res=await fetch('/fixture/notices/'+id+'/read',{method:'POST',signal});
   if(!res.ok) throw Error('Mark read failed');
 }
};
createRoot(document.getElementById('root')).render(<App client={client}/>);
`;

async function check(page, name) {
  const fits = await page.evaluate(
    () => document.documentElement.scrollWidth <= window.innerWidth,
  );
  assert.ok(fits, name + " overflow");
  const result = await new AxeBuilder({ page })
    .withTags(["wcag2a", "wcag2aa", "wcag21aa"])
    .analyze();
  assert.deepEqual(
    result.violations.map((v) => v.id),
    [],
    name,
  );
  await page.screenshot({
    path: path.join(process.env.RUNNER_TEMP, "router-shots", name + ".png"),
    fullPage: true,
  });
  console.log("PASS viewport / axe / screenshot", name);
}

async function journey(browser, profile, origin, synthetic) {
  const context = await browser.newContext({
    baseURL: origin,
    locale: "vi-VN",
    viewport: profile.viewport,
    hasTouch: profile.touch,
    isMobile: profile.touch,
    serviceWorkers: "block",
  });
  const errors = [];
  let attempts = 0;
  let status = 200;
  let revokeOnOpen = false;
  let failSecondContractOnce = false;
  let failNextInbox = false;
  let emptyNextInbox = false;
  let reads = 0;
  let contractReadAt = null;
  let readNoticeReadAt = storedReadAt;
  let approvalReadAt = null;
  const legacyUnreadReadAt = null;
  const legacyReadReadAt = storedReadAt;
  const markReads = [];
  const page = await context.newPage();
  page.setDefaultTimeout(8000);
  page.on("pageerror", () => errors.push("pageerror"));
  await context.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    if (url.origin !== origin) {
      errors.push("unexpected origin");
      return route.abort();
    }
    if (synthetic && url.pathname === "/fixture/inbox") {
      reads++;
      if (failNextInbox) {
        failNextInbox = false;
        return route.fulfill({ status: 500, json: {} });
      }
      if (emptyNextInbox) {
        emptyNextInbox = false;
        return route.fulfill({ json: [] });
      }
      return route.fulfill({
        json: [
          {
            id: contractNoticeId,
            workspace: "tenant",
            context: "contract",
            title: notice,
            body: noticeBody,
            readAt: contractReadAt,
            target: { type: "contract", id: contractId },
          },
          {
            id: readNoticeId,
            workspace: "tenant",
            context: "contract",
            title: readNoticeTitle,
            body: readNoticeBody,
            readAt: readNoticeReadAt,
            target: { type: "contract", id: readContractId },
          },
          {
            id: approvalNoticeId,
            workspace: "tenant",
            context: "landlord-approved",
            title: approvalTitle,
            body: approvalBody,
            readAt: approvalReadAt,
            target: null,
          },
          {
            id: legacyUnreadNoticeId,
            context: "contract",
            title: legacyUnreadTitle,
            body: legacyUnreadBody,
            readAt: legacyUnreadReadAt,
            target: { type: "contract", id: contractId },
          },
          {
            id: legacyReadNoticeId,
            workspace: null,
            context: "contract",
            title: legacyReadTitle,
            body: legacyReadBody,
            readAt: legacyReadReadAt,
            target: { type: "contract", id: readContractId },
          },
        ],
      });
    }
    if (
      synthetic &&
      (url.pathname === "/fixture/contracts/" + contractId ||
        url.pathname === "/fixture/contracts/" + readContractId)
    ) {
      attempts++;
      let code = status;
      if (revokeOnOpen && attempts === 2) {
        code = 403;
      } else if (failSecondContractOnce && attempts === 2) {
        failSecondContractOnce = false;
        code = 500;
      }
      const currentId = url.pathname.endsWith(readContractId)
        ? readContractId
        : contractId;
      return route.fulfill({
        status: code,
        json:
          code === 200
            ? {
                kind: "authorized",
                contractId: currentId,
                workspace: "tenant",
                title,
              }
            : {},
      });
    }
    if (
      synthetic &&
      route.request().method() === "POST" &&
      url.pathname.startsWith("/fixture/notices/") &&
      url.pathname.endsWith("/read")
    ) {
      const id = url.pathname.slice(
        "/fixture/notices/".length,
        -"/read".length,
      );
      markReads.push(id);
      if (id === contractNoticeId && contractReadAt === null) {
        contractReadAt = "2026-12-21T01:00:00Z";
      } else if (id === approvalNoticeId && approvalReadAt === null) {
        approvalReadAt = "2026-12-21T01:00:00Z";
      }
      return route.fulfill({ status: 204 });
    }
    // This API has no identity store. The release bundle starts as a guest.
    if (!synthetic && url.pathname === "/api/auth/refresh") {
      return route.fulfill({
        status: 401,
        json: { status: 401, code: "session_invalid" },
      });
    }
    if (url.pathname.startsWith("/fixture/"))
      errors.push("unexpected fixture request");
    return route.continue();
  });
  const heading = (name) => page.getByRole("heading", { name, exact: true });
  const link = (name) => page.getByRole("link", { name, exact: true });
  const nav = page.getByRole("navigation", { name: "Điều hướng chính" });
  const filterGroup = page.getByRole("group", { name: "Lọc thông báo" });
  const workspaceStatus = page.getByRole("status", {
    name: "Trạng thái không gian làm việc",
  });
  const noticeStatus = page.getByRole("status", {
    name: "Trạng thái thông báo",
  });
  const contractStatus = page.getByRole("status", {
    name: "Trạng thái hợp đồng",
  });
  const authStatus = page.getByRole("status", {
    name: "Trạng thái xác thực",
  });
  const open = page.getByRole("button", {
    name: "Mở thông báo " + notice,
    exact: true,
  });
  const openRead = page.getByRole("button", {
    name: "Mở thông báo " + readNoticeTitle,
    exact: true,
  });
  try {
    if (!synthetic) {
      await page.goto("/");
      await expect(heading("Tronee")).toBeVisible();
      await expect(page).toHaveTitle("Tronee");
      await expect(link("Tronee, về trang chủ")).toBeVisible();
      const live = page.waitForResponse(origin + "/health/live");
      await page.getByRole("button", { name: "Kiểm tra kết nối" }).focus();
      await page.keyboard.press("Enter");
      assert.equal((await live).status(), 200);
      await expect(page.getByRole("status")).toHaveText("API đang hoạt động.");
      await check(page, profile.name + "-home");
      await link("Thông báo").click();
      await expect(page).toHaveURL(origin + "/thong-bao");
      await expect(page).toHaveTitle("Thông báo, Tronee");
      await expect(page.getByRole("main")).toBeFocused();
      await expect(authStatus).toHaveText("Đăng nhập lại để tiếp tục");
      await page.goto(contractPath);
      await expect(authStatus).toHaveText("Đăng nhập lại để tiếp tục");
      await expect(heading(title)).toHaveCount(0);
      await page.goto("/khong-ton-tai");
      await expect(heading("Không tìm thấy trang")).toBeVisible();
      await link("Về trang chủ").click();
      await expect(heading("Tronee")).toBeVisible();
      console.log("PASS release bundle, live API, guest, 404", profile.name);
    } else {
      await page.goto("/thong-bao");
      await expect(page).toHaveTitle("Thông báo, Tronee");
      await expect(link("Tronee, về trang chủ")).toBeVisible();
      await expect(
        nav.getByRole("button", { name: "Người thuê", exact: true }),
      ).toHaveAttribute("aria-pressed", "true");
      await expect(page.getByText("3 thông báo chưa đọc")).toBeVisible();
      await expect(
        filterGroup.getByRole("button", { name: "Tất cả (3)", exact: true }),
      ).toBeVisible();
      await expect(
        filterGroup.getByRole("button", {
          name: "Người thuê (2)",
          exact: true,
        }),
      ).toBeVisible();
      await expect(
        filterGroup.getByRole("button", { name: "Chủ trọ (0)", exact: true }),
      ).toBeVisible();

      // Unclassified legacy notices (missing workspace field & workspace: null) appear in All only.
      await expect(
        page.getByText(legacyUnreadTitle, { exact: true }),
      ).toBeVisible();
      await expect(
        page.getByText(legacyUnreadBody, { exact: true }),
      ).toBeVisible();
      await expect(
        page.getByText("Hợp đồng, Chưa đọc", { exact: true }),
      ).toBeVisible();
      await expect(
        page.getByText(legacyReadTitle, { exact: true }),
      ).toBeVisible();
      await expect(
        page.getByText(legacyReadBody, { exact: true }),
      ).toBeVisible();
      await expect(page.getByText("Hợp đồng", { exact: true })).toBeVisible();
      await expect(
        page.getByText("Đích chưa mở được", { exact: true }),
      ).toHaveCount(2);
      await expect(
        page.getByRole("button", {
          name: "Mở thông báo " + legacyUnreadTitle,
          exact: true,
        }),
      ).toHaveCount(0);
      await expect(
        page.getByRole("button", {
          name: "Mở thông báo " + legacyReadTitle,
          exact: true,
        }),
      ).toHaveCount(0);

      await filterGroup
        .getByRole("button", { name: "Người thuê (2)", exact: true })
        .click();
      await expect(
        page.getByText(legacyUnreadTitle, { exact: true }),
      ).toHaveCount(0);
      await expect(
        page.getByText(legacyReadTitle, { exact: true }),
      ).toHaveCount(0);
      await expect(page.getByText(notice, { exact: true })).toBeVisible();

      await filterGroup
        .getByRole("button", { name: "Chủ trọ (0)", exact: true })
        .click();
      await expect(
        page.getByText(legacyUnreadTitle, { exact: true }),
      ).toHaveCount(0);
      await expect(
        page.getByText("Không có thông báo trong mục Chủ trọ.", {
          exact: true,
        }),
      ).toBeVisible();
      await page.getByRole("button", { name: "Xem tất cả", exact: true }).click();
      await expect(
        page.getByText(legacyUnreadTitle, { exact: true }),
      ).toBeVisible();
      await expect(
        page.getByText(legacyReadTitle, { exact: true }),
      ).toBeVisible();
      assert.deepEqual(markReads, []);

      // AUTH-04: keyboard Enter switches to Landlord; status announcement & H1 focus persist even on empty or failed inbox.
      await expect(page.getByText(approvalTitle, { exact: true })).toBeVisible();
      await expect(page.getByText(approvalBody, { exact: true })).toBeVisible();
      await expect(
        page.getByText("Người thuê, Hồ sơ chủ trọ đã được duyệt, Chưa đọc", {
          exact: true,
        }),
      ).toBeVisible();
      await expect(page.getByRole("button", { name: /Mở kết quả/ })).toHaveCount(
        0,
      );
      const switchButton = page.getByRole("button", {
        name: "Chuyển sang Chủ trọ",
        exact: true,
      });
      await expect(switchButton).toBeVisible();
      emptyNextInbox = true;
      await switchButton.focus();
      await page.keyboard.press("Enter");
      await expect(
        nav.getByRole("button", { name: "Chủ trọ", exact: true }),
      ).toHaveAttribute("aria-pressed", "true");
      await expect(workspaceStatus).toHaveText(
        "Đã chuyển sang không gian Chủ trọ.",
      );
      await expect(noticeStatus).toHaveText("Bạn chưa có thông báo.");
      const focusAfterEmptySwitch = await page.evaluate(() => ({
        tag: document.activeElement?.tagName ?? null,
        isBody: document.activeElement === document.body,
      }));
      assert.deepEqual(focusAfterEmptySwitch, { tag: "H1", isBody: false });
      assert.deepEqual(markReads, []);
      assert.equal(approvalReadAt, null);

      failNextInbox = true;
      await nav.getByRole("button", { name: "Người thuê", exact: true }).click();
      await expect(
        nav.getByRole("button", { name: "Người thuê", exact: true }),
      ).toHaveAttribute("aria-pressed", "true");
      await expect(workspaceStatus).toHaveText(
        "Đã chuyển sang không gian Người thuê.",
      );
      await expect(page.getByRole("alert")).toHaveText(
        "Chưa tải được thông báo.",
      );
      const focusAfterErrorSwitch = await page.evaluate(() => ({
        tag: document.activeElement?.tagName ?? null,
        isBody: document.activeElement === document.body,
      }));
      assert.deepEqual(focusAfterErrorSwitch, { tag: "H1", isBody: false });
      await page.getByRole("button", { name: "Thử lại", exact: true }).click();
      await expect(page.getByText("3 thông báo chưa đọc")).toBeVisible();
      await expect(workspaceStatus).toHaveText(
        "Đã chuyển sang không gian Người thuê.",
      );

      for (const code of [403, 404]) {
        status = code;
        await page.goto("/thong-bao");
        await open.click();
        await expect(noticeStatus).toHaveText("Không thể mở nội dung này");
        await expect(open).toBeVisible();
        await expect(page.getByText(notice, { exact: true })).toBeVisible();
        await expect(page.getByText(noticeBody, { exact: true })).toBeVisible();
        await expect(page).toHaveURL(origin + "/thong-bao");
        assert.deepEqual(markReads, []);
        assert.equal(contractReadAt, null);
      }
      await check(page, profile.name + "-blocked");

      status = 403;
      failNextInbox = true;
      await open.click();
      await expect(page).toHaveURL(origin + "/thong-bao");
      await expect(page.getByRole("alert")).toHaveText(
        "Chưa tải được nội dung. Vui lòng thử lại.",
      );
      await expect(page.getByText(notice, { exact: true })).toBeVisible();
      await expect(page.getByText(noticeBody, { exact: true })).toBeVisible();
      await expect(page.getByText("3 thông báo chưa đọc")).toBeVisible();
      assert.deepEqual(markReads, []);
      assert.equal(contractReadAt, null);
      await page.getByRole("button", { name: "Thử lại", exact: true }).click();
      await expect(page.getByRole("alert")).toHaveCount(0);
      await expect(page.getByText("3 thông báo chưa đọc")).toBeVisible();
      assert.equal(contractReadAt, null);

      failNextInbox = true;
      await openRead.click();
      await expect(page).toHaveURL(origin + "/thong-bao");
      await expect(page.getByRole("alert")).toHaveText(
        "Chưa tải được nội dung. Vui lòng thử lại.",
      );
      await expect(
        page.getByText(readNoticeTitle, { exact: true }),
      ).toBeVisible();
      await expect(
        page.getByText(readNoticeBody, { exact: true }),
      ).toBeVisible();
      await expect(page.getByText("3 thông báo chưa đọc")).toBeVisible();
      assert.deepEqual(markReads, []);
      assert.equal(readNoticeReadAt, storedReadAt);
      await page.getByRole("button", { name: "Thử lại", exact: true }).click();
      await expect(page.getByRole("alert")).toHaveCount(0);
      assert.equal(readNoticeReadAt, storedReadAt);

      attempts = 0;
      status = 200;
      revokeOnOpen = true;
      await open.click();
      await expect(page).toHaveURL(origin + contractPath);
      await expect(contractStatus).toHaveText("Không thể mở nội dung này");
      await expect(heading(title)).toHaveCount(0);
      assert.equal(attempts, 2);
      assert.deepEqual(markReads, []);
      assert.equal(contractReadAt, null);

      // NOTIF-06: transient 500 on second contract check keeps pending notice link; retry marks read once.
      revokeOnOpen = false;
      attempts = 0;
      status = 200;
      failSecondContractOnce = true;
      await page.goBack();
      await open.focus();
      await page.keyboard.press("Enter");
      await expect(page).toHaveURL(origin + contractPath);
      await expect(contractStatus).toHaveText(
        "Chưa tải được nội dung. Vui lòng thử lại.",
      );
      await expect(heading(title)).toHaveCount(0);
      assert.equal(attempts, 2);
      assert.deepEqual(markReads, []);
      assert.equal(contractReadAt, null);
      await link("Thử lại").click();
      await expect(heading(title)).toBeVisible();
      await expect(page).toHaveTitle("Hợp đồng, Tronee");
      await expect.poll(() => markReads).toEqual([contractNoticeId]);
      assert.equal(attempts, 3);
      assert.equal(approvalReadAt, null);
      await check(page, profile.name + "-contract");

      status = 403;
      await page.reload();
      await expect(contractStatus).toHaveText("Không thể mở nội dung này");
      await expect(heading(title)).toHaveCount(0);
      await link("Về thông báo").click();
      await expect(page.getByText("2 thông báo chưa đọc")).toBeVisible();

      status = 401;
      await open.click();
      await expect(authStatus).toHaveText("Đăng nhập lại để tiếp tục");
      await expect(open).toHaveCount(0);
      assert.ok(reads >= 8);
      console.log(
        "PASS synthetic S17/S40/S12, missing/null legacy, empty/error switch focus, reload retry, NOTIF-06 retry, revoke, sign-out",
        profile.name,
      );
    }
    assert.deepEqual(errors, []);
  } finally {
    await context.close();
  }
}

assert.equal(process.env.GITHUB_ACTIONS, "true");
assert.equal(process.env.TRONEE_RUNNER_ENVIRONMENT, "github-hosted");
assert.equal(process.env.TRONEE_API_PROXY_TARGET, "http://127.0.0.1:5149");
const fixture = await mkdtemp(
  path.join(process.env.RUNNER_TEMP, "router-fixture-"),
);
await mkdir(path.join(process.env.RUNNER_TEMP, "router-shots"));
await build({
  root,
  build: { outDir: fixture },
  plugins: [
    {
      name: "synthetic-entry",
      enforce: "pre",
      load(id) {
        if (id === path.join(root, "src/main.tsx")) return entry;
      },
    },
  ],
});
const browser = await chromium.launch({
  channel: "chrome",
  chromiumSandbox: true,
});
try {
  console.log("Sandboxed Chrome", browser.version());
  for (const synthetic of [false, true]) {
    const port = synthetic ? 4175 : 4174;
    const server = await preview({
      root,
      build: { outDir: synthetic ? fixture : "dist" },
      preview: { host, port, strictPort: true },
    });
    try {
      for (const profile of [
        {
          name: "desktop",
          viewport: { width: 1366, height: 850 },
          touch: false,
        },
        {
          name: "mobile-web",
          viewport: { width: 320, height: 740 },
          touch: true,
        },
      ])
        await journey(
          browser,
          profile,
          "http://" + host + ":" + port,
          synthetic,
        );
    } finally {
      await server.close();
    }
  }
} finally {
  await browser.close();
}
