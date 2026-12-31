// End-to-end checks in a real (headless) browser:   node tools/e2e/run.mjs
// Needs Node 22+, the .NET SDK, and Edge or Chrome (or BROWSER_PATH). Starts its own app on a COPY of
// SampleContent, so uploads and other changes never touch the real folder. Exit code 1 if any check fails.
// Optional: E2E_APP_PORT (default 5197), E2E_DEBUG_PORT (default 9333).

import { cpSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, truncateSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { extname, join } from 'node:path';
import browse from './browse.mjs';
import dialog from './dialog.mjs';
import operations from './operations.mjs';
import unit from './unit.mjs';
import large from './large.mjs';
import { connect, projectDir, startApp, startBrowser } from './lib.mjs';

// node tools/e2e/run.mjs [suite...]   (default: all)
const all = { unit, browse, dialog, operations, large };
const wanted = process.argv.slice(2);
const suites = Object.fromEntries(Object.entries(all).filter(([name]) => !wanted.length || wanted.includes(name)));

// Keep fixture byte sizes stable across Git's checkout line-ending conversions.
const textExtensions = new Set(['.csv', '.md', '.svg', '.txt']);
function normalizeTextFiles(directory) {
  for (const entry of readdirSync(directory, { withFileTypes: true })) {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) normalizeTextFiles(path);
    else if (entry.isFile() && textExtensions.has(extname(entry.name))) {
      const content = readFileSync(path, 'utf8');
      const normalized = content.replace(/\r\n/g, '\n');
      if (normalized !== content) writeFileSync(path, normalized);
    }
  }
}

const work = mkdtempSync(join(tmpdir(), 'tp-e2e-'));
const root = join(work, 'root');
cpSync(join(projectDir, 'SampleContent'), root, { recursive: true });
normalizeTextFiles(root);
const uploadFile = join(work, 'e2e-upload.txt');
writeFileSync(uploadFile, 'uploaded by the end-to-end checks\n');
const bigFile = join(work, 'too-big.bin');              // one byte over the default MaxUploadBytes; never sent
writeFileSync(bigFile, '');
truncateSync(bigFile, 200_000_001);
const folder = join(work, 'a folder');
mkdirSync(folder);

let app, browser, page;
try {
  console.log('Starting the app (dotnet run) and a headless browser…');
  app = await startApp({ port: Number(process.env.E2E_APP_PORT ?? 5197), root, stateDirectory: join(work, 'state') });
  browser = await startBrowser({ port: Number(process.env.E2E_DEBUG_PORT ?? 9333) });
  page = await connect(browser.port);

  for (const [name, suite] of Object.entries(suites)) {
    console.log(`\n# ${name}`);
    try {
      await suite(page, { baseUrl: app.url, uploadFile, bigFile, folder, root });
    } catch (e) {
      page.check(`${name} stopped early`, false, e.message);
    }
  }
  console.log(`\n${page.failures ? `${page.failures} check(s) FAILED` : 'All checks passed.'}`);
  process.exitCode = page.failures ? 1 : 0;
} catch (e) {
  console.error(e.message);
  process.exitCode = 1;
} finally {
  page?.close();
  await browser?.stop();
  app?.stop();
  rmSync(work, { recursive: true, force: true });
}
