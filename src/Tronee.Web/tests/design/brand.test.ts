import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import ts from 'typescript';
import {
  BRAND_ASSETS,
  BRAND_COLORS,
  BRAND_THEME_COLOR,
  HTML_BLOCK_TAGS,
  USER_VISIBLE_HTML_ATTRIBUTES,
  findAlwaysForbiddenBrandSeparators,
  findForbiddenBrandSeparators,
  findInlineBulletSeparators,
  scanHtmlForForbiddenBrandSeparators,
} from '../../src/design/brand.ts';

const testDir = path.dirname(fileURLToPath(import.meta.url));
const webRoot = path.resolve(testDir, '..', '..');
const tokensCssPath = path.join(webRoot, 'src', 'design', 'tokens.css');
const publicDir = path.join(webRoot, 'public');
const manifestPath = path.join(publicDir, 'site.webmanifest');

const EXPECTED_BINARY_ASSET_SHA256: Record<string, string> = {
  'favicon.ico':
    '07e2a7d2df8ec48fb0fbee766c63f1bc9f1591e6afee45823581ce7ec238ef50',
  'icons/favicon-16.png':
    '60d996210c59294ce66ab0a5fe93e3ecbce4b4b64185c0d0759ef4ebe934f5ab',
  'icons/favicon-32.png':
    '262e19435914c62072a34abaa679797cc32f469ff399453069250042417f4541',
  'icons/favicon-48.png':
    '0bd12fc4ad0278381f588e56dd517edd05ddf7423d7bdfd639adf8f836c8af83',
  'icons/apple-touch-icon.png':
    '61ceb6e8d800f1de661b0d77d12c0f6ba5b0eb2b03cee1ea5a0602e80ae3e12d',
  'icons/icon-192.png':
    'dad0fb08e8afaf909a5b07c6e5fc5a30683b94742553929c1a065d2bbf3c78ce',
  'icons/icon-512.png':
    'a8c2843b2d11e883fbcaccbe87f1377663708809df749be4e634a3c2d305fb14',
  'icons/icon-maskable-512.png':
    'da04b3d4075527ded204c428a901e1d27fb7a33dece6ee45f6846bafa3a8334e',
};

// D57-157 (Ghi chu TL 2026-12-21, PR #29, decision-register.md):
// Repo .gitattributes enforces "* text=auto eol=lf". Each PO brand SVG ends
// with a single CRLF; TL accepted storing LF-normalized SVGs while verifying
// SHA-256 against the PO package after CRLF->LF normalization (PNG/ICO stay byte-exact).
const EXPECTED_SVG_LF_SHA256: Record<string, string> = {
  'brand/Tronee-logo-ngang.svg':
    '44609871a2650370d599a2dd525492f8bfe4a20c721a542a6fb5deb95157f015',
  'brand/Tronee-logo-ngang-nen-toi.svg':
    'b665ee9712735561909d921421bd6acab07228bee98d5176f60acc5c67f9c542',
  'brand/Tronee-favicon.svg':
    '1de1a7b978181fdff28cec456e71c59a52be6699ef34a75d275278944bd7f6cf',
  'brand/Tronee-bieu-tuong.svg':
    'c3407394ed2ac91eb090643647b3138ebbb69956f609526a3de28a48a85e1c24',
};

const EXPECTED_MANIFEST_ICONS = [
  {
    src: '/icons/icon-192.png',
    sizes: '192x192',
    type: 'image/png',
    purpose: 'any',
  },
  {
    src: '/icons/icon-512.png',
    sizes: '512x512',
    type: 'image/png',
    purpose: 'any',
  },
  {
    src: '/icons/icon-maskable-512.png',
    sizes: '512x512',
    type: 'image/png',
    purpose: 'maskable',
  },
] as const;

const EXPECTED_LIGHT_TOKENS: Record<string, string> = {
  '--tronee-gold': '#D9B46A',
  '--tronee-gold-dark': '#9C7A3C',
  '--tronee-gold-text': '#7D5F26',
  '--tronee-ink': '#2B2416',
  '--tronee-cream': '#FAF6EC',
  '--tronee-surface': '#F1EEE6',
  '--tronee-border': '#E8E1D2',
  '--tronee-muted': '#5C5040',
  '--tronee-white': '#FFFFFF',
  '--color-bg': 'var(--tronee-cream)',
  '--color-surface': 'var(--tronee-surface)',
  '--color-card': 'var(--tronee-white)',
  '--color-text': 'var(--tronee-ink)',
  '--color-text-muted': 'var(--tronee-muted)',
  '--color-link': 'var(--tronee-gold-text)',
  '--color-primary': 'var(--tronee-gold)',
  '--color-primary-hover': '#CFA65A',
  '--color-on-primary': 'var(--tronee-ink)',
  '--color-border': 'var(--tronee-border)',
  '--color-focus': 'var(--tronee-gold-dark)',
  '--focus-ring-width': '3px',
  '--focus-ring-offset': '2px',
  '--fs-display': '48px',
  '--lh-display': '56px',
  '--fs-h1': '36px',
  '--lh-h1': '44px',
  '--fs-h2': '28px',
  '--lh-h2': '36px',
  '--fs-h3': '20px',
  '--lh-h3': '28px',
  '--fs-body': '16px',
  '--lh-body': '24px',
  '--fs-small': '14px',
  '--lh-small': '20px',
  '--fs-caption': '13px',
  '--lh-caption': '18px',
  '--fw-regular': '400',
  '--fw-medium': '500',
  '--fw-semibold': '600',
  '--fw-bold': '700',
  '--radius-sm': '8px',
  '--radius-md': '12px',
  '--radius-lg': '20px',
  '--radius-pill': '999px',
  '--space-1': '4px',
  '--space-2': '8px',
  '--space-3': '12px',
  '--space-4': '16px',
  '--space-5': '24px',
  '--space-6': '32px',
  '--space-7': '48px',
  '--space-8': '64px',
};

