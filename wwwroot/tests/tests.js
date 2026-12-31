// Client tests, framework-free. Two runners share this list:
//   node --test wwwroot/tests/node.test.mjs   pure modules (DOM tests are skipped)
//   /tests/ in a browser (dotnet run)          everything, including h() and the component
// This folder is never published (see TestProject.csproj).

import { ApiError, problemMessage, uploadFile } from '../js/api.js';
import { debounce, latestOnly } from '../js/async.js';
import { copyName, nameSelection } from '../js/dialogs.js';
import { h } from '../js/dom.js';
import { comparator, totals } from '../js/entries.js';
import { createFileBrowser } from '../js/file-browser.js';
import { formatBytes, formatDate } from '../js/format.js';
import { normalizePath, parentPath, readState, toSearch } from '../js/router.js';
import { uploadAll } from '../js/upload.js';

export const tests = [];
const test = (group, name, fn, { dom = false } = {}) => tests.push({ group, name, fn, dom });

function eq(actual, expected, msg) {
  const a = JSON.stringify(actual), e = JSON.stringify(expected);
  if (a !== e) throw new Error(`${msg ? msg + ': ' : ''}expected ${e}, got ${a}`);
}
function ok(cond, msg) { if (!cond) throw new Error(msg || 'expected truthy'); }
function throws(fn, type, msg) {
  try { fn(); } catch (e) { if (type && !(e instanceof type)) throw new Error(`${msg ?? ''} expected ${type.name}, got ${e?.name}`); return e; }
  throw new Error(`${msg ?? ''} expected a throw`);
}
async function rejects(promise, name) {
  try { await promise; } catch (e) { if (name && e?.name !== name) throw new Error(`expected ${name}, got ${e?.name}: ${e?.message}`); return e; }
  throw new Error(`expected rejection${name ? ' (' + name + ')' : ''}, but it resolved`);
}
const delay = (ms, v) => new Promise(r => setTimeout(() => r(v), ms));
const tick = () => delay(0);

// ---------- router ----------
const DEF = { open: false, path: '', q: '', sort: 'name', desc: false };
test('router', 'readState defaults', () => eq(readState(''), DEF));
test('router', 'readState parses all fields', () => eq(readState('?open=1&path=a%2Fb&q=pdf&sort=size&desc=1'), { open: true, path: 'a/b', q: 'pdf', sort: 'size', desc: true }));
test('router', 'readState open only for "1"', () => { eq(readState('?open=true').open, false); eq(readState('?open=1').open, true); });
test('router', 'readState normalizes path', () => eq(readState('?path=%2Fa%5C%5Cb%2F%2Fc%2F').path, 'a/b/c'));
test('router', 'readState rejects unknown sort', () => eq(readState('?sort=__proto__').sort, 'name'));
test('router', 'readState desc only for "1"', () => { eq(readState('?desc=true').desc, false); eq(readState('?desc=1').desc, true); });
test('router', 'readState decodes + as space', () => eq(readState('?q=annual+report').q, 'annual report'));
test('router', 'toSearch omits defaults', () => eq(toSearch(DEF), ''));
test('router', 'toSearch keeps / readable and orders keys', () => eq(toSearch({ open: true, path: 'a/b', q: 'x', sort: 'modified', desc: true }), '?open=1&path=a/b&q=x&sort=modified&desc=1'));
test('router', 'closing keeps the rest of the state', () => eq(toSearch({ ...readState('?open=1&path=docs&sort=size'), open: false }), '?path=docs&sort=size'));
test('router', 'round-trips hostile names', () => {
  for (const path of ['a&b #1 100% +x', 'ünï/cødé', 'q?=&', 'semi;colon/eq=sign', 'lit%2Feral']) {
    const s = { open: true, path, q: 'a+b & c', sort: 'size', desc: true };
    eq(readState(toSearch(s)), s, path);
  }
});
test('router', 'path helpers', () => {
  eq(normalizePath(null), '');
  eq([parentPath('a/b/c'), parentPath('a'), parentPath('')], ['a/b', '', '']);
});

