// Sorting and totals over API entries: { name, path, isDirectory, size, modified (ISO string) }.

// numeric: "file2" < "file10"; sensitivity 'base': "Docs" and "docs" compare equal (case-insensitive).
const collator = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });

const byName = (a, b) => collator.compare(a.name, b.name);
// A folder's size is everything below it, once the server has counted it (totals); until then it sorts as 0.
const sizeOf = e => (e.isDirectory ? e.totals?.bytes : e.size) ?? 0;
const KEYS = {
  name: byName,
  size: (a, b) => sizeOf(a) - sizeOf(b),
  // An unparseable date sorts as the epoch: a NaN difference would make the comparator inconsistent.
  modified: (a, b) => (Date.parse(a.modified) || 0) - (Date.parse(b.modified) || 0),
};

/**
 * Folders always first (in both directions); then the sort key in the given direction; ties broken by name
 * ascending. Unknown sort -> 'name' (Object.hasOwn: KEYS['__proto__'] would otherwise be Object.prototype).
 */
export function comparator(sort, desc) {
  const key = Object.hasOwn(KEYS, sort) ? KEYS[sort] : KEYS.name;
  const dir = desc ? -1 : 1;
  return (a, b) => {
    if (a.isDirectory !== b.isDirectory) return a.isDirectory ? -1 : 1;   // not multiplied by dir: folders stay on top
    return dir * key(a, b) || byName(a, b);
  };
}

/** {files, folders, bytes} for a list of entries (bytes = sum of file sizes only). Used for search results;
 *  folder listings use the server's counts, which cover the whole folder. */
export function totals(entries) {
  const t = { files: 0, folders: 0, bytes: 0 };
  for (const e of entries) {
    if (e.isDirectory) t.folders++;
    else { t.files++; t.bytes += e.size || 0; }
  }
  return t;
}
