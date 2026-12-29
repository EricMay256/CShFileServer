namespace TestProject.FileSystem;

/// <summary>A path that has passed containment checks. Virtual uses '/' and is relative to the root ("" = root).</summary>
public sealed record ResolvedPath(string Virtual, string Physical);

/// <summary>
/// The security boundary: every client-supplied path is resolved here before it touches the disk.
///
/// Contract:
///  * ctor: root must be fully qualified (ArgumentException) and exist (DirectoryNotFoundException).
///    Store it canonicalized. A drive root like C:\ must work.
///  * Resolve(virtualPath):
///    - null/"" => the root itself, Virtual "".
///    - '\' and '/' are both separators; leading/trailing slashes are ignored ("/a/b/" == "a/b").
///    - InvalidPathException if: rooted after trimming (e.g. "C:/x"), contains ':' or a control char (0-31; a NUL
///      would otherwise surface as a bare ArgumentException from Path.GetFullPath), any segment is a
///      reserved device name (CON, PRN, AUX, NUL, COM1-9, LPT1-9; case-insensitive; with or without extension),
///      or any segment other than "." / ".." ends with '.' or ' '.
///    - "." and ".." are allowed syntactically; after canonicalization the result must be the root or below it,
///      else OutsideRootException.
///    - Policy for links: if ANY existing segment between the root and the target is a reparse point
///      (symlink/junction), throw OutsideRootException — even if it points back inside. Simplest safe policy.
///    - Return Virtual normalized: '/' separators, no "." / "..", no leading/trailing slash.
/// </summary>
public sealed class PathGuard
{
    /// <summary>Canonical, fully qualified root with no trailing separator (except a drive root such as C:\).</summary>
    public string Root { get; }

    /// <exception cref="ArgumentNullException"><paramref name="root"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="root"/> is not fully qualified.</exception>
    /// <exception cref="DirectoryNotFoundException"><paramref name="root"/> does not exist.</exception>
    public PathGuard(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (!Path.IsPathFullyQualified(root))
            throw new ArgumentException($"Path '{root}' is not fully qualified.", nameof(root));
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Directory '{root}' does not exist.");

        // Writability is a configuration concern (FileBrowserOptions validates it unless ReadOnly), not a containment one.
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    /// <summary>Resolves a client-supplied virtual path to a location at or below <see cref="Root"/>.</summary>
    /// <exception cref="InvalidPathException">The path is malformed.</exception>
    /// <exception cref="OutsideRootException">The path escapes the root or crosses a reparse point.</exception>
    public ResolvedPath Resolve(string? virtualPath)
    {
        var trimmed = (virtualPath ?? "").Replace('\\', '/').Trim('/');
        if (trimmed.Length == 0) return new ResolvedPath("", Root);

        if (Path.IsPathRooted(trimmed) || trimmed.Contains(':') || trimmed.AsSpan().IndexOfAnyInRange('\0', '\u001f') >= 0)
            throw new InvalidPathException(virtualPath);

        foreach (var segment in trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..") continue;
            if (segment.EndsWith('.') || segment.EndsWith(' ') || ReservedDeviceNames.IsReserved(segment))
                throw new InvalidPathException(virtualPath);
        }

        var full = Path.GetFullPath(trimmed, Root);
        var relative = Path.GetRelativePath(Root, full);

        // GetRelativePath yields ".." segments (or a rooted path on another drive) when `full` is outside the root.
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(relative))
            throw new OutsideRootException(virtualPath);

        if (relative != ".") EnsureNoReparsePoints(relative, virtualPath);

        var canonicalVirtual = relative == "." ? "" : relative.Replace(Path.DirectorySeparatorChar, '/');
        return new ResolvedPath(canonicalVirtual, full);
    }

    private void EnsureNoReparsePoints(string relative, string? virtualPath)
    {
        var current = Root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
        {
            // Join, not Combine: Combine silently discards everything before a rooted segment.
            current = Path.Join(current, segment);
            if (!Path.Exists(current)) return;   // nothing below a missing segment can be a link
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new OutsideRootException(virtualPath);
        }
    }
}
