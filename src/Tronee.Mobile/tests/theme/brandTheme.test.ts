import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import {
  mkdirSync,
  mkdtempSync,
  readdirSync,
  readFileSync,
  rmSync,
  statSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

import {
  darkTheme,
  lightTheme,
  resolveTroneeTheme,
  type TroneeTheme,
} from "../../src/theme/theme.ts";
import {
  brandColors,
  fontTokens,
  mobileTypeScale,
  radiusTokens,
  spaceTokens,
  touchTargetTokens,
  typeScale,
} from "../../src/theme/tokens.ts";

const mobileRoot = path.resolve(
  path.dirname(fileURLToPath(import.meta.url)),
  "../..",
);

const scannerSelfRelativePath = "tests/theme/brandTheme.test.ts";

// Strict repo-wide §7.4 rule (TL 2026-12-21, shared across CI #36, Web #29, and Mobile #31):
// pure pattern list with no parser/context simulation or legacy exceptions.
// Bans direct code points (U+00B7, U+2022, U+2027, U+2219, U+22C5, U+30FB),
// backslash escapes (\[xu]?\{?0*<hex> and \N{...}), and HTML/XML character references
// (numeric dec/hex including Windows-1252 149/0x95 -> U+2022, and named &middot/&centerdot/&sdot/&bull)
// at any position across all text files in src/Tronee.Mobile.
// Only exception: the scanner's own source/test file.
// Visual list bullets must use list components (ul/ol/li, list-style) or styled View markers,
// never text characters or CSS content "\2022".
const forbiddenBrand74CodePoints = [
  0x00b7, // middle dot
  0x2022, // bullet
  0x2027, // hyphenation point
  0x2219, // bullet operator
  0x22c5, // dot operator
  0x30fb, // katakana middle dot
] as const;

const directCodePointsClass = forbiddenBrand74CodePoints
  .map((cp) => String.fromCodePoint(cp))
  .join("");

const strictBrand74Pattern = new RegExp(
  [
    `[${directCodePointsClass}]`,
    String.raw`\\[xu]?\{?0*(?:b7|2022|2027|2219|22c5|30fb)`,
    String.raw`\\N\{(?:MIDDLE DOT|BULLET|HYPHENATION POINT|BULLET OPERATOR|DOT OPERATOR|KATAKANA MIDDLE DOT)\}`,
    `&#0*(?:183|149|8226|8231|8729|8901|12539)`,
    `&#x0*(?:b7|95|2022|2027|2219|22c5|30fb)`,
    `&(?:middot|centerdot|sdot|bull)`,
  ].join("|"),
  "i",
);

const ignoredDirectoryNames = new Set([
  "node_modules",
  ".expo",
  "dist",
  "android",
  "ios",
  "build",
  "coverage",
  ".git",
  ".metro-cache",
]);

const ignoredGeneratedFileNames = new Set(["package-lock.json"]);

const binaryExtensions = new Set([
  ".png",
  ".ico",
  ".jpg",
  ".jpeg",
  ".webp",
  ".gif",
  ".bmp",
  ".ttf",
  ".otf",
  ".woff",
  ".woff2",
  ".pdf",
  ".zip",
  ".gz",
  ".jar",
  ".keystore",
  ".jks",
]);

function collectJsonStrings(value: unknown, output: string[] = []): string[] {
  if (typeof value === "string") {
    output.push(value);
  } else if (Array.isArray(value)) {
    for (const item of value) {
      collectJsonStrings(item, output);
    }
  } else if (value !== null && typeof value === "object") {
    for (const [key, nested] of Object.entries(value)) {
      output.push(key);
      collectJsonStrings(nested, output);
    }
  }
  return output;
}

function findBrand74Violation(
  content: string,
  kind: "source" | "json" | "plain" = "plain",
): string | null {
  const rawMatch = content.match(strictBrand74Pattern);
  if (rawMatch !== null) {
    return rawMatch[0];
  }

  if (kind === "json") {
    const parsed: unknown = JSON.parse(content);
    for (const text of collectJsonStrings(parsed)) {
      const decodedMatch = text.match(strictBrand74Pattern);
      if (decodedMatch !== null) {
        return decodedMatch[0];
      }
    }
  }

  return null;
}

function collectMobileTextFiles(
  rootDir: string,
  excludeScannerSelf = true,
): string[] {
  const files: string[] = [];

  function walk(currentDir: string): void {
    const entries = readdirSync(currentDir, { withFileTypes: true });
    for (const entry of entries) {
      const fullPath = path.join(currentDir, entry.name);
      if (entry.isDirectory()) {
        if (!ignoredDirectoryNames.has(entry.name)) {
          walk(fullPath);
        }
      } else if (entry.isFile()) {
        if (ignoredGeneratedFileNames.has(entry.name)) {
          continue;
        }
        const rel = path.relative(rootDir, fullPath).replaceAll(path.sep, "/");
        if (excludeScannerSelf && rel === scannerSelfRelativePath) {
          continue;
        }
        const ext = path.extname(entry.name).toLowerCase();
        if (binaryExtensions.has(ext)) {
          continue;
        }
        const raw = readFileSync(fullPath);
        if (raw.includes(0)) {
          continue;
        }
        files.push(fullPath);
      }
    }
  }

  walk(rootDir);
  return files.sort();
}

function scanDirectoryForBrand74(
  rootDir: string,
  excludeScannerSelf = true,
): { relativePath: string; violation: string }[] {
  const violations: { relativePath: string; violation: string }[] = [];
  for (const filePath of collectMobileTextFiles(rootDir, excludeScannerSelf)) {
    const content = readFileSync(filePath, "utf8");
    const kind = filePath.endsWith(".json") ? "json" : "source";
    const violation = findBrand74Violation(content, kind);
    if (violation !== null) {
      violations.push({
        relativePath: path
          .relative(rootDir, filePath)
          .replaceAll(path.sep, "/"),
        violation,
      });
    }
  }
  return violations;
}

function parseHexChannel(hex: string, offset: number): number {
  const value = Number.parseInt(hex.slice(offset, offset + 2), 16);
  const normalized = value / 255;
  return normalized <= 0.04045
    ? normalized / 12.92
    : ((normalized + 0.055) / 1.055) ** 2.4;
}

function relativeLuminance(hex: string): number {
  assert.match(hex, /^#[0-9A-Fa-f]{6}$/, `Invalid hex color: ${hex}`);
  const r = parseHexChannel(hex, 1);
  const g = parseHexChannel(hex, 3);
  const b = parseHexChannel(hex, 5);
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrastRatio(foreground: string, background: string): number {
  const l1 = relativeLuminance(foreground);
  const l2 = relativeLuminance(background);
  const lighter = Math.max(l1, l2);
  const darker = Math.min(l1, l2);
  return (lighter + 0.05) / (darker + 0.05);
}

function readPngDimensions(buffer: Buffer): { width: number; height: number } {
  const pngSignature = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);
  assert.ok(buffer.subarray(0, 8).equals(pngSignature), "Expected valid PNG");
  return {
    width: buffer.readUInt32BE(16),
    height: buffer.readUInt32BE(20),
  };
}

test("brand tokens match the PO D57-157 brand package", () => {
  assert.deepEqual(brandColors, {
    gold: "#D9B46A",
    goldDark: "#9C7A3C",
    goldText: "#7D5F26",
    goldPressed: "#CFA65A",
    ink: "#2B2416",
    cream: "#FAF6EC",
    surface: "#F1EEE6",
    border: "#E8E1D2",
    muted: "#5C5040",
    white: "#FFFFFF",
    darkCard: "#3A3120",
    darkMuted: "#CFC4AE",
    darkBorder: "#4A3F2B",
  });

  assert.equal(fontTokens.family, "Be Vietnam Pro");
  assert.equal(
    fontTokens.fallback,
    "system-ui, -apple-system, Segoe UI, Roboto, Arial, sans-serif",
  );
  assert.deepEqual(fontTokens.weights, {
    regular: "400",
    medium: "500",
    semibold: "600",
    bold: "700",
  });

  assert.deepEqual(typeScale, {
    display: { size: 48, lineHeight: 56, weight: "700" },
    h1: { size: 36, lineHeight: 44, weight: "700" },
    h2: { size: 28, lineHeight: 36, weight: "700" },
    h3: { size: 20, lineHeight: 28, weight: "600" },
    body: { size: 16, lineHeight: 24, weight: "400" },
    small: { size: 14, lineHeight: 20, weight: "500" },
    caption: { size: 13, lineHeight: 18, weight: "500" },
  });

  assert.deepEqual(mobileTypeScale, {
    display: { size: 36, lineHeight: 44, weight: "700" },
    h1: { size: 28, lineHeight: 36, weight: "700" },
    h2: { size: 28, lineHeight: 36, weight: "700" },
    h3: { size: 20, lineHeight: 28, weight: "600" },
    body: { size: 16, lineHeight: 24, weight: "400" },
    small: { size: 14, lineHeight: 20, weight: "500" },
    caption: { size: 13, lineHeight: 18, weight: "500" },
  });

  for (const [level, style] of Object.entries(mobileTypeScale)) {
    assert.ok(
      style.size >= 13,
      `Mobile type level ${level} must not be smaller than 13px`,
    );
    assert.ok(
      style.lineHeight > style.size,
      `Mobile type level ${level} must keep lineHeight above fontSize`,
    );
  }

  assert.deepEqual(radiusTokens, { sm: 8, md: 12, lg: 20, pill: 999 });
  assert.deepEqual(spaceTokens, [4, 8, 12, 16, 24, 32, 48, 64]);
  assert.ok(touchTargetTokens.minHeight >= 44);
  assert.ok(touchTargetTokens.minWidth >= 44);
  assert.ok(touchTargetTokens.androidMinHeight >= 48);
  assert.ok(touchTargetTokens.androidMinWidth >= 48);
  assert.equal(touchTargetTokens.focusRingWidth, 3);
  assert.equal(touchTargetTokens.focusRingOffset, 2);
});

test("resolveTroneeTheme selects light and dark themes from system color scheme", () => {
  assert.equal(resolveTroneeTheme("light"), lightTheme);
  assert.equal(resolveTroneeTheme("dark"), darkTheme);
  assert.equal(resolveTroneeTheme(null), lightTheme);
  assert.equal(resolveTroneeTheme(undefined), lightTheme);
  assert.equal(resolveTroneeTheme("unspecified"), lightTheme);

  assert.equal(lightTheme.colorScheme, "light");
  assert.equal(lightTheme.statusBarStyle, "dark-content");
  assert.equal(lightTheme.colors.background, "#FAF6EC");
  assert.equal(lightTheme.colors.card, "#FFFFFF");
  assert.equal(lightTheme.colors.text, "#2B2416");
  assert.equal(lightTheme.colors.textMuted, "#5C5040");
  assert.equal(lightTheme.colors.link, "#7D5F26");
  assert.equal(lightTheme.colors.border, "#E8E1D2");
  assert.equal(lightTheme.colors.primary, "#D9B46A");
  assert.equal(lightTheme.colors.primaryPressed, "#CFA65A");
  assert.equal(lightTheme.colors.onPrimary, "#2B2416");
  assert.equal(lightTheme.colors.focus, "#9C7A3C");

  assert.equal(darkTheme.colorScheme, "dark");
  assert.equal(darkTheme.statusBarStyle, "light-content");
  assert.equal(darkTheme.colors.background, "#2B2416");
  assert.equal(darkTheme.colors.card, "#3A3120");
  assert.equal(darkTheme.colors.text, "#FAF6EC");
  assert.equal(darkTheme.colors.textMuted, "#CFC4AE");
  assert.equal(darkTheme.colors.link, "#D9B46A");
  assert.equal(darkTheme.colors.border, "#4A3F2B");
  assert.equal(darkTheme.colors.primary, "#D9B46A");
  assert.equal(darkTheme.colors.primaryPressed, "#CFA65A");
  assert.equal(darkTheme.colors.onPrimary, "#2B2416");
  assert.equal(darkTheme.colors.focus, "#D9B46A");
});

test("focus ring colors match PO web/tokens.css in both light (line 28) and dark (line 56) themes", () => {
  assert.equal(lightTheme.colors.focus, "#9C7A3C");
  assert.equal(lightTheme.colors.focus, brandColors.goldDark);
  assert.equal(darkTheme.colors.focus, "#D9B46A");
  assert.equal(darkTheme.colors.focus, brandColors.gold);
});

test("all text and UI color pairs satisfy WCAG 2.2 AA in light and dark themes", () => {
  const themes: TroneeTheme[] = [lightTheme, darkTheme];

  for (const theme of themes) {
    const { colors, colorScheme } = theme;
    const surfaces = [
      ["background", colors.background],
      ["surface", colors.surface],
      ["card", colors.card],
    ] as const;

    for (const [surfaceName, bg] of surfaces) {
      for (const [role, fg] of [
        ["text", colors.text],
        ["textMuted", colors.textMuted],
        ["link", colors.link],
      ] as const) {
        const ratio = contrastRatio(fg, bg);
        assert.ok(
          ratio >= 4.5,
          `${colorScheme} ${role} (${fg}) on ${surfaceName} (${bg}) ratio ${ratio.toFixed(2)} < 4.5`,
        );
      }

      for (const [role, fg] of [
        ["focus", colors.focus],
        ["secondaryBorder", colors.secondaryBorder],
      ] as const) {
        const ratio = contrastRatio(fg, bg);
        assert.ok(
          ratio >= 3.0,
          `${colorScheme} ${role} (${fg}) on ${surfaceName} (${bg}) ratio ${ratio.toFixed(2)} < 3.0`,
        );
      }
    }

    for (const [buttonBgName, bg] of [
      ["primary", colors.primary],
      ["primaryPressed", colors.primaryPressed],
    ] as const) {
      const ratio = contrastRatio(colors.onPrimary, bg);
      assert.ok(
        ratio >= 4.5,
        `${colorScheme} onPrimary (${colors.onPrimary}) on ${buttonBgName} (${bg}) ratio ${ratio.toFixed(2)} < 4.5`,
      );
    }
  }

  // Brand §3.3 guardrail: honey gold must never be used as text on cream.
  assert.ok(contrastRatio(brandColors.gold, brandColors.cream) < 4.5);
  assert.notEqual(lightTheme.colors.text, brandColors.gold);
  assert.notEqual(lightTheme.colors.textMuted, brandColors.gold);
  assert.notEqual(lightTheme.colors.link, brandColors.gold);
});

test("mobile brand assets are byte-identical to the PO brand package", () => {
  const expectedAssets = [
    {
      relativePath: "assets/icon.png",
      width: 1024,
      height: 1024,
      sha256:
        "fb9588c22c024b0057d42dbc5b202f94adf503ee732ac488f49ea3eb11561c9c",
    },
    {
      relativePath: "assets/adaptive-icon.png",
      width: 512,
      height: 512,
      sha256:
        "da04b3d4075527ded204c428a901e1d27fb7a33dece6ee45f6846bafa3a8334e",
    },
    {
      relativePath: "assets/splash-icon.png",
      width: 512,
      height: 512,
      sha256:
        "a14f76ba41d122263acfa97de58c8611b08e7119e4d0f643333d92b52191ccbf",
    },
  ] as const;

  for (const asset of expectedAssets) {
    const filePath = path.join(mobileRoot, asset.relativePath);
    assert.ok(
      statSync(filePath).isFile(),
      `Missing asset ${asset.relativePath}`,
    );
    const content = readFileSync(filePath);
    const digest = createHash("sha256").update(content).digest("hex");
    assert.equal(
      digest,
      asset.sha256,
      `SHA-256 mismatch for ${asset.relativePath}`,
    );
    assert.deepEqual(readPngDimensions(content), {
      width: asset.width,
      height: asset.height,
    });
  }
});

test("strict §7.4 shared test table flags all forbidden code points, backslash escapes, and HTML/XML references", () => {
  const bs = String.fromCodePoint(92);
  const bullet = String.fromCodePoint(0x2022);
  const threeLineNestedText = [
    "<Text>",
    "  <Text>Phòng </Text>",
    `  <Text>${bullet}</Text>`,
    "  <Text> Giá</Text>",
    "</Text>",
  ].join("\n");

  const forbiddenCases: { name: string; input: string; kind?: "json" }[] = [
    // 1. Direct code points
    ...forbiddenBrand74CodePoints.map((cp) => ({
      name: `direct U+${cp.toString(16).toUpperCase().padStart(4, "0")}`,
      input: `Phòng 302 ${String.fromCodePoint(cp)} 3.450.000 ₫`,
    })),
    // 2. Backslash escapes: JS/TS, YAML, C#, CSS, Unicode \N{...}
    { name: "JS/TS \\xB7", input: `const s = "Phòng ${bs}xB7 Giá";` },
    { name: "JS/TS \\u00B7", input: `const s = "Phòng ${bs}u00B7 Giá";` },
    { name: "JS/TS \\u{b7}", input: `const s = "Phòng ${bs}u{b7} Giá";` },
    {
      name: "YAML quoted \\U000000B7",
      input: `title: "Tronee ${bs}U000000B7 Quản lý trọ"`,
    },
    {
      name: "C# string \\U000000B7",
      input: `var title = "Tronee ${bs}U000000B7 Quản lý trọ";`,
    },
    { name: "CSS escape \\b7", input: `.sep::before { content: "${bs}b7"; }` },
    {
      name: 'CSS content "\\2022"',
      input: `.item::before { content: "${bs}2022"; }`,
    },
    { name: "\\u2027", input: `const s = "${bs}u2027";` },
    { name: "\\u2219", input: `const s = "${bs}u2219";` },
    { name: "\\u22c5", input: `const s = "${bs}u22c5";` },
    { name: "\\u30fb", input: `const s = "${bs}u30fb";` },
    {
      name: "\\N{MIDDLE DOT}",
      input: `label = "${bs}N{MIDDLE DOT}"`,
    },
    {
      name: "\\N{BULLET}",
      input: `label = "${bs}N{BULLET}"`,
    },
    {
      name: "\\N{HYPHENATION POINT}",
      input: `label = "${bs}N{HYPHENATION POINT}"`,
    },
    {
      name: "\\N{BULLET OPERATOR}",
      input: `label = "${bs}N{BULLET OPERATOR}"`,
    },
    {
      name: "\\N{DOT OPERATOR}",
      input: `label = "${bs}N{DOT OPERATOR}"`,
    },
    {
      name: "\\N{KATAKANA MIDDLE DOT}",
      input: `label = "${bs}N{KATAKANA MIDDLE DOT}"`,
    },
    // 3. HTML/XML numeric (dec & hex, including Windows-1252 149 / 0x95) and named references
    { name: "&#183;", input: "Phòng &#183; Giá" },
    { name: "&#149", input: "Phòng &#149 Giá" },
    { name: "&#0149;", input: "Phòng &#0149; Giá" },
    { name: "&#x95", input: "Phòng &#x95 Giá" },
    { name: "&#X0095;", input: "Phòng &#X0095; Giá" },
    { name: "&#8226 without semicolon", input: "Phòng &#8226 Giá" },
    { name: "&#8231", input: "Phòng &#8231 Giá" },
    { name: "&#8729", input: "Phòng &#8729 Giá" },
    { name: "&#8901", input: "Phòng &#8901 Giá" },
    { name: "&#12539", input: "Phòng &#12539 Giá" },
    { name: "&#xB7", input: "Phòng &#xB7 Giá" },
    { name: "&#x2022", input: "Phòng &#x2022 Giá" },
    { name: "&#x2027", input: "Phòng &#x2027 Giá" },
    { name: "&#x2219", input: "Phòng &#x2219 Giá" },
    { name: "&#x22c5", input: "Phòng &#x22c5 Giá" },
    { name: "&#x30fb", input: "Phòng &#x30fb Giá" },
    { name: "&middot without semicolon", input: "Phòng &middot Giá" },
    { name: "&centerdot;", input: "Phòng &centerdot; Giá" },
    { name: "&CenterDot;", input: "Phòng &CenterDot; Giá" },
    { name: "&sdot;", input: "Phòng &sdot; Giá" },
    { name: "&bull;", input: "Phòng &bull; Giá" },
    { name: "&bullet;", input: "Phòng &bullet; Giá" },
    {
      name: "textarea pseudo-tag &middotx",
      input: '<textarea><b title="&middotx"></textarea>',
    },
    { name: "attribute title=&middotx", input: '<b title="&middotx">x</b>' },
    // JSX & JSON regressions
    { name: "3-line nested Text U+2022", input: threeLineNestedText },
    {
      name: "attribute with '>' + U+2022",
      input: `<Text testID="list > item">  ${bullet} Mục</Text>`,
    },
    {
      name: "conditional branch U+2022",
      input: `{cond && <Text>${bullet} Giá</Text>}`,
    },
    {
      name: "JSON escaped \\u00B7",
      input: `{"name": "Tronee ${bs}u00B7 App"}`,
      kind: "json",
    },
    {
      name: "JSON escaped \\u2022",
      input: `{"item": "  ${bs}u2022 Mục danh sách"}`,
      kind: "json",
    },
  ];

  for (const tc of forbiddenCases) {
    assert.notEqual(
      findBrand74Violation(tc.input, tc.kind ?? "source"),
      null,
      `Expected case "${tc.name}" to be flagged`,
    );
  }

  // Valid clean counterexamples (green).
  const allowedCases: { name: string; input: string; kind?: "json" }[] = [
    {
      name: "HTML ul/li list",
      input: "<ul><li>Mục 1</li><li>Mục 2</li></ul>",
    },
    {
      name: "CSS list-style: disc",
      input: ".terms { list-style: disc; padding-left: 20px; }",
    },
    {
      name: "React Native View/style bullet list",
      input:
        '<View testID="list > item" style={styles.row}><View style={styles.bulletDot} /><Text>Mục danh sách hợp lệ</Text></View>',
    },
    {
      name: "plain Vietnamese copy",
      input:
        'const label = "Phòng 302, 3.450.000 ₫"; const nav = "Hợp đồng / Hóa đơn / Tài sản";',
    },
    {
      name: "clean JSON",
      input: '{"item": "Mục danh sách hợp lệ"}',
      kind: "json",
    },
  ];

  for (const tc of allowedCases) {
    assert.equal(
      findBrand74Violation(tc.input, tc.kind ?? "source"),
      null,
      `Expected clean case "${tc.name}" to pass`,
    );
  }
});

test("fix4 regression: scanner covers index.ts, app.json, and sample data outside src/ while skipping generated directories", () => {
  const realScanned = collectMobileTextFiles(mobileRoot).map((filePath) =>
    path.relative(mobileRoot, filePath).replaceAll(path.sep, "/"),
  );
  assert.ok(
    realScanned.includes("index.ts"),
    "Scan list must include index.ts",
  );
  assert.ok(
    realScanned.includes("app.json"),
    "Scan list must include app.json",
  );
  assert.ok(
    realScanned.includes("src/FoundationScreen.tsx"),
    "Scan list must include src/ files",
  );
  assert.ok(
    !realScanned.includes(scannerSelfRelativePath),
    "Scan list must exclude only the scanner self file",
  );
  assert.ok(
    !realScanned.some(
      (rel) =>
        rel.startsWith("node_modules/") ||
        rel.startsWith(".expo/") ||
        rel.startsWith("dist/"),
    ),
    "Scan list must exclude node_modules, .expo, and dist",
  );
  assert.ok(
    !realScanned.includes("assets/icon.png"),
    "Scan list must exclude binary assets",
  );

  // Exercise full-tree scanning with sample data and seeded violations outside src/ in a temporary directory.
  const tempRoot = mkdtempSync(path.join(tmpdir(), "tronee-brand74-"));
  try {
    mkdirSync(path.join(tempRoot, "src"), { recursive: true });
    mkdirSync(path.join(tempRoot, "fixtures"), { recursive: true });
    mkdirSync(path.join(tempRoot, "node_modules/pkg"), { recursive: true });
    mkdirSync(path.join(tempRoot, ".expo"), { recursive: true });
    mkdirSync(path.join(tempRoot, "dist"), { recursive: true });

    writeFileSync(
      path.join(tempRoot, "index.ts"),
      'export const entry = "Tronee Mobile";\n',
    );
    writeFileSync(
      path.join(tempRoot, "app.json"),
      '{"expo":{"name":"Tronee Development"}}\n',
    );
    writeFileSync(
      path.join(tempRoot, "src/screen.tsx"),
      "export const title = 'Phòng 302, 3.450.000 ₫';\n",
    );
    writeFileSync(
      path.join(tempRoot, "fixtures/sample-data.json"),
      '{"room":"Phòng 302, 3.450.000 ₫"}\n',
    );

    const midDot = String.fromCodePoint(0x00b7);
    writeFileSync(
      path.join(tempRoot, "node_modules/pkg/index.js"),
      `export const ignored = "a ${midDot} b";\n`,
    );
    writeFileSync(
      path.join(tempRoot, ".expo/generated.json"),
      `{"ignored":"a ${midDot} b"}\n`,
    );
    writeFileSync(
      path.join(tempRoot, "dist/bundle.js"),
      `console.log("a ${midDot} b");\n`,
    );

    const tempScanned = collectMobileTextFiles(tempRoot, false).map(
      (filePath) => path.relative(tempRoot, filePath).replaceAll(path.sep, "/"),
    );
    assert.deepEqual(tempScanned, [
      "app.json",
      "fixtures/sample-data.json",
      "index.ts",
      "src/screen.tsx",
    ]);
    assert.deepEqual(scanDirectoryForBrand74(tempRoot, false), []);

    // Seed a forbidden character outside src/ (in index.ts) -> must be reported.
    writeFileSync(
      path.join(tempRoot, "index.ts"),
      `export const title = "Tronee ${midDot} Mobile";\n`,
    );
    const indexViolations = scanDirectoryForBrand74(tempRoot, false);
    assert.equal(indexViolations.length, 1);
    assert.equal(indexViolations[0]?.relativePath, "index.ts");

    // Clean index.ts and seed a forbidden numeric reference in sample data outside src/ -> must be reported.
    writeFileSync(
      path.join(tempRoot, "index.ts"),
      'export const entry = "Tronee Mobile";\n',
    );
    writeFileSync(
      path.join(tempRoot, "fixtures/sample-data.json"),
      '{"room":"Phòng 302 &#149 3.450.000 ₫"}\n',
    );
    const sampleViolations = scanDirectoryForBrand74(tempRoot, false);
    assert.equal(sampleViolations.length, 1);
    assert.equal(
      sampleViolations[0]?.relativePath,
      "fixtures/sample-data.json",
    );
  } finally {
    rmSync(tempRoot, { recursive: true, force: true });
  }
});

test("all text files in src/Tronee.Mobile contain no forbidden §7.4 characters or escapes", () => {
  const violations = scanDirectoryForBrand74(mobileRoot);
  assert.deepEqual(
    violations,
    [],
    `Forbidden brand §7.4 characters found: ${JSON.stringify(violations)}`,
  );
});

test("FoundationScreen adopts the Tronee theme without legacy placeholder colors", () => {
  const screenPath = path.join(mobileRoot, "src/FoundationScreen.tsx");
  const source = readFileSync(screenPath, "utf8");

  assert.match(source, /useTroneeTheme/);
  assert.match(source, /onFocus/);
  assert.match(source, /onBlur/);
  for (const legacyColor of [
    "#F4F6F8",
    "#17202B",
    "#344252",
    "#243A51",
    "#415B73",
  ]) {
    assert.ok(
      !source.includes(legacyColor),
      `FoundationScreen still contains legacy color ${legacyColor}`,
    );
  }
});
