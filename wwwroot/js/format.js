const UNITS = ['B', 'KB', 'MB', 'GB', 'TB'];

/**
 * 1024-based, like Windows Explorer. '' for negative/non-finite. Bytes as integers ("1023 B"); above that one
 * decimal when < 10 ("1.0 KB", "1.5 KB"), none otherwise ("10 KB", "512 MB").
 */
export function formatBytes(n) {
  if (typeof n !== 'number' || !Number.isFinite(n) || n < 0) return '';
  let v = Math.round(n), i = 0;                  // whole bytes first, so 1023.6 B becomes 1.0 KB, not "1024 B"
  while (v >= 1024 && i < UNITS.length - 1) { v /= 1024; i++; }
  if (i === 0) return `${v} B`;
  let text = v < 10 ? v.toFixed(1) : v.toFixed(0);
  // Rounding can cross a boundary: 9.96 -> "10.0" should read "10"; 1023.6 KB -> "1024 KB" should be "1.0 MB".
  if (text === '10.0') text = '10';
  if (Number(text) >= 1024 && i < UNITS.length - 1) { text = '1.0'; i++; }
  return `${text} ${UNITS[i]}`;
}

const dateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });

/** Local, human-readable date for an ISO timestamp; '' if it doesn't parse. */
export function formatDate(iso) {
  const t = Date.parse(iso);
  return Number.isFinite(t) ? dateFormat.format(t) : '';
}

/** "1 file", "2 files", "1,024 files". */
export function count(n, noun) {
  return `${n.toLocaleString()} ${noun}${n === 1 ? '' : 's'}`;
}
