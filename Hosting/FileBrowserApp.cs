using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace TestProject.Hosting;

/// <summary>
/// The host and request pipeline. Program.cs is just <c>FileBrowserApp.Build(args).Run();</c> so that tests can
/// start the real app, with the real pipeline, on a random port.
/// HTTPS by default. Kestrel serves the ASP.NET Core dev certificate: run <c>dotnet dev-certs https --trust</c> once.
/// </summary>
public static class FileBrowserApp
{
    /// <summary>
    /// Used only when nothing else picks the endpoints (no launchSettings.json here): HTTPS, plus HTTP that only redirects.
    /// Same ports as TestProject's https profile.
    /// </summary>
    private static readonly string[] DefaultUrls = ["https://localhost:7146", "http://localhost:5120"];

    private const string ContentSecurityPolicy =
        "default-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        if (!HasConfiguredEndpoints(builder.Configuration))
            builder.WebHost.UseUrls(DefaultUrls);
        builder.Services.AddFileBrowser();

        var app = builder.Build();

        // Set when the response starts, because the exception handler clears headers before writing an error.
        app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                // Browsers must not guess a type for anything we serve (e.g. an uploaded .html downloaded as octet-stream).
                headers.XContentTypeOptions = "nosniff";
                // Defence in depth for the SPA: only our own scripts and styles run (the client has no inline script or
                // style attribute), nothing may frame the app, and there are no plugins or <base> tricks.
                headers.ContentSecurityPolicy = ContentSecurityPolicy;
                return Task.CompletedTask;
            });
            return next(context);
        });

        app.UseExceptionHandler();   // IExceptionHandler + ProblemDetails registered in AddFileBrowser
        app.UseStatusCodePages();    // bare 404/405s from routing become ProblemDetails too

        // http -> 307 -> https, port found from the bound HTTPS endpoint. With no HTTPS endpoint (the tests bind
        // http://127.0.0.1:0) it logs one warning and passes requests through. No UseHsts: it excludes localhost.
        app.UseHttpsRedirection();

        // JSON listings and the client's own files compress ~10x. Downloads (application/octet-stream) are not in
        // the compressible types, so Range requests keep addressing the file's real bytes.
        app.UseResponseCompression();

        app.UseDefaultFiles();       // "/" -> wwwroot/index.html, so deep links like /?path=a/b load the SPA
        app.UseStaticFiles(new StaticFileOptions
        {
            // Revalidate on every use (a cheap 304 via ETag): an edited script is never served stale from cache.
            OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
        });
        // Localhost is reachable from every page the user's browser opens, so refuse changes other websites ask for.
        app.Use(CrossSiteRequests.RefuseChangesAsync);
        app.MapControllers();

        return app;
    }

    /// <summary>--urls, ASPNETCORE_URLS, ASPNETCORE_HTTP(S)_PORTS and Kestrel:Endpoints all take precedence over the defaults.</summary>
    private static bool HasConfiguredEndpoints(IConfiguration config)
        => !string.IsNullOrEmpty(config["urls"])
           || !string.IsNullOrEmpty(config["http_ports"])
           || !string.IsNullOrEmpty(config["https_ports"])
           || config.GetSection("Kestrel:Endpoints").Exists();
}
