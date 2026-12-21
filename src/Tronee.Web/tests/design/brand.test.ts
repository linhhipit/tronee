import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';

const testDir = path.dirname(fileURLToPath(import.meta.url));
const webRoot = path.resolve(testDir, '..', '..');
const tokensCssPath = path.join(webRoot, 'src', 'design', 'tokens.css');
const brandTsPath = path.join(webRoot, 'src', 'design', 'brand.ts');
const publicDir = path.join(webRoot, 'public');
const manifestPath = path.join(publicDir, 'site.webmanifest');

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

function buildForbiddenPattern(): RegExp {
  const forbiddenChars = String.fromCodePoint(
    0x00b7,
    0x2027,
    0x2219,
    0x22c5,
    0x30fb,
    0x2022,
  );
  const entitiesAndEscapes = [
    '&' + 'middot;',
    '&#' + '183;',
    '&#x' + 'B7;',
    '\\\\u' + '00B7',
    '\\\\00' + 'B7',
  ].join('|');
  return new RegExp(`[${forbiddenChars}]|${entitiesAndEscapes}`, 'i');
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

test('design/brand.ts exports canonical brand metadata and §7.4 separator detector', async () => {
  assert.ok(fs.existsSync(brandTsPath), 'Missing src/design/brand.ts');
  const mod = (await import(pathToFileURL(brandTsPath).href)) as {
    BRAND_COLORS: Record<string, string>;
    BRAND_THEME_COLOR: { light: string; dark: string; manifest: string };
    BRAND_ASSETS: Record<string, string>;
    findForbiddenBrandSeparators: (text: string) => string[];
  };

  assert.equal(mod.BRAND_COLORS.gold, '#D9B46A');
  assert.equal(mod.BRAND_COLORS.goldDark, '#9C7A3C');
  assert.equal(mod.BRAND_COLORS.goldText, '#7D5F26');
  assert.equal(mod.BRAND_COLORS.ink, '#2B2416');
  assert.equal(mod.BRAND_COLORS.cream, '#FAF6EC');
  assert.equal(mod.BRAND_THEME_COLOR.light, '#FAF6EC');
  assert.equal(mod.BRAND_THEME_COLOR.dark, '#2B2416');
  assert.equal(mod.BRAND_THEME_COLOR.manifest, '#2B2416');
  assert.equal(
    mod.BRAND_ASSETS.logoHorizontalLight,
    '/brand/Tronee-logo-ngang.svg',
  );
  assert.equal(
    mod.BRAND_ASSETS.logoHorizontalDark,
    '/brand/Tronee-logo-ngang-nen-toi.svg',
  );

  const middot = String.fromCodePoint(0x00b7);
  assert.equal(
    mod.findForbiddenBrandSeparators(`Tronee ${middot} Quan ly`).length,
    1,
  );
  assert.equal(
    mod.findForbiddenBrandSeparators('Tronee: Quan ly phong tro').length,
    0,
  );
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

test('public/site.webmanifest is valid and every referenced icon exists as a PNG', () => {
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
  assert.ok(Array.isArray(manifest.icons) && manifest.icons.length >= 3);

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
    const header = fs.readFileSync(assetPath).subarray(0, 8);
    assert.ok(header.equals(pngMagic), `Icon is not a valid PNG: ${icon.src}`);
  }
});

test('required public static brand icons and SVG logos exist and preserve two-tone brand geometry', () => {
  const icoPath = path.join(publicDir, 'favicon.ico');
  assert.ok(fs.existsSync(icoPath), 'Missing public/favicon.ico');
  const icoHeader = fs.readFileSync(icoPath).subarray(0, 4);
  assert.ok(
    icoHeader.equals(Buffer.from([0x00, 0x00, 0x01, 0x00])),
    'public/favicon.ico must have valid ICO header',
  );

  const requiredPngs = [
    'icons/favicon-16.png',
    'icons/favicon-32.png',
    'icons/favicon-48.png',
    'icons/apple-touch-icon.png',
    'icons/icon-192.png',
    'icons/icon-512.png',
    'icons/icon-maskable-512.png',
  ];
  const pngMagic = Buffer.from([
    0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a,
  ]);
  for (const rel of requiredPngs) {
    const filePath = path.join(publicDir, rel);
    assert.ok(fs.existsSync(filePath), `Missing public/${rel}`);
    assert.ok(
      fs.readFileSync(filePath).subarray(0, 8).equals(pngMagic),
      `Invalid PNG signature for public/${rel}`,
    );
  }

  const requiredSvgs = [
    'brand/Tronee-logo-ngang.svg',
    'brand/Tronee-logo-ngang-nen-toi.svg',
    'brand/Tronee-favicon.svg',
    'brand/Tronee-bieu-tuong.svg',
  ];
  for (const rel of requiredSvgs) {
    const filePath = path.join(publicDir, rel);
    assert.ok(fs.existsSync(filePath), `Missing public/${rel}`);
    const svg = fs.readFileSync(filePath, 'utf8');
    assert.ok(svg.includes('<svg'), `Invalid SVG root in public/${rel}`);
    assert.ok(
      svg.includes('<title>Tronee</title>'),
      `Missing accessible title in public/${rel}`,
    );
    assert.ok(
      svg.includes('#D9B46A') && svg.includes('#9C7A3C'),
      `Missing two-tone gold fills in public/${rel}`,
    );
    assert.ok(
      !/<script\b/i.test(svg),
      `Unexpected script tag in public/${rel}`,
    );
  }
});

test('src, index.html, and public manifests contain no forbidden brand §7.4 separator characters', () => {
  const forbidden = buildForbiddenPattern();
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

  // D57-157 baseline note: develop a4aa47fc has two pre-existing middot literals
  // in src/App.tsx owned by Integrator (tracked separately by lane webws).
  // Any other line in App.tsx or any other file must fail immediately.
  const knownDevelopBaselineAppLines = new Set([
    `: (heading?.textContent ?? 'Trang') + ' ${String.fromCodePoint(0x00b7)} Tronee';`,
    `<Link to="/" aria-label="Tronee ${String.fromCodePoint(0x00b7)} Trang chủ" className="brand">`,
  ]);

  const violations: string[] = [];
  for (const filePath of targets) {
    const rel = path.relative(webRoot, filePath);
    const lines = fs.readFileSync(filePath, 'utf8').split(/\r?\n/);
    for (let i = 0; i < lines.length; i += 1) {
      const line = lines[i] ?? '';
      if (!forbidden.test(line)) continue;
      if (
        rel === 'src/App.tsx' &&
        knownDevelopBaselineAppLines.has(line.trim())
      ) {
        continue;
      }
      violations.push(`${rel}:${i + 1}: ${line.trim()}`);
    }
  }

  assert.deepEqual(
    violations,
    [],
    `Found forbidden brand §7.4 separators:\n${violations.join('\n')}`,
  );
});
