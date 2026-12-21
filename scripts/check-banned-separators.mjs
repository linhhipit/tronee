import { isUtf8 } from 'node:buffer';
import { readFileSync, readdirSync } from 'node:fs';
import { join, relative, sep } from 'node:path';

const appDirectories = ['src/Tronee.Web', 'src/Tronee.Mobile'];
const generatedDirectories = new Set(['node_modules', 'dist', 'build', '.expo', 'coverage']);
const apiDirectory = 'src/Tronee.Api';

const forbiddenCodes = new Set([0x00b7, 0x2027, 0x2219, 0x22c5, 0x30fb, 0x2022]);
const namedReferences = new Map([
  ['&middot', 0x00b7],
  ['&middot;', 0x00b7],
  ['&CenterDot;', 0x00b7],
  ['&centerdot;', 0x00b7],
  ['&sdot;', 0x22c5],
  ['&bull;', 0x2022],
  ['&bullet;', 0x2022],
]);
const separatorTokens = new RegExp([
  /[\u00b7\u2027\u2219\u22c5\u30fb\u2022]/,
  /(?<named>&(?:middot;?|CenterDot;|centerdot;|sdot;|bull;|bullet;))/,
  /&#(?<decimal>\d+);?/,
  /&#[xX](?<htmlHex>[\da-fA-F]+);?/,
  /\\u(?<fixedHex>[\da-fA-F]{4})/,
  /\\x(?<shortHex>[\da-fA-F]{2})/,
  /\\[ux]\{(?<bracedHex>[\da-fA-F]+)\}/,
  /\\(?<cssHex>[\da-fA-F]{1,6})[ \t\f]?/,
].map((pattern) => pattern.source).join('|'), 'gu');

function listFiles(directory, { optional = false, skipDirectories = new Set() } = {}) {
  let entries;
  try {
    entries = readdirSync(directory, { withFileTypes: true });
  } catch (error) {
    if (optional && error.code === 'ENOENT' && error.path === directory) return [];
    throw error;
  }
  return entries.flatMap((entry) => {
    const path = join(directory, entry.name);
    if (entry.isFile()) return [path];
    if (entry.isDirectory() && !skipDirectories.has(entry.name)) {
      return listFiles(path, { skipDirectories });
    }
    return [];
  });
}

function isApiSample(path) {
  const withinApi = relative(apiDirectory, path);
  if (/^(?:bin|obj)[\\/]/i.test(withinApi)) return false;

  // Match seed and example data named by directory or file, including PascalCase.
  const words = withinApi.replace(/([a-z\d])([A-Z])/g, '$1 $2').replaceAll('_', ' ');
  return /\b(?:seed(?:s|ing|ers?|data)?|sample(?:s|data)?|demo(?:s|data)?)\b/i.test(words);
}

function separatorCode(match) {
  const { named, decimal, htmlHex, fixedHex, shortHex, bracedHex, cssHex } = match.groups;
  if (named) return namedReferences.get(named);
  if (decimal || htmlHex) {
    const code = decimal ? Number.parseInt(decimal, 10) : Number.parseInt(htmlHex, 16);
    // Of the WHATWG Windows-1252 replacements, only 0x95 maps to a forbidden code point.
    return code === 0x95 ? 0x2022 : code;
  }
  const hex = fixedHex ?? shortHex ?? bracedHex ?? cssHex;
  return hex ? Number.parseInt(hex, 16) : match[0].codePointAt(0);
}

// Only the legacy named reference needs HTML attribute context. Numeric
// references take the same path in text and attributes, including JSX markup.
function* attributeValueRanges(text) {
  const startTag = /<[a-z][\w.:-]*(?=[\s/>])(?:[^<>"'{}]|"[^"]*"|'[^']*'|\{[^{}]*\})*>/gi;
  const attribute = /\s+[^\s"'<>/={}]+(?:\s*=\s*(?:(?<value>"[^"]*"|'[^']*'|[^\s"'<>`{}]+)|\{[^{}]*\}))?/gd;
  for (const tag of text.matchAll(startTag)) {
    for (const match of tag[0].matchAll(attribute)) {
      const range = match.indices.groups.value;
      if (range) yield range.map((offset) => tag.index + offset);
    }
  }
}

function checkFile(path) {
  const bytes = readFileSync(path);
  if (!isUtf8(bytes)) return 0;
  const text = bytes.toString('utf8').replace(/^\uFEFF/, '');
  if (/[\u0000-\u0008\u000b\u000e-\u001f]/.test(text)) return 0;

  let violations = 0;
  const values = attributeValueRanges(text);
  let value = values.next();
  const newlines = text.matchAll(/\r\n|\n|\r/g);
  let newline = newlines.next();
  let line = 1;
  let lineStart = 0;
  for (const match of text.matchAll(separatorTokens)) {
    const code = separatorCode(match);
    if (!forbiddenCodes.has(code)) continue;

    const offset = match.index;
    if (match.groups.named === '&middot' && /[a-z\d=]/i.test(text[offset + match[0].length] ?? '')) {
      while (!value.done && value.value[1] <= offset) value = values.next();
      if (!value.done && value.value[0] <= offset) continue;
    }
    while (!newline.done && newline.value.index < offset) {
      lineStart = newline.value.index + newline.value[0].length;
      line++;
      newline = newlines.next();
    }
    const column = [...text.slice(lineStart, offset)].length + 1;
    const unicode = code.toString(16).toUpperCase().padStart(4, '0');
    console.error(`${path.split(sep).join('/')}:${line}:${column} U+${unicode}`);
    violations++;
  }
  return violations;
}

const files = [
  ...appDirectories.flatMap((directory) => listFiles(directory, { skipDirectories: generatedDirectories })),
  ...listFiles('contracts', { optional: true }),
  ...listFiles(apiDirectory, { optional: true }).filter(isApiSample),
].sort();

const violations = files.reduce((total, file) => total + checkFile(file), 0);
process.exitCode = violations > 0 ? 1 : 0;
