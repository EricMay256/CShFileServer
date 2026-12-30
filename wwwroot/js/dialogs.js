// Small modal dialogs for confirmations, names and picking a folder. Each is a native <dialog> opened with
// showModal(), so it stacks above the browser dialog, traps focus, and Esc cancels just the top one. Every function
// returns a promise that resolves with the answer, or null when cancelled.

import { latestOnly } from './async.js';
import { h } from './dom.js';

let nextId = 0;

/**
 * Shows a modal built from `content` and `buttons`; resolves with what `settle` was called with (null on cancel).
 * `setup(settle)` wires the dialog's own controls and returns the element to focus first.
 */
function showModal(title, content, buttons, setup) {
  return new Promise(resolve => {
    const titleId = `dialog-title-${++nextId}`;
    const dialog = h('dialog', { class: 'small-dialog', 'aria-labelledby': titleId },
      h('form', { class: 'small-dialog-form', novalidate: true },
        h('h2', { id: titleId }, title),
        content,
        h('div', { class: 'small-dialog-buttons' }, buttons)));
    let result = null;
    const settle = value => { result = value; dialog.close(); };
    dialog.addEventListener('close', () => { dialog.remove(); resolve(result); }, { once: true });
    document.body.append(dialog);
    const focus = setup(settle, dialog.querySelector('form'));
    dialog.showModal();
    focus?.focus();
  });
}

const button = (label, className, onclick) => h('button', { type: 'button', class: `button ${className}`, onclick }, label);

/** Resolves true when confirmed. Cancel has the initial focus when `danger`, so Enter alone never destroys anything. */
export function confirmDialog({ title, message, items = [], confirmLabel = 'OK', danger = false }) {
  let cancel, confirm;
  return showModal(title,
    [h('p', null, message), items.length > 0 && h('ul', { class: 'dialog-list' }, items.map(i => h('li', null, i)))],
    [cancel = button('Cancel', ''), confirm = button(confirmLabel, danger ? 'danger' : 'primary')],
    settle => {
      cancel.onclick = () => settle(false);
      confirm.onclick = () => settle(true);
      return danger ? cancel : confirm;
    }).then(value => value === true);
}

/** Resolves with the entered text, or null. `validate(text)` returns an error message or null. */
export function promptDialog({ title, label, value = '', confirmLabel = 'OK', validate = () => null, select }) {
  const inputId = `dialog-input-${++nextId}`;
  const input = h('input', { id: inputId, class: 'text-input', type: 'text', value, autocomplete: 'off', spellcheck: 'false' });
  const error = h('p', { class: 'field-error', role: 'alert', hidden: true });
  const submit = h('button', { type: 'submit', class: 'button primary' }, confirmLabel);
  const cancel = button('Cancel', '');
  return showModal(title,
    [h('label', { class: 'field-label', for: inputId }, label), input, error],
    [cancel, submit],
    (settle, form) => {
      cancel.onclick = () => settle(null);
      form.addEventListener('submit', e => {
        e.preventDefault();
        const text = input.value.trim();
        const problem = validate(text);
        error.textContent = problem ?? '';
        error.hidden = !problem;
        if (!problem) settle(text);
      });
      // e.g. select "report" in "report.pdf", so typing replaces the name but keeps the extension
      queueMicrotask(() => input.setSelectionRange(...(select ?? [0, input.value.length])));
      return input;
    });
}

/**
 * Lets the user walk the folder tree (folders only) and choose one. Resolves with its path ('' = root) or null.
 * `isAllowed(path)` false: shown, but can't be entered or chosen (e.g. a folder being moved, or its subfolders).
 */
export function pickFolder({ title, startPath = '', confirmLabel = 'Choose', api, isAllowed = () => true }) {
  let path = startPath;
  const crumbs = h('nav', { class: 'crumbs', 'aria-label': 'Folder path' });
  const list = h('ul', { class: 'folder-list', 'aria-label': 'Folders' });
  const status = h('p', { class: 'field-error', role: 'alert', hidden: true });
  const choose = h('button', { type: 'button', class: 'button primary' }, confirmLabel);
  const cancel = button('Cancel', '');
  const load = latestOnly((p, signal) => api.listFolder(p, signal));

  async function open(next) {
    path = next;
    choose.disabled = !isAllowed(path);
    const parts = path ? path.split('/') : [];
    crumbs.replaceChildren(h('ol', null, [{ name: 'Root', path: '' }, ...parts.map((name, i) => ({ name, path: parts.slice(0, i + 1).join('/') }))]
      .map((c, i, all) => h('li', null, i === all.length - 1
        ? h('span', { 'aria-current': 'location' }, c.name)
        : h('button', { type: 'button', class: 'link-button', dataset: { path: c.path } }, c.name)))));
    list.replaceChildren(h('li', { class: 'muted' }, 'Loading…'));
    status.hidden = true;
    try {
      const folders = (await load(path)).entries.filter(e => e.isDirectory).sort((a, b) => a.name.localeCompare(b.name, undefined, { numeric: true }));
      list.replaceChildren(...(folders.length ? folders.map(f => h('li', null,
        h('button', { type: 'button', class: 'folder-button', dataset: { path: f.path }, disabled: !isAllowed(f.path) }, f.name)))
        : [h('li', { class: 'muted' }, 'No subfolders.')]));
    } catch (e) {
      if (e.name === 'AbortError') return;
      list.replaceChildren();
      status.textContent = e.message;
      status.hidden = false;
    }
  }

  return showModal(title, [crumbs, list, status], [cancel, choose], (settle, form) => {
    cancel.onclick = () => settle(null);
    choose.onclick = () => settle(path);
    form.addEventListener('click', e => {
      const target = e.target.closest('button[data-path]');
      if (target && !target.disabled) open(target.dataset.path);
    });
    open(startPath);
    return choose;
  });
}

/** "report.pdf" -> [0, 6]: the part of a file name before its extension (the whole name for folders/dot-files). */
export function nameSelection(name, isDirectory) {
  const dot = name.lastIndexOf('.');
  return [0, isDirectory || dot <= 0 ? name.length : dot];
}

/** "a/b/report.pdf" copied into "a/b" -> "report (copy).pdf". */
export function copyName(name, isDirectory) {
  const [, end] = nameSelection(name, isDirectory);
  return `${name.slice(0, end)} (copy)${name.slice(end)}`;
}
