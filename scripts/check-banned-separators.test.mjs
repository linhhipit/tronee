import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { closeSync, mkdirSync, mkdtempSync, openSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const checker = fileURLToPath(new URL('./check-banned-separators.mjs', import.meta.url));

function scan(t, files) {
  const root = mkdtempSync(join(tmpdir(), 'tronee-separators-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));

  const sourceFiles = {
    'src/Tronee.Web/index.html': '',
    'src/Tronee.Web/src/App.tsx': '',
    'src/Tronee.Mobile/app.json': '{}',
    'src/Tronee.Mobile/src/App.tsx': '',
    ...files,
  };
  for (const [name, content] of Object.entries(sourceFiles)) {
    const path = join(root, name);
    mkdirSync(dirname(path), { recursive: true });
    writeFileSync(path, content);
  }

  // Capture diagnostics through a file descriptor, which works without IPC sockets.
  const diagnostics = join(root, 'stderr.log');
  const fd = openSync(diagnostics, 'w');
  try {
    const result = spawnSync(process.execPath, [checker], {
      cwd: root,
      stdio: ['ignore', 'ignore', fd],
    });
    assert.ifError(result.error);
    return { status: result.status, stderr: readFileSync(diagnostics, 'utf8') };
  } finally {
    closeSync(fd);
  }
}

for (const [source, code] of [
  ['\u00B7', 'U+00B7'],
  ['\u2027', 'U+2027'],
  ['\u2219', 'U+2219'],
  ['\u22C5', 'U+22C5'],
  ['\u30FB', 'U+30FB'],
  ['\u2022', 'U+2022'],
  ['&middot;', 'U+00B7'],
  ['&#183;', 'U+00B7'],
  ['&#xb7;', 'U+00B7'],
  [String.raw`\u00B7`, 'U+00B7'],
  [String.raw`\x{B7}`, 'U+00B7'],
  [String.raw`\00b7`, 'U+00B7'],
]) {
  test(`blocks ${JSON.stringify(source)} as ${code}`, (t) => {
    const path = 'src/Tronee.Web/src/labels.css';
    const result = scan(t, { [path]: `/* labels */\r\ncontent: "Phòng ${source} Giá";\n` });
    assert.equal(result.status, 1);
    assert.equal(result.stderr.trim(), `${path}:2:17 ${code}`);
  });
}

test('reports every violation across the selected product paths', (t) => {
  const files = {
    'src/Tronee.Web/index.html': '<title>A · B · C</title>',
    'src/Tronee.Web/public/banner.svg': '<text>A · B</text>',
    'src/Tronee.Mobile/src/i18n/vi.json': '{"label":"A·B"}',
    'src/Tronee.Mobile/app.json': '{"name":"A·B"}',
    'contracts/openapi/listings.yaml': 'example: A · B',
    'src/Tronee.Api/Infrastructure/Seeding/Rooms.cs': 'var title = "A·B";',
    'src/Tronee.Api/Features/Property/RoomSampleData.json': '["A·B"]',
  };
  const result = scan(t, files);
  assert.equal(result.status, 1);
  assert.deepEqual(result.stderr.trim().split('\n').sort(), [
    'contracts/openapi/listings.yaml:1:12 U+00B7',
    'src/Tronee.Api/Features/Property/RoomSampleData.json:1:4 U+00B7',
    'src/Tronee.Api/Infrastructure/Seeding/Rooms.cs:1:15 U+00B7',
    'src/Tronee.Mobile/app.json:1:11 U+00B7',
    'src/Tronee.Mobile/src/i18n/vi.json:1:12 U+00B7',
    'src/Tronee.Web/index.html:1:10 U+00B7',
    'src/Tronee.Web/index.html:1:14 U+00B7',
    'src/Tronee.Web/public/banner.svg:1:9 U+00B7',
  ]);
});

const codePoints = [0x00b7, 0x2027, 0x2219, 0x22c5, 0x30fb, 0x2022];

for (const [name, encode] of [
  ['fixed Unicode', (hex) => '\\u' + hex],
  ['braced Unicode', (hex) => '\\u{00' + hex + '}'],
  ['decimal HTML', (_hex, code) => '&#000' + code + ';'],
  ['hexadecimal HTML', (hex) => '&#X00' + hex.toLowerCase() + ';'],
  ['braced hexadecimal', (hex) => '\\x{00' + hex + '}'],
  ['CSS', (hex) => '\\' + hex.toLowerCase()],
  ['CSS with a terminator', (hex) => '\\00' + hex + '\t'],
]) {
  test('blocks all separators encoded as ' + name, (t) => {
    const path = 'src/Tronee.Web/src/escaped-labels.css';
    const hexCodes = codePoints.map((code) => code.toString(16).toUpperCase().padStart(4, '0'));
    const content = hexCodes.map((hex, index) => '"A' + encode(hex, codePoints[index]) + 'Giá"').join('\n');
    const expected = hexCodes.map((hex, index) => path + ':' + (index + 1) + ':3 U+' + hex);
    const result = scan(t, { [path]: content });
    assert.equal(result.status, 1);
    assert.deepEqual(result.stderr.trim().split('\n'), expected);
  });
}

test('reports the decoded separator and source column in JSON i18n', (t) => {
  const path = 'src/Tronee.Mobile/src/i18n/vi.json';
  const result = scan(t, {
    [path]: '{"title":"Phòng \\u22c5 Giá","price":"A\\u2022B","item":"\\u2022 Tùy chọn"}',
  });
  assert.equal(result.status, 1);
  assert.deepEqual(result.stderr.trim().split('\n'), [
    path + ':1:17 U+22C5',
    path + ':1:39 U+2022',
    path + ':1:56 U+2022',
  ]);
});

test('allows normal punctuation, semantic lists, binary assets and internal files', (t) => {
  const result = scan(t, {
    'src/Tronee.Web/src/labels.txt': 'Phòng 2. Giá 3.000 - Hợp lệ ⸱\n',
    'src/Tronee.Web/src/list.html': '<ul><li>Tính năng</li><li>Tùy chọn</li></ul>',
    'src/Tronee.Web/src/escaped-labels.css': [
      '"A\\20270 Giá"',
      '"A\\22190 Giá"',
      '"A\\001830 Giá"',
      '"A\\u{20270} Giá"',
      '"A&#x22190; Giá"',
      '"A&#0001830; Giá"',
      '"A\\x{22C50} Giá"',
    ].join('\n'),
    'src/Tronee.Web/public/asset.bin': Buffer.from([0, 0xc2, 0xb7]),
    'src/Tronee.Web/public/invalid-utf8.bin': Buffer.from([0xff, 0xc2, 0xb7]),
    'src/Tronee.Api/README.md': 'Nội bộ · API',
    'docs/business-flow.md': 'Tài liệu · nội bộ',
    'tests/Tronee.UnitTests/ExampleTests.cs': 'Kiểm thử · nội bộ',
  });
  assert.equal(result.status, 0);
  assert.equal(result.stderr, '');
});

test('blocks the reviewed JSX cases without reconstructing rendered lines', (t) => {
  const path = 'src/Tronee.Web/src/labels.tsx';
  const result = scan(t, {
    [path]: [
      '<p>A &middotFoo B</p>',
      '<p>Phòng <span>&#8226</span><span>302</span></p>',
      '<p>Phòng {showPrice && <span>• Giá</span>}</p>',
      '<p>Phòng',
      '  <span>•</span>',
      '  <span>302</span></p>',
    ].join('\n'),
  });
  assert.equal(result.status, 1);
  assert.deepEqual(result.stderr.trim().split('\n'), [
    path + ':1:6 U+00B7',
    path + ':2:16 U+2022',
    path + ':3:30 U+2022',
    path + ':5:9 U+2022',
  ]);
});

test('blocks bullet representations throughout Web and Mobile source and samples', (t) => {
  const files = {
    'src/Tronee.Web/templates/room.html': '&bull; &bullet; &#x2022 &#8226',
    'src/Tronee.Mobile/samples/room.json': '"• \\u2022"',
    'src/Tronee.Mobile/index.ts': '"\\u{2022}";',
    'src/Tronee.Web/src/room.css': '"\\2022 ";',
    'src/Tronee.Web/src/mark.ts': '"\\xB7";',
  };
  const result = scan(t, files);
  assert.equal(result.status, 1);
  assert.deepEqual(result.stderr.trim().split('\n'), [
    'src/Tronee.Mobile/index.ts:1:2 U+2022',
    'src/Tronee.Mobile/samples/room.json:1:2 U+2022',
    'src/Tronee.Mobile/samples/room.json:1:4 U+2022',
    'src/Tronee.Web/src/mark.ts:1:2 U+00B7',
    'src/Tronee.Web/src/room.css:1:2 U+2022',
    'src/Tronee.Web/templates/room.html:1:1 U+2022',
    'src/Tronee.Web/templates/room.html:1:8 U+2022',
    'src/Tronee.Web/templates/room.html:1:17 U+2022',
    'src/Tronee.Web/templates/room.html:1:25 U+2022',
  ]);
});

test('applies HTML character reference rules separately to text and attributes', (t) => {
  const path = 'src/Tronee.Web/index.html';
  const result = scan(t, {
    [path]: [
      '<p title="&middotx" data-skip=&middot=1>&middot=1</p>',
      '<p title="&middot!" aria-label="&middot;">ok</p>',
      '<p title="&#0008226x" data-hex=&#x00022c5>ok</p>',
      '<p title="&centerdot &sdot" data-yes="&CenterDot; &sdot;">&centerdot &sdot</p>',
      '<p title="a > b',
      ' &middotx">&middotFoo</p>',
    ].join('\n'),
  });
  assert.equal(result.status, 1);
  assert.deepEqual(result.stderr.trim().split('\n'), [
    path + ':1:41 U+00B7',
    path + ':2:11 U+00B7',
    path + ':2:33 U+00B7',
    path + ':3:11 U+2022',
    path + ':3:32 U+22C5',
    path + ':4:39 U+00B7',
    path + ':4:51 U+22C5',
    path + ':6:12 U+00B7',
  ]);
});

test('blocks Windows-1252 bullet references in HTML text and attributes', (t) => {
  const path = 'src/Tronee.Web/index.html';
  const references = ['&#149;', '&#149', '&#0149;', '&#0149', '&#x95;', '&#x95', '&#X0095;', '&#X0095'];
  const result = scan(t, {
    [path]: references.map((ref) => '<p title="' + ref + ' spacing">A ' + ref + ' B</p>').join('\n'),
  });
  assert.equal(result.status, 1);
  assert.deepEqual(result.stderr.trim().split('\n'), references.flatMap((ref, index) => [
    path + ':' + (index + 1) + ':11 U+2022',
    path + ':' + (index + 1) + ':' + (ref.length + 23) + ' U+2022',
  ]));
});

test('blocks direct HTML references before whitespace and keeps the full digit sequence', (t) => {
  const path = 'src/Tronee.Web/index.html';
  const result = scan(t, {
    [path]: [
      '<p>&#8226 Phòng</p>',
      '<p>&middot Phòng</p>',
      '<p>&sdot; Phòng</p>',
      '<p>&centerdot; Phòng</p>',
      '<p title="&#1490 &#x95a">&#1490 &#x95a &#148; &#x94;</p>',
    ].join('\n'),
    'src/Tronee.Web/src/escapes.ts': '"\\x95 \\u0095 \\u{0095}";',
    'src/Tronee.Web/src/escapes.css': 'span::after { content: "\\95 "; }',
  });
  assert.equal(result.status, 1);
  assert.deepEqual(result.stderr.trim().split('\n'), [
    path + ':1:4 U+2022',
    path + ':2:4 U+00B7',
    path + ':3:4 U+22C5',
    path + ':4:4 U+00B7',
  ]);
});