const EXPECTED_DARK_TOKENS: Record<string, string> = {
  '--color-bg': 'var(--tronee-ink)',
  '--color-surface': 'var(--tronee-ink)',
  '--color-card': '#3A3120',
  '--color-text': 'var(--tronee-cream)',
  '--color-text-muted': '#CFC4AE',
  '--color-link': 'var(--tronee-gold)',
  '--color-border': '#4A3F2B',
  '--color-focus': 'var(--tronee-gold)',
};

function sha256(data: Buffer | string): string {
  return crypto.createHash('sha256').update(data).digest('hex');
}

function readPngDimensions(bytes: Buffer): { width: number; height: number } {
  assert.ok(bytes.length >= 24, 'PNG buffer too short for IHDR');
  assert.equal(bytes.subarray(12, 16).toString('ascii'), 'IHDR');
  return {
    width: bytes.readUInt32BE(16),
    height: bytes.readUInt32BE(20),
  };
}

function makeEscapes(cp: number): {
  literal: string;
  jsU: string;
  jsBrace: string;
  pcreX: string;
  htmlDec: string;
  htmlHex: string;
  cssHex: string;
} {
  const hex4 = cp.toString(16).toUpperCase().padStart(4, '0');
  const hexMin = cp.toString(16).toUpperCase();
  const dec = cp.toString(10);
  return {
    literal: String.fromCodePoint(cp),
    jsU: `\\u${hex4}`,
    jsBrace: `\\u{${hexMin}}`,
    pcreX: `\\x{${hex4}}`,
    htmlDec: `&#${dec};`,
    htmlHex: `&#x${hexMin};`,
    cssHex: `\\${hex4}`,
  };
}

function stripComments(css: string): string {
  return css.replace(/\/\*[\s\S]*?\*\//g, '');
}

function parseDeclarations(block: string): Record<string, string> {
  const result: Record<string, string> = {};
  const regex = /(--[a-z0-9-]+)\s*:\s*([^;]+);/gi;
  let match: RegExpExecArray | null = regex.exec(block);
  while (match !== null) {
    const key = match[1];
    const value = match[2];
    if (key && value) {
      result[key] = value.trim().replace(/\s+/g, ' ');
    }
    match = regex.exec(block);
  }
  return result;
}

function parseTokensCss(css: string): {
  light: Record<string, string>;
  dark: Record<string, string>;
} {
  const clean = stripComments(css);
  const darkMediaRegex =
    /@media\s*\(\s*prefers-color-scheme\s*:\s*dark\s*\)\s*\{([\s\S]*?\})\s*\}/i;
  const darkMediaMatch = darkMediaRegex.exec(clean);
  const darkBlock = darkMediaMatch?.[1] ?? '';
  const withoutDark = darkMediaMatch
    ? clean.slice(0, darkMediaMatch.index) +
      clean.slice(darkMediaMatch.index + darkMediaMatch[0].length)
    : clean;

  const lightRootMatch = /:root\s*\{([\s\S]*?)\}/.exec(withoutDark);
  const darkRootMatch = /:root\s*\{([\s\S]*?)\}/.exec(darkBlock);

  return {
    light: parseDeclarations(lightRootMatch?.[1] ?? ''),
    dark: parseDeclarations(darkRootMatch?.[1] ?? ''),
  };
}

function resolveColor(
  token: string,
  map: Record<string, string>,
  depth = 0,
): string {
  assert.ok(depth < 8, `Circular CSS variable reference for ${token}`);
  const raw = map[token];
  assert.ok(raw, `Missing token ${token}`);
  const varMatch = /^var\(\s*(--[a-z0-9-]+)\s*\)$/i.exec(raw);
  if (varMatch?.[1]) {
    return resolveColor(varMatch[1], map, depth + 1);
  }
  return raw;
}

function hexToRgb(hex: string): [number, number, number] {
  const normalized = hex.trim();
  const match = /^#([0-9a-f]{6})$/i.exec(normalized);
  assert.ok(match?.[1], `Expected 6-digit hex color, received: ${hex}`);
  const num = Number.parseInt(match[1], 16);
  return [(num >> 16) & 0xff, (num >> 8) & 0xff, num & 0xff];
}

function relativeLuminance(hex: string): number {
  const [r, g, b] = hexToRgb(hex).map((channel) => {
    const s = channel / 255;
    return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  }) as [number, number, number];
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrastRatio(foregroundHex: string, backgroundHex: string): number {
  const l1 = relativeLuminance(foregroundHex);
  const l2 = relativeLuminance(backgroundHex);
  const lighter = Math.max(l1, l2);
  const darker = Math.min(l1, l2);
  return (lighter + 0.05) / (darker + 0.05);
}

function collectFilesRecursive(dir: string): string[] {
  const files: string[] = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      files.push(...collectFilesRecursive(full));
    } else if (entry.isFile()) {
      files.push(full);
    }
  }
  return files;
}

test('design/tokens.css defines all official Tronee brand v1.1 light and dark tokens', () => {
  assert.ok(fs.existsSync(tokensCssPath), 'Missing src/design/tokens.css');
  const css = fs.readFileSync(tokensCssPath, 'utf8');
  const { light, dark } = parseTokensCss(css);

  for (const [token, expected] of Object.entries(EXPECTED_LIGHT_TOKENS)) {
    assert.equal(
      light[token]?.toUpperCase(),
      expected.toUpperCase(),
      `Light token ${token} mismatch`,
    );
  }

  assert.ok(
    light['--font-sans']?.includes('Be Vietnam Pro'),
    'Missing Be Vietnam Pro in --font-sans',
  );
  assert.ok(
    light['--font-sans']?.includes('system-ui') &&
      light['--font-sans']?.includes('sans-serif'),
    'Missing system-ui / sans-serif fallback in --font-sans',
  );

  for (const [token, expected] of Object.entries(EXPECTED_DARK_TOKENS)) {
    assert.equal(
      dark[token]?.toUpperCase(),
      expected.toUpperCase(),
      `Dark token ${token} mismatch`,
    );
  }
});

