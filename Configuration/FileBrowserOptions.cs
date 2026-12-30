using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace TestProject.Configuration;

/// <summary>
/// Configuration. Bound from the "FileBrowser" section, so the root can be set in appsettings.json,
/// via the environment variable FileBrowser__RootPath, or with --FileBrowser:RootPath=... (later sources win).
/// </summary>
public sealed class FileBrowserOptions
{
    public const string Section = "FileBrowser";

    /// <summary>The home directory. Relative paths are resolved against the app's content root.</summary>
    [Required] public string RootPath { get; set; } = "";

    /// <summary>When true, every mutating operation is refused (403) and the root need not be writable.</summary>
    public bool ReadOnly { get; set; }

    /// <summary>The largest file that can be uploaded.</summary>
    [Range(1, long.MaxValue)] public long MaxUploadBytes { get; set; } = 200_000_000;

    [Range(1, 10_000)] public int MaxSearchResults { get; set; } = 1_000;

    /// <summary>Recursive searches running at once, across all clients; more wait their turn (or are cancelled).</summary>
    [Range(1, 64)] public int MaxConcurrentSearches { get; set; } = 4;
}

public static class FileBrowserOptionsRegistration
{
    /// <summary>Binds and validates <see cref="FileBrowserOptions"/>; a bad root fails host start, not the first request.</summary>
    public static IServiceCollection AddFileBrowserOptions(this IServiceCollection services)
    {
        services.AddOptions<FileBrowserOptions>()
            .BindConfiguration(FileBrowserOptions.Section)
            .PostConfigure<IHostEnvironment>((o, env) =>
            {
                // Keep "" as-is so [Required] fails; GetFullPath("", base) would silently serve the app's own folder.
                if (!string.IsNullOrWhiteSpace(o.RootPath))
                    o.RootPath = Path.GetFullPath(o.RootPath, env.ContentRootPath);
            })
            .ValidateDataAnnotations()
            .ValidateOnStart();
        // Exists, doesn't overlap the application, writable: see RootPathValidation.
        services.AddSingleton<IValidateOptions<FileBrowserOptions>, RootPathValidation>();
        return services;
    }
}
