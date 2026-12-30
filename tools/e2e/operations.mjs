// Rename, copy, move and delete through the real dialogs, checked against the files on disk.

import { execFileSync } from 'node:child_process';
import { existsSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

export default async function operations(page, { baseUrl, root }) {
  const onDisk = virtualPath => existsSync(join(root, ...virtualPath.split('/')));
  const smallDialog = `document.querySelector('.small-dialog[open]')`;
  const browserOpen = `document.getElementById('browser-dialog').open`;
  const selectRow = path => page.clickOn(`.select-box[data-path="${path}"]`);
  const notice = () => page.evaluate(`return document.querySelector('.notice').hidden ? '' : document.querySelector('.notice').textContent`);
  // Wait for THIS operation's summary: the previous one's notice may still be showing.
  const noticeSays = start => `!document.querySelector('.notice').hidden && document.querySelector('.notice').textContent.startsWith(${JSON.stringify(start)})`;

  await page.goto(`${baseUrl}/?open=1&path=docs`);
  await page.waitFor(`document.querySelector('.rows a.name.dir[data-nav="docs/archive"]')`, 'docs listing');

  // ---- rename: the prompt preselects the name without its extension, so typing keeps ".txt"
  await selectRow('docs/annual-report-2025.txt');
  page.check('selecting a row shows the actions bar', await page.evaluate(`return !document.querySelector('.actions').hidden`));
  await page.clickOn('button[data-action=rename]');
  await page.waitFor(`${smallDialog}?.querySelector('input')`, 'rename prompt');
  page.check('the rename prompt selects the name but not the extension',
    await page.evaluate(`const i = document.querySelector('.small-dialog[open] input'); return i.selectionStart === 0 && i.selectionEnd === 'annual-report-2025'.length`));
  await page.type('report-final');
  await page.key('Enter');
  await page.waitFor(`${noticeSays('Renamed 1 item.')} && document.querySelector('.rows a.name[href*="report-final.txt"]')`, 'renamed row');
  page.check('Enter renames; the listing and the disk agree', onDisk('docs/report-final.txt') && !onDisk('docs/annual-report-2025.txt'), await notice());

  // ---- copy through the folder picker: Root -> data -> "Copy here"
  await selectRow('docs/report-final.txt');
  await page.clickOn('button[data-action=copy]');
  await page.waitFor(`${smallDialog}?.querySelector('.folder-button')`, 'folder picker');
  await page.clickOn('.small-dialog[open] .crumbs button[data-path=""]');
  await page.waitFor(`document.querySelector('.small-dialog[open] .folder-button[data-path="data"]')`, 'root folders in picker');
  await page.clickOn('.small-dialog[open] .folder-button[data-path="data"]');
  await page.waitFor(`document.querySelector('.small-dialog[open] .crumbs [aria-current]')?.textContent === 'data'`, 'picker in data');
  await page.clickOn('.small-dialog[open] .button.primary');
  await page.waitFor(noticeSays('Copied 1 item.'), 'copy finished');
  page.check('copy via the picker lands in the chosen folder; the original stays',
    onDisk('data/report-final.txt') && onDisk('docs/report-final.txt'), await notice());

  // ---- the picker won't offer a folder as a destination for itself; Esc closes only the picker
  await selectRow('docs/archive');
  await page.clickOn('button[data-action=move]');
  await page.waitFor(`document.querySelector('.small-dialog[open] .folder-button[data-path="docs/archive"]')`, 'picker at docs');
  page.check('a folder being moved is disabled in the picker',
    await page.evaluate(`return document.querySelector('.small-dialog[open] .folder-button[data-path="docs/archive"]').disabled`));
  await page.key('Escape');
  await page.waitFor(`!${smallDialog}`, 'picker closed');
  page.check('Esc closes only the picker; the browser stays open with the selection kept',
    await page.evaluate(`return ${browserOpen} && !document.querySelector('.actions').hidden`));

  // ---- delete refuses a folder holding something the browser doesn't show
  const hidden = join(root, 'docs', 'archive', '.cache');
  writeFileSync(hidden, 'not shown');
  if (process.platform === 'win32') execFileSync('attrib', ['+h', hidden]);
  await page.clickOn('button[data-action=delete]');
  await page.waitFor(`${smallDialog}?.querySelector('.button.danger')`, 'delete confirmation');
  page.check('the delete confirmation starts on Cancel', await page.evaluate(`return document.activeElement?.textContent === 'Cancel'`));
  await page.clickOn('.small-dialog[open] .button.danger');
  await page.waitFor(`!document.querySelector('.banner').hidden`, 'refusal');
  page.check("a folder with hidden contents isn't deleted, and the reason is shown",
    onDisk('docs/archive/2024/q4-summary.txt') && existsSync(hidden),
    await page.evaluate(`return document.querySelector('.banner li')?.textContent`));
  await page.clickOn('.banner .link-button');

  // ---- an ordinary delete
  await selectRow('docs/meeting notes.md');
  await page.clickOn('button[data-action=delete]');
  await page.waitFor(`${smallDialog}?.querySelector('.button.danger')`, 'delete confirmation');
  await page.clickOn('.small-dialog[open] .button.danger');
  await page.waitFor(`${noticeSays('Deleted 1 item.')} && !document.querySelector('.rows a.name[href*="meeting%20notes.md"]')`, 'deleted row');
  page.check('delete removes the file from the listing and the disk', !onDisk('docs/meeting notes.md'), await notice());

  page.check('the browser dialog is still open', await page.evaluate(`return ${browserOpen}`));
}
