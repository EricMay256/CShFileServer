using System.Net;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Api;

/// <summary>
/// Another website must not be able to upload through the user's browser. The headers are the ones browsers send;
/// null means the header is absent, and "self" stands for the app's own origin (the port is only known at run time).
/// </summary>
public sealed class CrossSiteTests : IAsyncLifetime
{
    private FileBrowserHost _host = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _host = await FileBrowserHost.StartAsync();
    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, HttpContent? body, string? site, string? origin)
    {
        var request = new HttpRequestMessage(method, url) { Content = body };
        if (site is not null) request.Headers.Add("Sec-Fetch-Site", site);
        if (origin is not null) request.Headers.Add("Origin", origin == "self" ? _host.Http.BaseAddress!.GetLeftPart(UriPartial.Authority) : origin);
        return _host.Http.SendAsync(request, Ct);
    }

    private Task<HttpResponseMessage> Upload(string? site, string? origin)
        => Send(HttpMethod.Post, "api/files/upload", FileBrowserHost.FilePart("planted.txt", "x"), site, origin);

    [Theory]
    [InlineData("cross-site", "https://evil.example")]
    [InlineData("same-site", "http://127.0.0.1:1")]      // another app on this machine: same site, different port
    [InlineData(null, "https://evil.example")]           // a browser that doesn't send Sec-Fetch-Site
    [InlineData(null, "http://127.0.0.1:1")]
    [InlineData(null, "null")]                           // a sandboxed frame or a local file
    public async Task An_upload_from_another_site_is_refused_and_nothing_is_saved(string? site, string origin)
    {
        var body = await _host.AssertProblemAsync(await Upload(site, origin), HttpStatusCode.Forbidden);

        Assert.Contains("another website", body);
        Assert.False(File.Exists(Path.Combine(_host.Root, "planted.txt")));
    }

    [Theory]
    [InlineData("same-origin", "self")]                  // the app's own page
    [InlineData(null, "self")]                           // the same, in a browser that doesn't send Sec-Fetch-Site
    [InlineData("none", null)]                           // the user, not a page
    [InlineData(null, null)]                             // not a browser: curl, a script
    public async Task Uploads_from_the_app_itself_or_from_a_tool_work(string? site, string? origin)
        => Assert.Equal(HttpStatusCode.Created, (await Upload(site, origin)).StatusCode);

    [Fact]
    public async Task Links_from_another_site_still_work()
        => Assert.Equal(HttpStatusCode.OK,
            (await Send(HttpMethod.Get, "api/files/download?path=a.txt", null, "cross-site", null)).StatusCode);
}
