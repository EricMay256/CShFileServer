using System.IO.Compression;

namespace TestProject.FileSystem;

/// <summary>
/// Writes a folder as a zip straight to a stream, one file at a time: nothing is buffered whole in memory or saved to a
/// temporary file, so the folder's size doesn't matter and the download starts at once.
/// <para>
/// Holds what the browser shows, with the same rule as a copy: hidden and system entries are left out, and links are
/// never followed. Empty folders are kept. Paths in the zip start inside the folder, because extracting "docs.zip"
/// already creates "docs".
/// </para>
/// </summary>
public static class FolderZip
{
    private static readonly EnumerationOptions Shown = new()
    {
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,      // an unreadable folder fails the zip instead of being silently left out
    };

    /// <summary>
    /// Any file or folder that can't be read fails the whole zip with the exception that caused it: a zip that opens
    /// fine but misses files would be worse. The caller must then not let <paramref name="output"/> look complete.
    /// </summary>
    /// <param name="output">Left open. Needs no seeking.</param>
    public static async Task WriteAsync(string folder, Stream output, CancellationToken ct)
    {
        // No `using`: disposing writes the zip's index, which would turn a zip that failed halfway into a valid one.
        // It holds nothing else that needs freeing.
        var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        await AddContentsAsync(zip, new DirectoryInfo(folder), "", ct);
        zip.Dispose();
    }

    /// <param name="prefix">Where the folder's contents go in the zip: "" or "a/b/".</param>
    private static async Task AddContentsAsync(ZipArchive zip, DirectoryInfo folder, string prefix, CancellationToken ct)
    {
        var empty = true;
        foreach (var entry in folder.EnumerateFileSystemInfos("*", Shown))
        {
            ct.ThrowIfCancellationRequested();
            empty = false;
            if (entry is DirectoryInfo subfolder) await AddContentsAsync(zip, subfolder, $"{prefix}{entry.Name}/", ct);
            else await AddFileAsync(zip, entry, prefix + entry.Name, ct);
        }
        // Folders with contents exist through the paths of those contents; an empty one needs its own entry.
        if (empty && prefix.Length > 0) zip.CreateEntry(prefix).LastWriteTime = ZipTime(folder);
    }

    private static async Task AddFileAsync(ZipArchive zip, FileSystemInfo file, string name, CancellationToken ct)
    {
        // Opened before the entry is created, so nothing has been sent yet if the very first file can't be read.
        FileStream input;
        try
        {
            // Other programs may keep writing to, renaming or deleting the file: a long download shouldn't block them.
            input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            return;                      // deleted since the folder was listed: it's no longer part of it
        }

        await using (input)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Fastest);   // the disk or network should be the limit, not the CPU
            entry.LastWriteTime = ZipTime(file);
            await using var content = entry.Open();
            await input.CopyToAsync(content, ct);
        }
    }

    /// <summary>Zip stores local time and only the years 1980 to 2107; ZipArchive throws for anything else.</summary>
    private static DateTimeOffset ZipTime(FileSystemInfo entry)
        => entry.LastWriteTime is { Year: >= 1980 and <= 2107 } time ? time : new DateTime(1980, 1, 1);
}
