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
const contractPath = "/hop-dong/" + contractId;
const title = "Hợp đồng thuê phòng 302";
const notice = "Đã cập nhật hợp đồng thuê phòng 302";
const host = "127.0.0.1";

// Replace only the entry in a second build outside the release directory.
// The actual Web bundle has no test session or runtime switch.
const entry = `
import {createRoot} from 'react-dom/client';
import {App} from './App';
import './styles.css';
const client={
 sessionKey:'test-session', accountId:'test-account', workspace:'tenant',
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
  let reads = 0;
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
      return route.fulfill({
        json: [
          {
            id: "22222222-2222-4222-8222-222222222222",
            title: notice,
            target: { type: "contract", id: contractId },
          },
        ],
      });
    }
    if (synthetic && url.pathname === "/fixture/contracts/" + contractId) {
      attempts++;
      const code = revokeOnOpen && attempts === 2 ? 403 : status;
      return route.fulfill({
        status: code,
        json:
          code === 200
            ? { kind: "authorized", contractId, workspace: "tenant", title }
            : {},
      });
    }
    if (url.pathname.startsWith("/fixture/"))
      errors.push("unexpected fixture request");
    return route.continue();
  });
  const heading = (name) => page.getByRole("heading", { name, exact: true });
  const link = (name) => page.getByRole("link", { name, exact: true });
  const open = page.getByRole("button", { name: notice, exact: true });
  try {
    if (!synthetic) {
      await page.goto("/");
      await expect(heading("Tronee")).toBeVisible();
      const live = page.waitForResponse(origin + "/health/live");
      await page.getByRole("button", { name: "Kiểm tra kết nối" }).focus();
      await page.keyboard.press("Enter");
      assert.equal((await live).status(), 200);
      await expect(page.getByRole("status")).toHaveText("API đang hoạt động.");
      await check(page, profile.name + "-home");
      await link("Thông báo").click();
      await expect(page).toHaveURL(origin + "/thong-bao");
      await expect(page.getByRole("main")).toBeFocused();
      await expect(
        page.getByText("Bạn cần đăng nhập để xem nội dung này."),
      ).toBeVisible();
      await page.goto(contractPath);
      await expect(
        page.getByText("Bạn cần đăng nhập để xem nội dung này."),
      ).toBeVisible();
      await expect(heading(title)).toHaveCount(0);
      await page.goto("/khong-ton-tai");
      await expect(heading("Không tìm thấy trang")).toBeVisible();
      await link("Về trang chủ").click();
      await expect(heading("Tronee")).toBeVisible();
      console.log("PASS release bundle, live API, guest, 404", profile.name);
    } else {
      for (const code of [403, 404]) {
        status = code;
        await page.goto("/thong-bao");
        await open.click();
        await expect(page.getByRole("status")).toHaveText(
          "Không thể mở nội dung này",
        );
        await expect(open).toBeVisible();
        await expect(page).toHaveURL(origin + "/thong-bao");
      }
      await check(page, profile.name + "-blocked");
      attempts = 0;
      status = 200;
      revokeOnOpen = true;
      await open.click();
      await expect(page).toHaveURL(origin + contractPath);
      await expect(page.getByRole("status")).toHaveText(
        "Không thể mở nội dung này",
      );
      await expect(heading(title)).toHaveCount(0);
      assert.equal(attempts, 2);
      revokeOnOpen = false;
      await page.goBack();
      await open.focus();
      await page.keyboard.press("Enter");
      await expect(heading(title)).toBeVisible();
      assert.equal(attempts, 4);
      await check(page, profile.name + "-contract");
      status = 403;
      await page.reload();
      await expect(page.getByRole("status")).toHaveText(
        "Không thể mở nội dung này",
      );
      await expect(heading(title)).toHaveCount(0);
      await link("Về thông báo").click();
      status = 401;
      await open.click();
      await expect(page.getByRole("status")).toHaveText(
        "Đăng nhập lại để tiếp tục",
      );
      await expect(open).toHaveCount(0);
      assert.ok(reads >= 6);
      console.log(
        "PASS synthetic S17/S40/S12, revoke, Back, reload, sign-out",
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