test('design/brand.ts exports canonical metadata and rejects every always-forbidden §7.4 codepoint and escape form', () => {
  assert.equal(BRAND_COLORS.gold, '#D9B46A');
  assert.equal(BRAND_COLORS.goldDark, '#9C7A3C');
  assert.equal(BRAND_COLORS.goldText, '#7D5F26');
  assert.equal(BRAND_COLORS.ink, '#2B2416');
  assert.equal(BRAND_COLORS.cream, '#FAF6EC');
  assert.equal(BRAND_THEME_COLOR.light, '#FAF6EC');
  assert.equal(BRAND_THEME_COLOR.dark, '#2B2416');
  assert.equal(BRAND_THEME_COLOR.manifest, '#2B2416');
  assert.equal(
    BRAND_ASSETS.logoHorizontalLight,
    '/brand/Tronee-logo-ngang.svg',
  );
  assert.equal(
    BRAND_ASSETS.logoHorizontalDark,
    '/brand/Tronee-logo-ngang-nen-toi.svg',
  );

  const alwaysForbiddenCodePoints = [0x00b7, 0x2027, 0x2219, 0x22c5, 0x30fb];
  for (const cp of alwaysForbiddenCodePoints) {
    const esc = makeEscapes(cp);
    const samples: Array<[string, string]> = [
      ['literal at start', `${esc.literal} Đầu dòng`],
      ['literal inline', `Tronee ${esc.literal} Quản lý`],
      ['JS/JSON \\uXXXX', `{"title": "Tronee ${esc.jsU} Quản lý"}`],
      ['ES6 \\u{X}', `const s = "${esc.jsBrace} Đầu dòng";`],
      ['PCRE \\x{X}', `pattern ${esc.pcreX} test`],
      ['HTML decimal entity', `<span>A ${esc.htmlDec} B</span>`],
      ['HTML hex entity', `<span>A ${esc.htmlHex} B</span>`],
      ['CSS hex escape', `.sep::after { content: " ${esc.cssHex} "; }`],
    ];
    for (const [label, sample] of samples) {
      assert.ok(
        findForbiddenBrandSeparators(sample).length >= 1,
        `Expected §7.4 detection for U+${cp.toString(16).toUpperCase()} (${label}): ${sample}`,
      );
    }

    // Decoded JSON i18n string must also be caught.
    const rawJsonI18n = `{"roomSummary": "Phòng 302 ${esc.jsU} 3.450.000 ₫"}`;
    const parsedI18n = JSON.parse(rawJsonI18n) as { roomSummary: string };
    assert.ok(
      findForbiddenBrandSeparators(rawJsonI18n).length >= 1,
      `Raw JSON i18n escape must be caught for U+${cp.toString(16).toUpperCase()}`,
    );
    assert.ok(
      findForbiddenBrandSeparators(parsedI18n.roomSummary).length >= 1,
      `Decoded JSON i18n value must be caught for U+${cp.toString(16).toUpperCase()}`,
    );
  }

  // Named HTML entities for U+00B7 and U+22C5, plus 2-digit \xB7 escape
  for (const entity of [
    '&' + 'middot;',
    '&' + 'CenterDot;',
    '&' + 'sdot;',
    `\\x${(0x00b7).toString(16).toUpperCase()}`,
  ]) {
    assert.ok(
      findForbiddenBrandSeparators(`${entity} Đầu dòng`).length >= 1,
      `Named HTML entity or hex escape must be caught: ${entity}`,
    );
  }

  // Valid Vietnamese copy with normal separators must pass cleanly.
  const allowedCleanSamples = [
    'Tronee: Quản lý phòng trọ',
    'Phòng 302, 3.450.000 ₫',
    'Hợp đồng / Hóa đơn / Tài sản',
    '{"roomSummary": "Phòng 302, 3.450.000 ₫"}',
  ];
  for (const sample of allowedCleanSamples) {
    assert.deepEqual(
      findForbiddenBrandSeparators(sample),
      [],
      `Clean text must not trigger §7.4: ${sample}`,
    );
  }
});

