import { cpSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

// Only normalize the known text fixtures, not arbitrary files added to SampleContent.
const sampleFiles = [
  'readme.txt',
  'data/numbers.csv',
  'docs/annual-report-2025.txt',
  'docs/meeting notes.md',
  'docs/archive/2024/q4-summary.txt',
  'images/circle.svg',
];

export function copySampleContent(source, destination) {
  cpSync(source, destination, { recursive: true });
  for (const name of sampleFiles) {
    const path = join(destination, name);
    const content = readFileSync(path, 'utf8');
    writeFileSync(path, content.replace(/\r\n/g, '\n'));
  }
}