// The file browser component: breadcrumbs, search, sortable listing, uploads, counts and sizes.
// It knows nothing about the URL or where it is mounted. The host calls show(state) and is told about user
// navigation through onNavigate(state, { replace }) — so the same component works inline, in a dialog, or in tests.

import * as realApi from './api.js';
import { debounce, latestOnly } from './async.js';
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

/**
 * @param {HTMLElement} root the element to render into (its contents are replaced)
 * @param {{ onNavigate: (state, opts: {replace?: boolean}) => void, api?: object, searchDelayMs?: number }} options
 * @returns {{ show(state): void, refresh(): void, showError(message: string): void, focusSearch(): void, readonly busy: boolean }}
 *   busy: an upload is queued or running.
 */
export function createFileBrowser(root, { onNavigate, api = realApi, searchDelayMs = 250 }) {
  let state = null;          // what the host says we should show (normally: what the URL says)
  let view = null;           // { key, kind: 'listing' | 'search' | 'error', data?, error? } for the current state
  const listingCache = new Map();   // path -> DirectoryListing, most recently used last
  const uploads = [];        // upload items (see upload.js), newest last
  const uploadRows = new Map();     // item -> its row element

  // One request at a time for the main view: navigating away cancels a pending search, and vice versa.
  const loadView = latestOnly((s, signal) => s.q ? api.searchFiles(s.path, s.q, signal) : api.listFolder(s.path, signal));

  // ---------- skeleton (built once) ----------
  const crumbs = h('nav', { class: 'crumbs', 'aria-label': 'Folder path' });
  const searchInput = h('input', { type: 'search', class: 'search-input', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Search names' });
  const searchForm = h('form', { class: 'search', role: 'search', onsubmit: onSearchSubmit }, searchInput);
  const fileInput = h('input', { type: 'file', multiple: true, hidden: true, onchange: onFilesChosen });
  const uploadButton = h('button', { type: 'button', class: 'button', onclick: () => fileInput.click() }, 'Upload files…');
  const banner = h('div', { class: 'banner', role: 'alert', hidden: true });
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
    h('div', { class: 'toolbar' }, crumbs, searchForm, uploadButton, fileInput),
    banner, uploadsPanel, table, status, dropHint);

  // ---------- events (delegated: rows come and go, the listeners stay) ----------
  root.addEventListener('click', onClick);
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
    get busy() { return uploads.some(u => u.status === 'queued' || u.status === 'uploading'); },
  };

  // ---------- state -> screen ----------

  function show(next) {
    state = next;
    // Don't overwrite what the user is typing ahead of the debounce; do follow Back/Forward and links.
    if (document.activeElement !== searchInput) searchInput.value = next.q;
    searchInput.placeholder = next.path ? `Search in /${next.path}…` : 'Search all files…';
    renderCrumbs();

    const key = next.q ? `search\n${next.path}\n${next.q}` : `list\n${next.path}`;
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
    const searching = view.kind === 'search' || (view.kind === 'error' && state.q);
    table.classList.toggle('searching', Boolean(searching));
    renderHeader(searching);

    if (view.kind === 'error') {
      const notFound = view.error.status === 404;
      body.replaceChildren(messageRow(view.error.message, notFound && state.path && [' ', folderLink('', 'Go to the root folder')]));
      status.textContent = '';
      return;
    }
    if (!view.data) {
      body.replaceChildren(messageRow(searching ? 'Searching…' : 'Loading…'));
      status.textContent = '';
      return;
    }

    const entries = searching ? view.data.hits : view.data.entries;
    const rows = [...entries].sort(comparator(state.sort, state.desc)).map(e => entryRow(e, searching));
    body.replaceChildren(...(rows.length ? rows : [messageRow(searching
      ? `No names contain “${state.q}”${state.path ? ` in /${state.path}` : ''}.`
      : 'This folder is empty. Drop files here to upload.')]));
    status.textContent = searching ? searchStatus(view.data) : listingStatus(view.data);
  }

  function renderHeader(searching) {
    const columns = searching
      ? [SORT_COLUMNS[0], { key: null, label: 'Folder' }, SORT_COLUMNS[1], SORT_COLUMNS[2]]
      : SORT_COLUMNS;
    headerRow.replaceChildren(...columns.map(({ key, label }) => {
      if (!key) return h('div', { class: 'cell', role: 'columnheader' }, label);
      const active = state.sort === key;
      return h('div', { class: `cell ${key}`, role: 'columnheader', 'aria-sort': active ? (state.desc ? 'descending' : 'ascending') : 'none' },
        h('button', { type: 'button', class: 'sort', dataset: { sort: key } }, label,
          h('span', { class: 'sort-mark', 'aria-hidden': 'true' }, active ? (state.desc ? '▼' : '▲') : '')));
    }));
  }

  function entryRow(entry, searching) {
    const name = entry.isDirectory
      ? folderLink(entry.path, entry.name, 'name dir')
      : h('a', { class: 'name file', href: api.downloadUrl(entry.path), download: entry.name }, entry.name);
    const folder = parentPath(entry.path);
    return h('div', { class: 'row', role: 'row' },
      h('div', { class: 'cell name', role: 'cell' }, name),
      searching && h('div', { class: 'cell folder', role: 'cell' }, folderLink(folder, `/${folder}`)),
      h('div', { class: 'cell size', role: 'cell' }, entry.isDirectory ? '' : formatBytes(entry.size)),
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

  function listingStatus(listing) {
    return `${count(listing.directoryCount, 'folder')}, ${count(listing.fileCount, 'file')} · ${formatBytes(listing.totalBytes)}`;
  }

  function searchStatus(result) {
    const t = totals(result.hits);
    const where = state.path ? ` in /${state.path}` : '';
    const summary = `${count(result.hits.length, 'match')}${where}: ${count(t.folders, 'folder')}, ${count(t.files, 'file')} · ${formatBytes(t.bytes)}`;
    return result.truncated ? `${summary}. Showing the first ${result.hits.length.toLocaleString()} — refine the search to see the rest.` : summary;
  }

  // ---------- user actions ----------

  function onClick(e) {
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

  function showError(message) {
    banner.replaceChildren(
      h('span', null, message),
      h('button', { type: 'button', class: 'link-button', 'aria-label': 'Dismiss', onclick: () => { banner.hidden = true; } }, 'Dismiss'));
    banner.hidden = false;
  }

  // ---------- uploads ----------

  function onFilesChosen() {
    startUploads(fileInput.files);
    fileInput.value = '';                   // choosing the same file again must fire 'change' again
  }

  async function startUploads(fileList) {
    const files = [...fileList];
    if (!files.length) return;
    const folder = state.path;
    const batch = uploadAll(files, (file, opts) => api.uploadFile(folder, file, opts), { onChange: renderUpload });
    for (const item of batch.items) {
      item.folder = folder;
      uploads.push(item);
      renderUpload(item);
    }
    await batch.done;
    listingCache.delete(folder);
    if (!state.q && state.path === folder) refresh();
  }

  function renderUpload(item) {
    let row = uploadRows.get(item);
    if (!row) {
      row = {
        progress: h('progress', { max: 1, value: 0 }),
        text: h('span', { class: 'upload-status' }),
        cancel: h('button', { type: 'button', class: 'link-button', onclick: () => item.cancel() }, 'Cancel'),
      };
      row.li = h('li', { class: 'upload' },
        h('span', { class: 'upload-name' }, item.file.name, h('span', { class: 'upload-target' }, ` → /${item.folder}`)),
        row.progress, row.text, row.cancel);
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
    row.cancel.hidden = item.status !== 'queued' && item.status !== 'uploading';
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
