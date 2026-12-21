import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readdirSync, readFileSync, statSync } from "node:fs";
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

// Repo rule (stricter than brand guide §7.4, shared across Web #29 and Mobile #31):
// ban U+2022 alongside U+00B7, U+2027, U+2219, U+22C5, and U+30FB in every position
// and escape form across src/Tronee.Mobile/src, app.json, and sample data.
// Render visual list bullets with list components or styled View markers instead of
// embedding bullet characters in text.
const forbiddenBrand74CodePoints = [
  0x00b7, // middle dot
  0x2022, // bullet (banned in all forms by repo rule)
  0x2027, // hyphenation point
  0x2219, // bullet operator
  0x22c5, // dot operator
  0x30fb, // katakana middle dot
] as const;

function buildCodePointMatchParts(codePoint: number): string[] {
  const hexUpper = codePoint.toString(16).toUpperCase();
  const hex4 = hexUpper.padStart(4, "0");
  const hexTrimmed = hexUpper.replace(/^0+/, "");
  const dec = codePoint.toString(10);
  const parts = [
    String.fromCodePoint(codePoint),
    `\\\\u${hex4}`,
    `\\\\u\\{0*${hexTrimmed}\\}`,
    `\\\\0*${hex4}(?![0-9a-f])`,
    `&#0*${dec};`,
    `&#x0*${hexTrimmed};`,
  ];
  if (codePoint < 0x100) {
    const hex2 = hexUpper.padStart(2, "0");
    parts.push(`\\\\x${hex2}`);
  }
  return parts;
}

