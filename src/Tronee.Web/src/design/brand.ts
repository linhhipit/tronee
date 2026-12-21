export const BRAND_COLORS = {
  gold: '#D9B46A',
  goldDark: '#9C7A3C',
  goldText: '#7D5F26',
  goldHover: '#CFA65A',
  ink: '#2B2416',
  cream: '#FAF6EC',
  surface: '#F1EEE6',
  border: '#E8E1D2',
  muted: '#5C5040',
  white: '#FFFFFF',
  darkCard: '#3A3120',
  darkMuted: '#CFC4AE',
  darkBorder: '#4A3F2B',
} as const;

export const BRAND_THEME_COLOR = {
  light: BRAND_COLORS.cream,
  dark: BRAND_COLORS.ink,
  manifest: BRAND_COLORS.ink,
} as const;

export const BRAND_ASSETS = {
  faviconIco: '/favicon.ico',
  faviconSvg: '/brand/Tronee-favicon.svg',
  symbolSvg: '/brand/Tronee-bieu-tuong.svg',
  logoHorizontalLight: '/brand/Tronee-logo-ngang.svg',
  logoHorizontalDark: '/brand/Tronee-logo-ngang-nen-toi.svg',
  manifest: '/site.webmanifest',
} as const;

function buildCodePointTokenPattern(
  codePoint: number,
  namedEntities: readonly string[] = [],
): string {
  const literal = String.fromCodePoint(codePoint);
  const hexMin = codePoint.toString(16);
  const hex4 = hexMin.padStart(4, '0');
  const dec = codePoint.toString(10);

  const forms = [
    literal,
    `\\\\u(?:${hex4}|\\{0*${hexMin}\\})`,
    `\\\\x\\{0*${hexMin}\\}`,
    `&#0*${dec};`,
    `&#x0*${hexMin};`,
    codePoint <= 0xff
      ? `\\\\(?:0+${hexMin}(?![0-9a-f])|${hexMin}(?=[ \\t"';]|$))`
      : `\\\\0*${hexMin}(?![0-9a-f])`,
  ];

  if (codePoint <= 0xff) {
    forms.push(`\\\\x${hexMin}`);
  }

  for (const name of namedEntities) {
    forms.push(`&${name};`);
  }

  return `(?:${forms.join('|')})`;
}

const ALWAYS_FORBIDDEN_TOKENS = [
  buildCodePointTokenPattern(0x00b7, ['middot', 'centerdot']),
  buildCodePointTokenPattern(0x2027),
  buildCodePointTokenPattern(0x2219),
  buildCodePointTokenPattern(0x22c5, ['sdot']),
  buildCodePointTokenPattern(0x30fb),
].join('|');

const BULLET_TOKEN = buildCodePointTokenPattern(0x2022, ['bull', 'bullet']);

// Block HTML/JSX boundaries start a new visual line; inline tags and inline JSX
// string expressions stay on the same visual line so nested U+2022 separators
// inside inline markup are detected while leading list bullets stay valid.
const BLOCK_ELEMENT_TAG_REGEX =
  /<\/?(?:li|ul|ol|p|div|section|article|header|footer|main|aside|nav|h[1-6]|tr|td|th|dt|dd|blockquote|pre|br|hr)\b[^<>]*>/gi;

const INLINE_ELEMENT_TAG_REGEX =
  /<\/?(?:[A-Za-z][A-Za-z0-9.:_-]*(?:\s[^<>]*?)?)?\/?>/g;

const JSX_INLINE_STRING_EXPR_REGEX = /\{\s*(['"`])([^'"`\r\n]*)\1\s*\}/g;

function normalizeVisualLines(text: string): string {
  return text
    .replace(BLOCK_ELEMENT_TAG_REGEX, '\n')
    .replace(INLINE_ELEMENT_TAG_REGEX, '')
    .replace(JSX_INLINE_STRING_EXPR_REGEX, '$2');
}

// HUONG-DAN-THUONG-HIEU.md §7.4:
// - U+00B7, U+2027, U+2219, U+22C5, U+30FB (and their escapes) are forbidden anywhere.
// - U+2022 (and its escapes) is forbidden only when used as an inline separator
//   between two visible text segments on the same visual line; leading list bullets
//   (line start, <li> start, or string start after whitespace) are allowed.
const INLINE_BULLET_PATTERN = `(?<=[^\\s"'\`\\[({][^\\r\\n\\S]*)${BULLET_TOKEN}(?=[^\\r\\n\\S]*[^\\s"'\`\\])}])`;

const ALWAYS_FORBIDDEN_REGEX = new RegExp(ALWAYS_FORBIDDEN_TOKENS, 'gi');
const INLINE_BULLET_REGEX = new RegExp(INLINE_BULLET_PATTERN, 'gi');

export const FORBIDDEN_BRAND_SEPARATOR_REGEX = new RegExp(
  `${ALWAYS_FORBIDDEN_TOKENS}|${INLINE_BULLET_PATTERN}`,
  'gi',
);

export function findForbiddenBrandSeparators(text: string): string[] {
  const alwaysMatches = text.match(ALWAYS_FORBIDDEN_REGEX) ?? [];
  const inlineBulletMatches =
    normalizeVisualLines(text).match(INLINE_BULLET_REGEX) ?? [];
  return [...alwaysMatches, ...inlineBulletMatches];
}