// ---------- h() ----------
test('h', 'strings become text, never HTML', () => {
  const payload = '<img src=x onerror="window.__xss=1">';
  const el = h('td', null, payload);
  ok(!el.querySelector('img'), 'an <img> element was created');
  eq(el.textContent, payload);
}, { dom: true });
test('h', 'class, dataset, attributes, booleans', () => {
  const el = h('a', { class: 'x y', dataset: { path: 'a/b' }, href: '?path=a', hidden: true, title: null, 'aria-busy': false });
  eq(el.className, 'x y'); eq(el.dataset.path, 'a/b'); eq(el.getAttribute('href'), '?path=a');
  eq(el.getAttribute('hidden'), ''); ok(!el.hasAttribute('title')); ok(!el.hasAttribute('aria-busy'));
}, { dom: true });
test('h', 'value/checked are properties', () => {
  eq(h('input', { value: 'typed' }).value, 'typed');
  eq(h('input', { type: 'checkbox', checked: true }).checked, true);
}, { dom: true });
test('h', 'events and nested children', () => {
  let clicks = 0;
  const el = h('button', { onclick: () => clicks++ }, 'a', [h('b', null, 'b'), null, false, ['c']], undefined);
  el.click();
  eq(clicks, 1); eq(el.textContent, 'abc'); eq(el.childNodes.length, 3);
}, { dom: true });
test('h', 'an on* string is refused, not turned into an inline handler', () => {
  throws(() => h('a', { onclick: 'alert(1)' }), TypeError);
  ok(!h('a', { onclick: false }).hasAttribute('onclick'), 'false means "no handler"');
}, { dom: true });

// ---------- format ----------
test('format', 'formatBytes', () => {
  eq([0, 1023, 1024, 1536, 10 * 1024, 1048576, 5.5 * 1024 ** 3].map(formatBytes), ['0 B', '1023 B', '1.0 KB', '1.5 KB', '10 KB', '1.0 MB', '5.5 GB']);
  eq([-1, NaN, Infinity, '5'].map(formatBytes), ['', '', '', '']);
});
test('format', 'formatBytes rounding never crosses a unit boundary wrongly', () =>
  eq([1023.6, 10235, 1048575].map(formatBytes), ['1.0 KB', '10 KB', '1.0 MB']));
test('format', 'formatDate', () => {
  ok(formatDate('2026-01-03T00:00:00Z').length > 0);
  eq(formatDate('garbage'), '');
});

// ---------- entries ----------
const entries = [
  { name: 'file10.txt', isDirectory: false, size: 10, modified: '2026-01-03T00:00:00Z' },
  { name: 'Docs', isDirectory: true, size: 0, modified: '2026-01-01T00:00:00Z' },
  { name: 'file2.txt', isDirectory: false, size: 500, modified: '2026-01-02T00:00:00Z' },
  { name: 'archive', isDirectory: true, size: 0, modified: '2026-01-05T00:00:00Z' },
  { name: 'b.txt', isDirectory: false, size: 10, modified: '2026-01-04T00:00:00Z' },
];
const names = (sort, desc, list = entries) => [...list].sort(comparator(sort, desc)).map(e => e.name);
test('sort', 'name asc: folders first, natural, case-insensitive', () => eq(names('name', false), ['archive', 'Docs', 'b.txt', 'file2.txt', 'file10.txt']));
test('sort', 'name desc: folders STILL first', () => eq(names('name', true), ['Docs', 'archive', 'file10.txt', 'file2.txt', 'b.txt']));
test('sort', 'size desc with name tie-break', () => eq(names('size', true), ['archive', 'Docs', 'file2.txt', 'b.txt', 'file10.txt']));
test('sort', 'modified asc', () => eq(names('modified', false), ['Docs', 'archive', 'file2.txt', 'file10.txt', 'b.txt']));
test('sort', 'unknown and inherited keys fall back to name', () => {
  eq(names('bogus', false), names('name', false));
  eq(names('__proto__', false), names('name', false));
});
test('sort', 'unparseable dates sort consistently (as the epoch)', () => {
  const list = [
    { name: 'b', isDirectory: false, modified: '2026-01-02' },
    { name: 'a', isDirectory: false, modified: 'garbage' },
    { name: 'c', isDirectory: false, modified: '2026-01-01' },
  ];
  eq(names('modified', false, list), ['a', 'c', 'b']);
  eq(names('modified', false, [...list].reverse()), ['a', 'c', 'b']);
});
test('format', 'totals', () => eq(totals(entries), { files: 3, folders: 2, bytes: 520 }));

