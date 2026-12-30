// The dialog: trigger, URL state (open=1), every way of closing, Back, deep links, focus. Uses trusted input so
// the browser's own dialog handling (Esc, backdrop) is what's being tested.

export default async function dialog(page, { baseUrl }) {
  const url = () => page.evaluate('return location.search');
  const isOpen = () => page.evaluate(`return document.getElementById('browser-dialog').open`);
  const closedAt = search => `!document.getElementById('browser-dialog').open && location.search === '${search}'`;

  await page.goto(`${baseUrl}/`);
  page.check('a plain visit shows the landing page, dialog closed', !(await isOpen()) && (await url()) === '');

  await page.clickOn('#open-browser');
  await page.waitFor(`document.getElementById('browser-dialog').open && document.querySelector('.rows a.name')`, 'dialog with listing');
  page.check('the trigger opens the dialog and pushes ?open=1', (await url()) === '?open=1');
  page.check('focus starts in the search box', await page.evaluate(`return document.activeElement?.classList.contains('search-input')`));
  page.check('the page behind is inert (modal)', await page.evaluate(`return document.getElementById('browser-dialog').matches(':modal')`));

  await page.clickOn('.rows a.name.dir[data-nav="docs"]');
  await page.waitFor(`location.search === '?open=1&path=docs' && document.querySelector('.rows a.name.dir[data-nav="docs/archive"]')`, 'docs listing');
  page.check('navigating inside keeps the dialog open: ?open=1&path=docs', true);
  page.check('folder links carry open=1 (middle-click opens a tab with the dialog)',
    (await page.evaluate(`return document.querySelector('.rows a.name.dir').getAttribute('href')`)).startsWith('?open=1&'));

  await page.clickOn('.dialog-header h2');
  page.check('a click inside the dialog does not close it', await isOpen());

  await page.evaluate(`document.querySelector('.search-input').focus()`);
  await page.type('report');
  await page.waitFor(`location.search === '?open=1&path=docs&q=report'`, 'search');
  await page.key('Escape');
  await page.waitFor(`location.search === '?open=1&path=docs'`, 'search cleared');
  page.check('Esc with text in the search clears the search, dialog stays open', await isOpen());

  await page.key('Escape');
  await page.waitFor(closedAt('?path=docs'), 'closed by Esc');
  page.check('Esc again closes; the URL keeps the folder: ?path=docs', true);
  page.check('focus returns to the trigger', await page.evaluate(`return document.activeElement?.id === 'open-browser'`));

  await page.evaluate('history.back()');
  await page.waitFor(`document.getElementById('browser-dialog').open && location.search === '?open=1&path=docs'`, 'reopened by Back');
  page.check('Back reopens the dialog where it was', true);

  await page.clickAt(8, 8);                 // top-left corner: the backdrop
  await page.waitFor(closedAt('?path=docs'), 'closed by backdrop');
  page.check('a click on the backdrop closes it', true);

  await page.clickOn('#open-browser');
  await page.waitFor(`location.search === '?open=1&path=docs' && document.querySelector('.crumbs [aria-current]')?.textContent === 'docs'`, 'resume');
  page.check('reopening with the trigger resumes in the same folder', true);

  await page.clickOn('#close-browser');
  await page.waitFor(closedAt('?path=docs'), 'closed by button');
  page.check('the close button closes it', true);

  // Typing and closing in one step, so the search is certainly still waiting for its pause (250 ms) when the dialog closes.
  await page.clickOn('#open-browser');
  await page.waitFor(`location.search === '?open=1&path=docs' && document.getElementById('browser-dialog').open`, 'open again');
  await page.evaluate(`
    const input = document.querySelector('.search-input');
    input.value = 'report';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    document.getElementById('close-browser').click();`);
  await new Promise(resolve => setTimeout(resolve, 600));
  const reopened = await isOpen();                    // before the URL: it follows the 'close' event, a frame later
  await page.waitFor(closedAt('?path=docs'), 'closed right after typing');
  page.check('closing right after typing stays closed: the waiting search is dropped', !reopened);

  await page.goto(`${baseUrl}/?open=1&path=docs/archive`);
  await page.waitFor(`document.getElementById('browser-dialog')?.open && document.querySelector('.crumbs [aria-current]')?.textContent === 'archive'`, 'deep link');
  page.check('a deep link opens the dialog straight at the folder', true);

  await page.goto(`${baseUrl}/?open=1&q=report`);
  await page.waitFor(`document.querySelector('.rows a.name')`, 'deep-linked search');
  page.check('a deep-linked search shows its term in the (focused) search box',
    await page.evaluate(`const i = document.querySelector('.search-input'); return i.value === 'report' && document.activeElement === i`));
  page.check('no error banner', await page.evaluate(`return document.querySelector('.banner').hidden`));
}
