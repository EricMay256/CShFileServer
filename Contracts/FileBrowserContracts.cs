using System.ComponentModel.DataAnnotations;

namespace TestProject.Contracts;

// JSON shapes returned by the API. Every Path is virtual ('/'-separated, relative to the root); physical paths never
// leave the server. FileSearch's SearchHit is relative to wherever the search started, so it never leaves the
// FileSystem layer: FileSystemService maps it to a root-relative FileEntry.

/// <summary>A file or folder. <see cref="Totals"/>: for folders, everything below it (null for files, or while unknown).</summary>
public sealed record FileEntry(string Name, string Path, bool IsDirectory, long Size, DateTimeOffset Modified, FolderTotals? Totals = null);

/// <summary>
/// A folder's recursive totals: every visible file below it, and every visible folder below it (not counting itself).
/// <see cref="Complete"/> is false while part of the tree is still being counted.
/// </summary>
public sealed record FolderTotals(long Bytes, int Files, int Folders, bool Complete);

/// <summary>
/// Recursive search results. Each hit is a <see cref="FileEntry"/> like a listing entry: its Path is relative to the
/// root, so it is usable as ?path= anywhere. <see cref="Truncated"/> is true only if more matches existed than were returned.
/// </summary>
public sealed record SearchResponse(IReadOnlyList<FileEntry> Hits, bool Truncated);

/// <summary>
/// One folder's direct children plus the counts and sizes for the current view (not recursive); <see cref="Totals"/>
/// adds the folder's recursive totals when known.
/// </summary>
public sealed record DirectoryListing(
    string Path,
    IReadOnlyList<FileEntry> Entries,
    int DirectoryCount,
    int FileCount,
    long TotalBytes,
    FolderTotals? Totals = null);

/// <summary>
/// What an upload may be, so the client can refuse a file before sending it: a server that rejects a large body closes
/// the connection while the browser is still sending, and the browser then reports a network failure, not the reason.
/// </summary>
public sealed record UploadLimits(long MaxFileBytes);

/// <summary>
/// Body of move and copy. <see cref="Destination"/> is the target FOLDER ("" or null = the root); <see cref="Name"/> is
/// the new name (null = keep the current one). Rename = move to the same folder with a new name.
/// </summary>
public sealed record TransferRequest([Required] string Path, string? Destination, string? Name);

/// <summary>The new copy, and how many entries inside a copied folder were left out because they aren't shown here.</summary>
public sealed record CopyResult(FileEntry Entry, int Skipped);
