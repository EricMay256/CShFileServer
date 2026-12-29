// Page glue: the URL is the source of truth. Load, in-app navigation and Back/Forward all go through onRoute().

import { createFileBrowser } from './file-browser.js';
import { readState, toSearch } from './router.js';

const browser = createFileBrowser(document.getElementById('browser'), { onNavigate: navigate });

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
  browser.show(state);
}

addEventListener('popstate', onRoute);

// Safety net: an error nobody caught is shown, not just logged. AbortError only means "replaced by a newer request".
addEventListener('unhandledrejection', e => {
  if (e.reason?.name === 'AbortError') { e.preventDefault(); return; }
  browser.showError(e.reason?.message ?? String(e.reason));
});
addEventListener('error', e => browser.showError(e.message));

// Dropping a file outside the browser must not navigate the tab away to that file.
for (const type of ['dragover', 'drop']) addEventListener(type, e => e.preventDefault());

onRoute();
