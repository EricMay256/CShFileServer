# File Browser

[![CI](https://github.com/EricMay256/CShFileServer/actions/workflows/ci.yml/badge.svg)](https://github.com/EricMay256/CShFileServer/actions/workflows/ci.yml)
[![Release](https://github.com/EricMay256/CShFileServer/actions/workflows/release.yml/badge.svg)](https://github.com/EricMay256/CShFileServer/actions/workflows/release.yml)

A web app for browsing, searching, uploading and downloading the files in one folder on the server, plus renaming,
moving, copying and deleting them. An ASP.NET Core Web API serves JSON. The client is a single-page app in plain
JavaScript (ES modules, no framework or libraries) that renders everything in the browser. Every view has its own URL,
and the whole browser opens in a dialog from a button on the page.

![The file browser dialog showing a folder, its totals, and one selected file](docs/images/file-browser.png)

**Features:**
- **Browse:** breadcrumbs, and folders and files with sizes and dates. A folder's size is everything inside it.
- **Counts and sizes:** for the folder you're in, and in total with all its subfolders ("in all: 3 files, 2 folders, 157 B").
- **Search:** names below the current folder, recursively. It searches as you type and cancels stale searches.
- **Sort:** by name (natural order: `file2` before `file10`), size or date. Folders always come first.
- **Deep links:** the URL holds the state, so reload, bookmarks, Back and Forward all work, and folder links can be opened in a new tab.
- **Upload:** a button or drag and drop. Each file shows its own progress and a Cancel button, and a Retry button if it failed.
- **Download:** always as a file, never opened in the browser. **Download zip** saves the open folder with all its subfolders.
- **Rename, move, copy and delete:** for selected items, with a folder picker and confirmations.
- **Big folders:** a 100,000-entry folder opens in about 0.2 s and scrolls at 60 fps. See [docs/performance.md](docs/performance.md).

---

## Run it

**You need:** the .NET SDK 8 or newer. It was built and tested with SDK 8.0.428, 9.0.203 and 10.0.405. The project
targets `net8.0` so it opens in Visual Studio 2022. With `RollForward=Major` it also runs on a newer runtime if
ASP.NET Core 8 isn't installed.

```bash
cd TestProject
dotnet run --launch-profile http        # http://localhost:5120
```

Open the URL and click **Browse files…**. By default it browses the bundled `SampleContent` folder.
To undo your changes to it, run `node tools/reset-sample-content.mjs`: it **deletes everything in `SampleContent`**,
including files you added, and writes the original files again.

**HTTPS** (`https://localhost:7146`; plain HTTP then redirects there): run `dotnet dev-certs https --trust` once, then
`dotnet run --launch-profile https`. If you recently updated the SDK and HTTPS fails although you trusted a
certificate before, run the trust command again. A newer SDK can pick a new certificate that isn't trusted yet.

**Visual Studio:** open `TestProject.sln` and press F5. The default profile is `https`, so Visual Studio offers to trust
the development certificate.

## Configure it

Settings live in `appsettings.json`. Each one can be overridden by an environment variable or a command-line argument,
and later sources win:

```bash
dotnet run --launch-profile http -- --FileBrowser:RootPath=D:\Shared    # command line
set FileBrowser__RootPath=D:\Shared                                     # environment variable (Windows cmd)
export FileBrowser__RootPath=/srv/shared                                # environment variable (bash)
```

| Setting | Default | Meaning |
|---|---|---|
| `FileBrowser:RootPath` | `SampleContent` | **The folder to browse.** A relative path is resolved against the app's folder (the project folder under `dotnet run`). |
| `FileBrowser:ReadOnly` | `false` | Refuse every change (403); the root then doesn't need to be writable. |
| `FileBrowser:MaxUploadBytes` | 200,000,000 | Largest file that can be uploaded, in bytes. |
| `FileBrowser:MaxSearchResults` | 1,000 | Most results per search (1–10,000); the response says when there were more. |
| `FileBrowser:MaxConcurrentSearches` | 4 | Searches running at once across all users (1–64); more wait their turn. |
| `FolderStats:Enabled` | `true` | Recursive folder totals (sizes and counts below each folder). |
| `FolderStats:MaxFolders` | 1,000,000 | Above this many folders the totals switch off instead of using unbounded memory (~200 bytes per folder). |
| `FolderStats:StateDirectory` | local app data `\TestProject` | Where totals are saved between runs: one file per root, never inside it. |
| `FolderStats:SaveDelay` | 5 s | How long after the last change the totals are saved. |

**The root is checked at startup.** The app stops with a message naming the setting if the root:
- is missing, isn't a folder, or isn't writable (unless `ReadOnly`);
- **overlaps the app itself** (the project or publish folder, `wwwroot`, or the binaries), either inside it or
  containing it. Links are resolved first, so a junction to the app is caught too. Otherwise an upload into `wwwroot`
  would be served as a live page from the app's own address. The two exceptions are the data folders `Content` and
  `SampleContent`: neither is compiled or published, and `Content/` is in `.gitignore` for your own files.

## Use it

**URLs:** `/?open=1&path=docs/archive&q=report&sort=size&desc=1`

| Part | Meaning |
|---|---|
| `open=1` | The dialog is open. Closing it removes only this, so the trigger button reopens where you were. |
| `path` | The folder, relative to the root, with `/` separators. |
| `q` | Search term: names containing it, anywhere below `path`. |
| `sort`, `desc` | `name` (default), `size` or `modified`; `desc=1` reverses the order. Folders stay first either way. |

Default values are left out, and the URL is tidied when the page loads: `?path=/a//b/&sort=bogus` becomes `?path=a/b`.

**Keyboard:**
- **Esc** clears a search, then closes the dialog. In a small dialog it closes only that dialog.
- **Enter** in the search box searches immediately; otherwise search waits for a pause in typing.
- **Tab** moves through every row, including in very large folders.
- Delete confirmations start with focus on **Cancel**.

**API** (JSON; every error is a `ProblemDetails` body):

| Request | Success | Notes |
|---|---|---|
| `GET api/files?path=` | 200 listing | Entries, direct counts and size, and recursive `totals`. |
| `GET api/files/search?path=&q=&limit=` | 200 `{hits, truncated}` | Hits have the same shape as listing entries. `q` is a literal piece of the name (no wildcards). |
| `GET api/files/download?path=` | 200 / 206 / 304 | Always an attachment (`application/octet-stream`). Supports byte ranges and ETag revalidation. |
| `GET api/files/zip?path=` | 200 zip | Everything the browser shows below the folder, built while it's sent. No size in advance, no byte ranges. |
| `GET api/files/limits` | 200 `{maxFileBytes}` | The page checks a file's size against this before sending it. |
| `POST api/files/upload?path=` | 201 + `Location` | Multipart form, field `file`, one file per request. Never overwrites. |
| `DELETE api/files?path=&recursive=true` | 204 | A folder with contents needs `recursive=true`. |
| `POST api/files/move` `{path, destination, name?}` | 200 entry | Move and/or rename (rename = same `destination`, new `name`). |
| `POST api/files/copy` `{path, destination, name?}` | 201 `{entry, skipped}` | `skipped` = entries inside a folder that weren't copied (hidden, system, links). |

Error codes:
- **400:** malformed path or name, the root as a target, or a folder into itself.
- **403:** outside the root or through a link, read-only, a change requested by another website, or access denied.
- **404:** missing or hidden.
- **409:** already exists, folder not empty, folder holds hidden items, folder changed while being deleted, or file in use.

## Test it

| Command | What runs |
|---|---|
| `dotnet build TestProject.sln -c Release -warnaserror` | Builds the solution and fails on C# compiler or analyzer warnings. |
| `npm exec --yes --package=eslint@10.0.0 -- eslint wwwroot tools --max-warnings 0` | Lints browser code, JavaScript tests and tools. Use Node 24 to match CI. |
| `dotnet test` (in `TestProject/`) | **294** server tests: unit (path rules, names, search, deletion, folder totals) and API tests against the real app on a random port. |
| `node --test wwwroot/tests/node.test.mjs` | Client tests that don't need a DOM (Node 22+, nothing to install). |
| `node --test tools/e2e/fixtures.test.mjs` | Checks that the end-to-end sample copy uses LF without changing the source or extra binary files. |
| `/tests/` in the browser, while `dotnet run` is running | **All 64** client tests, including DOM and component tests. The page isn't published. |
| `node tools/e2e/run.mjs` | **52** end-to-end checks in headless Edge or Chrome (`BROWSER_PATH` to choose). It starts its own app on a temporary copy of `SampleContent` and also runs the client test page. Add suite names to run a subset: `unit browse dialog operations large`. |
| `node tools/perf/measure.mjs` | The performance measurements in [docs/performance.md](docs/performance.md). Builds a 100k-file test folder once. |

## GitHub Actions and releases

CI runs the .NET, Node, and headless browser suites, enforces C# compiler and analyzer warnings, and lints JavaScript. Replace `OWNER/REPO` in both badge URLs with your GitHub repository slug.

To release a tested commit, push an unused version tag.

```powershell
git tag v1.0.0
git push origin v1.0.0
```

The release workflow tests the tagged commit and publishes both packages after their smoke tests. Both contain editable settings, web assets, and the tracked sample files. Install a compatible x64 ASP.NET Core Runtime on the target machine.

| Platform | Release asset | Build locally |
|---|---|---|
| Windows x64 | `TestProject-win-x64.zip` | Run `./tools/publish-windows.ps1` in PowerShell. |
| Linux x64 | `TestProject-linux-x64.tar.gz` | Run `bash tools/publish-linux.sh` on Linux with the .NET SDK, Git, curl, and tar. |

The scripts expect fresh package paths in `bin/publish/`. You can attach both archives to a GitHub Release manually.

Extract the full archive and start the application from the extracted folder. Edit the adjacent `appsettings.json` and restart to apply settings. By default, a published app listens on `https://localhost:7146` and redirects HTTP at `http://localhost:5120` to HTTPS. Kestrel needs a certificate to start HTTPS; for local development it can use the current user's trusted ASP.NET Core development certificate.

```powershell
./TestProject.exe
```

```bash
tar -xzf TestProject-linux-x64.tar.gz
cd linux-x64
./TestProject
```

For HTTP-only local use, supply `--urls=http://127.0.0.1:5120` instead, unless `Kestrel:Endpoints` is configured (those endpoints take precedence over `--urls`). HTTP-only mode doesn't require a certificate.

## Design notes

**Security: every path goes through one check.** `FileSystem/PathGuard.cs` turns a client path into a real location
inside the root, or refuses it:
- The client only ever sees **virtual** paths (`/` separators, relative to the root); real paths never leave the server.
- `..` that leaves the root is refused, as are drive and device paths, streams (`a.txt::$DATA`), control characters,
  reserved Windows names (`CON`, `LPT1`, …, with or without an extension) and trailing dots or spaces.
- **Links are refused**, even ones that point back inside the root: the simplest rule that's safe.
- **Hidden and system entries are invisible and unreachable.** They aren't listed or searched, and typing their path
  gives 404.

**Changes never destroy data by accident:**
- Nothing is ever overwritten (409).
- Uploads and copies are written under a hidden temporary name and renamed into place, so a half-written file is never visible.
- **Delete refuses a folder holding anything the browser doesn't show** (hidden, system, links): the user never saw those, so couldn't choose to delete them.
  Each entry is checked again as it's deleted, and folders go only once they're empty (`FileSystem/VisibleDeletion.cs`),
  so a hidden file that arrives halfway stops the deletion (409) instead of being lost. What was already deleted stays deleted.
- Copy copies only what's shown and never follows a link; move takes everything, because on disk it's a rename.

**A zip is built while it's sent** (`FileSystem/FolderZip.cs`):
- No temporary file, and only one file open at a time, so memory use doesn't grow with the size of the files.
- It holds what the browser shows, like a copy: no hidden or system entries, and links aren't followed.
- **A zip never silently misses a file that couldn't be read.** If that happens after sending has begun, the server breaks
  off the connection, so the browser reports a failed download instead of saving a zip that looks complete.

**User content can't run as part of the app:**
- Downloads are attachments with `X-Content-Type-Options: nosniff`.
- The page has a strict Content-Security-Policy: only its own scripts and styles, and it can't be framed.
- The client builds all HTML through one helper that inserts text as text. File names are never parsed as HTML, and an
  event-handler attribute given as a string (e.g. `onclick: "…"`) throws instead of becoming script.

**Other websites can't make changes through your browser.** Listening on localhost doesn't stop a page you visit from
sending a form to this app, and an upload is just a form. `Hosting/CrossSiteRequests.cs` refuses every change that a
browser says came from another site (`Sec-Fetch-Site`, or `Origin` in older browsers). Links from elsewhere still open,
and tools that aren't browsers, like `curl`, aren't affected.

**No authentication.** This is a local, single-user tool: anyone who can reach the port can change files, so
`ReadOnly` mode and binding to localhost (the default) matter. With users, the next steps would be authentication and
authorization per folder.

**Folder totals** (`FileSystem/FolderStats.cs`) are maintained rather than recomputed:
- The app's own changes apply exact differences up the parent chain.
- A file watcher triggers a recount of only the folder that changed.
- While the app is changing a folder, it holds that folder, so a watcher recount can't land in between and count a change twice.
- Totals are saved and shown at once on the next start, then rechecked in the background, because editing a file
  doesn't change its folder's timestamp.

**Client:**
- The URL is the single source of truth: load, navigation, Back and Forward all go through one route handler.
- The browser component doesn't know about the URL or the dialog. The page passes it a state, and it reports when the user navigates.
- Its API and dialogs are passed in, so tests can supply fakes.
- One request per item, for uploads and for move, copy and delete: each item gets its own progress and error message.
- A file the browser can't read is retried for 5 seconds: virus scanners can block a downloaded file when it's first opened.

**Platform choices:**
- Sizes use 1024-based units labelled KB/MB, like Windows Explorer.
- The rules for names follow Windows on every OS, so a tree browsed on Linux stays valid on Windows.
- On Linux, a file whose name contains `\` can be listed but not opened: `\` counts as a separator in paths.
- It targets net8.0 for Visual Studio 2022. .NET 8 reached end of support on 2026-11-10; moving to net10.0 means changing `TargetFramework` in the two project files, once Visual Studio 2026 is acceptable.

## Known limitations

- **Links and timing:** the checks happen just before a file is used. A link created in that instant could still be
  followed, and a file hidden in that instant could still be deleted. The window is tiny and the risk is small for a
  local tool.
- **A failed final step can leave a file hidden:** if an upload or copy is renamed into place but restoring its normal
  (not hidden) attributes then fails, it stays hidden, so it isn't listed although it exists.
- An oversized upload returns **400**, not 413: ASP.NET's form handling reports the size limit as a validation error.
  A browser may only see a dropped connection, so the page checks the size itself first.
- **A failed zip download doesn't say why:** the browser only shows that it failed, for example because a file was in use.
  The server log names the file. A broken-off zip starts again from the beginning, because it has no byte ranges.
- **Dropping a folder** onto the browser isn't supported (that item fails with a message); files are fine.
- In **read-only** mode the change buttons are still shown, and the server refuses them with a clear message.
- Folder totals update live for this app's own changes. For changes made outside it, the server notices at once, but
  an open view shows them on its next fetch (navigating, sorting, reopening).
- In folders over 1,000 entries only the visible rows exist in the page, so the browser's find-in-page (Ctrl+F) sees
  only those. The search box searches everything. See [docs/performance.md](docs/performance.md).

## Where to start reading

| Area | Start here |
|---|---|
| The security boundary | `FileSystem/PathGuard.cs`, then `FileSystem/SafeFileName.cs` |
| What the API does | `Controllers/FilesController.cs` → `FileSystem/FileSystemService.cs` |
| Errors → HTTP | `Hosting/FileBrowserExceptionHandler.cs` |
| Startup, settings, headers | `Hosting/FileBrowserApp.cs`, `Hosting/FileBrowserServices.cs`, `Configuration/` |
| Folder totals | `FileSystem/FolderStats.cs`, `Hosting/FolderStatsWorker.cs` |
| The client | `wwwroot/js/app.js` (URL and dialog) → `wwwroot/js/file-browser.js` (the component) |
| Client building blocks | `router.js`, `dom.js` (`h()`), `async.js` (`latestOnly`, `debounce`), `api.js`, `upload.js`, `dialogs.js` |
| Tests | `TestProject.Tests/Unit`, `TestProject.Tests/Api`, `wwwroot/tests/tests.js`, `tools/e2e/` |

```
TestProject/
  Controllers/  Contracts/  Configuration/  FileSystem/  Hosting/     the server
  wwwroot/      index.html, css/, js/ (the client), tests/ (client tests; not published)
  SampleContent/                                                       the default root
  TestProject.Tests/                                                   server tests (xUnit v3)
  tools/e2e/    tools/perf/                                            browser checks, measurements
  docs/                                                                performance write-up, images
```
