using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TestProject.Configuration;
using TestProject.FileSystem;

namespace TestProject.Hosting;

/// <summary>Dependency injection: everything the file browser needs, in one call.</summary>
public static class FileBrowserServices
{
    /// <summary>Room for the multipart boundary and headers around the file in an upload request.</summary>
    private const long MultipartOverhead = 16 * 1024;

    public static IServiceCollection AddFileBrowser(this IServiceCollection services)
    {
        services.AddFileBrowserOptions();

        // Register the validated value so domain classes don't depend on IOptions<T>.
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<FileBrowserOptions>>().Value);
        services.AddSingleton(sp => new PathGuard(sp.GetRequiredService<FileBrowserOptions>().RootPath));
        services.AddSingleton<FileSystemService>();
        services.AddSingleton(sp => new SearchThrottle(sp.GetRequiredService<FileBrowserOptions>().MaxConcurrentSearches));

        // Recursive folder totals, kept current by a background worker (see FileSystem/FolderStats.cs).
        services.AddOptions<FolderStatsOptions>().BindConfiguration(FolderStatsOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<FolderStatsOptions>>().Value);
        services.AddSingleton<FolderStats>();
        services.AddHostedService<FolderStatsWorker>();

        // Controllers are discovered in the ENTRY assembly by default. Name ours explicitly so the same pipeline works
        // when something else hosts it (a test runner calling FileBrowserApp.Build).
        services.AddControllers().AddApplicationPart(typeof(FileBrowserServices).Assembly)
            // Leave out nulls (e.g. "totals" on every file): a 100k-entry listing measured 14.0 -> 12.7 MB (brotli 1.2 -> 1.1 MB).
            .AddJsonOptions(o => o.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);
        services.AddProblemDetails();
        // Brotli and gzip for the default text types (JSON, HTML, JS, CSS). HTTPS too: responses carry no secrets
        // an attacker could probe for with chosen input (the BREACH concern).
        services.AddResponseCompression(o => o.EnableForHttps = true);
        services.AddExceptionHandler<FileBrowserExceptionHandler>();

        // Upload size comes from configuration, so it can't be a [RequestSizeLimit] attribute constant.
        // The upload is the only endpoint that accepts a body, so a server-wide limit is equivalent.
        // Side effect: the host reads Kestrel options while it is built, so invalid FileBrowser settings already fail
        // in builder.Build() (verified); ValidateOnStart remains the guarantee if this wiring is ever removed.
        // MaxUploadBytes is the size of the FILE: the form limit applies to it exactly, the request limit adds the envelope.
        services.AddOptions<KestrelServerOptions>()
            .Configure<FileBrowserOptions>((kestrel, o) => kestrel.Limits.MaxRequestBodySize =
                Math.Min(o.MaxUploadBytes, long.MaxValue - MultipartOverhead) + MultipartOverhead);
        services.AddOptions<FormOptions>()
            .Configure<FileBrowserOptions>((form, o) => form.MultipartBodyLengthLimit = o.MaxUploadBytes);

        return services;
    }
}