// ---------- async ----------
test('async', 'latestOnly passes args and a signal; resolves', async () => {
  let got;
  const f = latestOnly(async (a, b, signal) => { got = [a, b, signal instanceof AbortSignal]; return a + b; });
  eq(await f(2, 3), 5); eq(got, [2, 3, true]);
});
test('async', 'latestOnly aborts the previous call', async () => {
  const signals = [];
  const f = latestOnly((ms, v, signal) => { signals.push(signal); return delay(ms, v); });
  const first = f(50, 'old');
  const second = f(5, 'new');
  eq(await second, 'new');
  await rejects(first, 'AbortError');
  ok(signals[0].aborted, 'first signal should be aborted'); ok(!signals[1].aborted, 'second signal should not be aborted');
});
test('async', 'latestOnly discards a stale result even if fn ignores the signal', async () => {
  const f = latestOnly((ms, v) => delay(ms, v));
  const first = f(30, 'old');
  const second = f(60, 'new');           // first finishes FIRST but is stale
  await rejects(first, 'AbortError');
  eq(await second, 'new');
});
test('async', "latestOnly passes the latest call's own error through", async () => {
  const f = latestOnly(async () => { throw new TypeError('boom'); });
  eq((await rejects(f(), 'TypeError')).message, 'boom');
});
test('async', 'latestOnly.cancel() aborts the call in flight', async () => {
  const f = latestOnly((ms, v) => delay(ms, v));
  const call = f(30, 'x');
  f.cancel();
  eq((await rejects(call, 'AbortError')).message, 'Cancelled');
  eq(await f(1, 'after'), 'after');      // usable again
});
test('async', 'debounce coalesces calls; flush runs now; cancel drops', async () => {
  const calls = [];
  const d = debounce(v => calls.push(v), 20);
  d(1); d(2); d(3);
  await delay(40);
  eq(calls, [3]);
  d(4); d.flush();
  eq(calls, [3, 4]);
  d(5); d.cancel();
  await delay(40);
  eq(calls, [3, 4]);
});

// ---------- api ----------
test('api', 'problemMessage prefers a specific validation error, then the title', () => {
  eq(problemMessage(400, { title: 'One or more validation errors occurred.', errors: { q: ['The q field is required.'] } }), 'The q field is required.');
  eq(problemMessage(404, { title: "'/x' was not found." }), "'/x' was not found.");
  eq(problemMessage(502, null), 'Request failed (HTTP 502).');
  eq(new ApiError(403, { title: 'The file browser is read-only.' }).message, 'The file browser is read-only.');
});

// ---------- uploads ----------
test('upload', 'at most `concurrency` uploads run at once, and all finish', async () => {
  let active = 0, peak = 0;
  const send = async () => { active++; peak = Math.max(peak, active); await delay(5); active--; return {}; };
  const { items, done } = uploadAll([1, 2, 3, 4, 5, 6, 7].map(String), send, { concurrency: 3 });
  await done;
  eq(peak, 3);
  eq(items.map(i => i.status), Array(7).fill('done'));
});
/** Runs fn(file, sends) with a fake server. The file can't be read, or sent, until `blockedMs` after its first use. */
async function withBlockedFile({ blockedMs, online = true }, fn) {
  const real = { fetch: globalThis.fetch, XMLHttpRequest: globalThis.XMLHttpRequest };
  const file = new File(['x'], 'a.pdf'), stream = file.stream.bind(file), sends = [];
  let since;
  const blocked = () => Date.now() - (since ??= Date.now()) < blockedMs;
  file.stream = () => blocked() ? new ReadableStream({ start: c => c.error(new TypeError('network error')) }) : stream();
  globalThis.fetch = async () => { throw new TypeError('offline'); };      // the size limit: unknown, so not checked
  globalThis.XMLHttpRequest = class {
    upload = {};
    open() {}
    abort() {}
    async send() {
      const fails = blocked() || !online;
      sends.push(fails ? 'failed' : 'sent');
      await tick();
      if (fails) return this.onerror();
      this.status = 201;
      this.response = { name: file.name };
      this.onload();
    }
  };
  try { await fn(file, sends); } finally { Object.assign(globalThis, real); }
}
test('upload', 'a file blocked for a moment (virus scan) is sent again once it can be read', () =>
  withBlockedFile({ blockedMs: 400 }, async (file, sends) => {
    eq(await uploadFile('', file), { name: 'a.pdf' });
    eq(sends, ['failed', 'sent']);
  }));
test('upload', 'a readable file is never sent twice: the first one may have been saved', () =>
  withBlockedFile({ blockedMs: 0, online: false }, async (file, sends) => {
    ok((await rejects(uploadFile('', file), 'ApiError')).message.startsWith("Can't reach the server."));
    eq(sends, ['failed']);
  }));
