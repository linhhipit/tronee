import { isUtf8 } from 'node:buffer';
import { execFileSync } from 'node:child_process';
import { closeSync, lstatSync, mkdtempSync, openSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, relative, sep } from 'node:path';

const apiDirectory = 'src/Tronee.Api';
const sourceDirectories = ['src/Tronee.Web', 'src/Tronee.Mobile', 'contracts', apiDirectory];

// These are source patterns. A match can be followed by any character.
const separatorForms = [
  { hex: 'b7', decimal: '183', name: 'MIDDLE DOT', entities: 'middot|centerdot' },
  { hex: '2022', decimal: '8226|149', name: 'BULLET', entities: 'bull', htmlHex: '2022|95' },
  { hex: '2027', decimal: '8231', name: 'HYPHENATION POINT' },
  { hex: '2219', decimal: '8729', name: 'BULLET OPERATOR' },
  { hex: '22c5', decimal: '8901', name: 'DOT OPERATOR', entities: 'sdot' },
  { hex: '30fb', decimal: '12539', name: 'KATAKANA MIDDLE DOT' },
];

const separatorTokens = new RegExp(separatorForms.map(({ hex, decimal, name, entities, htmlHex = hex }) => {
  const patterns = [
    String.fromCodePoint(Number.parseInt(hex, 16)),
    String.raw`\\[xu]?\{?0*${hex}`,
    String.raw`\\n\{${name}\}`,
    `&#0*(?:${decimal})`,
    `&#x0*(?:${htmlHex})`,
  ];
  if (entities) patterns.push(`&(?:amp;)*(?:${entities})`);
  return `(?<u${hex}>${patterns.join('|')})`;
}).join('|'), 'giu');

function trackedFiles() {
  // A file descriptor also works in offline runners that block IPC sockets.
  const temporaryDirectory = mkdtempSync(join(tmpdir(), 'tronee-tracked-files-'));
  const listing = join(temporaryDirectory, 'paths');
  try {
    const output = openSync(listing, 'w');
    try {
      execFileSync('git', ['ls-files', '-z', '--', ...sourceDirectories], {
        stdio: ['ignore', output, 'inherit'],
      });
    } finally {
      closeSync(output);
    }
    return new Set(readFileSync(listing, 'utf8').split('\0').filter(Boolean));
  } finally {
    rmSync(temporaryDirectory, { recursive: true, force: true });
  }
}

function isApiSample(path) {
  const withinApi = relative(apiDirectory, path);
  if (/^(?:bin|obj)[\\/]/i.test(withinApi)) return false;

  // Match seed and example data named by directory or file, including PascalCase.
  const words = withinApi.replace(/([a-z\d])([A-Z])/g, '$1 $2').replaceAll('_', ' ');
  return /\b(?:seed(?:s|ing|ers?|data)?|sample(?:s|data)?|demo(?:s|data)?)\b/i.test(words);
}

function checkFile(path) {
  if (!lstatSync(path, { throwIfNoEntry: false })?.isFile()) return 0;
  const bytes = readFileSync(path);
  if (!isUtf8(bytes)) return 0;
  const text = bytes.toString('utf8').replace(/^\uFEFF/, '');
  if (/[\u0000-\u0008\u000b\u000e-\u001f]/.test(text)) return 0;

  let violations = 0;
  const newlines = text.matchAll(/\r\n|\n|\r/g);
  let newline = newlines.next();
  let line = 1;
  let lineStart = 0;
  for (const match of text.matchAll(separatorTokens)) {
    const offset = match.index;
    while (!newline.done && newline.value.index < offset) {
      lineStart = newline.value.index + newline.value[0].length;
      line++;
      newline = newlines.next();
    }
    const column = [...text.slice(lineStart, offset)].length + 1;
    const [group] = Object.entries(match.groups).find(([, value]) => value !== undefined);
    const unicode = group.slice(1).toUpperCase().padStart(4, '0');
    console.error(`${path.split(sep).join('/')}:${line}:${column} U+${unicode}`);
    violations++;
  }
  return violations;
}

const files = [...trackedFiles()]
  .filter((path) => !path.startsWith(apiDirectory + '/') || isApiSample(path))
  .sort();

const violations = files.reduce((total, file) => total + checkFile(file), 0);
process.exitCode = violations > 0 ? 1 : 0;
