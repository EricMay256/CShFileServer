using System.Net;
using System.Net.Http.Headers;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Api;

/// <summary>Download headers (no inline rendering of user content), HTTP caching/ranges, and the error contract.</summary>
public sealed class DownloadAndProtocolTests(SharedHost shared) : IClassFixture<SharedHost>
{
    private FileBrowserHost Host => shared.Host;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Downloads_are_opaque_attachments()
    {
        var response = await Host.Download("page.html");   // an uploaded page must never run in our origin

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("page.html", response.Content.Headers.ContentDisposition?.FileNameStar);
        FileBrowserHost.AssertNoSniff(response);
        Assert.Equal("<script>alert(1)</script>", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_name_with_header_syntax_cannot_inject_disposition_parameters()
    {
        var response = await Host.Download("weird; name=x.txt");

        var disposition = response.Content.Headers.ContentDisposition!;
        Assert.Equal("attachment", disposition.DispositionType);
        Assert.Equal("weird; name=x.txt", disposition.FileNameStar);
        Assert.DoesNotContain(disposition.Parameters, p => p.Name == "name");
    }

    [Fact]
    public async Task Range_requests_return_partial_content()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/files/download?path=a.txt");
        request.Headers.Range = new RangeHeaderValue(1, 3);

        var response = await Host.Http.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("234", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Etag_revalidation_returns_not_modified()
    {
        var first = await Host.Download("a.txt");
        Assert.NotNull(first.Headers.ETag);

        using var request = new HttpRequestMessage(HttpMethod.Get, "api/files/download?path=a.txt");
        request.Headers.IfNoneMatch.Add(first.Headers.ETag!);
        var second = await Host.Http.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
    }

    [Theory]
    [InlineData("sub", HttpStatusCode.NotFound)]          // a directory is not a file
    [InlineData("", HttpStatusCode.BadRequest)]           // path is [Required]
    public async Task Only_existing_files_download(string path, HttpStatusCode expected)
        => await Host.AssertProblemAsync(await Host.Download(path), expected);

    [Fact]
    public async Task Listing_a_file_is_not_found()
        => await Host.AssertProblemAsync(await Host.List("a.txt"), HttpStatusCode.NotFound);

    [Theory]
    [InlineData("PUT", "api/files?path=a.txt", HttpStatusCode.MethodNotAllowed)]
    [InlineData("GET", "api/files/upload", HttpStatusCode.MethodNotAllowed)]
    [InlineData("GET", "api/nope", HttpStatusCode.NotFound)]
    [InlineData("GET", "api/files/../../appsettings.json", HttpStatusCode.NotFound)]
    public async Task Unknown_routes_and_methods_are_problem_details(string method, string url, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        var response = await Host.Http.SendAsync(request, Ct);
        await Host.AssertProblemAsync(response, expected);
    }

    [Fact]
    public async Task Successful_json_responses_carry_nosniff_too()
        => FileBrowserHost.AssertNoSniff(await Host.List(null));

    [Fact]
    public async Task Every_response_carries_a_strict_content_security_policy()
    {
        foreach (var response in new[] { await Host.List(null), await Host.Download("nope.txt") })
        {
            var csp = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("default-src 'self'", csp);       // no inline or third-party script
            Assert.Contains("frame-ancestors 'none'", csp);   // no clickjacking
        }
    }

    [Fact]
    public async Task Json_is_compressed_but_downloads_never_are()
    {
        // Host.Http doesn't decompress automatically, so Content-Encoding is visible.
        using var listing = new HttpRequestMessage(HttpMethod.Get, "api/files?path=");
        listing.Headers.AcceptEncoding.ParseAdd("br");
        Assert.Equal(["br"], (await Host.Http.SendAsync(listing, Ct)).Content.Headers.ContentEncoding);

        // A compressed download would break Range requests, which address the file's real bytes.
        using var download = new HttpRequestMessage(HttpMethod.Get, "api/files/download?path=a.txt");
        download.Headers.AcceptEncoding.ParseAdd("br");
        var response = await Host.Http.SendAsync(download, Ct);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal("12345", await response.Content.ReadAsStringAsync(Ct));
    }
}
