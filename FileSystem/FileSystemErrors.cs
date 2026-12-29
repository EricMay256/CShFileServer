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