test('§7.4 allows U+2022 as a leading list bullet while rejecting inline U+2022 and its escape forms', () => {
  const esc = makeEscapes(0x2022);
  const namedBull = '&' + 'bull;';

  // Leading list bullets at line start, <li> start, or string start are allowed.
  const allowedBulletSamples = [
    `${esc.literal} Mục đầu dòng`,
    `   ${esc.literal} Mục có thụt lề bằng khoảng trắng`,
    `\t${esc.literal} Mục có thụt lề bằng tab`,
    `Danh sách tiện ích:\n${esc.literal} Máy lạnh\n  ${esc.literal} Máy giặt`,
    `${esc.jsU} Mục đầu dòng dùng escape`,
    `{"item": "${esc.jsU} Mục đầu dòng JSON"}`,
    `{"item": "  ${esc.jsU} Mục đầu dòng JSON có khoảng trắng"}`,
    `<li>${esc.literal} Mục đầu dòng HTML</li>`,
    `<li>${namedBull} Mục đầu dòng HTML</li>`,
    `<li><span>${esc.literal}</span> Mục đầu dòng trong thẻ con</li>`,
    `<ul><li>${esc.literal} Mục một</li><li>${esc.literal} Mục hai</li></ul>`,
  ];
  for (const sample of allowedBulletSamples) {
    assert.deepEqual(
      findForbiddenBrandSeparators(sample),
      [],
      `Leading U+2022 list bullet must be allowed: ${JSON.stringify(sample)}`,
    );
  }

  // Inline U+2022 (literal, nested JSX/HTML tags, and all escape forms)
  // between two visible text segments on the same visual line is forbidden.
  const forbiddenInlineSamples: Array<[string, string, number]> = [
    ['literal inline', `Phòng 302 ${esc.literal} 3.450.000 ₫`, 1],
    ['literal tight inline', `Tronee${esc.literal}Quản lý`, 1],
    [
      'two inline literals',
      `Hợp đồng ${esc.literal} Hóa đơn ${esc.literal} Tài sản`,
      2,
    ],
    [
      'mixed valid leading + forbidden inline',
      `Danh sách:\n  ${esc.literal} Dòng hợp lệ\nPhòng 302 ${esc.literal} 3.450.000 ₫`,
      1,
    ],
    [
      'nested span inside <p>',
      `<p>Phòng <span>${esc.literal}</span> Giá</p>`,
      1,
    ],
    [
      'between sibling <span> elements',
      `<span>Phòng</span> ${esc.literal} <span>Giá</span>`,
      1,
    ],
    [
      'nested JSX expression inside <p>',
      `<p>Phòng {'${esc.literal}'} Giá</p>`,
      1,
    ],
    [
      'nested span with named bull entity inside <p>',
      `<p>Phòng <span>${namedBull}</span> Giá</p>`,
      1,
    ],
    [
      'leading bullet plus inline bullet in same <li>',
      `<li>${esc.literal} Phòng 302 ${esc.literal} 3.450.000 ₫</li>`,
      1,
    ],
    [
      'raw JSON i18n unicode escape inline',
      `{"title": "Phòng 302 ${esc.jsU} 3.450.000 ₫"}`,
      1,
    ],
    [
      'ES6 unicode-brace escape inline',
      `const title = "Phòng 302 ${esc.jsBrace} 3.450.000 ₫";`,
      1,
    ],
    ['PCRE hex-brace escape inline', `Phòng 302 ${esc.pcreX} 3.450.000 ₫`, 1],
    ['HTML decimal entity inline', `Phòng 302 ${esc.htmlDec} 3.450.000 ₫`, 1],
    ['HTML hex entity inline', `Phòng 302 ${esc.htmlHex} 3.450.000 ₫`, 1],
    ['HTML named bull entity inline', `Phòng 302 ${namedBull} 3.450.000 ₫`, 1],
    [
      'CSS hex escape inline',
      `.tag::before { content: "A ${esc.cssHex} B"; }`,
      1,
    ],
  ];
  for (const [label, sample, expectedCount] of forbiddenInlineSamples) {
    assert.equal(
      findForbiddenBrandSeparators(sample).length,
      expectedCount,
      `Expected ${expectedCount} inline U+2022 violation(s) for ${label}: ${sample}`,
    );
  }

  const parsedInlineJson = JSON.parse(
    `{"title": "Phòng 302 ${esc.jsU} 3.450.000 ₫"}`,
  ) as { title: string };
  assert.equal(findForbiddenBrandSeparators(parsedInlineJson.title).length, 1);
});

test('brand token pairs satisfy WCAG 2.2 AA contrast thresholds in light and dark modes', () => {
  assert.ok(fs.existsSync(tokensCssPath), 'Missing src/design/tokens.css');
  const css = fs.readFileSync(tokensCssPath, 'utf8');
  const { light, dark } = parseTokensCss(css);
  const darkResolvedMap = { ...light, ...dark };

  const lightTextPairs: Array<[string, string, string, number]> = [
    ['ink on cream (body)', '--color-text', '--color-bg', 4.5],
    ['ink on white (card)', '--color-text', '--color-card', 4.5],
    ['ink on surface', '--color-text', '--color-surface', 4.5],
    [
      'ink on gold (primary button)',
      '--color-on-primary',
      '--color-primary',
      4.5,
    ],
    [
      'ink on gold hover (primary button hover)',
      '--color-on-primary',
      '--color-primary-hover',
      4.5,
    ],
    ['gold-text on cream (link)', '--color-link', '--color-bg', 4.5],
    ['gold-text on white (link in card)', '--color-link', '--color-card', 4.5],
    ['muted on cream', '--color-text-muted', '--color-bg', 4.5],
    ['muted on white', '--color-text-muted', '--color-card', 4.5],
    ['focus ring gold-dark on cream', '--color-focus', '--color-bg', 3.0],
    ['focus ring gold-dark on white', '--color-focus', '--color-card', 3.0],
  ];

  for (const [label, fgToken, bgToken, minRatio] of lightTextPairs) {
    const fg = resolveColor(fgToken, light);
    const bg = resolveColor(bgToken, light);
    const ratio = contrastRatio(fg, bg);
    assert.ok(
      ratio >= minRatio,
      `Light ${label} (${fg} on ${bg}) contrast ${ratio.toFixed(2)}:1 < ${minRatio}:1`,
    );
  }

  const darkPairs: Array<[string, string, string, number]> = [
    ['cream on ink (dark body)', '--color-text', '--color-bg', 4.5],
    ['cream on dark card', '--color-text', '--color-card', 4.5],
    ['dark muted on ink', '--color-text-muted', '--color-bg', 4.5],
    ['dark muted on dark card', '--color-text-muted', '--color-card', 4.5],
    ['gold link on ink', '--color-link', '--color-bg', 4.5],
    ['gold link on dark card', '--color-link', '--color-card', 4.5],
    [
      'ink on gold (dark primary button)',
      '--color-on-primary',
      '--color-primary',
      4.5,
    ],
    ['gold focus ring on ink', '--color-focus', '--color-bg', 3.0],
    ['gold focus ring on dark card', '--color-focus', '--color-card', 3.0],
  ];

  for (const [label, fgToken, bgToken, minRatio] of darkPairs) {
    const fg = resolveColor(fgToken, darkResolvedMap);
    const bg = resolveColor(bgToken, darkResolvedMap);
    const ratio = contrastRatio(fg, bg);
    assert.ok(
      ratio >= minRatio,
      `Dark ${label} (${fg} on ${bg}) contrast ${ratio.toFixed(2)}:1 < ${minRatio}:1`,
    );
  }

  const forbiddenLightGoldOnCream = contrastRatio(
    resolveColor('--tronee-gold', light),
    resolveColor('--tronee-cream', light),
  );
  assert.ok(
    forbiddenLightGoldOnCream < 3.0,
    'Gold on cream must remain documented as non-text (< 3:1)',
  );
});

