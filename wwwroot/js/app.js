// Page glue: the URL is the source of truth, including whether the dialog is open (?open=1). Load, in-app
// navigation, the trigger, closing, and Back/Forward all end in onRoute().

import { createFileBrowser } from './file-browser.js';
import { readState, toSearch } from './router.js';

const dialog = document.getElementById('browser-dialog');
const trigger = document.getElementById('open-browser');
const browser = createFileBrowser(document.getElementById('browser'), {
  // Only while it's on screen. A search still waiting for a pause in typing can fire just after the dialog closed, and
  // its state says open=1, so it would open the dialog again. Checked here rather than in the 'close' event, which
  // comes with the next drawn frame: on a busy machine that can be after the search. Reopening calls show(), which drops the search.
  onNavigate: (state, options) => { if (dialog.open) navigate(state, options); },
});

function navigate(state, { replace = false } = {}) {
  // '' as a URL would mean "the current URL" (query and all), so the default state needs the bare path.
  const url = toSearch(state) || location.pathname;
  history[replace ? 'replaceState' : 'pushState'](null, '', url);
  onRoute();                                       // pushState does not fire popstate
}

function onRoute() {
  const state = readState(location.search);
  // Canonical URL: '?path=/a//b/&sort=bogus' becomes '?path=a/b', so every view has exactly one address.
  const canonical = toSearch(state);
  if (canonical !== location.search) history.replaceState(null, '', canonical || location.pathname);

  if (!state.open) {
    if (dialog.open) dialog.close();               // e.g. Back past the moment it was opened
    return;                                        // nothing to fetch while it's closed
  }
  const opening = !dialog.open;
  if (opening) dialog.showModal();
  browser.show(state);
  // Focus after show(): show() leaves a focused search box alone (the user may be typing ahead of the debounce),
  // so focusing first would leave a deep link's ?q= out of the box.
  if (opening) browser.focusSearch();
}

// Open: a new history entry, so Back closes it again. The rest of the URL (folder, search, sort) is kept while
// closed, so reopening resumes where you were.
trigger.addEventListener('click', () => navigate({ ...readState(location.search), open: true }));

// Close (button, Esc, backdrop): drop open=1 with a new entry, so Back reopens it. If the URL already says
// "closed" (we closed it in onRoute), there is nothing to record.
document.getElementById('close-browser').addEventListener('click', () => dialog.close());
dialog.addEventListener('close', () => {
  const state = readState(location.search);
  if (state.open) navigate({ ...state, open: false });
  trigger.focus();
});

// Backdrop click closes. The dialog has no padding, so a click whose target is the <dialog> itself landed on the
// backdrop. Require the press to start there too: a text selection dragged out of the dialog must not close it.
let pressedOnBackdrop = false;
dialog.addEventListener('pointerdown', e => { pressedOnBackdrop = e.target === dialog; });
dialog.addEventListener('click', e => {
  if (pressedOnBackdrop && e.target === dialog) dialog.close();
});

addEventListener('popstate', onRoute);

// Closing the dialog doesn't stop uploads (they continue, and show again on reopen); leaving the page would.
addEventListener('beforeunload', e => { if (browser.busy) e.preventDefault(); });

// Safety net: an error nobody caught is shown, not just logged. AbortError only means "replaced by a newer request".
addEventListener('unhandledrejection', e => {
  if (e.reason?.name === 'AbortError') { e.preventDefault(); return; }
  browser.showError(e.reason?.message ?? String(e.reason));
});
addEventListener('error', e => browser.showError(e.message));

// Dropping a file outside the browser must not navigate the tab away to that file.
for (const type of ['dragover', 'drop']) addEventListener(type, e => e.preventDefault());

onRoute();
