using Microsoft.Extensions.Logging.Abstractions;
using TestProject.Configuration;
using TestProject.Contracts;
using TestProject.FileSystem;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Unit;

/// <summary>
/// The totals tree, driven synchronously (RunUntilIdle) so there's no timing. The recurring check: after any exact
/// delta, a full recount from disk must find the same numbers.
/// </summary>
public sealed class FolderStatsTests : IDisposable
{
    private readonly TempTree _t = new();
    private readonly string _root;
    private readonly string _state;

    public FolderStatsTests()
    {
        // root/a.txt (5)  sub/b.txt (2)  sub/deeper/c.txt (3)  empty/   + a hidden file and a link, never counted
        _root = _t.Dir("root");
        _state = _t.Dir("state");
        _t.File("root/a.txt", "12345");
        _t.File("root/sub/b.txt", "xx");
        _t.File("root/sub/deeper/c.txt", "ccc");
        _t.Dir("root/empty");
        FileBrowserHost.Hide(_t.File("root/.hidden", "not counted"));
        _t.File("outside/big.txt", "outside, not counted");
        _t.Link("root/out", Path.Combine(_t.Root, "outside"));
    }

    public void Dispose() => _t.Dispose();

    private FolderStats NewStats(int maxFolders = 1_000_000)
        => new(new PathGuard(_root), new FolderStatsOptions { StateDirectory = _state, MaxFolders = maxFolders }, NullLogger<FolderStats>.Instance);

    private static FolderStats Scanned(FolderStats stats)
    {
        stats.InvalidateAll();
        stats.RunUntilIdle();
        return stats;
    }

    private static (long Bytes, int Files, int Folders, bool Complete) Of(FolderTotals? t)
        => t is null ? throw new Xunit.Sdk.XunitException("no totals") : (t.Bytes, t.Files, t.Folders, t.Complete);

    /// <summary>Recount everything from disk and compare: the exact-delta result must match it.</summary>
    private static void AssertRecountAgrees(FolderStats stats, params string[] folders)
    {
        var before = folders.Select(f => Of(stats.Get(f))).ToArray();
        Scanned(stats);
        Assert.Equal(before, folders.Select(f => Of(stats.Get(f))).ToArray());
    }

    [Fact]
    public void Counts_visible_files_and_folders_below_each_folder_and_nothing_else()
    {
        var stats = Scanned(NewStats());

        Assert.Equal((10L, 3, 3, true), Of(stats.Get("")));            // a+b+c; sub, deeper, empty (no link, no hidden)
        Assert.Equal((5L, 2, 1, true), Of(stats.Get("sub")));
        Assert.Equal((0L, 0, 0, true), Of(stats.Get("empty")));
        Assert.Null(stats.Get("out"));                                   // a link is not a folder here
        Assert.Null(stats.Get("a.txt"));
    }

    [Fact]
    public void Totals_are_incomplete_until_the_whole_subtree_is_scanned()
    {
        var stats = NewStats();
        Assert.False(Of(stats.Get("")).Complete);
        Assert.False(stats.IsIdle);
        Scanned(stats);
        Assert.True(stats.IsIdle);
    }

    [Fact]
    public void A_file_added_by_the_app_updates_the_folder_and_every_ancestor_at_once()
    {
        var stats = Scanned(NewStats());
        _t.File("root/sub/deeper/new.bin", new string('n', 100));

        stats.FileAdded("sub/deeper", 100);                              // no rescan needed

        Assert.Equal((110L, 4, 3, true), Of(stats.Get("")));
        Assert.Equal((105L, 3, 1, true), Of(stats.Get("sub")));
        AssertRecountAgrees(stats, "", "sub", "sub/deeper");
    }

    [Fact]
    public void A_rescan_finds_outside_changes_and_is_idempotent()
    {
        var stats = Scanned(NewStats());
        _t.File("root/sub/new.txt", "1234");                             // changed behind the app's back
        Directory.Delete(Path.Combine(_root, "sub", "deeper"), recursive: true);

        stats.Invalidate("sub");
        stats.RunUntilIdle();
        var once = Of(stats.Get(""));
        stats.Invalidate("sub");
        stats.RunUntilIdle();

        Assert.Equal((11L, 3, 2, true), once);                           // a 5 + b 2 + new 4; deeper and its file gone
        Assert.Equal(once, Of(stats.Get("")));                           // seeing it twice changes nothing
    }

    [Fact]
    public void A_moved_folder_is_reattached_not_rescanned()
    {
        var stats = Scanned(NewStats());
        Directory.Move(Path.Combine(_root, "sub", "deeper"), Path.Combine(_root, "empty", "deeper"));

        stats.FolderMoved("sub/deeper", "empty/deeper");

        Assert.Equal((2L, 1, 0, true), Of(stats.Get("sub")));
        Assert.Equal((3L, 1, 1, true), Of(stats.Get("empty")));
        Assert.Equal((10L, 3, 3, true), Of(stats.Get("")));              // nothing left the root
        AssertRecountAgrees(stats, "", "sub", "empty", "empty/deeper");
    }

