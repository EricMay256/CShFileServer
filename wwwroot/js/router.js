// URL <-> view state. The URL is the single source of truth: everything the user sees can be reloaded, bookmarked
// and shared, and Back/Forward just work.

const SORTS = ['name', 'size', 'modified'];

/** '\a\\b//c/' -> 'a/b/c'. Null-safe because URLSearchParams.get() returns null for a missing key. */
export function normalizePath(p) {
  return (p ?? '').replace(/\\/g, '/').replace(/\/{2,}/g, '/').replace(/^\/+|\/+$/g, '');
}

/** 'a/b/c' -> 'a/b'; 'a' -> ''; '' -> ''. */
export function parentPath(path) {
  const i = path.lastIndexOf('/');
  return i < 0 ? '' : path.slice(0, i);
}

/**
 * Parse a query string into view state. Unknown or hostile values fall back to defaults.
 * @param {string} search e.g. '?path=a%2Fb&sort=size'
 * @returns {{open: boolean, path: string, q: string, sort: 'name'|'size'|'modified', desc: boolean}}
 *   open: whether the browser dialog is showing. The rest is kept while it's closed, so reopening resumes there.
 */
export function readState(search) {
  // URLSearchParams strips a leading '?', percent-decodes, and decodes '+' as space.
  const p = new URLSearchParams(search);
  const sort = p.get('sort');
  return {
    open: p.get('open') === '1',
    path: normalizePath(p.get('path')),
    q: p.get('q') ?? '',
    sort: SORTS.includes(sort) ? sort : 'name',
    desc: p.get('desc') === '1',
  };
}

/**
 * Canonical query string for a state: defaults omitted, keys in a fixed order (open, path, q, sort, desc),
 * '/' left readable.
 * '' when everything is default. Round-trips: readState(toSearch(s)) deep-equals s for any normalized s.
 */
export function toSearch(state) {
  const p = new URLSearchParams();
  if (state.open) p.set('open', '1');
  if (state.path) p.set('path', state.path);
  if (state.q) p.set('q', state.q);
  if (state.sort && state.sort !== 'name') p.set('sort', state.sort);
  if (state.desc) p.set('desc', '1');
  // A literal '%' is already encoded as %25, so every remaining '%2F' really is a '/'.
  const qs = p.toString().replaceAll('%2F', '/');
  return qs ? '?' + qs : '';
}