test('upload', 'cancelling works while waiting for a blocked file', () =>
  withBlockedFile({ blockedMs: 60_000 }, async (file, sends) => {
    const controller = new AbortController();
    const upload = uploadFile('', file, { signal: controller.signal });
    setTimeout(() => controller.abort(), 100);
    await rejects(upload, 'AbortError');
    eq(sends, ['failed']);
  }));
test('upload', 'one failure does not stop the others', async () => {
  const send = async f => { if (f === 'bad') throw new ApiError(409, { title: "'/bad' already exists." }); return {}; };
  const { items, done } = uploadAll(['a', 'bad', 'c'], send, { concurrency: 1 });
  await done;
  eq(items.map(i => i.status), ['done', 'failed', 'done']);
  eq(items[1].error.message, "'/bad' already exists.");
});
test('upload', 'a queued upload cancelled before its turn never starts', async () => {
  const started = [];
  const send = async f => { started.push(f); await delay(5); return {}; };
  const { items, done } = uploadAll(['a', 'b'], send, { concurrency: 1 });
  items[1].cancel();
  await done;
  eq(started, ['a']);
  eq(items.map(i => i.status), ['done', 'cancelled']);
});

// ---------- component (with a fake API) ----------
/** A fake API over fixed listings. Mutations are recorded in `calls`; `refuse` maps a path to the error it gets. */
function fakeApi(listings, { refuse = {} } = {}) {
  const calls = [];
  const mutate = (name, path, ...args) => {
    calls.push([name, path, ...args]);
    if (path in refuse) throw refuse[path];
    return name === 'copyEntry' ? { entry: {}, skipped: 0 } : null;
  };
  return {
    calls,
    listFolder: async path => {
      calls.push(['listFolder', path]);
      if (!(path in listings)) throw new ApiError(404, { title: `'/${path}' was not found.` });
      return listings[path];
    },
    searchFiles: async () => ({ hits: [], truncated: false }),
    downloadUrl: path => `api/files/download?path=${encodeURIComponent(path)}`,
    folderZipUrl: path => `api/files/zip?path=${encodeURIComponent(path)}`,
    uploadFile: async () => ({}),
    deleteEntry: async (path, { recursive }) => mutate('deleteEntry', path, recursive),
    moveEntry: async (path, destination, name) => mutate('moveEntry', path, destination, name),
    copyEntry: async (path, destination, name) => mutate('copyEntry', path, destination, name),
  };
}

/** Dialogs that answer immediately, as the user would have. */
const answering = ({ confirm = true, prompt = null, folder = null } = {}) => ({
  confirmDialog: async () => confirm,
  promptDialog: async () => prompt,
  pickFolder: async () => folder,
});
const listing = (path, entries) => ({
  path, entries,
  directoryCount: entries.filter(e => e.isDirectory).length,
  fileCount: entries.filter(e => !e.isDirectory).length,
  totalBytes: entries.reduce((n, e) => n + (e.isDirectory ? 0 : e.size), 0),
});
async function mount(listings, state = DEF, { api = fakeApi(listings), dialogs = answering(), searchDelayMs } = {}) {
  const root = document.createElement('div');
  // Connected (but hidden): a checkbox's click() only fires 'change' when the element is in a document.
  root.hidden = true;
  document.body.append(root);
  const navigations = [];
  const browser = createFileBrowser(root, { api, dialogs, searchDelayMs, onNavigate: (s, o) => navigations.push([s, o]) });
  browser.show(state);
  await tick();
  return { root, browser, navigations, api };
}

const file = (path, size = 1) => ({ name: path.split('/').pop(), path, isDirectory: false, size, modified: '2026-01-01T00:00:00Z' });
const folder = path => ({ name: path.split('/').pop(), path, isDirectory: true, size: 0, modified: '2026-01-01T00:00:00Z' });
const select = (root, ...paths) => {
  for (const p of paths) root.querySelector(`.select-box[data-path="${p}"]`).click();   // click() fires 'change'
};

test('component', 'selecting rows shows the actions; rename needs exactly one', async () => {
  const { root } = await mount({ '': listing('', [file('a.txt'), file('b.txt'), folder('docs')]) });
  const actions = root.querySelector('.actions');
  ok(actions.hidden, 'actions hidden with nothing selected');

  select(root, 'a.txt');
  ok(!actions.hidden);
  eq(root.querySelector('.selection-count').textContent, '1 item selected');
  eq(root.querySelector('button[data-action=rename]').disabled, false);
  eq(root.querySelector('.select-all').indeterminate, true);

  select(root, 'b.txt');
  eq(root.querySelector('.selection-count').textContent, '2 items selected');
  eq(root.querySelector('button[data-action=rename]').disabled, true);

  root.querySelector('.select-all').click();
  eq(root.querySelector('.selection-count').textContent, '3 items selected');
  eq([...root.querySelectorAll('.select-box')].every(b => b.checked), true);
}, { dom: true });