const forbiddenBrand74Pattern = new RegExp(
  [
    ...forbiddenBrand74CodePoints.flatMap(buildCodePointMatchParts),
    "&middot;",
    "&centerdot;",
    "&bull;",
    "&bullet;",
  ].join("|"),
  "i",
);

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
  kind: "source" | "json" | "plain",
): string | null {
  const rawMatch = content.match(forbiddenBrand74Pattern);
  if (rawMatch !== null) {
    return rawMatch[0];
  }

  if (kind === "json") {
    const parsed: unknown = JSON.parse(content);
    for (const text of collectJsonStrings(parsed)) {
      const decodedMatch = text.match(forbiddenBrand74Pattern);
      if (decodedMatch !== null) {
        return decodedMatch[0];
      }
    }
  }

  return null;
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

function collectFiles(directory: string): string[] {
  const entries = readdirSync(directory, { withFileTypes: true });
  const files: string[] = [];
  for (const entry of entries) {
    const fullPath = path.join(directory, entry.name);
    if (entry.isDirectory()) {
      files.push(...collectFiles(fullPath));
    } else if (entry.isFile()) {
      files.push(fullPath);
    }
  }
  return files.sort();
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

test("§7.4 repo rule flags all six forbidden characters and escapes (including \\xB7) in any position", () => {
  const backslash = String.fromCodePoint(92);

  for (const cp of forbiddenBrand74CodePoints) {
    const raw = String.fromCodePoint(cp);
    const hex4 = cp.toString(16).toUpperCase().padStart(4, "0");
    const hexLower = cp.toString(16).toLowerCase();
    const dec = cp.toString(10);

    const forms = [
      raw,
      `${backslash}u${hex4}`,
      `${backslash}u${hex4.toLowerCase()}`,
      `${backslash}u{${hexLower}}`,
      `${backslash}u{00${hex4}}`,
      `&#${dec};`,
      `&#x${hexLower};`,
      `&#X${hex4};`,
    ];
    if (cp < 0x100) {
      const hex2 = cp.toString(16).toUpperCase().padStart(2, "0");
      forms.push(`${backslash}x${hex2}`, `${backslash}x${hex2.toLowerCase()}`);
    }

    for (const token of forms) {
      assert.notEqual(
        findBrand74Violation(`  ${token} Mục đầu dòng`, "plain"),
        null,
        `Expected leading ${token} (U+${hex4}) to be flagged`,
      );
      assert.notEqual(
        findBrand74Violation(
          `const label = "Phòng 302 ${token} 3.450.000 ₫";`,
          "source",
        ),
        null,
        `Expected inline ${token} (U+${hex4}) to be flagged`,
      );
    }

    const jsonWithEscape = `{"name": "Tronee ${backslash}u${hex4} App"}`;
    assert.notEqual(
      findBrand74Violation(jsonWithEscape, "json"),
      null,
      `Expected JSON escape U+${hex4} to be flagged`,
    );
  }

  for (const entity of ["&middot;", "&centerdot;", "&bull;", "&bullet;"]) {
    assert.notEqual(
      findBrand74Violation(`<span>Tronee ${entity} Mobile</span>`, "source"),
      null,
      `Expected named entity ${entity} inline to be flagged`,
    );
    assert.notEqual(
      findBrand74Violation(`  ${entity} Mục đầu dòng`, "plain"),
      null,
      `Expected named entity ${entity} leading to be flagged`,
    );
  }
});

test("fix3 regression: repo rule bans U+2022 in 3-line JSX, attribute with '>', and conditional branch while allowing View/style lists", () => {
  const backslash = String.fromCodePoint(92);
  const bullet = String.fromCodePoint(0x2022);
  const threeLineNestedText = [
    "<Text>",
    "  <Text>Phòng </Text>",
    `  <Text>${bullet}</Text>`,
    "  <Text> Giá</Text>",
    "</Text>",
  ].join("\n");

  assert.notEqual(
    findBrand74Violation(threeLineNestedText, "source"),
    null,
    "Expected U+2022 in three-line nested Text to be flagged",
  );
  assert.notEqual(
    findBrand74Violation(
      `<Text testID="list > item">  ${bullet} Mục</Text>`,
      "source",
    ),
    null,
    "Expected U+2022 with '>' in attribute to be flagged",
  );
  assert.notEqual(
    findBrand74Violation(`{cond && <Text>${bullet} Giá</Text>}`, "source"),
    null,
    "Expected U+2022 inside conditional branch to be flagged",
  );
  assert.notEqual(
    findBrand74Violation(
      `{"item": "  ${backslash}u2022 Mục danh sách"}`,
      "json",
    ),
    null,
    "Expected escaped U+2022 in JSON string to be flagged",
  );

  // Valid list built with View/style bullet marker and clean Vietnamese copy.
  assert.equal(
    findBrand74Violation(
      `<View testID="list > item" style={styles.row}><View style={styles.bulletDot} /><Text>Mục danh sách hợp lệ</Text></View>`,
      "source",
    ),
    null,
    "Expected list rendered with View/style marker to be allowed",
  );
  assert.equal(
    findBrand74Violation(
      `const label = "Phòng 302, 3.450.000 ₫"; const nav = "Hợp đồng / Hóa đơn / Tài sản";`,
      "source",
    ),
    null,
  );
  assert.equal(
    findBrand74Violation(`{"item": "Mục danh sách hợp lệ"}`, "json"),
    null,
  );
});

test("src/Tronee.Mobile/src and app.json contain no forbidden §7.4 characters or escapes", () => {
  const srcFiles = collectFiles(path.join(mobileRoot, "src"));
  assert.ok(srcFiles.length > 0);

  for (const filePath of srcFiles) {
    const content = readFileSync(filePath, "utf8");
    const violation = findBrand74Violation(content, "source");
    assert.equal(
      violation,
      null,
      `Forbidden brand §7.4 character (${violation}) found in ${path.relative(mobileRoot, filePath)}`,
    );
  }

  const appJsonPath = path.join(mobileRoot, "app.json");
  const appJsonViolation = findBrand74Violation(
    readFileSync(appJsonPath, "utf8"),
    "json",
  );
  assert.equal(
    appJsonViolation,
    null,
    `Forbidden brand §7.4 character (${appJsonViolation}) found in app.json`,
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
