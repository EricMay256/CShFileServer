namespace TestProject.Contracts;

// JSON shapes returned by the API. Every Path is virtual ('/'-separated, relative to the root); physical paths never
// leave the server. FileSearch's SearchHit is relative to wherever the search started, so it never leaves the
// FileSystem layer: FileSystemService maps it to a root-relative FileEntry.

public sealed record FileEntry(string Name, string Path, bool IsDirectory, long Size, DateTimeOffset Modified);

/// <summary>
/// Recursive search results. Each hit is a <see cref="FileEntry"/> like a listing entry: its Path is relative to the
/// root, so it is usable as ?path= anywhere. <see cref="Truncated"/> is true only if more matches existed than were returned.
/// </summary>
public sealed record SearchResponse(IReadOnlyList<FileEntry> Hits, bool Truncated);

/// <summary>One folder's direct children plus the counts and sizes for the current view (not recursive).</summary>
public sealed record DirectoryListing(
    string Path,
    IReadOnlyList<FileEntry> Entries,
    int DirectoryCount,
    int FileCount,
    long TotalBytes);
