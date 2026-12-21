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

export const HTML_BLOCK_TAGS: ReadonlySet<string> = new Set([
  'address',
  'article',
  'aside',
  'blockquote',
  'br',
  'dd',
  'details',
  'div',
  'dl',
  'dt',
  'fieldset',
  'figcaption',
  'figure',
  'footer',
  'form',
  'h1',
  'h2',
  'h3',
  'h4',
  'h5',
  'h6',
  'header',
  'hr',
  'li',
  'main',
  'nav',
  'ol',
  'p',
  'pre',
  'section',
  'summary',
  'table',
  'tbody',
  'td',
  'tfoot',
  'th',
  'thead',
  'tr',
  'ul',
]);

export const USER_VISIBLE_HTML_ATTRIBUTES: ReadonlySet<string> = new Set([
  'alt',
  'aria-label',
  'placeholder',
  'title',
]);

function buildCodePointTokenPattern(
  codePoint: number,
  namedEntities: readonly string[] = [],
): string {
  const literal = String.fromCodePoint(codePoint);
  const hexMin = codePoint.toString(16);
  const hex4 = hexMin.padStart(4, '0');
  const dec = codePoint.toString(10);

  // HTML character references may omit a trailing semicolon when followed by
  // a non-continuing boundary (non-digit for decimal, non-hex for hex,
  // non-alphanumeric for named references).
  const forms = [
    literal,
    `\\\\u(?:${hex4}|\\{0*${hexMin}\\})`,
    `\\\\x\\{0*${hexMin}\\}`,
    `&#0*${dec}(?:;|(?![0-9]))`,
    `&#x0*${hexMin}(?:;|(?![0-9a-f]))`,
    codePoint <= 0xff
      ? `\\\\(?:0+${hexMin}(?![0-9a-f])|${hexMin}(?=[ \\t"';]|$))`
      : `\\\\0*${hexMin}(?![0-9a-f])`,
  ];

  if (codePoint <= 0xff) {
    forms.push(`\\\\x${hexMin}`);
  }

  for (const name of namedEntities) {
    forms.push(`&${name}(?:;|(?![a-z0-9]))`);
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

// HUONG-DAN-THUONG-HIEU.md §7.4:
// - U+00B7, U+2027, U+2219, U+22C5, U+30FB (and their escapes/HTML refs) are
//   forbidden anywhere.
// - U+2022 (and its escapes/HTML refs) is forbidden only when used as an inline
//   separator between two visible text segments on the same visual line;
//   leading list bullets (line start, <li> start, or string start after
//   whitespace) are allowed.
const INLINE_BULLET_PATTERN = `(?<=[^\\s"'\`\\[({][^\\r\\n\\S]*)${BULLET_TOKEN}(?=[^\\r\\n\\S]*[^\\s"'\`\\])}])`;

export const ALWAYS_FORBIDDEN_BRAND_REGEX = new RegExp(
  ALWAYS_FORBIDDEN_TOKENS,
  'gi',
);
export const INLINE_BULLET_BRAND_REGEX = new RegExp(
  INLINE_BULLET_PATTERN,
  'gi',
);

export const FORBIDDEN_BRAND_SEPARATOR_REGEX = new RegExp(
  `${ALWAYS_FORBIDDEN_TOKENS}|${INLINE_BULLET_PATTERN}`,
  'gi',
);

const JSX_INLINE_STRING_EXPR_REGEX = /\{\s*(['"`])([^'"`\r\n]*)\1\s*\}/g;

type ParsedHtmlTag = {
  end: number;
  kind: 'comment' | 'declaration' | 'open' | 'close';
  name: string;
  selfClosing: boolean;
  visibleAttributes: Array<{ name: string; value: string }>;
};

function isAsciiLetter(ch: string | undefined): boolean {
  if (!ch) return false;
  const code = ch.charCodeAt(0);
  return (code >= 65 && code <= 90) || (code >= 97 && code <= 122);
}

function isTagNameChar(ch: string | undefined): boolean {
  if (!ch) return false;
  return /[A-Za-z0-9.:_-]/.test(ch);
}

function parseVisibleAttributes(
  rawAttrs: string,
): Array<{ name: string; value: string }> {
  const attrs: Array<{ name: string; value: string }> = [];
  let i = 0;
  const len = rawAttrs.length;
  while (i < len) {
    while (i < len && /\s/.test(rawAttrs[i] ?? '')) i += 1;
    if (i >= len || rawAttrs[i] === '/') break;
    const nameStart = i;
    while (i < len && !/[\s=/>]/.test(rawAttrs[i] ?? '')) i += 1;
    const name = rawAttrs.slice(nameStart, i).toLowerCase();
    while (i < len && /\s/.test(rawAttrs[i] ?? '')) i += 1;
    if (rawAttrs[i] !== '=') continue;
    i += 1;
    while (i < len && /\s/.test(rawAttrs[i] ?? '')) i += 1;
    if (i >= len) break;
    let value: string;
    const quote = rawAttrs[i];
    if (quote === '"' || quote === "'") {
      i += 1;
      const valStart = i;
      while (i < len && rawAttrs[i] !== quote) i += 1;
      value = rawAttrs.slice(valStart, i);
      if (i < len && rawAttrs[i] === quote) i += 1;
    } else {
      const valStart = i;
      while (i < len && !/[\s/>]/.test(rawAttrs[i] ?? '')) i += 1;
      value = rawAttrs.slice(valStart, i);
    }
    if (USER_VISIBLE_HTML_ATTRIBUTES.has(name)) {
      attrs.push({ name, value });
    }
  }
  return attrs;
}

function parseHtmlTag(html: string, start: number): ParsedHtmlTag | null {
  if (html.startsWith('<!--', start)) {
    const close = html.indexOf('-->', start + 4);
    return {
      end: close === -1 ? html.length : close + 3,
      kind: 'comment',
      name: '',
      selfClosing: true,
      visibleAttributes: [],
    };
  }

  const next = html[start + 1];
  if (next === '>') {
    return {
      end: start + 2,
      kind: 'open',
      name: '',
      selfClosing: false,
      visibleAttributes: [],
    };
  }
  if (next === '/' && html[start + 2] === '>') {
    return {
      end: start + 3,
      kind: 'close',
      name: '',
      selfClosing: false,
      visibleAttributes: [],
    };
  }

  const isClose = next === '/';
  const isDeclaration = next === '!';
  if (!isClose && !isDeclaration && !isAsciiLetter(next)) {
    return null;
  }
  if (isClose && !isAsciiLetter(html[start + 2])) {
    return null;
  }

  let quote: '"' | "'" | null = null;
  let endBracket = -1;
  for (let i = start + 1; i < html.length; i += 1) {
    const ch = html[i];
    if (quote) {
      if (ch === quote) quote = null;
      continue;
    }
    if (ch === '"' || ch === "'") {
      quote = ch;
      continue;
    }
    if (ch === '>') {
      endBracket = i;
      break;
    }
  }
  if (endBracket === -1) return null;

  if (isDeclaration) {
    return {
      end: endBracket + 1,
      kind: 'declaration',
      name: '',
      selfClosing: true,
      visibleAttributes: [],
    };
  }

  let cursor = start + (isClose ? 2 : 1);
  const nameStart = cursor;
  while (cursor < endBracket && isTagNameChar(html[cursor])) cursor += 1;
  const name = html.slice(nameStart, cursor).toLowerCase();
  const rest = html.slice(cursor, endBracket);
  const selfClosing = !isClose && /\/\s*$/.test(rest);
  const visibleAttributes = isClose ? [] : parseVisibleAttributes(rest);

  return {
    end: endBracket + 1,
    kind: isClose ? 'close' : 'open',
    name,
    selfClosing,
    visibleAttributes,
  };
}

export function extractHtmlVisualContent(html: string): {
  hasTags: boolean;
  visualText: string;
  visibleAttributes: Array<{ name: string; value: string }>;
} {
  let hasTags = false;
  const visibleAttributes: Array<{ name: string; value: string }> = [];
  const rawSegments: Array<{ kind: 'break' | 'text'; value: string }> = [];
  let rawTextMode: 'script' | 'style' | null = null;
  let textStart = 0;
  let i = 0;

  while (i < html.length) {
    if (rawTextMode) {
      const closePattern = new RegExp(`</${rawTextMode}\\s*>`, 'gi');
      closePattern.lastIndex = i;
      const match = closePattern.exec(html);
      if (!match) {
        i = html.length;
        textStart = i;
        break;
      }
      rawTextMode = null;
      i = match.index + match[0].length;
      textStart = i;
      continue;
    }

    if (html[i] === '<') {
      const tag = parseHtmlTag(html, i);
      if (tag) {
        hasTags = true;
        if (i > textStart) {
          rawSegments.push({ kind: 'text', value: html.slice(textStart, i) });
        }
        if (tag.visibleAttributes.length > 0) {
          visibleAttributes.push(...tag.visibleAttributes);
        }
        if (
          tag.kind === 'open' &&
          !tag.selfClosing &&
          (tag.name === 'script' || tag.name === 'style')
        ) {
          rawTextMode = tag.name;
          rawSegments.push({ kind: 'break', value: '\n' });
        } else if (HTML_BLOCK_TAGS.has(tag.name)) {
          rawSegments.push({ kind: 'break', value: '\n' });
        }
        i = tag.end;
        textStart = i;
        continue;
      }
    }
    i += 1;
  }

  if (!rawTextMode && textStart < html.length) {
    rawSegments.push({ kind: 'text', value: html.slice(textStart) });
  }

  if (!hasTags) {
    return {
      hasTags: false,
      visualText: html,
      visibleAttributes,
    };
  }

  const out: string[] = [];
  for (const seg of rawSegments) {
    if (seg.kind === 'break') {
      out.push('\n');
    } else {
      // Inside HTML inline flow, source newlines collapse to a single space
      // while preserving line breaks emitted at block boundaries.
      const collapsed = seg.value
        .replace(JSX_INLINE_STRING_EXPR_REGEX, '$2')
        .replace(/\r?\n/g, ' ');
      out.push(collapsed);
    }
  }

  return {
    hasTags: true,
    visualText: out.join(''),
    visibleAttributes,
  };
}

export function findAlwaysForbiddenBrandSeparators(text: string): string[] {
  return text.match(ALWAYS_FORBIDDEN_BRAND_REGEX) ?? [];
}

export function findInlineBulletSeparators(visualText: string): string[] {
  return visualText.match(INLINE_BULLET_BRAND_REGEX) ?? [];
}

export function scanHtmlForForbiddenBrandSeparators(html: string): string[] {
  const alwaysMatches = findAlwaysForbiddenBrandSeparators(html);
  const { visualText, visibleAttributes } = extractHtmlVisualContent(html);
  const inlineMatches = findInlineBulletSeparators(visualText);
  const attrMatches: string[] = [];
  for (const attr of visibleAttributes) {
    attrMatches.push(...findInlineBulletSeparators(attr.value));
  }
  return [...alwaysMatches, ...inlineMatches, ...attrMatches];
}

export function findForbiddenBrandSeparators(text: string): string[] {
  const alwaysMatches = findAlwaysForbiddenBrandSeparators(text);
  const { hasTags, visualText, visibleAttributes } =
    extractHtmlVisualContent(text);
  const inlineMatches = findInlineBulletSeparators(
    hasTags ? visualText : text.replace(JSX_INLINE_STRING_EXPR_REGEX, '$2'),
  );
  const attrMatches: string[] = [];
  for (const attr of visibleAttributes) {
    attrMatches.push(...findInlineBulletSeparators(attr.value));
  }
  return [...alwaysMatches, ...inlineMatches, ...attrMatches];
}
