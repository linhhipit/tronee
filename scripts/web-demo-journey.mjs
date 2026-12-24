// Demo journey of the Web release bundle behind Nginx, with the real API, PostgreSQL and object storage:
// an account becomes a landlord and a guest opens the room that this landlord published.
// Use only an isolated database: it creates synthetic accounts and changes them with psql.
//
//   TRONEE_WEB_ORIGIN           http://localhost:PORT of Nginx (the session cookie needs a secure origin)
//   TRONEE_MEDIA_ORIGIN         https origin of the public listing images
//   TRONEE_API_COMMAND          a program that runs Tronee.Api with the arguments that it gets
//   TRONEE_JOURNEY_OUTPUT       an existing directory for the screenshots
//   TRONEE_JOURNEY_DISPOSABLE   1, confirms that the database may be changed
//   TRONEE_JOURNEY_ACCESS       optional, 1 puts a stand-in for Cloudflare Access in front of Nginx
//   TRONEE_JOURNEY_LAST_STEP    optional, the name of the step to stop after
//   TRONEE_JOURNEY_LOCAL_TLS    optional, 1 accepts the test certificate of a local media origin
//   TRONEE_JOURNEY_OUTER_SANDBOX  optional, 1 turns the Chromium sandbox off. Only for a run that is
//                               already inside its own sandbox
//   TRONEE_CHROMIUM_EXECUTABLE  optional, otherwise the installed Chrome
//   PGHOST                      the directory of a Unix socket, or this computer
//   PGDATABASE, PGUSER          and other libpq settings for psql
//
// Before the run: migrate the database, import the administrative units, create the demo contract
// template and start the API with object storage and Kyc:Mode=Simulated. No Admin may exist yet.
//
// A Web bundle without the room screens stops at the step tao-phong. Set the last step to
// quyen-chu-tro there.
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { createHash, createHmac, randomBytes } from "node:crypto";
import http from "node:http";
import { createRequire } from "node:module";
import path from "node:path";

const e2e = createRequire(path.resolve("tests/Tronee.E2E/package.json"));
const { chromium, expect: baseExpect } = e2e("@playwright/test");
const { AxeBuilder } = e2e("@axe-core/playwright");

// One screen can wait for several API calls and an upload.
const expect = baseExpect.configure({ timeout: 15_000 });

const webOrigin = process.env.TRONEE_WEB_ORIGIN;
const mediaOrigin = process.env.TRONEE_MEDIA_ORIGIN;
const apiCommand = process.env.TRONEE_API_COMMAND;
const output = process.env.TRONEE_JOURNEY_OUTPUT;
const lastStep = process.env.TRONEE_JOURNEY_LAST_STEP;
assert.equal(process.env.TRONEE_JOURNEY_DISPOSABLE, "1");
assert.equal(new URL(webOrigin).origin, webOrigin);
assert.equal(new URL(webOrigin).protocol, "http:");
assert.equal(new URL(webOrigin).hostname, "localhost");
assert.equal(new URL(mediaOrigin).origin, mediaOrigin);
assert.equal(new URL(mediaOrigin).protocol, "https:");
// The journey changes accounts with psql, so the database must be on this computer. libpq reads a
// list of hosts from PGHOST, and the other two settings can replace it.
const { PGHOST = "", PGHOSTADDR, PGSERVICE } = process.env;
assert.ok(
  (path.isAbsolute(PGHOST) && !PGHOST.includes(",")) ||
    ["localhost", "127.0.0.1", "::1"].includes(PGHOST),
  "PGHOST must be a Unix socket directory or this computer",
);
assert.ok(!PGHOSTADDR && !PGSERVICE, "Unset PGHOSTADDR and PGSERVICE");
assert.ok(path.isAbsolute(apiCommand));
assert.ok(path.isAbsolute(output));

const password = randomBytes(18).toString("base64url");
const uuid = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/;
const run = randomBytes(4).toString("hex");
const landlordEmail = `landlord-${run}@example.invalid`;
const adminEmail = `admin-${run}@example.invalid`;
const propertyName = `Khu trọ Mẫu ${run}`;
const roomNumber = "101";

function sql(statement) {
  return execFileSync(
    "psql",
    ["-XAtqw", "-v", "ON_ERROR_STOP=1", "-c", statement],
    { encoding: "utf8" },
  ).trim();
}

