using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Options;

namespace TestProject.Configuration;

/// <summary>
/// Checks FileBrowser:RootPath in order and reports the first problem: it must exist, must not overlap the
/// application, and must be writable (unless ReadOnly). Overlap comes before writability so the write probe never
/// creates a file inside an application folder.
/// </summary>
/// <remarks>
/// Why overlap matters: with the root inside the app (or the app inside the root), an upload into wwwroot is served
/// as a live page from our own origin (stored XSS, and CSP allows it as 'self'), an uploaded .cs in a source folder
/// is compiled by the next build, a new appsettings.{Environment}.json changes configuration on restart, and
/// appsettings.json can be downloaded.
/// </remarks>
public sealed class RootPathValidation(IWebHostEnvironment env) : IValidateOptions<FileBrowserOptions>
{
    /// <summary>
    /// The only folders inside the content root that may be (or contain) the root: data, never code. Each must also be
    /// excluded from Compile/Content/None in TestProject.csproj, so nothing uploaded there is ever built or published.
    /// </summary>
    public static readonly string[] DataFolders = ["Content", "SampleContent"];

    public ValidateOptionsResult Validate(string? name, FileBrowserOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.RootPath)) return ValidateOptionsResult.Skip;   // [Required] reports it

        if (!Directory.Exists(options.RootPath))
            return ValidateOptionsResult.Fail("FileBrowser:RootPath must be an existing directory.");

        if (FindOverlap(options.RootPath) is { } overlap)
            return ValidateOptionsResult.Fail(overlap);

        if (!options.ReadOnly && !CanWrite(options.RootPath))
            return ValidateOptionsResult.Fail("FileBrowser:RootPath is not writable. Grant write access or set FileBrowser:ReadOnly=true.");

        return ValidateOptionsResult.Success;
    }

    /// <summary>A message naming the conflicting application folder, or null if the root is safe.</summary>
    private string? FindOverlap(string rootPath)
    {
        // Compare real locations: a junction or symlink to the app must not slip through.
        var root = ResolveLinks(rootPath);
        var contentRoot = ResolveLinks(env.ContentRootPath);

        if (DataFolders.Any(folder => IsSameOrInside(root, ResolveLinks(Path.Join(contentRoot, folder)))))
            return null;

        // The web root is normally inside the content root, but --webroot can put it elsewhere; the binaries are
        // inside it under `dotnet run` and ARE it when published.
        string?[] appFolders = [env.ContentRootPath, env.WebRootPath, AppContext.BaseDirectory];
        foreach (var folder in appFolders.OfType<string>().Select(ResolveLinks))
        {
            if (IsSameOrInside(root, folder))
                return $"FileBrowser:RootPath '{rootPath}' is inside the application folder '{folder}'. "
                     + $"Choose a folder outside the application, or one of its data folders: {string.Join(", ", DataFolders)}.";
            if (IsSameOrInside(folder, root))
                return $"FileBrowser:RootPath '{rootPath}' contains the application folder '{folder}'. "
                     + "Choose a folder that doesn't contain the application.";
        }
        return null;
    }

    /// <summary>True if <paramref name="path"/> is <paramref name="folder"/> or below it (OS case rules).</summary>
    private static bool IsSameOrInside(string path, string folder)
    {
        var relative = Path.GetRelativePath(folder, path);
        return relative == "."
            || !(relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(relative));
    }

    /// <summary>The full path with every directory link along it replaced by its final target.</summary>
    private static string ResolveLinks(string path)
    {
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full)!;
        foreach (var segment in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Join(current, segment);
            var directory = new DirectoryInfo(current);
            if (directory.Exists && directory.LinkTarget is not null)
                current = directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? current;
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    private static bool CanWrite(string directory)
    {
        try
        {
            var probe = Path.Join(directory, $".{Guid.NewGuid():N}.probe");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