    [Fact]
    public void A_copied_folder_gets_the_source_totals_without_a_scan()
    {
        var stats = Scanned(NewStats());
        _t.File("root/sub-copy/b.txt", "xx");
        _t.File("root/sub-copy/deeper/c.txt", "ccc");

        stats.FolderCopied("sub", "sub-copy");

        Assert.Equal((5L, 2, 1, true), Of(stats.Get("sub-copy")));
        Assert.Equal((15L, 5, 5, true), Of(stats.Get("")));
        AssertRecountAgrees(stats, "", "sub-copy", "sub-copy/deeper");
    }

    [Fact]
    public void A_rescan_during_an_app_change_waits_so_nothing_is_counted_twice()
    {
        var stats = Scanned(NewStats());
        using (stats.Hold("sub"))
        {
            _t.File("root/sub/upload.bin", new string('u', 50));      // the disk change...
            stats.Invalidate("sub");                                   // ...seen by the watcher before the delta
            stats.RunUntilIdle();                                      // deferred: sub is held
            stats.FileAdded("sub", 50);                                // the exact delta
        }
        stats.RunUntilIdle();                                          // the release's check rescan

        Assert.Equal((55L, 3, 1, true), Of(stats.Get("sub")));         // counted once, not twice
    }

    [Fact]
    public void A_rescan_during_a_move_cannot_drop_the_folder_before_it_is_reattached()
    {
        var stats = Scanned(NewStats());
        using (stats.Hold("sub", "", "sub/deeper"))
        {
            Directory.Move(Path.Combine(_root, "sub", "deeper"), Path.Combine(_root, "deeper"));
            stats.Invalidate("sub");                                   // the watcher saw "deeper" leave sub...
            stats.Invalidate("");                                      // ...and appear in the root
            stats.RunUntilIdle();
            stats.FolderMoved("sub/deeper", "deeper");
            Assert.Equal((3L, 1, 0, true), Of(stats.Get("deeper")));   // complete at once: re-attached, not rediscovered
        }
        stats.RunUntilIdle();

        AssertRecountAgrees(stats, "", "sub", "deeper");
    }

    [Fact]
    public void Removing_a_file_or_folder_subtracts_it_everywhere_above()
    {
        var stats = Scanned(NewStats());
        File.Delete(Path.Combine(_root, "a.txt"));
        Directory.Delete(Path.Combine(_root, "sub", "deeper"), recursive: true);

        stats.FileRemoved("", 5);
        stats.FolderRemoved("sub/deeper");

        Assert.Equal((2L, 1, 2, true), Of(stats.Get("")));
        AssertRecountAgrees(stats, "", "sub");
    }

    [Fact]
    public void A_change_in_an_unknown_folder_rescans_the_nearest_known_one()
    {
        var stats = Scanned(NewStats());
        _t.File("root/sub/brand/new/deep.txt", "1234567");

        stats.Invalidate("sub/brand/new");                               // not in the tree yet
        stats.RunUntilIdle();

        Assert.Equal((7L, 1, 1, true), Of(stats.Get("sub/brand")));     // Folders counts what is BELOW it: just "new"
        Assert.Equal((17L, 4, 5, true), Of(stats.Get("")));
    }

    [Fact]
    public void Saved_totals_load_complete_before_any_scan()
    {
        var first = Scanned(NewStats());
        first.FileAdded("sub", 1000);                                     // pretend: so we can tell loaded from scanned
        first.Save();

        var second = NewStats();
        second.Load();

        Assert.Equal((1010L, 4, 3, true), Of(second.Get("")));
        Assert.Equal(first.StatePath, second.StatePath);
        Scanned(second);                                                  // the verification pass corrects it
        Assert.Equal((10L, 3, 3, true), Of(second.Get("")));
    }

    [Fact]
    public void An_unreadable_state_file_is_ignored_and_everything_is_recounted()
    {
        var stats = NewStats();
        File.WriteAllText(stats.StatePath, "{ not json");

        stats.Load();
        Assert.False(Of(stats.Get("")).Complete);
        Assert.Equal((10L, 3, 3, true), Of(Scanned(stats).Get("")));
    }

    [Fact]
    public void Too_many_folders_switches_the_totals_off_instead_of_growing_without_limit()
    {
        var stats = Scanned(NewStats(maxFolders: 2));
        Assert.False(stats.Enabled);
        Assert.Null(stats.Get(""));
    }
}