test('component', 'delete asks, then deletes each item (folders recursively) and refreshes', async () => {
  const listings = { '': listing('', [file('a.txt'), folder('docs')]) };
  const api = fakeApi(listings);
  const { root } = await mount(listings, DEF, { api });
  root.querySelector('.select-all').click();
  root.querySelector('button[data-action=delete]').click();
  await delay(10);
  eq(api.calls.filter(c => c[0] === 'deleteEntry'), [['deleteEntry', 'a.txt', false], ['deleteEntry', 'docs', true]]);
  eq(api.calls.filter(c => c[0] === 'listFolder').length, 2, 'the listing was fetched again');
  ok(root.querySelector('.notice').textContent.startsWith('Deleted 2 items.'));
  ok(root.querySelector('.actions').hidden, 'selection cleared');
}, { dom: true });

test('component', 'declining the confirmation deletes nothing', async () => {
  const listings = { '': listing('', [file('a.txt')]) };
  const api = fakeApi(listings);
  const { root } = await mount(listings, DEF, { api, dialogs: answering({ confirm: false }) });
  select(root, 'a.txt');
  root.querySelector('button[data-action=delete]').click();
  await delay(10);
  eq(api.calls.filter(c => c[0] === 'deleteEntry'), []);
  ok(!root.querySelector('.actions').hidden, 'still selected');
}, { dom: true });

test('component', 'one refused item is reported and the others still move', async () => {
  const listings = { '': listing('', [file('a.txt'), file('b.txt')]) };
  const api = fakeApi(listings, { refuse: { 'b.txt': new ApiError(409, { title: "'/docs/b.txt' already exists." }) } });
  const { root } = await mount(listings, DEF, { api, dialogs: answering({ folder: 'docs' }) });
  root.querySelector('.select-all').click();
  root.querySelector('button[data-action=move]').click();
  await delay(10);
  eq(api.calls.filter(c => c[0] === 'moveEntry').map(c => c.slice(1, 3)), [['a.txt', 'docs'], ['b.txt', 'docs']]);
  ok(root.querySelector('.notice').textContent.startsWith('Moved 1 of 2 items.'));
  ok(root.querySelector('.banner').textContent.includes("b.txt: '/docs/b.txt' already exists."));
}, { dom: true });

test('component', 'copying into the same folder gives the copy a new name', async () => {
  const listings = { docs: listing('docs', [file('docs/report.pdf')]) };
  const api = fakeApi(listings);
  const { root } = await mount(listings, { ...DEF, path: 'docs' }, { api, dialogs: answering({ folder: 'docs' }) });
  select(root, 'docs/report.pdf');
  root.querySelector('button[data-action=copy]').click();
  await delay(10);
  eq(api.calls.filter(c => c[0] === 'copyEntry'), [['copyEntry', 'docs/report.pdf', 'docs', 'report (copy).pdf']]);
}, { dom: true });

test('component', 'rename sends the new name to the same folder', async () => {
  const listings = { docs: listing('docs', [file('docs/report.pdf')]) };
  const api = fakeApi(listings);
  const { root } = await mount(listings, { ...DEF, path: 'docs' }, { api, dialogs: answering({ prompt: 'final.pdf' }) });
  select(root, 'docs/report.pdf');
  root.querySelector('button[data-action=rename]').click();
  await delay(10);
  eq(api.calls.filter(c => c[0] === 'moveEntry'), [['moveEntry', 'docs/report.pdf', 'docs', 'final.pdf']]);
}, { dom: true });

const totals$ = (bytes, files, folders, complete = true) => ({ bytes, files, folders, complete });

test('sort', 'folders sort by everything inside them once counted', () => {
  const list = [
    { ...folder('small'), totals: totals$(10, 1, 0) },
    { ...folder('big'), totals: totals$(5000, 9, 2) },
    { ...folder('uncounted') },
    file('f.txt', 100),
  ];
  eq(names('size', true, list), ['big', 'small', 'uncounted', 'f.txt']);
});

