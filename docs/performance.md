# Performance

How the file browser stays fast with large folders and trees, what was measured, and what was deliberately left out.

**In short:** the server was already fast enough, so it didn't need server-side paging. The browser wasn't: a 100,000-entry folder took a second to draw and scrolled at about 3 frames per second. Drawing only the rows near the viewport fixed that (31 ms to render, 60 fps scrolling). The other optimizations described below were built in from the start rather than added after measuring.

---

## How it was measured

`node tools/perf/measure.mjs` (needs Node 22+, the .NET SDK, and Edge or Chrome) does the following:

1. It builds a test root once, in the temp folder, and reuses it on later runs:
   - `big/`: 100,000 files in one folder (0–99 bytes each)
   - `tree/`: 4 levels × 10 folders wide, so 11,110 folders, with 2 files in each
2. It starts the app on that root, plus a headless browser at 1280×900.
3. **Server:** it requests the listing of `big/` and a search across `tree/` five times each, after one warm-up request, and reports the median time. It also reports the bytes actually sent, both uncompressed and with brotli.
4. **Client:** it opens `big/` in the real app and reports:
   - the render time, from User Timing marks the component records (`fb:render`, also visible in DevTools' Performance panel);
   - how many rows and elements are in the DOM;
   - the cost of a re-sort, average frame time over 60 frames of scrolling, and the time to select all.

All numbers are from one Windows 11 machine with the files on a local SSD. They're for comparison, not guarantees.
Repeat runs vary: the listing measured 97–112 ms and the search 486–538 ms across runs, so differences of that size
are noise.

## Results

| Measurement | Before | After | What changed |
|---|---|---|---|
| Server: listing of 100k entries | 114 ms, 14.0 MB raw, 1.2 MB brotli | 97 ms, 12.7 MB raw, 1.1 MB brotli | Null fields left out of the JSON |
| Server: search "needle" across 11,110 folders | 625 ms | 486 ms | Nothing in search changed: treat this as run-to-run variation |
| Client: render the 100k folder | 1,039 ms | **31 ms** | Only the rows near the viewport are drawn |
| Client: re-sort by size | 975 ms | **60 ms** | Sorting remains; drawing 100k rows doesn't |
| Client: scrolling | 315 ms per frame (~3 fps) | **16.5 ms per frame (60 fps)** | Only the rows near the viewport are drawn |
| Client: elements in the page | 700,062 | **330** | Only the rows near the viewport are drawn |
| Client: from navigation to rendered | 2.7 s | **190 ms** | Includes download and parsing, which barely changed; the old figure also included laying out 700k elements |
| Client: select all | 38 ms | 9 ms | Small either way |
| Client: JavaScript heap | 19 MB | 31 MB | A single sample that depends on garbage collection timing; not a meaningful comparison |

**Why server paging wasn't built:** the optimization thresholds were more than 1 s or more than 5 MB compressed for a 100k-entry listing. The measured 97 ms and 1.1 MB are well under both. Paging would also have moved sorting to the server and needed a cache of sorted listings, all for a folder size that's already fast.

---

## Server-side optimizations

**Listing a folder is one pass over the directory.**
`FileSystemEnumerable` returns each entry's name, size, timestamp and attributes from the same directory read, so there's no extra disk call per file. Hidden, system and link entries are skipped while enumerating, not filtered out afterwards.

**Search is bounded and stops promptly.**
- It's one recursive enumeration with a plain name check. No wildcard parsing, so `*` and `?` are just characters.
- Links are never followed, so a junction loop can't make it run forever.
- It stops at the result limit plus one: the extra hit is only how it knows to report "there were more".
- The results list starts small and never grows beyond that limit, so a 10,000-result cap doesn't reserve an oversized array up front.
- Cancellation is checked on **every entry**, not just once per folder, so a search in a huge flat folder with no matches still stops quickly. The request's own cancellation token is used, so typing another letter (which cancels the previous request in the browser) stops the server's search too.
- **At most `FileBrowser:MaxConcurrentSearches` searches run at once** (default 4), across all users. More searches wait their turn, and a search cancelled while waiting never touches the disk.

**Responses are compressed, except downloads.**
Brotli or gzip applies to JSON, HTML, JS and CSS. A 100k-entry listing goes from 12.7 MB to 1.1 MB. Downloads (`application/octet-stream`) are left alone, so a byte-range request still addresses the file's real bytes.

**JSON leaves out empty fields.**
For example, a file has no `totals`. That's 14.0 → 12.7 MB raw for 100k entries.

**Downloads use HTTP's own machinery.**
`PhysicalFile` streams the file without loading it into memory and supports byte ranges (resumable downloads, media seeking). An `ETag` and `Last-Modified` header let the browser revalidate with a `304 Not Modified` instead of downloading again.

**Static files are revalidated, not re-downloaded.**
`Cache-Control: no-cache` plus `ETag`: the browser asks each time and usually gets a tiny 304. An edited script is still never served stale.

**Uploads and copies are streamed.**
Each file is written straight to disk (with `PreallocationSize`, so the file system can reserve the space in one go) under a hidden temporary name, then renamed into place. Copies stream the same way, can be cancelled, and keep the original timestamp.

**Folder totals are maintained, not recomputed** (Phase E):
- Changes the app makes itself update the folder and its parents directly, in O(depth) with no disk access. A moved folder is re-attached with its totals, and a copied one reuses the original's totals.
- Changes made outside the app trigger a recount of only the affected folder's direct entries. The difference is passed up to its parents.
- Totals are saved per root, so on the next start they're available at once. They're then re-verified in the background.
- Memory is bounded: above `FolderStats:MaxFolders` (default 1,000,000 folders, about 200 bytes each), totals switch off instead of growing without limit.

---

## Client-side optimizations

**Windowed rendering for big folders** (above 1,000 rows):
- Only the rows near the viewport, plus 20 above and below, are in the DOM, between two spacer elements that keep the scrollbar the right size.
- Rows have a fixed height in this mode, so row *i* is at *i* × height. No measuring is needed while scrolling.
- Scroll and resize are handled at most once per animation frame. The sorted list is kept, so scrolling never re-sorts.
- `aria-rowcount` and `aria-rowindex` give screen readers the real size and position, even though most rows aren't in the DOM.
- Selection lives in a set of paths, not in the checkboxes. Selecting all covers every entry, and a selected row stays selected when it scrolls out of view and back.
- Below 1,000 rows every row is real, so the browser's find-in-page and tabbing through all rows still work there.

**Cheap rendering for normal folders:**
- Rows use `content-visibility: auto`, so the browser skips layout and paint for rows outside the viewport.
- New rows go into the page in one `DocumentFragment` insertion. That's also how a very long list avoids a JavaScript limit on how many arguments one call can take.
- The `Intl.Collator` used for natural, case-insensitive name sorting is created once and reused.

**Fewer and smarter requests:**
- **Search waits for a pause in typing** (250 ms) before sending a request.
- **Only the latest request counts:** a new folder or search cancels the previous request, and a slow old response is never allowed to overwrite a newer one (`latestOnly`).
- **The last 20 folder listings are cached.** Back and Forward show a folder instantly, then refresh it in the background.
- **Uploads run up to 3 at a time**, each with its own progress and cancel.
- **While folder totals are still being counted**, the view refreshes itself every 1.5 s. It stops as soon as counting is complete, or when you navigate away.

**Keyboard focus survives redraws.**
Whenever rows are redrawn (sorting, folder totals refreshing while counting, the window following the scroll), the
element that had focus is removed, and the browser drops focus to `<body>`. A keyboard user would be sent back to the
start of the dialog. Before each redraw the component notes what had focus (the row's entry path and which control,
or the sort button). Afterwards it focuses the same control in the new row without scrolling. In windowed mode it also
redraws as soon as focus enters a row. Tabbing scrolls the row into view immediately, but the scroll event only
arrives a frame later, and a fast Tab could otherwise leave the drawn rows. Found by measuring: Tab never got past
the first ~38 rows of a 100k folder. Now it moves through steadily (an end-to-end check tabs to row 80+ of 3,000).

**Fixes found along the way** (they would have mattered at scale):
- Removing selected items that disappeared after a refresh used to compare every selected item against every entry. It's now a single pass using a set.
- A very long list used to be inserted with one argument per row, which can exceed the JavaScript engine's limit on arguments. It's now inserted as one fragment.

---

## Deliberately not done

| Idea | Why not, and when it would be worth it |
|---|---|
| Server-side paging | Measured under the thresholds (above). Worth it for folders well beyond 100k entries, or slow links where even 1 MB matters. It would need server-side sorting and a cache of sorted listings. |
| Streaming search results (NDJSON) | Searching 11k folders takes about 0.5 s. Worth it for very large trees, so the first matches appear before the search finishes. |
| A search index | Search walks the disk each time. Folder totals already keep folder names in memory; adding file names (around 100 bytes per file) would make search an in-memory scan. Worth it if search is the main way the app is used. |
| A `Server-Timing` header | The measurement script times requests from the client. Useful if server time needs to be seen in browser DevTools. |
| Pushing updated totals to the page | After counting finishes, a file changed outside the app updates the server's totals, but an open view only shows the change on its next fetch (navigating, sorting, reopening). Server-sent events could push it. |

## Known limits of windowed rendering

- In folders with more than 1,000 entries, **find-in-page (Ctrl+F) only sees the rows in the DOM**. The search box searches everything.
- **Tab** works through the whole list (see "Keyboard focus survives redraws"). But if focus is on a row and you
  scroll far away with the mouse, that row leaves the DOM and focus returns to the start of the dialog.
- Rows have a **fixed height** in that mode, so a name never wraps onto a second line. It's cut off with an ellipsis, as it is everywhere else.
