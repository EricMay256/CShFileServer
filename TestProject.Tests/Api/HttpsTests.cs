using System.Net;
using TestProject.Hosting;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Api;

/// <summary>With an HTTPS endpoint bound, plain HTTP only redirects to it.</summary>
public sealed class HttpsTests : IDisposable
{
    private readonly TempTree _t = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task Http_redirects_to_the_bound_https_port()
    {
        var app = FileBrowserApp.Build(
            [$"--contentRoot={_t.Dir("app")}", $"--FolderStats:StateDirectory={_t.Dir("state")}", $"--FileBrowser:RootPath={_t.Dir("root")}", "--urls=https://127.0.0.1:0;http://127.0.0.1:0", "--Logging:LogLevel:Default=None"]);
        await using var _ = app;
        try
        {
            await app.StartAsync(Ct);
        }
        catch (InvalidOperationException e) when (e.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Skip("No ASP.NET Core dev certificate on this machine: run `dotnet dev-certs https --trust`.");
        }

        var https = new Uri(app.Urls.Single(u => u.StartsWith("https://", StringComparison.Ordinal)));
        var http = new Uri(app.Urls.Single(u => u.StartsWith("http://", StringComparison.Ordinal)));
        using var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            // Whether the dev cert is trusted is a machine setting, not app behaviour.
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
        });

        var redirect = await client.GetAsync(new Uri(http, "api/files?path="), Ct);

        Assert.Equal(HttpStatusCode.TemporaryRedirect, redirect.StatusCode);   // 307 keeps the method and body
        Assert.Equal(new Uri(https, "api/files?path="), redirect.Headers.Location);
        FileBrowserHost.AssertNoSniff(redirect);

        var response = await client.GetAsync(redirect.Headers.Location, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
