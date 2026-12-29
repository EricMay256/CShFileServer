using System.Diagnostics;
using TestProject.FileSystem;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Unit;

public sealed class FileSearchTests : IDisposable
{
    private readonly TempTree _t = new();
    private readonly string _root;

    public FileSearchTests()
    {
        _root = _t.Dir("root");
        _t.File("root/needle.txt");
        _t.File("root/sub/Needle-2.LOG");
        _t.Dir("root/sub/needle-dir");
        _t.File("root/sub/deeper/hay.txt");
        _t.File("root/sub/deeper/haystack-needle.md", "12345");
        for (var i = 0; i < 30; i++) _t.File($"root/bulk/item-{i:00}.dat");

        var hidden = _t.File("root/.needle-hidden.txt");        // dot-files count as Hidden on Linux/macOS
        if (OperatingSystem.IsWindows()) File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);

        var outside = _t.Dir("outside");
        _t.File("outside/needle-outside.txt");
        _t.Link("root/loop", _root);                             // cycle
        _t.Link("root/escape", outside);                         // escape
    }

    public void Dispose() => _t.Dispose();

    private SearchResult Find(string term, int limit = 100) => FileSearch.Find(_root, term, limit, TestContext.Current.CancellationToken);

    [Fact]
    public void Finds_files_and_directories_case_insensitively_and_recursively()
    {
        var sw = Stopwatch.StartNew();
        var result = Find("NEEDLE");
        sw.Stop();

        Assert.Equal(
            new[] { "needle.txt", "sub/Needle-2.LOG", "sub/deeper/haystack-needle.md", "sub/needle-dir" }.Order(),
            result.Hits.Select(h => h.RelativePath).Order());
        Assert.False(result.Truncated);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "Took too long: is it following the junction loop?");
    }

    [Fact]
    public void Reports_name_kind_size_and_modified()
    {
        var hits = Find("needle").Hits.ToDictionary(h => h.RelativePath);

        var dir = hits["sub/needle-dir"];
        Assert.Equal(("needle-dir", true, 0L), (dir.Name, dir.IsDirectory, dir.Size));

        var file = hits["sub/deeper/haystack-needle.md"];
        Assert.Equal(("haystack-needle.md", false, 5L), (file.Name, file.IsDirectory, file.Size));
        var physical = Path.Combine(_root, "sub", "deeper", "haystack-needle.md");
        Assert.Equal(File.GetLastWriteTimeUtc(physical), file.Modified.UtcDateTime);
    }

    [Fact]
    public void Never_follows_links_and_skips_hidden()
    {
        var paths = Find("needle").Hits.Select(h => h.RelativePath).ToList();
        Assert.DoesNotContain(paths, p => p.StartsWith("loop/") || p.StartsWith("escape/"));
        Assert.DoesNotContain(paths, p => p.Contains("needle-outside"));
        Assert.DoesNotContain(paths, p => p.Contains("needle-hidden"));
    }

    [Fact]
    public void Skips_the_contents_of_hidden_directories()
    {
        var dir = _t.Dir("root/.hidden-dir");
        _t.File("root/.hidden-dir/needle-in-hidden.txt");
        if (OperatingSystem.IsWindows()) File.SetAttributes(dir, File.GetAttributes(dir) | FileAttributes.Hidden);

        Assert.Empty(Find("needle-in-hidden").Hits);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("?")]
    [InlineData("sub/needle")]          // names never contain separators
    public void Wildcards_are_literal(string term) => Assert.Empty(Find(term).Hits);

    [Theory]
    [InlineData(10, 10, true)]
    [InlineData(29, 29, true)]
    [InlineData(30, 30, false)]   // exactly the number of matches: NOT truncated
    [InlineData(31, 30, false)]
    public void Limits_and_reports_truncation(int limit, int expectedCount, bool expectedTruncated)
    {
        var r = Find("item-", limit);
        Assert.Equal(expectedCount, r.Hits.Count);
        Assert.Equal(expectedTruncated, r.Truncated);
    }

    [Fact]
    public void Root_with_trailing_separator_gives_the_same_paths()
    {
        var hits = FileSearch.Find(_root + Path.DirectorySeparatorChar, "needle", 100, TestContext.Current.CancellationToken).Hits;
        Assert.Equal(Find("needle").Hits.Select(h => h.RelativePath).Order(), hits.Select(h => h.RelativePath).Order());
    }

    [Fact]
    public void Honours_cancellation()
        => Assert.ThrowsAny<OperationCanceledException>(() => FileSearch.Find(_root, "needle", 10, new CancellationToken(canceled: true)));

    [Fact]
    public void Validates_arguments()
    {
        Assert.ThrowsAny<ArgumentException>(() => FileSearch.Find(_root, "  ", 10, TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentOutOfRangeException>(() => FileSearch.Find(_root, "x", 0, TestContext.Current.CancellationToken));
    }
}
