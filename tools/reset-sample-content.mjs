// Puts SampleContent back to its original files:   node tools/reset-sample-content.mjs
// DELETES EVERYTHING in this project's SampleContent folder, including files you added, then writes the sample
// files again. It always works on that folder, whatever FileBrowser:RootPath says. The app can stay running.

import { lstatSync, mkdirSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '../SampleContent');

// Kept here rather than restored with git, so it also works in a copy without a repository. Line endings are always LF
// (template strings are, however this file is checked out), because the end-to-end checks expect these exact sizes.
const files = {
  'readme.txt': `Sample root for the file browser.
Point FileBrowser:RootPath (appsettings.json, env FileBrowser__RootPath, or --FileBrowser:RootPath=...) at any folder to browse it instead.
`,
  'data/numbers.csv': `id,name,value
1,alpha,10
2,beta,20
3,gamma,30
`,
  'docs/annual-report-2025.txt': `Annual report 2025
==================
Revenue up, bugs down.
`,
  'docs/meeting notes.md': `# Meeting notes

- Ship the file browser
- Review search performance
`,
  'docs/archive/2024/q4-summary.txt': `Q4 2024 summary: archived.
`,
  'images/circle.svg': `<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64"><circle cx="32" cy="32" r="28" fill="#2a6"/></svg>
`,
};

const existing = lstatSync(root, { throwIfNoEntry: false });
if (existing && !existing.isDirectory()) {      // lstat: a link or junction isn't a directory here
  console.error(`${root} is a link or a file, not a folder. Nothing was changed.`);
  process.exit(1);
}

// Empty the folder but keep the folder itself: a running app is watching it. Links inside are removed, not followed.
mkdirSync(root, { recursive: true });
for (const name of readdirSync(root)) {
  rmSync(join(root, name), { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
}
for (const [path, content] of Object.entries(files)) {
  const target = join(root, path);
  mkdirSync(dirname(target), { recursive: true });
  writeFileSync(target, content);
}
console.log(`Reset ${root}: ${Object.keys(files).length} files.`);
