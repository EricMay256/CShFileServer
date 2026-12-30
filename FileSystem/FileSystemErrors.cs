namespace TestProject.FileSystem;

// Domain failures raised by the file-system layer. Messages carry VIRTUAL paths or the client's own input only, so
// they are safe to show clients. Hosting/FileBrowserExceptionHandler maps each one to a status code.

/// <summary>Malformed client input (rooted, drive/stream colon, reserved name, trailing dot/space segment). Maps to 400.</summary>
public sealed class InvalidPathException(string? path) : Exception($"Invalid path '{path}'.");

/// <summary>Input that canonicalizes outside the root, or crosses a reparse point. Maps to 403.</summary>
public sealed class OutsideRootException(string? path) : Exception($"Path '{path}' is outside the root.");

/// <summary>Unacceptable upload file name. Maps to 400.</summary>
public sealed class InvalidNameException(string? name, string reason) : Exception($"Invalid file name '{name}': {reason}.");

/// <summary>The path is valid and inside the root but nothing of the expected kind is there. Maps to 404.</summary>
public sealed class EntryNotFoundException(string virtualPath) : Exception($"'/{virtualPath}' was not found.");

/// <summary>The target name is already taken. Maps to 409.</summary>
public sealed class EntryExistsException(string virtualPath) : Exception($"'/{virtualPath}' already exists.");

/// <summary>A mutation was attempted while FileBrowser:ReadOnly is set. Maps to 403.</summary>
public sealed class ReadOnlyModeException() : Exception("The file browser is read-only.");

/// <summary>Delete, move and copy work on entries inside the root, never on the root itself. Maps to 400.</summary>
public sealed class CannotModifyRootException() : Exception("The root folder can't be deleted, moved or copied.");

/// <summary>A folder can't be moved or copied into itself or one of its own subfolders. Maps to 400.</summary>
public sealed class IntoItselfException(string sourceVirtual, string destinationVirtual)
    : Exception($"'/{sourceVirtual}' can't be moved or copied into itself ('/{destinationVirtual}').");

/// <summary>Deleting a folder with contents needs recursive=true, so a client bug can't empty a tree. Maps to 409.</summary>
public sealed class FolderNotEmptyException(string virtualPath)
    : Exception($"'/{virtualPath}' isn't empty. Confirm deleting its contents too (recursive=true).");

/// <summary>
/// The folder holds entries the browser never shows (hidden, system, or links), which the user couldn't have seen
/// or chosen to delete. Maps to 409.
/// </summary>
public sealed class ContainsHiddenItemsException(string virtualPath, int count)
    : Exception($"'/{virtualPath}' contains {count} item{(count == 1 ? "" : "s")} that aren't shown here (hidden, system or links), so it can't be deleted from the browser.");

/// <summary>
/// Something that isn't shown, or that arrived too late to be checked, turned up in a folder while it was being deleted.
/// It was kept; what had been deleted before it stays deleted. Maps to 409.
/// </summary>
public sealed class FolderChangedException(string virtualPath)
    : Exception($"'/{virtualPath}' changed while it was being deleted, so not everything in it was deleted. Check what's left and try again.");
