using System.Net;
using System.Net.Http.Json;
using TestProject.Contracts;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Api;

/// <summary>What List and Search show: only visible, in-root entries, with virtual paths and correct totals.</summary>
public sealed class ListingAndSearchTests(SharedHost shared) : IClassFixture<SharedHost>
{
    private FileBrowserHost Host => shared.Host;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<T> Ok<T>(Task<HttpResponseMessage> request)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}");
        FileBrowserHost.AssertNoSniff(response);
        Host.AssertNoPhysicalPaths(body);
        return (await response.Content.ReadFromJsonAsync<T>(Ct))!;
    }

    [Fact]
    public async Task Root_listing_hides_hidden_system_and_link_entries_and_totals_the_view()
    {
        var listing = await Ok<DirectoryListing>(Host.List(null));

        Assert.Equal("", listing.Path);
        Assert.Equal(["a.txt", "image.svg", "page.html", "sub", "weird; name=x.txt"], listing.Entries.Select(e => e.Name).Order());
        Assert.Equal(1, listing.DirectoryCount);
        Assert.Equal(4, listing.FileCount);
        var expectedBytes = new[] { "a.txt", "image.svg", "page.html", "weird; name=x.txt" }
            .Sum(n => new FileInfo(Path.Combine(Host.Root, n)).Length);
        Assert.Equal(expectedBytes, listing.TotalBytes);
        Assert.Equal(0, listing.Entries.Single(e => e.Name == "sub").Size);
    }

    [Theory]
    [InlineData("/sub/")]
    [InlineData(@"sub\")]
    [InlineData("sub/deeper/..")]
    [InlineData("escapejunction/../sub")]   // lexically collapsed before any link is touched: never enters the link
    public async Task Path_spellings_normalize_to_one_virtual_path(string spelling)
    {
        var listing = await Ok<DirectoryListing>(Host.List(spelling));

        Assert.Equal("sub", listing.Path);
        Assert.Equal(["sub/deeper", "sub/needle-dir", "sub/needle.txt"], listing.Entries.Select(e => e.Path).Order());
        Assert.Equal((2, 1, 2L), (listing.DirectoryCount, listing.FileCount, listing.TotalBytes));
    }

    [Fact]
    public async Task Search_finds_only_visible_in_root_matches_shaped_like_listing_entries()
    {
        var result = await Ok<SearchResponse>(Host.Search(null, "NEEDLE"));

        // Not: outside/needle-outside.txt (via escapejunction), inner/needle.txt (link), .hidden-dir/needle-in-hidden.txt
        Assert.Equal(["sub/deeper/needle-deep.md", "sub/needle-dir", "sub/needle.txt"], result.Hits.Select(h => h.Path).Order());
        Assert.False(result.Truncated);

        var file = result.Hits.Single(h => h.Path == "sub/needle.txt");
        Assert.Equal(("needle.txt", false, 2L), (file.Name, file.IsDirectory, file.Size));
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(Host.Root, "sub", "needle.txt")), file.Modified.UtcDateTime);
    }

    [Theory]
    [InlineData("sub", new[] { "sub/deeper/needle-deep.md", "sub/needle-dir", "sub/needle.txt" })]
    [InlineData("/sub/deeper/", new[] { "sub/deeper/needle-deep.md" })]
    public async Task Search_below_a_folder_reports_root_relative_paths(string path, string[] expected)
    {
        var result = await Ok<SearchResponse>(Host.Search(path, "needle"));
        Assert.Equal(expected, result.Hits.Select(h => h.Path).Order());
    }

    [Theory]
    [InlineData("*")]                    // no wildcards
    [InlineData("..")]                   // no traversal through the term
    [InlineData("<script>")]             // just characters
    [InlineData("secret")]               // .secret.txt is hidden; outside/secret.txt is outside
    public async Task Search_terms_are_literal_name_fragments(string term)
    {
        var result = await Ok<SearchResponse>(Host.Search(null, term));
        Assert.Empty(result.Hits);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task Missing_or_blank_search_terms_are_bad_requests(string? term)
    {
        var url = term is null ? "api/files/search" : $"api/files/search?q={FileBrowserHost.Q(term)}";
        await Host.AssertProblemAsync(await Host.Http.GetAsync(url, Ct), HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("0", 1, true)]                   // clamped up to 1
    [InlineData("3", 3, false)]                  // exactly the number of matches: not truncated
    [InlineData("2147483647", 3, false)]         // clamped down to MaxSearchResults
    public async Task Limit_is_clamped_and_truncation_reported(string limit, int expectedCount, bool expectedTruncated)
    {
        var result = await Ok<SearchResponse>(Host.Search(null, "needle", limit));
        Assert.Equal(expectedCount, result.Hits.Count);
        Assert.Equal(expectedTruncated, result.Truncated);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("99999999999")]                  // overflows int
    public async Task Non_numeric_limits_are_bad_requests(string limit)
        => await Host.AssertProblemAsync(await Host.Search(null, "needle", limit), HttpStatusCode.BadRequest);

    [Fact]
    public async Task Configured_maximum_caps_any_requested_limit()
    {
        await using var capped = await FileBrowserHost.StartAsync("MaxSearchResults=2");
        var response = await capped.Search(null, "needle", "1000");
        var result = (await response.Content.ReadFromJsonAsync<SearchResponse>(Ct))!;
        Assert.Equal(2, result.Hits.Count);
        Assert.True(result.Truncated);
    }
}