test('component', 'folders show their total size; the status adds totals for the whole folder', async () => {
  const docs = { ...folder('docs'), totals: totals$(2048, 3, 1) };
  const root = { ...listing('', [docs, file('a.txt', 10)]), totals: totals$(2058, 4, 2) };
  const { root: el } = await mount({ '': root });
  const cell = el.querySelector('.cell.folder-size');
  eq(cell.textContent, '2.0 KB');
  eq(cell.title, '3 files, 1 folder inside');
  eq(el.querySelector('.status').textContent, '1 folder, 1 file · 10 B · in all: 4 files, 2 folders, 2.0 KB');
}, { dom: true });

test('component', 'while the server is still counting, the view refreshes itself', async () => {
  const counting = { ...listing('', [{ ...folder('docs'), totals: totals$(10, 1, 0, false) }]), totals: totals$(10, 1, 1, false) };
  const api = fakeApi({ '': counting });
  const host = document.createElement('div');
  host.hidden = true;
  document.body.append(host);
  const browser = createFileBrowser(host, { api, dialogs: answering(), onNavigate: () => {}, countingPollMs: 20 });
  browser.show(DEF);
  await delay(120);
  ok(api.calls.filter(c => c[0] === 'listFolder').length >= 3, 'fetched again while counting');
  ok(host.querySelector('.status').textContent.includes('still counting'));
  ok(host.querySelector('.cell.folder-size.counting'));
  browser.show({ ...DEF, path: 'gone' });                // navigating away stops the polling
  await delay(60);
  const after = api.calls.length;
  await delay(80);
  eq(api.calls.length, after, 'no more polling after leaving');
}, { dom: true });

test('component', 'deleting a folder says what is inside it', async () => {
  let asked;
  const listings = { '': listing('', [{ ...folder('archive'), totals: totals$(4321, 12, 3) }]) };
  const { root } = await mount(listings, DEF, { dialogs: { ...answering({ confirm: false }), confirmDialog: async o => { asked = o; return false; } } });
  select(root, 'archive');
  root.querySelector('button[data-action=delete]').click();
  await delay(10);
  eq(asked.items, ['archive/ (12 files, 3 folders, 4.2 KB)']);
}, { dom: true });

test('component', 'a big folder keeps only a window of rows in the DOM, yet every entry stays selectable', async () => {
  const many = Array.from({ length: 5000 }, (_, i) => file(`f-${String(i).padStart(4, '0')}.txt`, i));
  const { root } = await mount({ '': listing('', many) });
  const inDom = root.querySelectorAll('.rows .row').length;
  ok(inDom > 0 && inDom < 100, `${inDom} rows in the DOM`);
  eq(root.querySelector('.table').getAttribute('aria-rowcount'), '5001');                 // header + every entry
  eq(root.querySelector('.rows .row').getAttribute('aria-rowindex'), '2');
  root.querySelector('.select-all').click();
  eq(root.querySelector('.selection-count').textContent, `${(5000).toLocaleString()} items selected`);
}, { dom: true });

test('component', 'a small folder renders every row', async () => {
  const few = Array.from({ length: 300 }, (_, i) => file(`f-${i}.txt`));
  const { root } = await mount({ '': listing('', few) });
  eq(root.querySelectorAll('.rows .row').length, 300);
  ok(!root.querySelector('.table').classList.contains('virtual'));
}, { dom: true });

test('dialogs', 'name helpers keep the extension', () => {
  eq([nameSelection('report.pdf', false), nameSelection('.gitignore', false), nameSelection('v1.2', true)], [[0, 6], [0, 10], [0, 4]]);
  eq([copyName('report.pdf', false), copyName('docs', true), copyName('.env', false)], ['report (copy).pdf', 'docs (copy)', '.env (copy)']);
});