test('public/site.webmanifest locks icon sizes, maskable purpose, and matching PNG dimensions', () => {
  assert.ok(fs.existsSync(manifestPath), 'Missing public/site.webmanifest');
  const raw = fs.readFileSync(manifestPath, 'utf8');
  const manifest = JSON.parse(raw) as {
    name?: string;
    short_name?: string;
    lang?: string;
    theme_color?: string;
    background_color?: string;
    display?: string;
    icons?: Array<{
      src?: string;
      sizes?: string;
      type?: string;
      purpose?: string;
    }>;
  };

  assert.equal(manifest.name, 'Tronee');
  assert.equal(manifest.short_name, 'Tronee');
  assert.equal(manifest.lang, 'vi');
  assert.equal(manifest.theme_color, '#2B2416');
  assert.equal(manifest.background_color, '#FAF6EC');
  assert.equal(manifest.display, 'standalone');
  assert.deepEqual(manifest.icons, EXPECTED_MANIFEST_ICONS);

  const maskable = manifest.icons.find(
    (icon) => icon.src === '/icons/icon-maskable-512.png',
  );
  assert.ok(maskable, 'Missing icon-maskable-512.png entry in manifest');
  assert.equal(maskable.sizes, '512x512');
  assert.equal(maskable.purpose, 'maskable');

  const pngMagic = Buffer.from([
    0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a,
  ]);
  for (const icon of manifest.icons) {
    assert.ok(
      typeof icon.src === 'string' && icon.src.startsWith('/'),
      `Icon src must be root-relative: ${icon.src}`,
    );
    const assetPath = path.join(publicDir, icon.src.slice(1));
    assert.ok(
      fs.existsSync(assetPath),
      `Missing manifest icon file: ${icon.src}`,
    );
    const bytes = fs.readFileSync(assetPath);
    assert.ok(
      bytes.subarray(0, 8).equals(pngMagic),
      `Icon is not a valid PNG: ${icon.src}`,
    );
    const { width, height } = readPngDimensions(bytes);
    assert.equal(
      `${width}x${height}`,
      icon.sizes,
      `Actual PNG dimensions for ${icon.src} must match manifest sizes`,
    );
  }
});

test('all public binary icons match exact PO brand package SHA-256 and SVGs match LF-normalized PO SHA-256', () => {
  const icoMagic = Buffer.from([0x00, 0x00, 0x01, 0x00]);
  const pngMagic = Buffer.from([
    0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a,
  ]);

  for (const [rel, expectedDigest] of Object.entries(
    EXPECTED_BINARY_ASSET_SHA256,
  )) {
    const filePath = path.join(publicDir, rel);
    assert.ok(fs.existsSync(filePath), `Missing public/${rel}`);
    const bytes = fs.readFileSync(filePath);
    if (rel.endsWith('.ico')) {
      assert.ok(
        bytes.subarray(0, 4).equals(icoMagic),
        `Invalid ICO header for public/${rel}`,
      );
    } else {
      assert.ok(
        bytes.subarray(0, 8).equals(pngMagic),
        `Invalid PNG signature for public/${rel}`,
      );
    }
    assert.equal(
      sha256(bytes),
      expectedDigest,
      `SHA-256 mismatch for binary asset public/${rel}`,
    );
  }

  for (const [rel, expectedLfDigest] of Object.entries(
    EXPECTED_SVG_LF_SHA256,
  )) {
    const filePath = path.join(publicDir, rel);
    assert.ok(fs.existsSync(filePath), `Missing public/${rel}`);
    const rawSvg = fs.readFileSync(filePath, 'utf8');
    const lfNormalizedSvg = rawSvg.replace(/\r\n/g, '\n');
    assert.equal(
      sha256(Buffer.from(lfNormalizedSvg, 'utf8')),
      expectedLfDigest,
      `LF-normalized SHA-256 mismatch for SVG public/${rel}`,
    );
    assert.ok(
      lfNormalizedSvg.includes('<svg'),
      `Invalid SVG root in public/${rel}`,
    );
    assert.ok(
      lfNormalizedSvg.includes('<title>Tronee</title>'),
      `Missing accessible title in public/${rel}`,
    );
    assert.ok(
      lfNormalizedSvg.includes('#D9B46A') &&
        lfNormalizedSvg.includes('#9C7A3C'),
      `Missing two-tone gold fills in public/${rel}`,
    );
    assert.ok(
      !/<script\b/i.test(lfNormalizedSvg),
      `Unexpected script tag in public/${rel}`,
    );
  }
});

function cleanJsxText(raw: string): string {
  const lines = raw.split(/\r\n|\n|\r/);
  if (lines.length === 1) {
    return raw;
  }
  const cleaned: string[] = [];
  for (let i = 0; i < lines.length; i += 1) {
    let line = lines[i] ?? '';
    if (i > 0) line = line.replace(/^[ \t]+/, '');
    if (i < lines.length - 1) line = line.replace(/[ \t]+$/, '');
    if (line.length > 0) cleaned.push(line);
  }
  return cleaned.join(' ');
}

function getJsxTagName(tagName: ts.JsxTagNameExpression): string {
  if (ts.isIdentifier(tagName)) {
    return tagName.text.toLowerCase();
  }
  return tagName.getText().toLowerCase();
}

function unwrapExpression(expr: ts.Expression): ts.Expression {
  let current = expr;
  while (
    ts.isParenthesizedExpression(current) ||
    ts.isAsExpression(current) ||
    ts.isSatisfiesExpression(current) ||
    ts.isNonNullExpression(current)
  ) {
    current = current.expression;
  }
  return current;
}

