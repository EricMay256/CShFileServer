// Browsing, search, history and upload inside the open dialog.

export default async function browse(page, { baseUrl, uploadFile }) {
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

  page.check('no error banner', await page.evaluate(`return document.querySelector('.banner').hidden`));
}
