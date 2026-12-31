// The file browser component: breadcrumbs, search, sortable listing, selection with rename/move/copy/delete,
// uploads, counts and sizes.
// It knows nothing about the URL or where it is mounted. The host calls show(state) and is told about user
// navigation through onNavigate(state, { replace }) — so the same component works inline, in a dialog, or in tests.

import * as realApi from './api.js';
import { debounce, latestOnly } from './async.js';
import * as realDialogs from './dialogs.js';
import { copyName, nameSelection } from './dialogs.js';
import { h } from './dom.js';
import { comparator, totals } from './entries.js';
import { count, formatBytes, formatDate } from './format.js';
import { parentPath, toSearch } from './router.js';
import { uploadAll } from './upload.js';

const SORT_COLUMNS = [
  { key: 'name', label: 'Name' },
  { key: 'size', label: 'Size' },
  { key: 'modified', label: 'Modified' },
];
const LISTING_CACHE_SIZE = 20;
// Above this many rows only the rows near the viewport exist in the DOM (measured: 100k plain rows took 1 s to
// render and scrolled at ~3 fps). Below it, every row is real: find-in-page and tabbing through all rows work.
const VIRTUAL_THRESHOLD = 1000;
const OVERSCAN = 20;                // rows kept above and below the visible ones, so fast scrolling doesn't show gaps

/**
 * @param {HTMLElement} root the element to render into (its contents are replaced)
 * @param {{ onNavigate: (state, opts: {replace?: boolean}) => void, api?: object, dialogs?: object, searchDelayMs?: number }} options
 *   api and dialogs default to the real modules; tests pass fakes.
 * @returns {{ show(state): void, refresh(): void, showError(message: string, details?: string[]): void, focusSearch(): void, readonly busy: boolean }}
 *   busy: an upload or a delete/move/copy is still running.
 */
