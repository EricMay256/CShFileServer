using System.IO.Compression;
using System.Net;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Api;

/// <summary>GET api/files/zip: what's in the zip, its name, and that a zip that couldn't be finished never looks complete.</summary>
public sealed class ZipDownloadTests(SharedHost shared) : IClassFixture<SharedHost>
{
    private FileBrowserHost Host => shared.Host;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<ZipArchive> OpenAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new ZipArchive(await response.Content.ReadAsStreamAsync(Ct));
    }

    private static string Read(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task Holds_everything_below_the_folder_with_paths_inside_it()
    {
        var response = await Host.Zip("sub");

        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("sub.zip", response.Content.Headers.ContentDisposition?.FileNameStar);
        FileBrowserHost.AssertNoSniff(response);
        using var zip = await OpenAsync(response);
        Assert.Equal(["deeper/needle-deep.md", "needle-dir/", "needle.txt"],      // needle-dir is empty, and kept
            zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        Assert.Equal("xx", Read(zip, "needle.txt"));
        Assert.Equal("deep", Read(zip, "deeper/needle-deep.md"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task The_root_zip_leaves_out_hidden_entries_and_links(string? path)
    {
        var response = await Host.Zip(path);

        Assert.Equal("files.zip", response.Content.Headers.ContentDisposition?.FileNameStar);   // not the real folder's name
        using var zip = await OpenAsync(response);
        // No .secret.txt, .hidden-dir, sys.txt, and nothing through escapejunction or inner.
        Assert.Equal(
            ["a.txt", "image.svg", "page.html", "sub/deeper/needle-deep.md", "sub/needle-dir/", "sub/needle.txt", "weird; name=x.txt"],
            zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("a.txt", HttpStatusCode.NotFound)]              // a file is not a folder
    [InlineData("nope", HttpStatusCode.NotFound)]
    [InlineData(".hidden-dir", HttpStatusCode.NotFound)]
    [InlineData("../outside", HttpStatusCode.Forbidden)]
    [InlineData("escapejunction", HttpStatusCode.Forbidden)]
    [InlineData("C:/Windows", HttpStatusCode.BadRequest)]
    public async Task Only_visible_folders_inside_the_root_can_be_zipped(string path, HttpStatusCode expected)
        => await Host.AssertProblemAsync(await Host.Zip(path), expected);

    [Fact]
    public async Task Works_in_read_only_mode_and_with_names_and_dates_zip_finds_difficult()
    {
        await using var host = await FileBrowserHost.StartAsync("ReadOnly=true");
        var old = host.Tree.File("root/été 100%/日本.txt", "text");
        File.SetLastWriteTimeUtc(old, new DateTime(1975, 6, 1, 0, 0, 0, DateTimeKind.Utc));   // before zip's first year

        var response = await host.Zip("été 100%");

        Assert.Equal("été 100%.zip", response.Content.Headers.ContentDisposition?.FileNameStar);
        using var zip = await OpenAsync(response);
        Assert.Equal("text", Read(zip, "日本.txt"));
        Assert.Equal(1980, zip.GetEntry("日本.txt")!.LastWriteTime.Year);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_first_is_an_ordinary_error()
    {
        await using var host = await FileBrowserHost.StartAsync();
        var locked = host.Tree.File("root/busy/locked.txt");
        await using var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        await host.AssertProblemAsync(await host.Zip("busy"), HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_halfway_breaks_off_the_download()
    {
        await using var host = await FileBrowserHost.StartAsync();
        host.Tree.File("root/busy/a.txt", new string('a', 1000));
        var locked = host.Tree.File("root/busy/b.txt");
        host.Tree.File("root/busy/c.txt", new string('c', 1000));
        await using var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        // The 200 has been sent by then, so the only honest signal left is a connection that closes early: browsers
        // report a failed download. (Linux may list b.txt first, which is the ordinary error above.)
        try
        {
            var response = await host.Zip("busy");
            Assert.False(response.IsSuccessStatusCode, "A zip without b.txt arrived as a complete download.");
        }
        catch (HttpRequestException) { }
    }
}