// The local mail sink never shows a link, and the database holds only the hash of
// its token. So the journey puts the hash of a token that it knows in its place.
function knownVerificationToken(email) {
  const token = randomBytes(32).toString("base64url");
  const hash = createHash("sha256").update(token).digest("hex").toUpperCase();
  assert.equal(
    sql(`UPDATE "AuthUsers" SET "VerificationHash" = '${hash}'
         WHERE "Email" = '${email}' AND "VerifiedAt" IS NULL AND "VerificationHash" IS NOT NULL
         RETURNING 1`),
    "1",
  );
  return token;
}

// RFC 6238 with the settings that the API uses: SHA-1, 30 seconds, six digits.
function totp(base32) {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  const bits = [...base32]
    .map((letter) => alphabet.indexOf(letter).toString(2).padStart(5, "0"))
    .join("");
  const secret = Buffer.from(
    bits.match(/.{8}/g).map((byte) => parseInt(byte, 2)),
  );
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30_000)));
  const hash = createHmac("sha1", secret).update(counter).digest();
  const value = hash.readUInt32BE(hash.at(-1) & 15) & 0x7fffffff;
  return String(value % 1_000_000).padStart(6, "0");
}

const errors = [];

// Development stands behind Cloudflare Access. A request without the cookie of Access never reaches
// Nginx: it gets a redirect to another origin. This stand-in does the same, so a fetch that leaves
// the cookies out fails here as it fails there.
async function startAccess() {
  const cookie = {
    name: "TRONEE_TEST_ACCESS",
    value: randomBytes(18).toString("hex"),
  };
  const login = "https://access.invalid/login";
  const pair = `${cookie.name}=${cookie.value}`;
  const server = http.createServer((request, response) => {
    if (!(request.headers.cookie ?? "").split("; ").includes(pair)) {
      const { pathname } = new URL(request.url, webOrigin);
      // The first request of the journey proves the redirect and has no page.
      if (pathname !== "/access-check")
        errors.push(`no Access cookie: ${request.method} ${pathname}`);
      response.writeHead(302, { location: login }).end();
      return;
    }
    const upstream = http.request(
      webOrigin + request.url,
      { method: request.method, headers: request.headers },
      (answer) => {
        response.writeHead(answer.statusCode, answer.rawHeaders);
        answer.pipe(response);
      },
    );
    upstream.on("error", () => response.destroy());
    response.on("close", () => upstream.destroy());
    request.pipe(upstream);
  });
  await new Promise((resolve) => server.listen(0, "localhost", resolve));
  const address = `http://localhost:${server.address().port}`;
  const refused = await fetch(address + "/access-check", {
    redirect: "manual",
  });
  assert.equal(refused.status, 302);
  assert.equal(refused.headers.get("location"), login);
  return { cookie, address, server };
}

const access =
  process.env.TRONEE_JOURNEY_ACCESS === "1" ? await startAccess() : undefined;
const origin = access?.address ?? webOrigin;

const browser = await chromium.launch({
  ...(process.env.TRONEE_CHROMIUM_EXECUTABLE
    ? { executablePath: process.env.TRONEE_CHROMIUM_EXECUTABLE }
    : { channel: "chrome" }),
  chromiumSandbox: process.env.TRONEE_JOURNEY_OUTER_SANDBOX !== "1",
});

async function newPage() {
  const context = await browser.newContext({
    baseURL: origin,
    locale: "vi-VN",
    viewport: { width: 1366, height: 850 },
    serviceWorkers: "block",
    ignoreHTTPSErrors: process.env.TRONEE_JOURNEY_LOCAL_TLS === "1",
  });
  context.setDefaultTimeout(10_000);
  if (access)
    await context.addCookies([
      {
        ...access.cookie,
        domain: "localhost",
        path: "/",
        httpOnly: true,
        secure: true,
        sameSite: "Lax",
      },
    ]);
  context.on("weberror", (error) => errors.push(String(error.error())));
  context.on("request", (request) => {
    const target = new URL(request.url()).origin;
    // Only listing images may come from another origin.
    if (
      target !== origin &&
      !(target === mediaOrigin && request.resourceType() === "image")
    )
      errors.push("other origin: " + target);
  });
  context.on("response", (response) => {
    if (response.status() >= 500)
      errors.push(`${response.status()} ${new URL(response.url()).pathname}`);
  });
  return context.newPage();
}

