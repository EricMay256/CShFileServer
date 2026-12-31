// Browsing, search, history and upload inside the open dialog.

import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';

/** With what the system has: Windows' own tar.exe reads zips (Git Bash's tar, which may come first in PATH, doesn't). */
const unzip = (zip, into) => process.platform === 'win32'
  ? execFileSync(join(process.env.SystemRoot, 'System32/tar.exe'), ['-xf', zip, '-C', into])
  : execFileSync('unzip', ['-q', zip, '-d', into]);

export default async function browse(page, { baseUrl, uploadFile, bigFile, folder, root, downloads }) {
  const rows = `[...document.querySelectorAll('.rows a.name')].map(a => a.textContent)`;

  await page.goto(`${baseUrl}/?open=1`);
  await page.waitFor(`document.querySelector('.rows a.name')`, 'root listing');
  page.check('root listing rendered', (await page.evaluate(`return ${rows}`)).includes('docs'));

  // docs holds 61 + 69 + 27 bytes in three files (one of them in archive/2024): counted by the background scan,
  // which the page polls for while it's still running.
  const docsSize = `document.querySelector('.rows a[data-nav="docs"]')?.closest('.row').querySelector('.folder-size:not(.counting)')`;
  await page.waitFor(docsSize, 'docs folder total', 15_000);
  page.check('a folder shows the total size of everything inside it',
    await page.evaluate(`return ${docsSize}.textContent === '157 B' && ${docsSize}.title === '3 files, 2 folders inside'`),
    await page.evaluate(`return ${docsSize}.textContent + ' / ' + ${docsSize}.title`));

  await page.clickOn('.rows a.name.dir[data-nav="docs"]');
  await page.waitFor(`location.search === '?open=1&path=docs' && document.querySelector('.rows a.name.dir[data-nav="docs/archive"]')`, 'docs folder');
  page.check('clicking a folder pushes ?open=1&path=docs and shows it', true, await page.evaluate(`return ${rows}.join(', ')`));

  // A real click and a real download, unpacked by a different zip program than the one that wrote it.
  await page.send('Browser.setDownloadBehavior', { behavior: 'allow', downloadPath: downloads });
  await page.clickOn('.toolbar a[download]');
  const zip = join(downloads, 'docs.zip');
  for (const end = Date.now() + 10_000; !existsSync(zip) && Date.now() < end;) await new Promise(r => setTimeout(r, 50));
  const unpacked = join(downloads, 'docs');
  mkdirSync(unpacked);
  unzip(zip, unpacked);
  const files = readdirSync(unpacked, { recursive: true, withFileTypes: true }).filter(e => e.isFile()).map(e => e.name).sort();
  page.check('Download zip saves the folder with its subfolders',
    files.join() === 'annual-report-2025.txt,meeting notes.md,q4-summary.txt'
      && readFileSync(join(unpacked, 'archive/2024/q4-summary.txt')).equals(readFileSync(join(root, 'docs/archive/2024/q4-summary.txt'))),
    files.join(', '));

  await page.evaluate(`history.back()`);
  await page.waitFor(`location.search === '?open=1' && document.querySelector('.crumbs [aria-current]')?.textContent === 'Root'`, 'back to root');
  page.check('Back returns to the root listing', true);

  const middleClickLeftAlone = await page.evaluate(`
    const e = new MouseEvent('click', { bubbles: true, cancelable: true, button: 1 });
    document.querySelector('.rows a.name.dir').dispatchEvent(e);
    return !e.defaultPrevented`);
  page.check('middle-click is left to the browser (real href)', middleClickLeftAlone);

  await page.evaluate(`document.querySelector('.search-input').focus()`);
  await page.type('summ');
  page.check('no request before the debounce', (await page.evaluate(`return location.search`)) === '?open=1');
  await page.waitFor(`location.search === '?open=1&q=summ' && document.querySelector('.rows a.name')?.textContent === 'q4-summary.txt'`, 'debounced search');
  page.check('typing searches after the debounce: ?open=1&q=summ', true, await page.evaluate(`return document.querySelector('.status').textContent`));

  const historyLength = await page.evaluate(`return history.length`);
  await page.type('a');
  await page.waitFor(`location.search === '?open=1&q=summa'`, 'refined search');
  page.check('refining a search replaces the history entry', (await page.evaluate(`return history.length`)) === historyLength);

  await page.key('Escape');
  await page.waitFor(`location.search === '?open=1' && document.querySelector('.rows a.name.dir')`, 'cleared search');
  page.check('Esc clears the search and returns to the folder', await page.evaluate(`return document.getElementById('browser-dialog').open`));

  await page.setFiles('input[type=file]', [uploadFile]);
  await page.waitFor(`document.querySelector('.upload[data-status="done"]')`, 'upload done');
  await page.waitFor(`${rows}.includes('e2e-upload.txt')`, 'uploaded file in listing');
  page.check('upload through the file input shows Done and appears in the listing', true, await page.evaluate(`return document.querySelector('.status').textContent`));

  await page.setFiles('input[type=file]', [uploadFile]);
  await page.waitFor(`document.querySelector('.upload[data-status="failed"]')`, 'conflict');
  page.check('uploading the same name again fails with the server message', true,
    await page.evaluate(`return document.querySelector('.upload[data-status="failed"] .upload-status').textContent`));

  // The name is freed on the server, as if someone had moved the old file away.
  await page.evaluate(`return fetch('api/files?path=e2e-upload.txt', { method: 'DELETE' }).then(r => r.status)`);
  await page.evaluate(`[...document.querySelectorAll('.upload[data-status="failed"] button')].find(b => b.textContent === 'Retry' && !b.hidden).click()`);
  await page.waitFor(`document.querySelectorAll('.upload[data-status="done"]').length === 2 && !document.querySelector('.upload[data-status="failed"]')`, 'retried upload');
  page.check('Retry sends a failed upload again, without choosing the file again',
    await page.evaluate(`return fetch('api/files/download?path=e2e-upload.txt').then(r => r.text())`) === 'uploaded by the end-to-end checks\n');

  // Both used to say the server couldn't be reached. Dropped together with a good file, which must still go through.
  const statusOf = name => page.evaluate(`return [...document.querySelectorAll('.upload')]
    .filter(u => u.querySelector('.upload-name').textContent.startsWith(${JSON.stringify(name)}))
    .at(-1).querySelector('.upload-status').textContent`);
  await page.evaluate(`document.querySelector('.uploads .link-button').click()`);          // Clear finished
  await page.evaluate(`document.querySelector('.rows a[data-nav="data"]').click()`);       // the good file is new there
  await page.waitFor(`${rows}.includes('numbers.csv')`, 'data folder');
  const [x, y] = await page.evaluate(`const r = document.querySelector('.rows').getBoundingClientRect(); return [r.x + r.width / 2, r.y + 10]`);
  for (const type of ['dragEnter', 'dragOver', 'drop'])
    await page.send('Input.dispatchDragEvent', { type, x, y, data: { items: [], files: [bigFile, folder, uploadFile], dragOperationsMask: 1 } });
  await page.waitFor(`document.querySelectorAll('.upload[data-status="failed"]').length === 2 && document.querySelector('.upload[data-status="done"]')`, 'dropped files settle', 15_000);
  const [tooBig, unreadable] = [await statusOf('too-big.bin'), await statusOf('a folder')];
  page.check('a file over the limit is refused with the limit', tooBig === 'Too big to upload. The limit is 191 MB per file.', tooBig);
  page.check("a dropped folder says it can't be read", unreadable.startsWith("Can't read this file."), unreadable);

  page.check('no error banner', await page.evaluate(`return document.querySelector('.banner').hidden`));
}
