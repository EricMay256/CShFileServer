using System.Net;
using System.Net.Http.Json;
using TestProject.Contracts;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Api;

/// <summary>
/// Recursive totals through the real app: background scan, exact deltas from the app's own changes, the file watcher
/// for outside changes, and the state file. Fixture: sub/needle.txt "xx", sub/needle-dir/, sub/deeper/needle-deep.md
/// "deep", so sub = 6 bytes, 2 files, 2 folders.
/// </summary>
public sealed class FolderStatsApiTests : IAsyncLifetime
{
    private FileBrowserHost _host = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _host = await FileBrowserHost.StartAsync();
        await TotalsOf("sub", t => t.Complete);   // the background scan has finished
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<DirectoryListing> List(string path = "")
        => (await (await _host.List(path)).Content.ReadFromJsonAsync<DirectoryListing>(Ct))!;

    /// <summary>The totals of a folder in the root listing, once <paramref name="until"/> holds (or fail after 10 s).</summary>
    private async Task<FolderTotals> TotalsOf(string folder, Func<FolderTotals, bool> until)
    {
        FolderTotals? last = null;
        for (var end = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < end; await Task.Delay(50, Ct))
        {
            last = (await List()).Entries.SingleOrDefault(e => e.Name == folder)?.Totals;
            if (last is not null && until(last)) return last;
        }
        throw new Xunit.Sdk.XunitException($"totals of '{folder}' never matched; last: {last}");
    }

    [Fact]
    public async Task Listings_carry_recursive_totals_for_folders_and_for_the_folder_itself()
    {
        var root = await List();
        Assert.Equal(new FolderTotals(6, 2, 2, true), root.Entries.Single(e => e.Name == "sub").Totals);
        Assert.Null(root.Entries.Single(e => e.Name == "a.txt").Totals);

        var sub = await List("sub");
        Assert.Equal(new FolderTotals(6, 2, 2, true), sub.Totals);
        Assert.Equal(new FolderTotals(4, 1, 0, true), sub.Entries.Single(e => e.Name == "deeper").Totals);
    }

    [Fact]
    public async Task The_apps_own_changes_show_up_immediately()
    {
        Assert.Equal(HttpStatusCode.Created, (await _host.Upload("sub/deeper", "new.txt", "1234567")).StatusCode);
        Assert.Equal(new FolderTotals(13, 3, 2, true), (await List()).Entries.Single(e => e.Name == "sub").Totals);   // no waiting

        Assert.Equal(HttpStatusCode.OK, (await _host.Move("sub/deeper", "")).StatusCode);
        var root = await List();
        Assert.Equal(new FolderTotals(2, 1, 1, true), root.Entries.Single(e => e.Name == "sub").Totals);
        Assert.Equal(new FolderTotals(11, 2, 0, true), root.Entries.Single(e => e.Name == "deeper").Totals);

        Assert.Equal(HttpStatusCode.NoContent, (await _host.Delete("deeper", recursive: true)).StatusCode);
        Assert.DoesNotContain((await List()).Entries, e => e.Name == "deeper");
        Assert.Equal(new FolderTotals(2, 1, 1, true), (await List()).Entries.Single(e => e.Name == "sub").Totals);
    }

    [Fact]
    public async Task Changes_made_outside_the_app_are_picked_up_by_the_watcher()
    {
        _host.Tree.File("root/sub/deeper/dropped-in.txt", new string('d', 10));

        var totals = await TotalsOf("sub", t => t.Files == 3);

        Assert.Equal(new FolderTotals(16, 3, 2, true), totals);
    }

    [Fact]
    public async Task Totals_are_saved_for_the_next_start()
    {
        await _host.Upload("sub", "kept.txt", "kept");
        await Task.Delay(800, Ct);                                        // past the (test) save delay of 200 ms

        // The format and the load path are covered by the unit tests; here: the worker writes it, where configured.
        var saved = Assert.Single(Directory.GetFiles(Path.Combine(_host.Tree.Root, "state"), "folder-stats-*.json"));
        Assert.Contains("\"Name\":\"sub\"", File.ReadAllText(saved));   // folder names and counts; never file names
    }
}

/// <summary>Totals switched off by configuration.</summary>
public sealed class FolderStatsDisabledTests : IDisposable
{
    private readonly TempTree _t = new();

    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task With_folder_stats_off_listings_carry_no_totals_and_nothing_is_saved()
    {
        _t.File("root/sub/x.txt", "x");
        var state = _t.Dir("state");
        await using var app = TestProject.Hosting.FileBrowserApp.Build([
            $"--contentRoot={_t.Dir("app")}", $"--FileBrowser:RootPath={_t.Dir("root")}",
            $"--FolderStats:StateDirectory={state}", "--FolderStats:Enabled=false",
            "--urls=http://127.0.0.1:0", "--Logging:LogLevel:Default=Warning"]);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        var listing = (await http.GetFromJsonAsync<DirectoryListing>("api/files?path=", TestContext.Current.CancellationToken))!;
        await app.StopAsync(TestContext.Current.CancellationToken);

        Assert.Null(listing.Totals);
        Assert.All(listing.Entries, e => Assert.Null(e.Totals));
        Assert.Empty(Directory.GetFiles(state));
    }
}
