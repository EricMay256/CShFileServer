namespace TestProject.FileSystem;

/// <summary>
/// Deletes a file or a folder tree, but cancels the operation if it encounters an entry the browser doesn't show (hidden, 
/// system, or a link), even if other programs change the tree while it runs.
/// <para>
/// Checking a tree first and then calling <c>Directory.Delete(recursive: true)</c> leaves a gap: whatever appears in
/// between is deleted unseen. Two rules close it here:
/// </para>
/// <list type="bullet">
/// <item>Each entry's attributes are read again right before it is deleted or entered.</item>
/// <item>Folders are deleted from the bottom up and only when empty. The operating system enforces that, so an entry
/// that arrives after its folder was listed stops the deletion instead of disappearing with the folder.</item>
/// </list>
/// The price is that a stopped deletion has already removed part of the tree. Everything it removed was visible, and
/// the error says that some of it was kept.
/// </summary>
public static class VisibleDeletion
{
    private const FileAttributes NotShown = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;

    /// <summary>
    /// Deletes <paramref name="target"/> with everything in it. Takes no cancellation token on purpose: a client that
    /// disconnects shouldn't leave half a folder behind.
    /// </summary>
    /// <exception cref="FolderChangedException">Something that isn't shown, or a late arrival, was found and kept.</exception>
    public static void Delete(ResolvedPath target) => Delete(target.Physical, target.Virtual);

    /// <param name="virtualTarget">The folder the user chose, for the error message.</param>
    private static void Delete(string path, string virtualTarget)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & NotShown) != 0) throw new FolderChangedException(virtualTarget);
        if ((attributes & FileAttributes.Directory) == 0)
        {
            File.Delete(path);
            return;
        }

        foreach (var entry in Directory.GetFileSystemEntries(path))      // all of them, hidden ones included
        {
            try { Delete(entry, virtualTarget); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // Someone else deleted or moved it first: it's gone from here, which is what was asked for.
            }
        }

        try { Directory.Delete(path, recursive: false); }
        catch (IOException) when (Directory.EnumerateFileSystemEntries(path).Any())
        {
            throw new FolderChangedException(virtualTarget);
        }
    }
}
