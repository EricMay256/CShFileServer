using System.IO.Enumeration;

namespace TestProject.FileSystem;

/// <summary>One match. <see cref="RelativePath"/> is relative to where the search started, with '/' separators.</summary>
public sealed record SearchHit(string RelativePath, string Name, bool IsDirectory, long Size, DateTimeOffset Modified);

public sealed record SearchResult(IReadOnlyList<SearchHit> Hits, bool Truncated);

/// <summary>
/// Bounded recursive name search.
///
/// Contract:
///  * Find entries (files AND directories) under rootPhysical, recursively, whose NAME contains `term`
///    case-insensitively. The term is literal: '*' and '?' are not wildcards.
///  * ArgumentException for null/whitespace term; ArgumentOutOfRangeException for limit &lt; 1.
///  * Never follow reparse points (no junction loops, no escaping the root). Keep skipping Hidden and System
///    entries (the defaults) — assigning AttributesToSkip REPLACES the default.
///  * Ignore inaccessible directories.
///  * Return at most `limit` hits; Truncated = true only if more matches existed (fetch limit + 1).
///  * Honour `ct`: throw OperationCanceledException when cancelled (also when already cancelled on entry).
///  * SearchHit.RelativePath is relative to rootPhysical with '/' separators; Size is 0 for directories.
///    Name and Modified come from the same directory entry, so a hit costs no extra file-system call.
/// </summary>
public static class FileSearch
{
    public static SearchResult Find(string rootPhysical, string term, int limit, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(term);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ct.ThrowIfCancellationRequested();

        var root = Path.GetFullPath(rootPhysical);

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            // Replaces the default (Hidden | System), so restate those and add ReparsePoint:
            // a skipped junction/symlink is neither reported nor recursed into.
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };

        // FileSystemEnumerable instead of Directory.Enumerate*(root, pattern): no search-pattern parsing at all,
        // so '*' and '?' in the term are just characters matched by the predicate below.
        var enumerable = new FileSystemEnumerable<SearchHit>(
            root,
            // OS separator -> URL separator. Input is tolerant (PathGuard accepts '\' too); output is exact. On Linux
            // '\' is a legal name character, so such entries show correctly here but can't be opened through PathGuard.
            (ref FileSystemEntry e) => new SearchHit(
                Path.GetRelativePath(root, e.ToFullPath()).Replace(Path.DirectorySeparatorChar, '/'),
                e.FileName.ToString(),
                e.IsDirectory,
                e.IsDirectory ? 0 : e.Length,
                e.LastWriteTimeUtc),
            options)
        {
            // Runs for every entry (matching or not), so cancellation is observed even in a flat folder with no hits.
            ShouldIncludePredicate = (ref FileSystemEntry e) =>
            {
                ct.ThrowIfCancellationRequested();
                return e.FileName.Contains(term, StringComparison.OrdinalIgnoreCase);
            },
        };

        // Fetch one extra: if it exists, there were more matches than the caller asked for.
        // Start small, double as usual, but never grow past limit + 1 (the most we'll ever hold).
        var hits = new List<SearchHit>(Math.Min(limit, 1024) + 1);
        foreach (var hit in enumerable)
        {
            if (hits.Count == hits.Capacity) hits.Capacity = (int)Math.Min(2L * hits.Capacity, limit + 1L);
            hits.Add(hit);
            if (hits.Count > limit) break;
        }

        var truncated = hits.Count > limit;
        if (truncated) hits.RemoveAt(hits.Count - 1);
        return new SearchResult(hits, truncated);
    }
}