function isJsxContainerNode(
  node: ts.Node,
): node is ts.JsxElement | ts.JsxSelfClosingElement | ts.JsxFragment {
  return (
    ts.isJsxElement(node) ||
    ts.isJsxSelfClosingElement(node) ||
    ts.isJsxFragment(node)
  );
}

function isInsideJsxSubtree(node: ts.Node): boolean {
  let parent = node.parent;
  while (parent) {
    if (
      ts.isJsxElement(parent) ||
      ts.isJsxSelfClosingElement(parent) ||
      ts.isJsxFragment(parent)
    ) {
      return true;
    }
    parent = parent.parent;
  }
  return false;
}

function scanTypeScriptSourceForForbiddenSeparators(
  rel: string,
  content: string,
  knownDevelopBaselineAppLines: ReadonlySet<string>,
): string[] {
  const violations: string[] = [];
  const lines = content.split(/\r?\n/);

  // 1. Always-forbidden §7.4 codepoints and escapes are disallowed anywhere.
  for (let i = 0; i < lines.length; i += 1) {
    const line = lines[i] ?? '';
    if (findAlwaysForbiddenBrandSeparators(line).length === 0) continue;
    if (
      rel === 'src/App.tsx' &&
      knownDevelopBaselineAppLines.has(line.trim())
    ) {
      continue;
    }
    violations.push(`${rel}:${i + 1}: ${line.trim()}`);
  }

  // 2. AST-based JSX rendered text & user-visible attribute check for U+2022.
  const scriptKind = rel.endsWith('.tsx')
    ? ts.ScriptKind.TSX
    : ts.ScriptKind.TS;
  const sf = ts.createSourceFile(
    rel,
    content,
    ts.ScriptTarget.Latest,
    true,
    scriptKind,
  );

  const lineOf = (node: ts.Node): number =>
    sf.getLineAndCharacterOfPosition(node.getStart(sf)).line + 1;

  const isKnownBaselineLine = (lineNumber: number): boolean => {
    if (rel !== 'src/App.tsx') return false;
    return knownDevelopBaselineAppLines.has(
      (lines[lineNumber - 1] ?? '').trim(),
    );
  };

  function collectExpressionText(
    expr: ts.Expression,
    nestedJsxAttributes: Array<
      ts.JsxElement | ts.JsxSelfClosingElement | ts.JsxFragment
    >,
  ): string {
    const node = unwrapExpression(expr);
    if (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) {
      return node.text;
    }
    if (ts.isNumericLiteral(node)) {
      return node.text;
    }
    if (ts.isTemplateExpression(node)) {
      let out = node.head.text;
      for (const span of node.templateSpans) {
        const inner = collectExpressionText(
          span.expression,
          nestedJsxAttributes,
        );
        out += (inner.length > 0 ? inner : 'X') + span.literal.text;
      }
      return out;
    }
    if (
      ts.isBinaryExpression(node) &&
      node.operatorToken.kind === ts.SyntaxKind.PlusToken
    ) {
      return (
        collectExpressionText(node.left, nestedJsxAttributes) +
        collectExpressionText(node.right, nestedJsxAttributes)
      );
    }
    if (ts.isConditionalExpression(node)) {
      return `${collectExpressionText(node.whenTrue, nestedJsxAttributes)}\n${collectExpressionText(node.whenFalse, nestedJsxAttributes)}`;
    }
    if (isJsxContainerNode(node)) {
      return collectJsxVisualText(node, nestedJsxAttributes);
    }
    return 'X';
  }

  function inspectJsxAttributes(
    attributes: ts.JsxAttributes,
    nestedJsxAttributes: Array<
      ts.JsxElement | ts.JsxSelfClosingElement | ts.JsxFragment
    >,
  ): void {
    for (const prop of attributes.properties) {
      if (!ts.isJsxAttribute(prop) || !prop.initializer) continue;
      const attrName = prop.name.getText(sf).toLowerCase();
      const isVisible = USER_VISIBLE_HTML_ATTRIBUTES.has(attrName);

      if (ts.isStringLiteral(prop.initializer)) {
        if (isVisible) {
          const ln = lineOf(prop);
          if (
            !isKnownBaselineLine(ln) &&
            findInlineBulletSeparators(prop.initializer.text).length > 0
          ) {
            violations.push(
              `${rel}:${ln}: attribute ${attrName} contains inline U+2022`,
            );
          }
        }
      } else if (
        ts.isJsxExpression(prop.initializer) &&
        prop.initializer.expression
      ) {
        const expr = unwrapExpression(prop.initializer.expression);
        if (isJsxContainerNode(expr)) {
          nestedJsxAttributes.push(expr);
        } else if (isVisible) {
          const text = collectExpressionText(expr, nestedJsxAttributes);
          const ln = lineOf(prop);
          if (
            !isKnownBaselineLine(ln) &&
            findInlineBulletSeparators(text).length > 0
          ) {
            violations.push(
              `${rel}:${ln}: attribute ${attrName} contains inline U+2022`,
            );
          }
        }
      }
    }
  }

  function collectJsxVisualText(
    node: ts.JsxElement | ts.JsxSelfClosingElement | ts.JsxFragment,
    nestedJsxAttributes: Array<
      ts.JsxElement | ts.JsxSelfClosingElement | ts.JsxFragment
    >,
  ): string {
    if (ts.isJsxSelfClosingElement(node)) {
      inspectJsxAttributes(node.attributes, nestedJsxAttributes);
      const tag = getJsxTagName(node.tagName);
      return HTML_BLOCK_TAGS.has(tag) ? '\n' : '';
    }
    if (ts.isJsxFragment(node)) {
      let out = '';
      for (const child of node.children) {
        out += collectJsxChildText(child, nestedJsxAttributes);
      }
      return out;
    }
    inspectJsxAttributes(node.openingElement.attributes, nestedJsxAttributes);
    const tag = getJsxTagName(node.openingElement.tagName);
    let inner = '';
    for (const child of node.children) {
      inner += collectJsxChildText(child, nestedJsxAttributes);
    }
    return HTML_BLOCK_TAGS.has(tag) ? `\n${inner}\n` : inner;
  }

  function collectJsxChildText(
    child: ts.JsxChild,
    nestedJsxAttributes: Array<
      ts.JsxElement | ts.JsxSelfClosingElement | ts.JsxFragment
    >,
  ): string {
    if (ts.isJsxText(child)) {
      return cleanJsxText(child.getText(sf));
    }
    if (ts.isJsxExpression(child)) {
      if (!child.expression) return '';
      return collectExpressionText(child.expression, nestedJsxAttributes);
    }
    return collectJsxVisualText(child, nestedJsxAttributes);
  }

  function checkOutermostJsx(
    root: ts.JsxElement | ts.JsxSelfClosingElement | ts.JsxFragment,
  ): void {
    const nestedFromAttrs: Array<
      ts.JsxElement | ts.JsxSelfClosingElement | ts.JsxFragment
    > = [];
    const visualText = collectJsxVisualText(root, nestedFromAttrs);
    const ln = lineOf(root);
    if (
      !isKnownBaselineLine(ln) &&
      findInlineBulletSeparators(visualText).length > 0
    ) {
      violations.push(
        `${rel}:${ln}: JSX rendered line contains inline U+2022 separator`,
      );
    }
    for (const nested of nestedFromAttrs) {
      checkOutermostJsx(nested);
    }
  }

  function visit(node: ts.Node): void {
    if (isJsxContainerNode(node)) {
      checkOutermostJsx(node);
      return;
    }

    if (
      (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) &&
      !isInsideJsxSubtree(node) &&
      !ts.isImportDeclaration(node.parent) &&
      !ts.isExportDeclaration(node.parent)
    ) {
      const ln = lineOf(node);
      const rawInner = node.getText(sf).slice(1, -1);
      if (
        !isKnownBaselineLine(ln) &&
        (findInlineBulletSeparators(node.text).length > 0 ||
          findInlineBulletSeparators(rawInner).length > 0)
      ) {
        violations.push(`${rel}:${ln}: string literal contains inline U+2022`);
      }
      return;
    }

    if (ts.isTemplateExpression(node) && !isInsideJsxSubtree(node)) {
      const nestedFromAttrs: Array<
        ts.JsxElement | ts.JsxSelfClosingElement | ts.JsxFragment
      > = [];
      const text = collectExpressionText(node, nestedFromAttrs);
      const ln = lineOf(node);
      if (
        !isKnownBaselineLine(ln) &&
        findInlineBulletSeparators(text).length > 0
      ) {
        violations.push(
          `${rel}:${ln}: template literal contains inline U+2022`,
        );
      }
      for (const nested of nestedFromAttrs) {
        checkOutermostJsx(nested);
      }
      return;
    }

    ts.forEachChild(node, visit);
  }

  visit(sf);
  return violations;
}