// Synthetic pictures. The text on them says that they are samples.
async function picture(text, color) {
  const page = await browser.newPage({
    viewport: { width: 1200, height: 800 },
  });
  await page.setContent(
    `<body style="margin:0;height:100vh;display:grid;place-items:center;font:64px sans-serif;background:${color}">${text}`,
  );
  const buffer = await page.screenshot({ type: "jpeg", quality: 80 });
  await page.close();
  return { name: "mau.jpg", mimeType: "image/jpeg", buffer };
}

const heading = (page, name) =>
  page.getByRole("heading", { name, exact: true, level: 1 });
const button = (page, name) => page.getByRole("button", { name, exact: true });
const mainLink = (page, name) =>
  page.getByRole("main").getByRole("link", { name, exact: true });
const card = (page, name) =>
  page
    .getByRole("main")
    .locator(".prop-card")
    .filter({ has: page.getByRole("heading", { name, exact: true }) });

// Opens a screen by its address. A bundle without the screen gets a clear message.
async function open(page, address, name) {
  await page.goto(address);
  const missing = heading(page, "Không tìm thấy trang");
  await expect(heading(page, name).or(missing)).toBeVisible();
  assert.equal(
    await missing.count(),
    0,
    `This Web bundle has no screen "${name}" at ${address}`,
  );
}

async function imagesLoaded(page, count) {
  const images = page.getByRole("main").locator("img");
  await expect(images).toHaveCount(count);
  for (const image of await images.all()) {
    await image.scrollIntoViewIfNeeded();
    await expect
      .poll(() => image.evaluate((node) => node.complete && node.naturalWidth))
      .toBeGreaterThan(0);
  }
}

const looks = [
  { name: "360-light", width: 360, colorScheme: "light" },
  { name: "360-dark", width: 360, colorScheme: "dark" },
  { name: "1366-light", width: 1366, colorScheme: "light" },
  { name: "1366-dark", width: 1366, colorScheme: "dark" },
];

// Checks one screen in every look without loading it again.
async function look(page, name) {
  // The MFA key must not stay in a file or a log.
  const key = page.locator(".access-secret code");
  const showsKey = (await key.count()) > 0;
  for (const { name: suffix, width, colorScheme } of looks) {
    await page.setViewportSize({ width, height: 850 });
    await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    const label = `demo-${name}-${suffix}`;
    await page.screenshot({
      path: path.join(output, label + ".png"),
      fullPage: true,
      mask: [key],
    });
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
      violations.map(({ id, nodes }) => [
        id,
        showsKey ? nodes[0]?.target : nodes[0]?.html,
      ]),
      [],
      label,
    );
  }
  await page.setViewportSize({ width: 1366, height: 850 });
}

async function register(page, email, name) {
  await open(page, "/dang-ky", "Đăng ký");
  await page.getByLabel("Tên hiển thị").fill(name);
  await page.getByLabel("Địa chỉ email").fill(email);
  await page.getByLabel("Mật khẩu").fill(password);
  await button(page, "Tạo tài khoản").click();
  await expect(heading(page, "Xác minh email")).toBeVisible();
  await page.goto("/xac-minh-email#token=" + knownVerificationToken(email));
  await button(page, "Xác minh email").click();
  await expect(page.getByText("Email đã được xác minh.")).toBeVisible();
}

async function signIn(page, email) {
  await open(page, "/dang-nhap", "Đăng nhập");
  await page.getByLabel("Địa chỉ email").fill(email);
  await page.getByLabel("Mật khẩu").fill(password);
  await button(page, "Đăng nhập").click();
}

// Every step starts from the pages and records that the steps before it left.
let landlord;
let admin;
let guest;
let propertyId;
let roomId;

const propertyStatus = () =>
  sql(`SELECT "Status" FROM "RentalProperties" WHERE "Id" = '${propertyId}'`);

// Reads the review queue as the page does, with the bearer token that the page used last.
function reviewQueue(page) {
  let bearer;
  page.on("request", (request) => {
    bearer = request.headers().authorization ?? bearer;
  });
  return async () => {
    assert.match(bearer ?? "", /^Bearer ./);
    return page.evaluate(async (authorization) => {
      const response = await fetch("/api/admin/property-applications", {
        headers: { authorization },
      });
      return { status: response.status, body: await response.text() };
    }, bearer);
  };
}

