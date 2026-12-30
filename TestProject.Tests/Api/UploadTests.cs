using System.Net;
using System.Net.Http.Json;
using TestProject.Contracts;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Api;

/// <summary>Uploads write, so every test gets its own host and tree.</summary>
public sealed class UploadTests : IAsyncLifetime
{
    private FileBrowserHost _host = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _host = await FileBrowserHost.StartAsync();
    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private string Physical(string virtualPath) => Path.Combine(_host.Root, virtualPath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// Every file in the test's tree, inside the root or not. Leaves out the saved folder totals, which the app writes in
    /// the background at any moment.
    /// </summary>
    private string[] FilesExceptSavedTotals()
    {
        var state = Path.Combine(_host.Tree.Root, "state") + Path.DirectorySeparatorChar;
        return FileBrowserHost.AllFiles(_host.Tree.Root).Where(f => !f.StartsWith(state, StringComparison.Ordinal)).Order().ToArray();
    }

    private void AssertNoTempFiles()
        => Assert.DoesNotContain(FileBrowserHost.AllFiles(_host.Tree.Root), f => f.EndsWith(".upload", StringComparison.Ordinal));

    [Theory]
    [InlineData("", "report.txt", "report.txt")]
    [InlineData("/sub/deeper/", "report.txt", "sub/deeper/report.txt")]
    [InlineData("sub", @"C:\fakepath\evil.txt", "sub/evil.txt")]       // directory parts of the client name are dropped
    [InlineData("sub", "../escapejunction/evil.txt", "sub/evil.txt")]  // ... so the name can't aim through a link either
    [InlineData("", "résumé 📄.pdf", "résumé 📄.pdf")]
    public async Task Saves_only_the_final_name_into_the_target_directory(string dir, string clientName, string expectedPath)
    {
        var response = await _host.Upload(dir, clientName, "payload");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var entry = (await response.Content.ReadFromJsonAsync<FileEntry>(Ct))!;
        Assert.Equal(expectedPath, entry.Path);
        Assert.Equal(7, entry.Size);
        Assert.Equal("payload", File.ReadAllText(Physical(expectedPath)));
        Assert.False(File.GetAttributes(Physical(expectedPath)).HasFlag(FileAttributes.Hidden) && OperatingSystem.IsWindows(),
            "the temp file's Hidden attribute must not survive the rename");
        Assert.Equal($"/api/files/download?path={Uri.EscapeDataString(expectedPath)}", response.Headers.Location?.PathAndQuery);
        _host.AssertOutsideUntouched();
        AssertNoTempFiles();
    }

    /// <summary>One name per SafeFileName rule, proving the endpoint is wired to it (the rules: Unit/SafeFileNameTests).</summary>
    [Theory]
    [InlineData("..")]                      // relative segment
    [InlineData("dir/")]                    // no file name
    [InlineData("con.txt")]                 // reserved device name
    [InlineData("x.txt::$DATA")]            // stream colon
    [InlineData("a?b")]                     // invalid character
    [InlineData("line\r\nbreak.txt")]       // control characters
    [InlineData("name.")]                   // trailing dot
    public async Task Rejects_hostile_file_names(string clientName)
    {
        var before = FilesExceptSavedTotals();

        var body = await _host.AssertProblemAsync(await _host.Upload("sub", clientName), HttpStatusCode.BadRequest);

        Assert.Equal(before, FilesExceptSavedTotals());
        Assert.Contains("Invalid file name", body);
        AssertNoTempFiles();
    }

    [Fact]
    public async Task A_part_without_a_file_name_is_not_a_file()
        => await _host.AssertProblemAsync(await _host.Upload("", FileBrowserHost.FilePart(null, "x")), HttpStatusCode.BadRequest);

    [Fact]
    public async Task A_non_multipart_body_is_rejected()
    {
        var response = await _host.Http.PostAsync("api/files/upload", new StringContent("{\"file\":\"x\"}", System.Text.Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Theory]
    [InlineData("a.txt")]                 // existing file
    [InlineData(".secret.txt")]           // existing hidden file: still never overwritten
    public async Task Never_overwrites(string existing)
    {
        var before = File.ReadAllText(Physical(existing));

        await _host.AssertProblemAsync(await _host.Upload("", existing, "overwrite attempt"), HttpStatusCode.Conflict);

        Assert.Equal(before, File.ReadAllText(Physical(existing)));
        AssertNoTempFiles();
    }

    [Fact]
    public async Task Never_overwrites_a_case_variant_on_windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Case-insensitive names are a Windows property.");
        await _host.AssertProblemAsync(await _host.Upload("", "A.TXT", "overwrite attempt"), HttpStatusCode.Conflict);
        Assert.Equal("12345", File.ReadAllText(Physical("a.txt")));
    }

    [Fact]
    public async Task Concurrent_uploads_of_one_name_have_exactly_one_winner_and_no_torn_file()
    {
        var payloads = Enumerable.Range(0, 8).Select(i => new string((char)('a' + i), 100_000)).ToArray();

        var responses = await Task.WhenAll(payloads.Select(p => _host.Upload("sub", "race.txt", p)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Created), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        Assert.Contains(File.ReadAllText(Physical("sub/race.txt")), payloads);
        AssertNoTempFiles();
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("a.txt")]                 // a file is not a directory
    public async Task Target_directory_must_exist(string dir)
    {
        await _host.AssertProblemAsync(await _host.Upload(dir, "x.txt"), HttpStatusCode.NotFound);
        AssertNoTempFiles();
    }

    [Fact]
    public async Task Empty_files_are_fine()
    {
        var response = await _host.Upload("", "empty.txt", "");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(0, new FileInfo(Physical("empty.txt")).Length);
    }

    [Fact]
    public async Task Uploaded_files_show_up_in_listing_and_search()
    {
        await _host.Upload("sub", "fresh-needle.txt", "n");

        var listing = (await (await _host.List("sub")).Content.ReadFromJsonAsync<DirectoryListing>(Ct))!;
        var search = (await (await _host.Search(null, "fresh")).Content.ReadFromJsonAsync<SearchResponse>(Ct))!;

        Assert.Contains(listing.Entries, e => e.Path == "sub/fresh-needle.txt");
        Assert.Equal(["sub/fresh-needle.txt"], search.Hits.Select(h => h.Path));
    }

    [Fact]
    public async Task In_flight_upload_files_are_invisible_and_unreachable()
    {
        // What a temp file looks like while an upload is being written (see FileSystemService.SaveFileAsync).
        var temp = _host.Tree.File($"root/sub/.{Guid.NewGuid():N}.upload", "partial");
        FileBrowserHost.Hide(temp);
        var name = Path.GetFileName(temp);

        var listing = (await (await _host.List("sub")).Content.ReadFromJsonAsync<DirectoryListing>(Ct))!;
        var search = (await (await _host.Search(null, "upload")).Content.ReadFromJsonAsync<SearchResponse>(Ct))!;

        Assert.DoesNotContain(listing.Entries, e => e.Name == name);
        Assert.Empty(search.Hits);
        await _host.AssertProblemAsync(await _host.Download($"sub/{name}"), HttpStatusCode.NotFound);
    }
}

/// <summary>Uploads against hosts configured differently.</summary>
public sealed class UploadPolicyTests
{
    [Fact]
    public async Task Read_only_mode_refuses_uploads_but_still_serves_reads()
    {
        await using var host = await FileBrowserHost.StartAsync("ReadOnly=true");

        var body = await host.AssertProblemAsync(await host.Upload("", "x.txt"), HttpStatusCode.Forbidden);

        Assert.Contains("read-only", body);
        Assert.False(File.Exists(Path.Combine(host.Root, "x.txt")));
        Assert.Equal(HttpStatusCode.OK, (await host.List(null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Download("a.txt")).StatusCode);
    }

    [Fact]
    public async Task Read_only_is_checked_before_the_name_or_target()
    {
        await using var host = await FileBrowserHost.StartAsync("ReadOnly=true");
        // Writable, this would be 404 (no such directory) or 400 (reserved name); read-only wins first.
        var body = await host.AssertProblemAsync(await host.Upload("nope", "con.txt"), HttpStatusCode.Forbidden);
        Assert.Contains("read-only", body);
    }

    [Theory]
    [InlineData(1_001, "Multipart body length limit 1000 exceeded")]   // the file is over the limit
    [InlineData(50_000, "Request body too large")]                     // so is the request: refused without reading it
    public async Task Oversized_uploads_are_rejected_and_leave_nothing_behind(int size, string reason)
    {
        await using var host = await FileBrowserHost.StartAsync("MaxUploadBytes=1000");

        var response = await host.Upload("", "big.bin", new string('x', size));

        // Kestrel raises 413, but [ApiController] model binding turns the failed form read into a 400 validation
        // problem (verified). A true 413 would need the action to read the form itself.
        var body = await host.AssertProblemAsync(response, HttpStatusCode.BadRequest);
        Assert.Contains(reason, body);
        Assert.False(File.Exists(Path.Combine(host.Root, "big.bin")));
        Assert.DoesNotContain(FileBrowserHost.AllFiles(host.Root), f => f.EndsWith(".upload", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(1_000)]   // the limit is the file's size, not the request's
    public async Task Uploads_within_the_limit_succeed(int size)
    {
        await using var host = await FileBrowserHost.StartAsync("MaxUploadBytes=1000");
        Assert.Equal(HttpStatusCode.Created, (await host.Upload("", "small.bin", new string('x', size))).StatusCode);
    }

    [Fact]
    public async Task The_limit_is_published_for_the_client()
    {
        await using var host = await FileBrowserHost.StartAsync("MaxUploadBytes=1000");
        var limits = await host.Http.GetFromJsonAsync<UploadLimits>("api/files/limits", TestContext.Current.CancellationToken);
        Assert.Equal(1000, limits!.MaxFileBytes);
    }
}
