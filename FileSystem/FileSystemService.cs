using System.IO.Enumeration;
using TestProject.Configuration;
using TestProject.Contracts;

namespace TestProject.FileSystem;

/// <summary>
/// The file-system operations behind the API. Every client path goes through <see cref="PathGuard"/>
/// first; results contain virtual paths only. Knows nothing about HTTP. After each successful change it tells
/// <see cref="FolderStats"/> exactly what changed, so recursive totals stay current without rescanning.
/// </summary>
public sealed class FileSystemService(PathGuard guard, FileBrowserOptions options, FolderStats? stats = null, SearchThrottle? searches = null)
{
    // Same visibility policy as FileSearch: no hidden/system entries, and links are neither shown nor followed.
    private static readonly EnumerationOptions ListingOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
    };

    public DirectoryListing List(string? path, CancellationToken ct)
    {
        var dir = ResolveExistingDirectory(path);

        var enumerable = new FileSystemEnumerable<FileEntry>(
            dir.Physical,
            (ref FileSystemEntry e) => new FileEntry(
                e.FileName.ToString(),
                Join(dir.Virtual, e.FileName.ToString()),
                e.IsDirectory,
                e.IsDirectory ? 0 : e.Length,
                e.LastWriteTimeUtc,
                e.IsDirectory ? stats?.Get(Join(dir.Virtual, e.FileName.ToString())) : null),
            ListingOptions)
        {
            ShouldIncludePredicate = (ref FileSystemEntry _) =>
            {
                ct.ThrowIfCancellationRequested();
                return true;
            },
        };

        var entries = enumerable.ToList();
        var files = entries.Where(e => !e.IsDirectory).ToList();
        return new DirectoryListing(dir.Virtual, entries, entries.Count - files.Count, files.Count, files.Sum(f => f.Size), stats?.Get(dir.Virtual));
    }

    /// <summary>
    /// Recursive name search below <paramref name="path"/>; <paramref name="limit"/> is clamped to the configured
    /// maximum. Waits for a free slot first (FileBrowser:MaxConcurrentSearches), so a burst can't saturate the disk.
    /// </summary>
    public async Task<SearchResponse> SearchAsync(string? path, string term, int? limit, CancellationToken ct)
    {
        var dir = ResolveExistingDirectory(path);
        using var slot = searches is null ? null : await searches.EnterAsync(ct);
        var cappedLimit = Math.Clamp(limit ?? options.MaxSearchResults, 1, options.MaxSearchResults);

        var result = FileSearch.Find(dir.Physical, term, cappedLimit, ct);

        // FileSearch reports paths relative to where it started; clients need them relative to the root.
        // Same shape as a listing entry, so the client renders and sorts search results with the same code.
        var hits = result.Hits.Select(h =>
        {
            var hitPath = Join(dir.Virtual, h.RelativePath);
            return new FileEntry(h.Name, hitPath, h.IsDirectory, h.Size, h.Modified, h.IsDirectory ? stats?.Get(hitPath) : null);
        }).ToList();
        return new SearchResponse(hits, result.Truncated);
    }

    /// <summary>The file to stream for a download. Callers may hand its physical path to the web server, never to the client.</summary>
    public FileInfo GetFile(string? path)
    {
        var file = ResolveVisible(path);
        var info = new FileInfo(file.Physical);
        return info.Exists ? info : throw new EntryNotFoundException(file.Virtual);
    }

    /// <summary>The folder to zip for a download (see <see cref="FolderZip"/>). Same caution about its physical path.</summary>
    public ResolvedPath GetFolder(string? path) => ResolveExistingDirectory(path);

    /// <summary>
    /// Saves one uploaded file into the directory at <paramref name="directoryPath"/>. Never overwrites (409).
    /// The content goes to a hidden temp file first and is renamed into place, so readers never see a partial file.
    /// </summary>
    public async Task<FileEntry> SaveFileAsync(string? directoryPath, string clientFileName, Stream content, long length, CancellationToken ct)
    {
        EnsureWritable();
        var dir = ResolveExistingDirectory(directoryPath);
        var name = SafeFileName.Validate(clientFileName);
        var dest = guard.Resolve(Join(dir.Virtual, name));   // defense in depth: re-check containment on the final path

        using var hold = stats?.Hold(dir.Virtual);                        // until the totals know about it
        // Dot prefix hides it on Unix; the Hidden attribute hides it on Windows. Both keep it out of List/Search.
        var temp = Path.Join(dir.Physical, $".{Guid.NewGuid():N}.upload");
        try
        {
            await using (var stream = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                PreallocationSize = length,
            }))
            {
                File.SetAttributes(stream.SafeFileHandle, FileAttributes.Hidden);
                await content.CopyToAsync(stream, ct);
            }

            try
            {
                File.Move(temp, dest.Physical, overwrite: false);
            }
            catch (IOException) when (Path.Exists(dest.Physical))
            {
                throw new EntryExistsException(dest.Virtual);
            }

            Unhide(dest.Physical);   // the rename keeps the temp file's attributes
        }
        finally
        {
            File.Delete(temp);       // no-op after a successful move; cleans up after failure or cancellation
        }

        var saved = new FileInfo(dest.Physical);
        stats?.FileAdded(dir.Virtual, saved.Length);
        return new FileEntry(saved.Name, dest.Virtual, false, saved.Length, saved.LastWriteTimeUtc);
    }

    /// <summary>
    /// Deletes a file, or a folder. A folder with contents needs <paramref name="recursive"/>; a folder holding anything
    /// the browser doesn't show (hidden, system, links) is refused outright: the user never saw those to choose them.
    /// </summary>
    public void Delete(string? path, bool recursive, CancellationToken ct)
    {
        EnsureWritable();
        var target = ResolveVisible(path);
        if (target.Virtual.Length == 0) throw new CannotModifyRootException();
        using var hold = stats?.Hold(ParentOf(target.Virtual), target.Virtual);

        if (File.Exists(target.Physical))
        {
            var size = new FileInfo(target.Physical).Length;
            File.Delete(target.Physical);
            stats?.FileRemoved(ParentOf(target.Virtual), size);
            return;
        }
        if (!Directory.Exists(target.Physical)) throw new EntryNotFoundException(target.Virtual);

        var (visible, invisible) = CountContents(target.Physical, ct);
        if (invisible > 0) throw new ContainsHiddenItemsException(target.Virtual, invisible);
        if (visible > 0 && !recursive) throw new FolderNotEmptyException(target.Virtual);
        // The count above refuses early, before anything is touched. The folder can still change after it, so the deletion
        // checks every entry again. If it stops halfway there is no exact delta to report: the file watcher sees each
        // deletion and recounts the folders it happened in.
        VisibleDeletion.Delete(target);
        stats?.FolderRemoved(target.Virtual);
    }

    /// <summary>
    /// Moves (or renames) an entry into <paramref name="destinationFolder"/>, optionally under a new name. Never
    /// overwrites. A move is a rename on disk, so a folder moves with everything in it, shown or not.
    /// </summary>
    public FileEntry Move(string? path, string? destinationFolder, string? newName)
    {
        EnsureWritable();
        var (source, dest) = ResolveTransfer(path, destinationFolder, newName);
        if (dest.Virtual == source.Virtual) return Describe(source);      // already there: nothing to do
        using var hold = stats?.Hold(ParentOf(source.Virtual), ParentOf(dest.Virtual), source.Virtual);

        try
        {
            if (IsCaseOnlyRename(source, dest)) RenameViaTemporaryName(source.Physical, dest.Physical);
            else MoveEntry(source.Physical, dest.Physical);
        }
        catch (IOException) when (Path.Exists(dest.Physical))
        {
            throw new EntryExistsException(dest.Virtual);
        }

        var moved = Describe(dest);
        if (moved.IsDirectory) stats?.FolderMoved(source.Virtual, dest.Virtual);
        else if (ParentOf(source.Virtual) != ParentOf(dest.Virtual))
        {
            stats?.FileRemoved(ParentOf(source.Virtual), moved.Size);
            stats?.FileAdded(ParentOf(dest.Virtual), moved.Size);
        }
        return Describe(dest);                                            // again: totals now reflect the move
    }

    /// <summary>
    /// Copies an entry into <paramref name="destinationFolder"/>, optionally under a new name. Never overwrites. The
    /// copy is built under a hidden temporary name and renamed into place, so nobody sees a half-finished copy; a
    /// failure or cancellation removes it. Copies only what the browser shows: hidden and system entries are skipped,
    /// and links are never followed (their count is returned).
    /// </summary>
    public async Task<CopyResult> CopyAsync(string? path, string? destinationFolder, string? newName, CancellationToken ct)
    {
        EnsureWritable();
        var (source, dest) = ResolveTransfer(path, destinationFolder, newName);
        if (Path.Exists(dest.Physical)) throw new EntryExistsException(dest.Virtual);   // before copying gigabytes
        using var hold = stats?.Hold(ParentOf(dest.Virtual));

        var temp = Path.Join(Path.GetDirectoryName(dest.Physical), $".{Guid.NewGuid():N}.copy");
        var skipped = 0;
        try
        {
            if (Directory.Exists(source.Physical))
            {
                File.SetAttributes(Directory.CreateDirectory(temp).FullName, FileAttributes.Directory | FileAttributes.Hidden);
                skipped = await CopyDirectoryAsync(source.Physical, temp, ct);
            }
            else
            {
                await CopyFileAsync(source.Physical, temp, hidden: true, ct);
            }

            try
            {
                MoveEntry(temp, dest.Physical);
            }
            catch (IOException) when (Path.Exists(dest.Physical))
            {
                throw new EntryExistsException(dest.Virtual);              // someone else got there first
            }
            Unhide(dest.Physical);                                        // the rename keeps the temp's attributes
        }
        finally
        {
            // No-op after a successful rename. The temp tree holds only files we created (no links), so recursing is safe.
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            else File.Delete(temp);
        }
        var copy = Describe(dest);
        if (copy.IsDirectory) stats?.FolderCopied(source.Virtual, dest.Virtual);
        else stats?.FileAdded(ParentOf(dest.Virtual), copy.Size);
        return new CopyResult(Describe(dest), skipped);
    }

    /// <summary>The read-only seam: every mutating operation calls this first, before reading names or touching disk.</summary>
    private void EnsureWritable()
    {
        if (options.ReadOnly) throw new ReadOnlyModeException();
    }

    private ResolvedPath ResolveExistingDirectory(string? path)
    {
        var dir = ResolveVisible(path);
        return Directory.Exists(dir.Physical) ? dir : throw new EntryNotFoundException(dir.Virtual);
    }

    /// <summary>
    /// <see cref="PathGuard.Resolve"/> plus the listing's visibility policy: what List/Search never show (Hidden or
    /// System entries, e.g. dot-files on Unix or in-flight uploads) can't be reached by typing its path either.
    /// The root itself is exempt (a drive root carries Hidden | System).
    /// </summary>
    private ResolvedPath ResolveVisible(string? path)
    {
        var resolved = guard.Resolve(path);
        var current = guard.Root;
        foreach (var segment in resolved.Virtual.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Join(current, segment);
            if (!Path.Exists(current)) break;
            if ((File.GetAttributes(current) & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                throw new EntryNotFoundException(resolved.Virtual);
        }
        return resolved;
    }

    /// <summary>
    /// Source and final destination of a move or copy. The source must be a visible entry other than the root; the
    /// destination folder must be a visible folder; a folder can't go into itself; a typed name must be a bare name.
    /// </summary>
    private (ResolvedPath Source, ResolvedPath Destination) ResolveTransfer(string? path, string? destinationFolder, string? newName)
    {
        var source = ResolveVisible(path);
        if (source.Virtual.Length == 0) throw new CannotModifyRootException();
        if (!Path.Exists(source.Physical)) throw new EntryNotFoundException(source.Virtual);

        var folder = ResolveExistingDirectory(destinationFolder);
        if (Directory.Exists(source.Physical) && IsSameOrInside(folder.Virtual, source.Virtual))
            throw new IntoItselfException(source.Virtual, folder.Virtual);

        var name = string.IsNullOrEmpty(newName) ? Path.GetFileName(source.Physical) : SafeFileName.ValidateExact(newName);
        return (source, guard.Resolve(Join(folder.Virtual, name)));   // re-checks containment on the final path
    }

    /// <summary>
    /// Every entry below a folder, split into what the browser shows and what it doesn't (hidden, system, links).
    /// Never looks inside a link or a hidden folder: the entry itself already counts as not shown.
    /// </summary>
    private static (int Visible, int Invisible) CountContents(string directory, CancellationToken ct)
    {
        const FileAttributes notShown = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;
        var entries = new FileSystemEnumerable<bool>(directory, (ref FileSystemEntry e) => (e.Attributes & notShown) == 0,
            // See everything. IgnoreInaccessible defaults to true: off, so an unreadable folder refuses (403) instead of
            // being silently left out of the check.
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldIncludePredicate = (ref FileSystemEntry _) => { ct.ThrowIfCancellationRequested(); return true; },
            ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & notShown) == 0,
        };
        int visible = 0, invisible = 0;
        foreach (var shown in entries)
            if (shown) visible++; else invisible++;
        return (visible, invisible);
    }

    /// <summary>Copies the visible contents of one folder into another; returns how many entries were skipped.</summary>
    private static async Task<int> CopyDirectoryAsync(string from, string to, CancellationToken ct)
    {
        const FileAttributes notShown = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;
        var skipped = 0;
        foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
        {
            ct.ThrowIfCancellationRequested();
            if ((entry.Attributes & notShown) != 0) { skipped++; continue; }   // never follows a link
            var target = Path.Join(to, entry.Name);
            if (entry is DirectoryInfo)
            {
                Directory.CreateDirectory(target);
                skipped += await CopyDirectoryAsync(entry.FullName, target, ct);
            }
            else
            {
                await CopyFileAsync(entry.FullName, target, hidden: false, ct);
            }
        }
        return skipped;
    }

    /// <summary>Streams a file (cancellable, unlike File.Copy), optionally hidden from its first byte, keeping its timestamp.</summary>
    private static async Task CopyFileAsync(string from, string to, bool hidden, CancellationToken ct)
    {
        await using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var output = new FileStream(to, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
            PreallocationSize = input.Length,
        }))
        {
            if (hidden) File.SetAttributes(output.SafeFileHandle, FileAttributes.Hidden);
            await input.CopyToAsync(output, ct);
        }
        File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
    }

    private static void MoveEntry(string from, string to)
    {
        if (Directory.Exists(from)) Directory.Move(from, to);    // fails if 'to' exists: never overwrites
        else File.Move(from, to, overwrite: false);
    }

    /// <summary>"a.txt" -> "A.txt" on a case-insensitive file system: the destination "exists" because it IS the source.</summary>
    private static bool IsCaseOnlyRename(ResolvedPath source, ResolvedPath dest)
        => OperatingSystem.IsWindows() && string.Equals(source.Virtual, dest.Virtual, StringComparison.OrdinalIgnoreCase);

    private static void RenameViaTemporaryName(string from, string to)
    {
        var temp = Path.Join(Path.GetDirectoryName(from), $".{Guid.NewGuid():N}.rename");
        MoveEntry(from, temp);
        try { MoveEntry(temp, to); }
        catch { MoveEntry(temp, from); throw; }                  // put it back under its old name
    }

    /// <summary>Virtual paths: <paramref name="path"/> is <paramref name="folder"/> or below it (OS case rules).</summary>
    private static bool IsSameOrInside(string path, string folder)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.Equals(folder, comparison) || path.StartsWith(folder + "/", comparison);
    }

    private FileEntry Describe(ResolvedPath entry)
    {
        FileSystemInfo info = Directory.Exists(entry.Physical) ? new DirectoryInfo(entry.Physical) : new FileInfo(entry.Physical);
        return new FileEntry(info.Name, entry.Virtual, info is DirectoryInfo, info is FileInfo f ? f.Length : 0, info.LastWriteTimeUtc,
            info is DirectoryInfo ? stats?.Get(entry.Virtual) : null);
    }

    private static string ParentOf(string virtualPath) => virtualPath.LastIndexOf('/') is var i and >= 0 ? virtualPath[..i] : "";

    private static void Unhide(string physicalPath)
    {
        var attributes = File.GetAttributes(physicalPath) & ~FileAttributes.Hidden;
        File.SetAttributes(physicalPath, attributes == 0 ? FileAttributes.Normal : attributes);
    }

    private static string Join(string virtualDirectory, string relative)
        => virtualDirectory.Length == 0 ? relative : $"{virtualDirectory}/{relative}";
}