function scanSourceFileForForbiddenSeparators(
  rel: string,
  content: string,
  knownDevelopBaselineAppLines: ReadonlySet<string> = new Set(),
): string[] {
  if (rel.endsWith('.ts') || rel.endsWith('.tsx')) {
    return scanTypeScriptSourceForForbiddenSeparators(
      rel,
      content,
      knownDevelopBaselineAppLines,
    );
  }
  if (rel.endsWith('.html')) {
    const matches = scanHtmlForForbiddenBrandSeparators(content);
    return matches.length > 0
      ? [`${rel}: HTML contains forbidden §7.4 separator (${matches.length})`]
      : [];
  }
  const matches = findForbiddenBrandSeparators(content);
  return matches.length > 0
    ? [`${rel}: contains forbidden §7.4 separator (${matches.length})`]
    : [];
}

test('§7.4 detects multiline TSX and HTML inline U+2022 separators while allowing multiline list bullets and > in attributes', () => {
  const bullet = String.fromCodePoint(0x2022);

  // Red regression 1: three-line JSX spans rendering on the same visual line.
  const multilineTsxInline = [
    'export function RoomMeta() {',
    '  return (',
    '    <p>',
    '      <span>Phòng</span>',
    `      <span>${bullet}</span>`,
    '      <span>Giá</span>',
    '    </p>',
    '  );',
    '}',
  ].join('\n');
  assert.ok(
    scanSourceFileForForbiddenSeparators('src/Sample.tsx', multilineTsxInline)
      .length >= 1,
    'Three-line TSX inline U+2022 separator must be rejected',
  );

  // Red regression 2: three-line HTML spans rendering on the same visual line.
  const multilineHtmlInline = [
    '<p>',
    '  <span>Phòng</span>',
    `  <span>${bullet}</span>`,
    '  <span>Giá</span>',
    '</p>',
  ].join('\n');
  assert.ok(
    scanSourceFileForForbiddenSeparators('sample.html', multilineHtmlInline)
      .length >= 1,
    'Three-line HTML inline U+2022 separator must be rejected',
  );

  // Red regression 3: inline U+2022 in visible attribute (aria-label/title/alt/placeholder).
  const tsxVisibleAttr = `export const btn = <button aria-label="Phòng ${bullet} Giá">Xem</button>;`;
  assert.ok(
    scanSourceFileForForbiddenSeparators('src/Attr.tsx', tsxVisibleAttr)
      .length >= 1,
    'Inline U+2022 in aria-label must be rejected',
  );

  // Green regression 1: valid multiline list bullets in TSX and HTML.
  const multilineTsxList = [
    'export function Amenities() {',
    '  return (',
    '    <ul>',
    '      <li>',
    `        ${bullet} Máy lạnh`,
    '      </li>',
    '      <li>',
    `        ${bullet} Máy giặt`,
    '      </li>',
    '    </ul>',
    '  );',
    '}',
  ].join('\n');
  assert.deepEqual(
    scanSourceFileForForbiddenSeparators('src/List.tsx', multilineTsxList),
    [],
    'Valid multiline TSX list bullets must be allowed',
  );

  const multilineHtmlList = [
    '<ul>',
    '  <li>',
    `    ${bullet} Máy lạnh`,
    '  </li>',
    '  <li>',
    `    ${bullet} Máy giặt`,
    '  </li>',
    '</ul>',
  ].join('\n');
  assert.deepEqual(
    scanSourceFileForForbiddenSeparators('list.html', multilineHtmlList),
    [],
    'Valid multiline HTML list bullets must be allowed',
  );

  // Green regression 2: attributes containing '>' must not break tag parsing.
  const tsxAttrWithGt = [
    'export function PriceNote() {',
    '  return (',
    '    <p title="Giá > 3 triệu" data-expr="a > b">',
    `      <span>${bullet} Đã bao gồm nước</span>`,
    '    </p>',
    '  );',
    '}',
  ].join('\n');
  assert.deepEqual(
    scanSourceFileForForbiddenSeparators('src/Note.tsx', tsxAttrWithGt),
    [],
    'TSX attribute containing ">" with leading bullet must be allowed',
  );

  const htmlAttrWithGt = [
    '<p title="a > b">',
    `  <span>${bullet} Đã bao gồm nước</span>`,
    '</p>',
  ].join('\n');
  assert.deepEqual(
    scanSourceFileForForbiddenSeparators('note.html', htmlAttrWithGt),
    [],
    'HTML attribute containing ">" with leading bullet must be allowed',
  );

  // Non-visible attribute values must not be treated as visible text.
  const tsxNonVisibleAttr = `export const el = <div data-raw="a ${bullet} b">Nội dung</div>;`;
  assert.deepEqual(
    scanSourceFileForForbiddenSeparators('src/Data.tsx', tsxNonVisibleAttr),
    [],
    'Non-visible JSX attribute must be ignored for U+2022 separator check',
  );
});

