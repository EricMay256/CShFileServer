// A folder big enough for windowed rendering (more than 1,000 rows), with real layout and scrolling.

import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

export default async function large(page, { baseUrl, root }) {
  const count = 3000;
  const dir = join(root, 'many');
  mkdirSync(dir, { recursive: true });
  for (let i = 0; i < count; i++) writeFileSync(join(dir, `f-${String(i).padStart(4, '0')}.txt`), 'x');
  const named = name => `[...document.querySelectorAll('.rows a.name')].some(a => a.textContent === '${name}')`;
  const table = `document.querySelector('.table')`;

  await page.goto(`${baseUrl}/?open=1&path=many`);
  await page.waitFor(`document.querySelector('.table.virtual .rows a.name')`, 'windowed listing', 15_000);
  const inDom = await page.evaluate(`return document.querySelectorAll('.rows .row').length`);
  page.check('only a window of rows is in the DOM', inDom > 10 && inDom < 150, `${inDom} of ${count}`);
  page.check('the scrollbar spans every row', await page.evaluate(`return ${table}.scrollHeight > ${count} * 30`));

  await page.evaluate(`${table}.scrollTop = ${table}.scrollHeight`);
  await page.waitFor(named('f-2999.txt'), 'the last row after scrolling');
  page.check('scrolling to the end renders the last rows', true);

  await page.clickOn('.select-box[data-path="many/f-2999.txt"]');      // fails if the row isn't really where it's drawn
  page.check('a row reached by scrolling is clickable and selectable',
    await page.evaluate(`return document.querySelector('.selection-count').textContent === '1 item selected'`));

  await page.evaluate(`${table}.scrollTop = 0`);
  await page.waitFor(`${named('f-0000.txt')} && !${named('f-2999.txt')}`, 'back at the top');
  await page.evaluate(`${table}.scrollTop = ${table}.scrollHeight`);
  await page.waitFor(named('f-2999.txt'), 'the end again');
  page.check('the selection survives its row leaving and re-entering the DOM',
    await page.evaluate(`return document.querySelector('.select-box[data-path="many/f-2999.txt"]').checked`));

  // Keyboard: Tab must carry on past the rows first drawn. (Before the fix, redrawing the window removed the focused
  // row and focus fell back to <body>, restarting at the top of the dialog.)
  await page.evaluate(`${table}.scrollTop = 0`);
  await page.waitFor(named('f-0000.txt'), 'top again');
  await page.evaluate(`document.querySelector('.rows a.name').focus()`);
  for (let i = 0; i < 160; i++) await page.key('Tab');                // two stops per row: checkbox, name
  const focused = await page.evaluate(`const a = document.activeElement; return { row: Number(a.closest('.row')?.getAttribute('aria-rowindex') ?? 0), inDom: document.querySelectorAll('.rows .row').length }`);
  page.check("Tab moves on through rows that weren't drawn at first", focused.row > 60, `focus on row ${focused.row}`);

  await page.evaluate(`document.querySelector('button[data-sort=size]').focus()`);
  await page.key('Enter');
  await page.waitFor(`document.querySelector('[role=columnheader].size')?.getAttribute('aria-sort') === 'ascending'`, 'sorted by size');
  page.check('sorting from the keyboard keeps focus on the sort button',
    await page.evaluate(`return document.activeElement?.dataset.sort === 'size'`));
}