const steps = {
  async "dang-ky"() {
    landlord = await newPage();
    await register(landlord, landlordEmail, "Nguyễn Minh Thử");
  },

  async "dang-nhap"() {
    await signIn(landlord, landlordEmail);
    await expect(landlord.getByText("Nguyễn Minh Thử")).toBeVisible();
  },

  // Simulated by the API. The page must say so.
  async kyc() {
    await open(landlord, "/kyc", "Xác minh danh tính (KYC)");
    await expect(landlord.getByText("Mô phỏng", { exact: true })).toBeVisible();
    await button(landlord, "Bắt đầu xác minh mô phỏng").click();
    await expect(
      landlord.getByRole("radio", { name: /^Xác minh đạt/ }),
    ).toBeChecked();
    await look(landlord, "kyc-session");
    await button(landlord, "Hoàn tất kịch bản").click();
    await expect(
      landlord.getByText("Đã xác minh", { exact: true }),
    ).toBeVisible();
    await look(landlord, "kyc-done");
  },

  async "nop-tai-san"() {
    await open(landlord, "/tai-san/nop-ho-so", "Nộp hồ sơ tài sản");
    await landlord
      .getByLabel("Loại tài sản")
      .selectOption({ label: "Khu trọ" });
    await landlord.getByLabel("Tên tài sản").fill(propertyName);
    await landlord
      .getByLabel("Mô tả tài sản")
      .fill("Dữ liệu mẫu cho buổi trình diễn. Không phải tài sản thật.");
    await landlord
      .getByLabel("Tỉnh, thành phố")
      .selectOption({ label: "Thành phố Đà Nẵng" });
    await landlord
      .getByLabel("Xã, phường")
      .selectOption({ label: "Phường Thanh Khê" });
    await landlord.getByLabel("Địa chỉ chi tiết").fill("1 Đường Mẫu");
    await landlord.getByLabel("Vĩ độ").fill("16.0678");
    await landlord.getByLabel("Kinh độ").fill("108.1870");
    await landlord
      .getByLabel("Chọn tệp giấy tờ")
      .setInputFiles(await picture("GIẤY TỜ MẪU, KHÔNG CÓ GIÁ TRỊ", "#eee"));
    await expect(
      landlord
        .getByRole("list", { name: "Giấy tờ đã tải lên cho hồ sơ" })
        .getByRole("listitem"),
    ).toHaveCount(1);
    await look(landlord, "property-form");
    await button(landlord, "Nộp hồ sơ tài sản").click();
    await expect(heading(landlord, propertyName)).toBeVisible();
    propertyId = new URL(landlord.url()).pathname.split("/").at(-1);
    assert.match(propertyId, uuid);
    assert.equal(propertyStatus(), "Pending");
    // The owner reads names, not the codes of the catalogue.
    await expect(landlord.getByRole("main")).toContainText("Phường Thanh Khê");
    await expect(landlord.getByRole("main")).not.toContainText("mã xã");
    await look(landlord, "property-pending");
  },

  // The operator command ends the sessions of the account, so sign-in comes after it.
  async "admin-mfa"() {
    admin = await newPage();
    await register(admin, adminEmail, "Trần Quản Trị Thử");
    execFileSync(
      apiCommand,
      [
        "--create-first-admin",
        "--email",
        adminEmail,
        "--permissions",
        "property-review,landlord-verification",
        "--reason",
        "Demo journey",
      ],
      { stdio: ["ignore", "ignore", "inherit"] },
    );
    const readQueue = reviewQueue(admin);
    await signIn(admin, adminEmail);
    await expect(heading(admin, "Bật xác thực hai lớp")).toBeVisible();
    await open(admin, "/quan-tri/duyet-tai-san", "Duyệt tài sản");
    // No right to review before the second factor, on the page and in the API.
    await expect(mainLink(admin, "Xác thực hai lớp")).toBeVisible();
    await expect(admin.getByText(propertyName)).toHaveCount(0);
    const refused = await readQueue();
    assert.equal(refused.status, 403);
    assert.ok(!refused.body.includes(propertyId));
    await mainLink(admin, "Xác thực hai lớp").click();
    await button(admin, "Tạo khóa thiết lập").click();
    const key = admin.locator(".access-secret code");
    await expect(key).toBeVisible();
    await look(admin, "admin-mfa");
    const secret = (await key.innerText()).replace(/\s/g, "");
    await admin.getByLabel("Mã 6 chữ số").fill(totp(secret));
    await button(admin, "Bật xác thực").click();
    await expect(heading(admin, "Duyệt tài sản")).toBeVisible();
    await expect(mainLink(admin, propertyName)).toBeVisible();
    // The same call works now, so the refusal came from the missing factor.
    const queue = await readQueue();
    assert.equal(queue.status, 200);
    assert.ok(queue.body.includes(propertyId));
    await look(admin, "admin-queue");
  },

  async "admin-duyet"() {
    await open(admin, "/quan-tri/duyet-tai-san", "Duyệt tài sản");
    await mainLink(admin, propertyName).click();
    await expect(heading(admin, propertyName)).toBeVisible();
    await admin.getByRole("button", { name: /^Xem Giấy chứng nhận/ }).click();
    await imagesLoaded(admin, 1);
    await admin.getByRole("radio", { name: /^Duyệt/ }).check();
    await admin
      .getByLabel("Tôi đã đối chiếu quyền cho thuê trong giấy tờ")
      .check();
    await admin.getByLabel("Lý do").fill("Hồ sơ mẫu đủ giấy tờ.");
    await look(admin, "admin-decision");
    await button(admin, "Duyệt hồ sơ").click();
    await expect(
      admin.getByText("Đã duyệt hồ sơ và cấp quyền Chủ trọ.", { exact: false }),
    ).toBeVisible();
    assert.equal(propertyStatus(), "Hidden");
    await look(admin, "admin-approved");
  },

  // AUTH-04: the landlord's open session gets the new right without a new sign-in.
  async "quyen-chu-tro"() {
    await mainLink(landlord, "Về danh sách tài sản").click();
    await mainLink(landlord, "Mở chi tiết hồ sơ").click();
    await button(landlord, "Cập nhật quyền Chủ trọ").click();
    await expect(
      landlord.getByRole("heading", { name: "Công khai tài sản" }),
    ).toBeVisible();
    await look(landlord, "property-approved");
  },

  async "tao-phong"() {
    await open(landlord, "/tai-san/" + propertyId, propertyName);
    await mainLink(landlord, "Tạo phòng mới").click();
    await expect(heading(landlord, "Tạo phòng mới")).toBeVisible();
    await landlord.getByLabel("Số phòng").fill(roomNumber);
    await landlord.getByLabel("Tầng").fill("1");
    await landlord.getByLabel("Diện tích (m²)").fill("22.5");
    await landlord.getByLabel("Số người ở tối đa").fill("3");
    await landlord.getByLabel("Giá thuê tháng").fill("2500000");
    await button(landlord, "Tạo phòng nháp").click();
    await expect(
      heading(landlord, "Quản lý phòng " + roomNumber),
    ).toBeVisible();
    roomId = new URL(landlord.url()).pathname.split("/").at(-1);
    assert.match(roomId, uuid);
    await look(landlord, "room-draft");
  },

  async "them-anh"() {
    await open(landlord, "/tai-san/" + propertyId, propertyName);
    const gallery = card(landlord, "Thư viện ảnh tài sản");
    await gallery
      .getByLabel("Thêm ảnh tài sản")
      .setInputFiles(await picture("ẢNH MẪU KHU TRỌ", "#cfe3d4"));
    await expect(gallery.getByText("Ảnh bìa", { exact: true })).toBeVisible();
    await imagesLoaded(landlord, 1);

    await open(
      landlord,
      `/tai-san/${propertyId}/phong/${roomId}`,
      "Quản lý phòng " + roomNumber,
    );
    const roomGallery = card(landlord, "Ảnh phòng và ảnh bìa");
    for (const count of [1, 2]) {
      await roomGallery
        .getByLabel("Thêm ảnh phòng")
        .setInputFiles(await picture(`ẢNH MẪU PHÒNG ${count}`, "#d8dff0"));
      await imagesLoaded(landlord, count);
    }
    await expect(roomGallery.getByText("Ảnh bìa", { exact: true })).toHaveCount(
      1,
    );
    await look(landlord, "room-images");
  },

  async "cong-khai"() {
    await open(landlord, "/tai-san/" + propertyId, propertyName);
    const policy = card(landlord, "Chính sách cho thuê");
    await policy.getByLabel("Thời hạn thuê tối thiểu").fill("6");
    await policy.getByLabel("Ngày thanh toán").fill("5");
    await policy
      .getByLabel("Mẫu hợp đồng")
      .selectOption({ label: "Mẫu trình diễn, không có giá trị pháp lý" });
    await policy.getByLabel("Số tháng đặt cọc").fill("1");
    await policy.getByLabel("Nội quy tài sản").fill("Giữ yên lặng sau 22 giờ.");
    await button(policy, "Lưu chính sách cho thuê").click();
    await expect(policy.getByText("Đã lưu chính sách cho thuê.")).toBeVisible();
    await button(landlord, "Công khai tài sản").click();
    await expect(
      landlord.getByText("Tài sản đã được công khai."),
    ).toBeVisible();
    assert.equal(propertyStatus(), "Published");
    await look(landlord, "property-published");

    await mainLink(landlord, "Phòng " + roomNumber).click();
    await button(landlord, "Công khai phòng").click();
    await expect(landlord.getByText("Phòng đã được công khai.")).toBeVisible();
    await look(landlord, "room-published");
  },

  // A visitor without an account, in a browser of their own.
  async "khach-xem"() {
    guest = await newPage();
    await guest.goto("/");
    await button(guest, "Kiểm tra kết nối").click();
    await expect(guest.getByText("API đang hoạt động.")).toBeVisible();
    await open(guest, "/tin-dang/" + propertyId, propertyName);
    await imagesLoaded(guest, 2);
    await look(guest, "guest-property");
    await mainLink(guest, "Xem phòng " + roomNumber).click();
    await expect(heading(guest, "Phòng " + roomNumber)).toBeVisible();
    await expect(guest.getByRole("main")).toContainText(/2\.500\.000/);
    await expect(guest.getByRole("main")).toContainText(
      "Giữ yên lặng sau 22 giờ.",
    );
    await expect(guest.getByRole("main")).toContainText(
      "Chưa thể gửi yêu cầu thuê hoặc đặt cọc trên Web.",
    );
    await guest.reload();
    await expect(heading(guest, "Phòng " + roomNumber)).toBeVisible();
    await look(guest, "guest-room");
    const cookies = await guest.context().cookies();
    assert.deepEqual(
      cookies
        .map(({ name }) => name)
        .filter((name) => name !== access?.cookie.name),
      [],
    );
  },

  // A hidden property hides its published room. The landlord reads why.
  async "an-roi-cong-khai-lai"() {
    const roomAddress = `/tin-dang/${propertyId}/phong/${roomId}`;
    await open(landlord, "/tai-san/" + propertyId, propertyName);
    await button(landlord, "Gỡ công khai tài sản").click();
    await expect(
      landlord.getByText("Tài sản đã được gỡ công khai (chuyển sang ẩn)."),
    ).toBeVisible();
    assert.equal(propertyStatus(), "Hidden");

    await guest.goto(roomAddress);
    await expect(heading(guest, "Không tìm thấy phòng")).toBeVisible();
    await expect(guest.getByRole("main")).not.toContainText(/2\.500\.000/);
    await look(guest, "guest-room-hidden");

    await mainLink(landlord, "Phòng " + roomNumber).click();
    await expect(
      heading(landlord, "Quản lý phòng " + roomNumber),
    ).toBeVisible();
    await expect(
      landlord.getByText(/nên chưa ai ngoài bạn xem được phòng này/),
    ).toBeVisible();
    await expect(mainLink(landlord, "Xem trang phòng công khai")).toHaveCount(
      0,
    );
    await look(landlord, "room-property-hidden");

    await mainLink(landlord, "Về chi tiết tài sản").click();
    await button(landlord, "Công khai tài sản").click();
    await expect(
      landlord.getByText("Tài sản đã được công khai."),
    ).toBeVisible();
    assert.equal(propertyStatus(), "Published");
    await open(guest, roomAddress, "Phòng " + roomNumber);
    await expect(guest.getByRole("main")).toContainText(/2\.500\.000/);
  },
};

assert.ok(!lastStep || lastStep in steps, "Unknown step " + lastStep);
let current;
try {
  console.log("Chromium", browser.version());
  if (access) console.log("Behind the stand-in for Cloudflare Access");
  for (const [name, step] of Object.entries(steps)) {
    current = name;
    const start = Date.now();
    await step();
    assert.deepEqual(errors, []);
    console.log(`PASS ${name} ${Date.now() - start} ms`);
    if (name === lastStep) break;
  }
  console.log(lastStep ? `PASS up to ${lastStep}` : "PASS all steps");
} catch (error) {
  console.error(`FAIL ${current}`, errors);
  throw error;
} finally {
  await browser.close();
  access?.server.close();
}