export function createFileBrowser(root, { onNavigate, api = realApi, dialogs = realDialogs, searchDelayMs = 250, countingPollMs = 1500 }) {
  let state = null;          // what the host says we should show (normally: what the URL says)
  let view = null;           // { key, kind: 'listing' | 'search' | 'error', data?, error? } for the current state
  const listingCache = new Map();   // path -> DirectoryListing, most recently used last
  const uploads = [];        // upload items (see upload.js), newest last
  const uploadRows = new Map();     // item -> its row element
  const selected = new Set();       // paths of selected entries in the current view
  let selectionKey = null;          // the view the selection belongs to: navigating elsewhere clears it
  let operationRunning = false;     // a delete/move/copy/rename is in progress
  let countingTimer = null;         // re-fetches the view while the server is still counting folder totals
  let sorted = [];                  // the view's entries in display order (sorted once per render, not per scroll)
  let windowFirst = -1, windowLast = -1;   // the rows currently in the DOM when virtual
  let rowHeight = 0;                // measured once from a real row
  let windowQueued = false;

  // One request at a time for the main view: navigating away cancels a pending search, and vice versa.
  const loadView = latestOnly((s, signal) => s.q ? api.searchFiles(s.path, s.q, signal) : api.listFolder(s.path, signal));

  // ---------- skeleton (built once) ----------
  const crumbs = h('nav', { class: 'crumbs', 'aria-label': 'Folder path' });
  const searchInput = h('input', { type: 'search', class: 'search-input', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Search names' });
  const searchForm = h('form', { class: 'search', role: 'search', onsubmit: onSearchSubmit }, searchInput);
  const fileInput = h('input', { type: 'file', multiple: true, hidden: true, onchange: onFilesChosen });
  const uploadButton = h('button', { type: 'button', class: 'button', onclick: () => fileInput.click() }, 'Upload files…');
  // A plain link, like the files' own: the browser saves the zip while it arrives and shows the progress.
  const zipLink = h('a', { class: 'button', download: true }, 'Download zip');
  const banner = h('div', { class: 'banner', role: 'alert', hidden: true });
  const notice = h('div', { class: 'notice', role: 'status', hidden: true });
  const selectionCount = h('span', { class: 'selection-count' });
  const actionButton = (action, label, className = 'button') => h('button', { type: 'button', class: className, dataset: { action } }, label);
  const renameButton = actionButton('rename', 'Rename…');
  const actions = h('div', { class: 'actions', role: 'toolbar', 'aria-label': 'Selected items', hidden: true },
    selectionCount, renameButton, actionButton('move', 'Move to…'), actionButton('copy', 'Copy to…'),
    actionButton('delete', 'Delete…', 'button danger-outline'), actionButton('clear', 'Clear selection', 'link-button'));
  const uploadList = h('ul', { class: 'upload-list' });
  const clearUploadsButton = h('button', { type: 'button', class: 'link-button', onclick: clearFinishedUploads }, 'Clear finished');
  const uploadsPanel = h('section', { class: 'uploads', 'aria-label': 'Uploads', hidden: true },
    h('div', { class: 'uploads-head' }, h('h2', null, 'Uploads'), clearUploadsButton), uploadList);
  const headerRow = h('div', { class: 'row head', role: 'row' });
  const body = h('div', { class: 'rows', role: 'rowgroup' });
  const table = h('div', { class: 'table', role: 'table', 'aria-label': 'Folder contents' },
    h('div', { role: 'rowgroup' }, headerRow), body);
  const status = h('p', { class: 'status', role: 'status' });
  const dropHint = h('div', { class: 'drop-hint', 'aria-hidden': 'true' });

  root.classList.add('file-browser');
  root.replaceChildren(
    h('div', { class: 'toolbar' }, crumbs, searchForm, zipLink, uploadButton, fileInput),
    actions, banner, notice, uploadsPanel, table, status, dropHint);

  // ---------- events (delegated: rows come and go, the listeners stay) ----------
  root.addEventListener('click', onClick);
  root.addEventListener('change', onSelectionChange);
  // Windowed rendering follows scrolling and resizing (at most once per frame).
  table.addEventListener('scroll', queueWindow, { passive: true });
  // Focusing a row scrolls it into view at once, but the scroll event (and so the redraw) waits a frame; a fast Tab
  // could leave the last drawn row in between. Redraw right away instead (a no-op if the window hasn't moved).
  body.addEventListener('focusin', () => renderWindow());
  if (typeof ResizeObserver !== 'undefined') new ResizeObserver(queueWindow).observe(table);
  const commitSearch = debounce(q => {
    if (q === state.q) return;
    // The first keystroke of a search pushes (so Back returns to the folder); refinements replace that entry.
    onNavigate({ ...state, q }, { replace: Boolean(state.q) });
  }, searchDelayMs);
  searchInput.addEventListener('input', () => commitSearch(searchInput.value.trim()));
  searchInput.addEventListener('keydown', e => {
    if (e.key !== 'Escape' || !searchInput.value) return;
    e.preventDefault();                     // clear the search; don't let Escape also close a surrounding dialog
    searchInput.value = '';
    commitSearch('');
    commitSearch.flush();
  });
  wireDragAndDrop();

  return {
    show,
    refresh,
    showError,
    focusSearch: () => searchInput.focus(),
    get busy() { return operationRunning || uploads.some(u => u.status === 'queued' || u.status === 'uploading'); },
  };

  // ---------- state -> screen ----------

  function show(next) {
    // Another view replaces what the user was typing: a search still waiting for a pause would drag them back out of it.
    // refresh() passes the same state again (an upload finished, totals are still counting) and must not lose the typing.
    if (next !== state) commitSearch.cancel();
    state = next;
    // Don't overwrite what the user is typing ahead of the debounce; do follow Back/Forward and links.
    if (document.activeElement !== searchInput) searchInput.value = next.q;
    searchInput.placeholder = next.path ? `Search in /${next.path}…` : 'Search all files…';
    renderCrumbs();
    zipLink.href = api.folderZipUrl(next.path);
    zipLink.title = `Download everything in /${next.path}, with its subfolders, as one zip file`;

    const key = next.q ? `search\n${next.path}\n${next.q}` : `list\n${next.path}`;
    if (key !== selectionKey) {             // another folder or search: what was selected isn't on screen anymore
      selected.clear();
      selectionKey = key;
      table.scrollTop = 0;                  // and start it at the top
    }
    if (view?.key === key && view.kind !== 'error') renderView();   // only the sort changed: no request
    else fetchView(next, key);
  }

  function refresh() {
    view = null;
    if (state) show(state);
  }

  async function fetchView(s, key) {
    const cached = !s.q && listingCache.get(s.path);
    view = cached ? { key, kind: 'listing', data: cached } : { key, kind: s.q ? 'search' : 'listing', data: null };
    renderView();                           // cached: instant Back/Forward, revalidated below
    root.setAttribute('aria-busy', 'true');
    try {
      const data = await loadView(s);
      if (!s.q) remember(s.path, data);
      view = { key, kind: s.q ? 'search' : 'listing', data };
    } catch (e) {
      if (e.name === 'AbortError') return;  // a newer navigation replaced this one
      view = { key, kind: 'error', error: e };
    } finally {
      if (state === s) root.removeAttribute('aria-busy');
    }
    renderView();
  }

  // Move this listing to the newest end of the cache before evicting the oldest.
  function remember(path, listing) {
    listingCache.delete(path);
    listingCache.set(path, listing);
    if (listingCache.size > LISTING_CACHE_SIZE) listingCache.delete(listingCache.keys().next().value);
  }

  function renderCrumbs() {
    const parts = state.path ? state.path.split('/') : [];
    const items = [{ name: 'Root', path: '' }, ...parts.map((name, i) => ({ name, path: parts.slice(0, i + 1).join('/') }))];
    crumbs.replaceChildren(h('ol', null, items.map((item, i) => h('li', null,
      i === items.length - 1 && !state.q
        ? h('span', { 'aria-current': 'page' }, item.name)
        : folderLink(item.path, item.name)))));
  }

  function renderView() {
    const focus = focusedControl();           // rows and header are rebuilt below: put keyboard focus back afterwards
    try {
      renderViewContent();
    } finally {
      restoreFocus(focus);
    }
  }

  /**
   * What has keyboard focus, described so it can be found again after a redraw: a row's control by the entry's path
   * (order may change: a re-sort), or a header control. Removing the focused element would otherwise drop focus to
   * <body>, sending a keyboard user back to the start of the dialog.
   */
  function focusedControl() {
    const active = document.activeElement;
    if (!active || !root.contains(active)) return null;
    const row = active.closest('.row[data-path]');
    if (row) {
      const control = ['.select-box', 'a.name', 'a.folder-link'].find(selector => active.matches(selector));
      return control ? { path: row.dataset.path, control } : null;
    }
    if (active.matches('button[data-sort]')) return { sort: active.dataset.sort };
    if (active.matches('.select-all')) return { selectAll: true };
    return null;
  }

  function restoreFocus(focus) {
    if (!focus || (document.activeElement && document.activeElement !== document.body)) return;   // focus wasn't lost
    const target = focus.sort ? headerRow.querySelector(`button[data-sort="${focus.sort}"]`)
      : focus.selectAll ? headerRow.querySelector('.select-all')
        : body.querySelector(`.row[data-path="${CSS.escape(focus.path)}"] ${focus.control}`);
    target?.focus({ preventScroll: true });
  }

  function renderViewContent() {
    const searching = view.kind === 'search' || (view.kind === 'error' && state.q);
    table.classList.toggle('searching', Boolean(searching));
    renderHeader(searching);
    // Only where it's clear what it downloads: a folder with something in it. Not next to search results, which it ignores.
    // While a folder loads it stays, so the toolbar doesn't jump on every click.
    zipLink.hidden = Boolean(searching) || view.kind === 'error' || view.data?.entries.length === 0;

    if (view.kind === 'error') {
      const notFound = view.error.status === 404;
      body.replaceChildren(messageRow(view.error.message, notFound && state.path && [' ', folderLink('', 'Go to the root folder')]));
      status.textContent = '';
      updateSelection();
      return;
    }
    if (!view.data) {
      body.replaceChildren(messageRow(searching ? 'Searching…' : 'Loading…'));
      status.textContent = '';
      updateSelection();
      return;
    }

    performance.mark('fb:render:start');      // User Timing: visible in DevTools' Performance panel and to the perf script
    const entries = currentEntries();
    const present = new Set(entries.map(e => e.path));
    for (const path of selected) if (!present.has(path)) selected.delete(path);   // gone after a refresh
    sorted = [...entries].sort(comparator(state.sort, state.desc));
    const virtual = sorted.length > VIRTUAL_THRESHOLD;
    table.classList.toggle('virtual', virtual);
    table.setAttribute('aria-rowcount', String(sorted.length + 1));   // screen readers hear the real size, header included
    if (!sorted.length) {
      body.replaceChildren(messageRow(searching
        ? `No names contain “${state.q}”${state.path ? ` in /${state.path}` : ''}.`
        : 'This folder is empty. Drop files here to upload.'));
    } else if (virtual) {
      windowFirst = windowLast = -1;
      renderWindow();
    } else {
      body.replaceChildren(rowsFragment(0, sorted.length));
    }
    status.textContent = searching ? searchStatus(view.data) : listingStatus(view.data);
    updateSelection();
    pollWhileCounting();
    performance.measure('fb:render', 'fb:render:start');
  }

  /** The entries on screen (listing or search hits); [] while loading or after an error. */
  function currentEntries() {
    if (!view?.data) return [];
    return view.kind === 'search' ? view.data.hits : view.data.entries;
  }

  function renderHeader(searching) {
    const columns = searching
      ? [SORT_COLUMNS[0], { key: null, label: 'Folder' }, SORT_COLUMNS[1], SORT_COLUMNS[2]]
      : SORT_COLUMNS;
    const selectAll = h('input', { type: 'checkbox', class: 'select-all', 'aria-label': 'Select all' });
    headerRow.replaceChildren(h('div', { class: 'cell select', role: 'columnheader' }, selectAll), ...columns.map(({ key, label }) => {
      if (!key) return h('div', { class: 'cell folder', role: 'columnheader' }, label);
      const active = state.sort === key;
      return h('div', { class: `cell ${key}`, role: 'columnheader', 'aria-sort': active ? (state.desc ? 'descending' : 'ascending') : 'none' },
        h('button', { type: 'button', class: 'sort', dataset: { sort: key } }, label,
          h('span', { class: 'sort-mark', 'aria-hidden': 'true' }, active ? (state.desc ? '▼' : '▲') : '')));
    }));
  }

  /** Rows first..last-1 of `sorted`, built into one fragment: one DOM insertion, and no argument-count limit. */
  function rowsFragment(first, last) {
    const searching = view.kind === 'search';
    const fragment = document.createDocumentFragment();
    for (let i = first; i < last; i++) fragment.append(entryRow(sorted[i], searching, i));
    return fragment;
  }

  // Coalesce scroll and resize events into one redraw per frame.
  function queueWindow() {
    if (windowQueued || !table.classList.contains('virtual')) return;
    windowQueued = true;
    requestAnimationFrame(() => { windowQueued = false; renderWindow(); });
  }

  /**
   * Windowed rendering: only the rows near the viewport exist, between two spacers that keep the scrollbar honest.
   * Rows have a fixed height in this mode (CSS), so row i is at i * rowHeight.
   */
  function renderWindow() {
    if (!table.classList.contains('virtual') || !sorted.length) return;
    if (!rowHeight) {
      const probe = entryRow(sorted[0], view.kind === 'search', 0);
      body.replaceChildren(probe);
      rowHeight = probe.getBoundingClientRect().height;      // 0 while hidden (dialog closed): measured again next time
      windowFirst = windowLast = -1;                         // the probe replaced the rows: always redraw below
    }
    const height = rowHeight || 37;
    // How far the rows' top is from the top of the scrolled content (the sticky header sits above it).
    const rowsTop = body.getBoundingClientRect().top - table.getBoundingClientRect().top + table.scrollTop;
    const scrolled = Math.max(0, table.scrollTop - rowsTop);
    const first = Math.max(0, Math.floor(scrolled / height) - OVERSCAN);
    const last = Math.min(sorted.length, Math.ceil((scrolled + table.clientHeight) / height) + OVERSCAN);
    if (first === windowFirst && last === windowLast) return;
    windowFirst = first;
    windowLast = last;
    const spacer = rows => {
      const el = h('div', { class: 'spacer', 'aria-hidden': 'true' });
      el.style.height = `${rows * height}px`;               // CSSOM, not a style attribute: allowed by the CSP
      return el;
    };
    // Tabbing to a row near the window's edge scrolls it into view, which moves the window: keep that row focused,
    // so Tab carries on into the rows that just appeared.
    const focus = focusedControl();
    body.replaceChildren(spacer(first), rowsFragment(first, last), spacer(sorted.length - last));
    restoreFocus(focus);
  }

  function entryRow(entry, searching, index) {
    const name = entry.isDirectory
      ? folderLink(entry.path, entry.name, 'name dir')
      : h('a', { class: 'name file', href: api.downloadUrl(entry.path), download: entry.name }, entry.name);
    const folder = parentPath(entry.path);
    return h('div', { class: 'row', role: 'row', 'aria-rowindex': index + 2, dataset: { path: entry.path } },   // 1 is the header row
      h('div', { class: 'cell select', role: 'cell' },
        h('input', { type: 'checkbox', class: 'select-box', 'aria-label': `Select ${entry.name}`, checked: selected.has(entry.path), dataset: { path: entry.path } })),
      h('div', { class: 'cell name', role: 'cell' }, name),
      searching && h('div', { class: 'cell folder', role: 'cell' }, folderLink(folder, `/${folder}`)),
      entry.isDirectory ? folderSizeCell(entry.totals) : h('div', { class: 'cell size', role: 'cell' }, formatBytes(entry.size)),
      h('div', { class: 'cell modified', role: 'cell', title: entry.modified }, formatDate(entry.modified)));
  }

  function messageRow(...content) {
    return h('div', { class: 'row message', role: 'row' }, h('div', { class: 'cell', role: 'cell' }, content));
  }

  /** A real link (open in new tab, copy link address) that the click handler turns into in-app navigation. */
  function folderLink(path, text, className = 'folder-link') {
    const href = toSearch({ ...state, path, q: '' }) || './';
    return h('a', { class: className, href, dataset: { nav: path } }, text);
  }

  /** A folder's size is everything below it; the tooltip says how many files and folders that is. */
  function folderSizeCell(totals) {
    if (!totals) return h('div', { class: 'cell size', role: 'cell' });
    const what = `${count(totals.files, 'file')}, ${count(totals.folders, 'folder')} inside`;
    return h('div', { class: `cell size folder-size${totals.complete ? '' : ' counting'}`, role: 'cell',
      title: totals.complete ? what : `Still counting: ${what} so far` }, formatBytes(totals.bytes));
  }

  /** "Folder contents: 2 folders, 3 files · 1.2 KB · in all: 40 files, 6 folders, 3.4 MB". */
  function totalsText(totals) {
    if (!totals) return '';
    const all = `in all: ${count(totals.files, 'file')}, ${count(totals.folders, 'folder')}, ${formatBytes(totals.bytes)}`;
    return totals.complete ? ` · ${all}` : ` · ${all} so far (still counting…)`;
  }

  /**
   * While the server is still counting (a fresh start, or a big folder that just appeared), fetch the view again
   * every so often; a navigation replaces the timer.
   */
  function pollWhileCounting() {
    clearTimeout(countingTimer);
    const entries = currentEntries();
    const counting = view?.data?.totals?.complete === false || entries.some(e => e.totals && !e.totals.complete);
    if (!counting) return;
    const key = view.key;
    countingTimer = setTimeout(() => { if (view?.key === key && !operationRunning) refresh(); }, countingPollMs);
  }

  function listingStatus(listing) {
    return `${count(listing.directoryCount, 'folder')}, ${count(listing.fileCount, 'file')} · ${formatBytes(listing.totalBytes)}${totalsText(listing.totals)}`;
  }

  function searchStatus(result) {
    const t = totals(result.hits);
    const where = state.path ? ` in /${state.path}` : '';
    const summary = `${count(result.hits.length, 'match')}${where}: ${count(t.folders, 'folder')}, ${count(t.files, 'file')} · ${formatBytes(t.bytes)}`;
    return result.truncated ? `${summary}. Showing the first ${result.hits.length.toLocaleString()} — refine the search to see the rest.` : summary;
  }

  // ---------- user actions ----------

  function onClick(e) {
    const action = e.target.closest('button[data-action]');
    if (action) {
      runAction(action.dataset.action);
      return;
    }
    const sortButton = e.target.closest('button[data-sort]');
    if (sortButton) {
      const sort = sortButton.dataset.sort;
      // Replace: Back should leave the folder, not undo a sort.
      onNavigate({ ...state, sort, desc: state.sort === sort ? !state.desc : false }, { replace: true });
      return;
    }
    const link = e.target.closest('a[data-nav]');
    // Let the browser handle new-tab/new-window clicks on the real href.
    if (!link || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
    e.preventDefault();
    onNavigate({ ...state, path: link.dataset.nav, q: '' }, {});
  }

  // Enter commits the pending search immediately.
  function onSearchSubmit(e) {
    e.preventDefault();
    commitSearch(searchInput.value.trim());
    commitSearch.flush();
  }

  function showError(message, details = []) {
    banner.replaceChildren(
      h('div', null, h('span', null, message), details.length > 0 && h('ul', { class: 'banner-list' }, details.map(d => h('li', null, d)))),
      h('button', { type: 'button', class: 'link-button', onclick: () => { banner.hidden = true; } }, 'Dismiss'));
    banner.hidden = false;
  }

  function showNotice(message) {
    notice.replaceChildren(
      h('span', null, message),
      h('button', { type: 'button', class: 'link-button', onclick: () => { notice.hidden = true; } }, 'Dismiss'));
    notice.hidden = false;
  }

  // ---------- selection and rename / move / copy / delete ----------

  // Select all applies to the full result set, including rows outside the viewport.
  function onSelectionChange(e) {
    if (e.target.matches('.select-box')) {
      if (e.target.checked) selected.add(e.target.dataset.path);
      else selected.delete(e.target.dataset.path);
    } else if (e.target.matches('.select-all')) {
      for (const entry of currentEntries()) {
        if (e.target.checked) selected.add(entry.path);
        else selected.delete(entry.path);
      }
      for (const box of body.querySelectorAll('.select-box')) box.checked = e.target.checked;
    } else {
      return;
    }
    updateSelection();
  }

  /** Header checkbox, the actions bar and its buttons, from `selected` and whether an operation is running. */
  function updateSelection() {
    const entries = currentEntries();
    const n = entries.filter(e => selected.has(e.path)).length;
    const selectAll = headerRow.querySelector('.select-all');
    if (selectAll) {
      selectAll.checked = n > 0 && n === entries.length;
      selectAll.indeterminate = n > 0 && n < entries.length;
      selectAll.disabled = entries.length === 0 || operationRunning;
    }
    actions.hidden = n === 0;
    selectionCount.textContent = operationRunning ? 'Working…' : `${count(n, 'item')} selected`;
    for (const button of actions.querySelectorAll('button')) button.disabled = operationRunning;
    renameButton.disabled = operationRunning || n !== 1;
  }

  async function runAction(action) {
    if (operationRunning) return;
    if (action === 'clear') {
      selected.clear();
      for (const box of body.querySelectorAll('.select-box')) box.checked = false;
      updateSelection();
      return;
    }
    const items = currentEntries().filter(e => selected.has(e.path));
    if (!items.length) return;
    const plan = action === 'delete' ? await planDelete(items)
      : action === 'rename' ? await planRename(items[0])
        : await planTransfer(action, items);
    if (plan) await perform(plan);
  }

  // A function declaration, like everything after the `return` above: a `const` here would never be initialized.
  function describe(items) {
    return items.length === 1 ? `“${items[0].name}”` : `${items.length} items`;
  }

  async function planDelete(items) {
    // Say what a folder holds before it goes: "archive/ (12 files, 3 folders, 4.2 MB)".
    const describeItem = i => !i.isDirectory ? i.name
      : i.totals ? `${i.name}/ (${count(i.totals.files, 'file')}, ${count(i.totals.folders, 'folder')}, ${formatBytes(i.totals.bytes)})`
        : `${i.name}/`;
    const preview = items.slice(0, 6).map(describeItem)
      .concat(items.length > 6 ? [`…and ${items.length - 6} more`] : []);
    const confirmed = await dialogs.confirmDialog({
      title: `Delete ${describe(items)}?`,
      message: items.some(i => i.isDirectory)
        ? "Folders are deleted with everything in them. This can't be undone."
        : "This can't be undone.",
      items: items.length > 1 || items[0].isDirectory ? preview : [],
      confirmLabel: 'Delete',
      danger: true,
    });
    if (!confirmed) return null;
    // recursive only for folders the user just confirmed; the server still refuses one holding hidden items
    return { verb: 'Deleted', items, run: item => api.deleteEntry(item.path, { recursive: item.isDirectory }) };
  }

  async function planRename(item) {
    const name = await dialogs.promptDialog({
      title: 'Rename',
      label: `New name for “${item.name}”`,
      value: item.name,
      confirmLabel: 'Rename',
      select: nameSelection(item.name, item.isDirectory),
      validate: text => !text ? 'Enter a name.'
        : /[\\/]/.test(text) ? "A name can't contain / or \\."
          : null,                           // everything else is checked by the server, which has the full rules
    });
    if (name === null || name === item.name) return null;
    return { verb: 'Renamed', items: [item], run: i => api.moveEntry(i.path, parentPath(i.path), name) };
  }

  async function planTransfer(action, items) {
    const moving = action === 'move';
    const destination = await dialogs.pickFolder({
      title: `${moving ? 'Move' : 'Copy'} ${describe(items)} to…`,
      startPath: state.path,
      confirmLabel: moving ? 'Move here' : 'Copy here',
      api,
      // A folder can't go into itself or anything below it.
      isAllowed: path => !items.some(i => i.isDirectory && (path === i.path || path.startsWith(`${i.path}/`))),
    });
    if (destination === null) return null;
    return {
      verb: moving ? 'Moved' : 'Copied',
      items,
      run: item => moving
        ? api.moveEntry(item.path, destination)
        // Copying into the folder it's already in needs a new name.
        : api.copyEntry(item.path, destination, parentPath(item.path) === destination ? copyName(item.name, item.isDirectory) : undefined),
    };
  }

  /** One request per item, in order; a failure doesn't stop the rest. Then one summary and a refresh. */
  async function perform({ verb, items, run }) {
    operationRunning = true;
    updateSelection();
    notice.hidden = true;
    const failures = [];
    let skipped = 0;
    for (const item of items) {
      try {
        skipped += (await run(item))?.skipped ?? 0;
      } catch (e) {
        failures.push(`${item.name}: ${e.message}`);
      }
    }
    operationRunning = false;
    selected.clear();
    listingCache.clear();                   // folders on both sides of a move changed; dropping the cache is always right
    const done = items.length - failures.length;
    if (done > 0) {
      showNotice(`${verb} ${failures.length ? `${done} of ${items.length} items` : count(done, 'item')}.`
        + (skipped ? ` ${count(skipped, 'hidden item')} inside ${skipped === 1 ? 'was' : 'were'} not copied.` : ''));
    }
    if (failures.length) showError(`${failures.length === 1 ? 'One item' : `${failures.length} items`} couldn't be ${verb.toLowerCase()}:`, failures);
    refresh();
  }

  // ---------- uploads ----------

  function onFilesChosen() {
    startUploads(fileInput.files);
    fileInput.value = '';                   // choosing the same file again must fire 'change' again
  }

  async function startUploads(fileList, folder = state.path) {
    const files = [...fileList];
    if (!files.length) return;
    // The first uploads start, and call onChange, before uploadAll returns, so the folder is passed along
    // rather than set on the items afterwards.
    const render = item => renderUpload(item, folder);
    const batch = uploadAll(files, (file, opts) => api.uploadFile(folder, file, opts), { onChange: render });
    for (const item of batch.items) {
      uploads.push(item);
      render(item);
    }
    await batch.done;
    listingCache.delete(folder);
    if (!state.q && state.path === folder) refresh();
  }

  /** Sends a failed file again, as a new upload that takes over the old one's place in the list. */
  function retryUpload(item, folder) {
    const oldRow = uploadRows.get(item);
    uploadRows.delete(item);
    uploads.splice(uploads.indexOf(item), 1);
    startUploads([item.file], folder);                       // adds its row, at the end, before returning
    const row = uploadRows.get(uploads.at(-1));
    oldRow.li.replaceWith(row.li);
    row.cancel.focus();
  }

  function renderUpload(item, folder) {
    let row = uploadRows.get(item);
    if (!row) {
      row = {
        progress: h('progress', { max: 1, value: 0 }),
        text: h('span', { class: 'upload-status' }),
        cancel: h('button', { type: 'button', class: 'link-button', onclick: () => item.cancel() }, 'Cancel'),
        retry: h('button', { type: 'button', class: 'link-button', onclick: () => retryUpload(item, folder) }, 'Retry'),
      };
      row.li = h('li', { class: 'upload' },
        h('span', { class: 'upload-name' }, item.file.name, h('span', { class: 'upload-target' }, ` → /${folder}`)),
        row.progress, row.text, row.cancel, row.retry);
      uploadRows.set(item, row);
      uploadList.append(row.li);
      uploadsPanel.hidden = false;
    }
    row.li.dataset.status = item.status;
    row.progress.value = item.progress;
    row.text.textContent = {
      queued: 'Waiting…',
      uploading: `${Math.round(item.progress * 100)}%`,
      done: 'Done',
      cancelled: 'Cancelled',
      failed: item.error?.message ?? 'Failed',
    }[item.status];
    const hadFocus = row.li.contains(document.activeElement);
    row.cancel.hidden = item.status !== 'queued' && item.status !== 'uploading';
    // Not for a file the server never accepts: a bad name (400) or too big (413). A name that's taken can be freed.
    row.retry.hidden = item.status !== 'failed' || [400, 413].includes(item.error?.status);
    if (hadFocus && row.cancel.hidden) (row.retry.hidden ? clearUploadsButton : row.retry).focus();
  }

  function clearFinishedUploads() {
    for (let i = uploads.length - 1; i >= 0; i--) {
      const item = uploads[i];
      if (item.status === 'queued' || item.status === 'uploading') continue;
      uploadRows.get(item)?.li.remove();
      uploadRows.delete(item);
      uploads.splice(i, 1);
    }
    uploadsPanel.hidden = uploads.length === 0;
  }

  function wireDragAndDrop() {
    // dragenter/dragleave also fire when crossing child elements, so count depth instead of toggling.
    let depth = 0;
    const hasFiles = e => e.dataTransfer?.types.includes('Files');
    root.addEventListener('dragenter', e => {
      if (!hasFiles(e)) return;
      e.preventDefault();
      if (depth++ === 0) {
        dropHint.textContent = `Drop to upload to /${state.path}`;
        root.classList.add('dragging');
      }
    });
    root.addEventListener('dragover', e => {
      if (!hasFiles(e)) return;
      e.preventDefault();                   // the default action of dragover is "not droppable"
      e.dataTransfer.dropEffect = 'copy';
    });
    root.addEventListener('dragleave', e => {
      if (hasFiles(e) && --depth === 0) root.classList.remove('dragging');
    });
    root.addEventListener('drop', e => {
      if (!hasFiles(e)) return;
      e.preventDefault();
      depth = 0;
      root.classList.remove('dragging');
      startUploads(e.dataTransfer.files);
    });
  }
}