test('component', 'hostile file names render as text', async () => {
  const evil = '<img src=x onerror="window.__xss=1">.txt';
  const { root } = await mount({ '': listing('', [{ name: evil, path: evil, isDirectory: false, size: 1, modified: '2026-01-01T00:00:00Z' }]) });
  ok(!root.querySelector('.rows img'), 'an <img> element was created');
  eq(root.querySelector('.rows a.name').textContent, evil);
}, { dom: true });
test('component', 'folders are real links that navigate in-app; files are download links', async () => {
  const { root, navigations } = await mount({
    '': listing('', [
      { name: 'docs', path: 'docs', isDirectory: true, size: 0, modified: '2026-01-01T00:00:00Z' },
      { name: 'a b.txt', path: 'a b.txt', isDirectory: false, size: 3, modified: '2026-01-01T00:00:00Z' },
    ]),
  }, { ...DEF, sort: 'size' });
  const folder = root.querySelector('.rows a.name.dir');
  eq(folder.getAttribute('href'), '?path=docs&sort=size');      // keeps the sort, drops the search
  eq(root.querySelector('.rows a.name.file').getAttribute('href'), 'api/files/download?path=a%20b.txt');
  folder.click();
  eq(navigations, [[{ ...DEF, path: 'docs', sort: 'size' }, {}]]);
}, { dom: true });
test('component', 'Download zip links to the open folder, and only shows when there is something to zip', async () => {
  const { root, browser } = await mount({ 'a b': listing('a b', [file('a b/x.txt')]), empty: listing('empty', []) }, { ...DEF, path: 'a b' });
  const link = [...root.querySelectorAll('.toolbar a')].find(a => a.textContent === 'Download zip');
  const shownAt = async state => { browser.show({ ...DEF, ...state }); await tick(); return !link.hidden; };
  eq([link.hidden, link.hasAttribute('download'), link.getAttribute('href')], [false, true, 'api/files/zip?path=a%20b']);
  eq(await shownAt({ path: 'a b', q: 'x' }), false);          // search results: the zip wouldn't be those
  eq(await shownAt({ path: 'empty' }), false);
  eq(await shownAt({ path: 'gone' }), false);
  eq(await shownAt({ path: 'a b' }), true);
}, { dom: true });
/** Types into the search box the way a user does: the search itself waits for a pause. */
const typeSearch = (root, text) => {
  const input = root.querySelector('.search-input');
  input.value = text;
  input.dispatchEvent(new Event('input', { bubbles: true }));
};
test('component', 'a search still waiting for a pause is dropped when the host shows another view', async () => {
  const { root, browser, navigations } = await mount({ '': listing('', []), docs: listing('docs', []) }, DEF, { searchDelayMs: 20 });
  typeSearch(root, 'report');
  browser.show({ ...DEF, path: 'docs' });                     // e.g. a folder link, or Back
  await delay(60);
  eq(navigations, []);
}, { dom: true });
test('component', 'a refresh does not drop a search the user is still typing', async () => {
  const { root, browser, navigations } = await mount({ '': listing('', []) }, DEF, { searchDelayMs: 20 });
  typeSearch(root, 'report');
  browser.refresh();                                          // e.g. an upload finished while the user was typing
  await delay(60);
  eq(navigations, [[{ ...DEF, q: 'report' }, { replace: false }]]);
}, { dom: true });
test('component', 'sort headers report and toggle the sort', async () => {
  const { root, navigations } = await mount({ '': listing('', []) }, { ...DEF, sort: 'size' });
  eq(root.querySelector('[role=columnheader].size').getAttribute('aria-sort'), 'ascending');
  root.querySelector('button[data-sort=size]').click();
  eq(navigations, [[{ ...DEF, sort: 'size', desc: true }, { replace: true }]]);
}, { dom: true });
test('component', 'shows server counts, and a missing folder as a message with a way out', async () => {
  const { root, browser } = await mount({ '': listing('', [{ name: 'x', path: 'x', isDirectory: false, size: 2048, modified: '' }]) });
  eq(root.querySelector('.status').textContent, '0 folders, 1 file · 2.0 KB');
  browser.show({ ...DEF, path: 'gone' });
  await tick();
  ok(root.querySelector('.rows').textContent.includes("'/gone' was not found."));
  eq(root.querySelector('.rows a[data-nav=""]')?.textContent, 'Go to the root folder');
}, { dom: true });
/** Chooses files to upload, as the file picker would. */
function choose(root, ...names) {
  const picked = new DataTransfer();
  for (const name of names) picked.items.add(new File(['x'], name));
  const input = root.querySelector('input[type=file]');
  input.files = picked.files;
  input.dispatchEvent(new Event('change'));
}
const uploadRow = (root, name) => [...root.querySelectorAll('.upload')].find(r => r.querySelector('.upload-name').textContent.startsWith(name));
const buttons = row => [...row.querySelectorAll('button')].filter(b => !b.hidden).map(b => b.textContent);
const press = (row, label) => [...row.querySelectorAll('button')].find(b => b.textContent === label && !b.hidden).click();

