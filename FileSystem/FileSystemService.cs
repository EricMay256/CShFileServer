using System.IO.Enumeration;
using TestProject.Configuration;
using TestProject.Contracts;

namespace TestProject.FileSystem;

/// <summary>
/// The file-system operations behind the API. Every client path goes through <see cref="PathGuard"/>
/// first; results contain virtual paths only. Knows nothing about HTTP.
/// </summary>
public sealed class FileSystemService(PathGuard guard, FileBrowserOptions options)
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
                e.LastWriteTimeUtc),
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
        return new DirectoryListing(dir.Virtual, entries, entries.Count - files.Count, files.Count, files.Sum(f => f.Size));
    }

    /// <summary>Recursive name search below <paramref name="path"/>; <paramref name="limit"/> is clamped to the configured maximum.</summary>
    public SearchResponse Search(string? path, string term, int? limit, CancellationToken ct)
    {
        var dir = ResolveExistingDirectory(path);
        var cappedLimit = Math.Clamp(limit ?? options.MaxSearchResults, 1, options.MaxSearchResults);

        var result = FileSearch.Find(dir.Physical, term, cappedLimit, ct);

        // FileSearch reports paths relative to where it started; clients need them relative to the root.
        // Same shape as a listing entry, so the client renders and sorts search results with the same code.
        var hits = result.Hits.Select(h => new FileEntry(h.Name, Join(dir.Virtual, h.RelativePath), h.IsDirectory, h.Size, h.Modified)).ToList();
        return new SearchResponse(hits, result.Truncated);
    }

    /// <summary>The file to stream for a download. Callers may hand its physical path to the web server, never to the client.</summary>
    public FileInfo GetFile(string? path)
    {
        var file = ResolveVisible(path);
        var info = new FileInfo(file.Physical);
        return info.Exists ? info : throw new EntryNotFoundException(file.Virtual);
    }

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
        return new FileEntry(saved.Name, dest.Virtual, false, saved.Length, saved.LastWriteTimeUtc);
    }

    /// <summary>The read-only seam: every mutating operation (upload today; delete/move/copy later) calls this first.</summary>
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

    private static void Unhide(string physicalPath)
    {
        var attributes = File.GetAttributes(physicalPath) & ~FileAttributes.Hidden;
        File.SetAttributes(physicalPath, attributes == 0 ? FileAttributes.Normal : attributes);
    }

    private static string Join(string virtualDirectory, string relative)
        => virtualDirectory.Length == 0 ? relative : $"{virtualDirectory}/{relative}";
}
