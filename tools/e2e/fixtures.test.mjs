import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { copySampleContent } from './fixtures.mjs';

test('sample copy normalizes CRLF without changing the source or extra binary files', t => {
  const work = mkdtempSync(join(tmpdir(), 'tp-fixtures-'));
  t.after(() => rmSync(work, { recursive: true, force: true }));
  const source = join(work, 'source');
  const destination = join(work, 'copy');
  const files = {
    'readme.txt': 'sample\n',
    'data/numbers.csv': 'id,name\n',
    'docs/annual-report-2025.txt': 'Annual report 2025\n==================\nRevenue up, bugs down.\n',
    'docs/meeting notes.md': '# Meeting notes\n\n- Ship the file browser\n- Review search performance\n',
    'docs/archive/2024/q4-summary.txt': 'Q4 2024 summary: archived.\n',
    'images/circle.svg': '<svg/>\n',
  };
  for (const [name, content] of Object.entries(files)) {
    const path = join(source, name);
    mkdirSync(dirname(path), { recursive: true });
    writeFileSync(path, content.replace(/\n/g, '\r\n'));
  }
  const binary = Buffer.from([0, 13, 10, 255]);
  const extra = join(source, 'extra', 'binary.bin');
  mkdirSync(dirname(extra), { recursive: true });
  writeFileSync(extra, binary);

  copySampleContent(source, destination);

  let total = 0;
  for (const [name, content] of Object.entries(files)) {
    const original = readFileSync(join(source, name));
    const copied = readFileSync(join(destination, name));
    assert.deepEqual(original, Buffer.from(content.replace(/\n/g, '\r\n')));
    assert.deepEqual(copied, Buffer.from(content));
    if (name.startsWith('docs/')) total += copied.length;
  }
  assert.equal(total, 157);
  assert.deepEqual(readFileSync(join(destination, 'extra', 'binary.bin')), binary);
});