test('component', 'every upload row names its target folder, whether it starts at once or waits', async () => {
  const { root } = await mount({ docs: listing('docs', []) }, { ...DEF, path: 'docs' });
  choose(root, '1.txt', '2.txt', '3.txt', '4.txt');           // 3 start at once, 1 waits
  await delay(10);
  eq([...root.querySelectorAll('.upload-name')].map(e => e.textContent),
    ['1.txt → /docs', '2.txt → /docs', '3.txt → /docs', '4.txt → /docs']);
}, { dom: true });
test('component', 'Retry sends a failed upload again: same row, same folder, even after navigating away', async () => {
  const listings = { docs: listing('docs', []), '': listing('', []) }, api = fakeApi(listings), sent = [];
  let online = false;
  api.uploadFile = async (path, f) => { sent.push(`${path}/${f.name}`); if (f.name === 'b.txt' && !online) throw new ApiError(0, null, 'offline'); return {}; };
  const { root, browser } = await mount(listings, { ...DEF, path: 'docs' }, { api });
  const names = () => [...root.querySelectorAll('.upload-name')].map(e => e.textContent);
  choose(root, 'a.txt', 'b.txt', 'c.txt');
  await delay(10);
  eq(['a.txt', 'b.txt'].map(n => buttons(uploadRow(root, n))), [[], ['Retry']]);
  browser.show(DEF);
  await tick();
  press(uploadRow(root, 'b.txt'), 'Retry');                  // still offline: fails again, and can be retried again
  await delay(10);
  eq([uploadRow(root, 'b.txt').dataset.status, buttons(uploadRow(root, 'b.txt'))], ['failed', ['Retry']]);
  online = true;
  press(uploadRow(root, 'b.txt'), 'Retry');
  await delay(10);
  eq([uploadRow(root, 'b.txt').dataset.status, buttons(uploadRow(root, 'b.txt'))], ['done', []]);
  eq(names(), ['a.txt → /docs', 'b.txt → /docs', 'c.txt → /docs']);
  eq(sent, ['docs/a.txt', 'docs/b.txt', 'docs/c.txt', 'docs/b.txt', 'docs/b.txt']);
  root.querySelector('.uploads .link-button').click();        // Clear finished: nothing of the old attempts is left
  eq([names(), root.querySelector('.uploads').hidden], [[], true]);
}, { dom: true });
test('component', 'Retry is not offered for a file that can never be accepted, or a cancelled one', async () => {
  const api = fakeApi({ '': listing('', []) });
  const status = { 'big.bin': 413, 'bad.txt': 400, 'taken.txt': 409, 'server.txt': 500 };
  api.uploadFile = (path, f, { signal }) => new Promise((_, reject) => {
    if (status[f.name]) reject(new ApiError(status[f.name], null));
    signal.addEventListener('abort', () => reject(signal.reason));
  });
  const { root } = await mount({ '': listing('', []) }, DEF, { api });
  choose(root, 'big.bin', 'bad.txt', 'taken.txt', 'server.txt', 'cancelled.txt');
  await delay(10);
  press(uploadRow(root, 'cancelled.txt'), 'Cancel');
  await delay(10);
  eq(['big.bin', 'bad.txt', 'taken.txt', 'server.txt', 'cancelled.txt'].map(n => buttons(uploadRow(root, n))), [[], [], ['Retry'], ['Retry'], []]);
}, { dom: true });
test('component', 'keyboard focus stays in the uploads panel through a retry', async () => {
  const api = fakeApi({ '': listing('', []) });
  let online = false;
  api.uploadFile = async () => { await delay(5); if (!online) throw new ApiError(0, null, 'offline'); return {}; };
  const { root } = await mount({ '': listing('', []) }, DEF, { api });
  root.hidden = false;                                        // hidden elements can't take focus
  try {
    choose(root, 'a.txt');
    await delay(20);
    const seen = [], look = () => seen.push(document.activeElement.textContent);
    const retry = () => { const b = [...uploadRow(root, 'a.txt').querySelectorAll('button')].find(x => x.textContent === 'Retry'); b.focus(); b.click(); };
    retry(); look();
    await delay(20); look();                                  // failed again
    online = true;
    retry(); await delay(20); look();                         // done: the row has no buttons left
    eq(seen, ['Cancel', 'Retry', 'Clear finished']);
  } finally { root.hidden = true; }
}, { dom: true });

/** Runs every test (skipping DOM tests without a DOM); calls report(result) as each finishes. */
export async function run(report) {
  const hasDom = typeof document !== 'undefined';
  const results = [];
  for (const t of tests) {
    let result;
    if (t.dom && !hasDom) result = { ...t, status: 'skip' };
    else {
      try { await t.fn(); result = { ...t, status: 'pass' }; }
      catch (e) { result = { ...t, status: 'fail', error: e }; }
    }
    results.push(result);
    report?.(result);
  }
  return results;
}