test('§7.4 detects HTML character references missing trailing semicolon while avoiding boundary false positives', () => {
  const missingSemicolonForbidden: Array<[string, string]> = [
    ['decimal &#183 without semicolon', `A ${'&#' + '183'} B`],
    ['decimal &#183 before tag', `<span>${'&#' + '183'}</span>`],
    ['hex &#xB7 without semicolon', `A ${'&#x' + 'B7'} B`],
    ['hex &#x00b7 without semicolon', `A ${'&#x' + '00b7'} B`],
    ['named &middot without semicolon', `A ${'&' + 'middot'} B`],
    ['named &centerdot without semicolon', `A ${'&' + 'centerdot'} B`],
    ['named &sdot without semicolon', `A ${'&' + 'sdot'} B`],
    ['decimal &#8231 without semicolon', `A ${'&#' + '8231'} B`],
    ['hex &#x2027 without semicolon', `A ${'&#x' + '2027'} B`],
    ['inline &bull without semicolon', `Phòng 302 ${'&' + 'bull'} 3.450.000 ₫`],
    [
      'inline &#8226 without semicolon',
      `Phòng 302 ${'&#' + '8226'} 3.450.000 ₫`,
    ],
    [
      'inline &#x2022 without semicolon',
      `Phòng 302 ${'&#x' + '2022'} 3.450.000 ₫`,
    ],
  ];

  for (const [label, sample] of missingSemicolonForbidden) {
    assert.ok(
      findForbiddenBrandSeparators(sample).length >= 1,
      `Missing-semicolon HTML reference must be caught (${label}): ${sample}`,
    );
  }

  // Boundary guards: longer numeric/hex/identifier tokens must not false-positive.
  const allowedBoundarySamples = [
    `A ${'&#' + '1830'} B`,
    `A ${'&#x' + 'B70'} B`,
    `A ${'&' + 'middotFoo'} B`,
    `Phòng 302 ${'&' + 'bullhorn'} 3.450.000 ₫`,
    `<li>${'&' + 'bull'} Mục đầu dòng</li>`,
  ];
  for (const sample of allowedBoundarySamples) {
    assert.deepEqual(
      findForbiddenBrandSeparators(sample),
      [],
      `Boundary guard must not false-positive: ${sample}`,
    );
  }
});

test('src, index.html, and public manifests contain no forbidden brand §7.4 separator characters', () => {
  const targets = [
    ...collectFilesRecursive(path.join(webRoot, 'src')),
    path.join(webRoot, 'index.html'),
    ...(fs.existsSync(publicDir)
      ? fs
          .readdirSync(publicDir)
          .filter((name) => name.endsWith('.webmanifest'))
          .map((name) => path.join(publicDir, name))
      : []),
  ];

  // D57-157 baseline note: develop 21d32d3d still has two pre-existing middot
  // literals in src/App.tsx owned by Integrator (tracked separately by lane webws).
  // Any other line in App.tsx or any other file must fail immediately.
  const knownDevelopBaselineAppLines = new Set([
    `: (heading?.textContent ?? 'Trang') + ' ${String.fromCodePoint(0x00b7)} Tronee';`,
    `<Link to="/" aria-label="Tronee ${String.fromCodePoint(0x00b7)} Trang chủ" className="brand">`,
  ]);

  const violations: string[] = [];
  for (const filePath of targets) {
    const rel = path.relative(webRoot, filePath);
    const content = fs.readFileSync(filePath, 'utf8');
    violations.push(
      ...scanSourceFileForForbiddenSeparators(
        rel,
        content,
        knownDevelopBaselineAppLines,
      ),
    );
  }

  assert.deepEqual(
    violations,
    [],
    `Found forbidden brand §7.4 separators:\n${violations.join('\n')}`,
  );
});
