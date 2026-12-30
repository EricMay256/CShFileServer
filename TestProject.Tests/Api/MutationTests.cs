using System.Net;
using System.Net.Http.Json;
using TestProject.Contracts;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Api;

/// <summary>Delete, move and copy. They write, so every test gets its own host and tree (see FileBrowserHost).</summary>
public sealed class MutationTests : IAsyncLifetime
{
    private FileBrowserHost _host = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _host = await FileBrowserHost.StartAsync();
    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private string Physical(string virtualPath) => _host.Physical(virtualPath);

    /// <summary>A file the browser doesn't show (dot-name everywhere, plus the Hidden attribute on Windows).</summary>
    private string HiddenFile(string virtualPath)
    {
        var path = _host.Tree.File($"root/{virtualPath}", "hidden");
        FileBrowserHost.Hide(path);
        return path;
    }

    private void AssertNoTempEntries()
        => Assert.DoesNotContain(Directory.GetFileSystemEntries(_host.Root, "*", SearchOption.AllDirectories),
            p => p.EndsWith(".copy", StringComparison.Ordinal) || p.EndsWith(".rename", StringComparison.Ordinal));

    /// <summary>The rules themselves: CrossSiteTests. This proves that every kind of change is covered, not just uploads.</summary>
    [Fact]
    public async Task Another_website_cannot_delete_move_or_copy()
    {
        _host.Http.DefaultRequestHeaders.Add("Sec-Fetch-Site", "cross-site");

        foreach (var response in new[] { await _host.Delete("a.txt"), await _host.Move("a.txt", "sub"), await _host.Copy("a.txt", "sub") })
            Assert.Contains("another website", await _host.AssertProblemAsync(response, HttpStatusCode.Forbidden));

        Assert.True(File.Exists(Physical("a.txt")));
        Assert.False(File.Exists(Physical("sub/a.txt")));
    }

    // ---------- delete ----------

    [Fact]
    public async Task Deletes_a_file()
    {
        Assert.Equal(HttpStatusCode.NoContent, (await _host.Delete("a.txt")).StatusCode);
        Assert.False(File.Exists(Physical("a.txt")));
    }

    [Fact]
    public async Task Deletes_an_empty_folder_without_confirmation()
    {
        Assert.Equal(HttpStatusCode.NoContent, (await _host.Delete("sub/needle-dir")).StatusCode);
        Assert.False(Directory.Exists(Physical("sub/needle-dir")));
    }

    [Fact]
    public async Task A_folder_with_contents_needs_recursive()
    {
        await _host.AssertProblemAsync(await _host.Delete("sub/deeper"), HttpStatusCode.Conflict);
        Assert.True(File.Exists(Physical("sub/deeper/needle-deep.md")));

        Assert.Equal(HttpStatusCode.NoContent, (await _host.Delete("sub/deeper", recursive: true)).StatusCode);
        Assert.False(Directory.Exists(Physical("sub/deeper")));
    }

    [Fact]
    public async Task A_folder_holding_hidden_items_is_refused_even_recursively()
    {
        var hidden = HiddenFile("sub/deeper/.cache");

        var body = await _host.AssertProblemAsync(await _host.Delete("sub/deeper", recursive: true), HttpStatusCode.Conflict);

        Assert.Contains("aren't shown", body);
        Assert.True(File.Exists(hidden));
        Assert.True(File.Exists(Physical("sub/deeper/needle-deep.md")));
    }

    [Fact]
    public async Task A_folder_holding_a_link_is_refused_and_the_link_target_is_untouched()
    {
        _host.Tree.Link("root/sub/deeper/out", _host.Outside);

        await _host.AssertProblemAsync(await _host.Delete("sub/deeper", recursive: true), HttpStatusCode.Conflict);

        _host.AssertOutsideUntouched();
        Assert.True(Directory.Exists(Physical("sub/deeper/out")));
    }

    [Theory]
    [InlineData("/", HttpStatusCode.BadRequest)]          // the root itself
    [InlineData("nope.txt", HttpStatusCode.NotFound)]
    public async Task Delete_needs_an_existing_entry_below_the_root(string path, HttpStatusCode expected)
        => await _host.AssertProblemAsync(await _host.Delete(path, recursive: true), expected);

    // ---------- move ----------

    [Fact]
    public async Task Renames_in_place()
    {
        var response = await _host.Move("a.txt", "", "b.txt");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("b.txt", (await response.Content.ReadFromJsonAsync<FileEntry>(Ct))!.Path);
        Assert.False(File.Exists(Physical("a.txt")));
        Assert.Equal("12345", File.ReadAllText(Physical("b.txt")));
    }

    [Fact]
    public async Task Moves_a_folder_with_everything_in_it()
    {
        HiddenFile("sub/deeper/.cache");   // a move is a rename on disk: hidden contents travel with the folder

        var response = await _host.Move("sub/deeper", "");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("deeper", (await response.Content.ReadFromJsonAsync<FileEntry>(Ct))!.Path);
        Assert.False(Directory.Exists(Physical("sub/deeper")));
        Assert.True(File.Exists(Physical("deeper/needle-deep.md")));
        Assert.True(File.Exists(Physical("deeper/.cache")));
    }

    [Fact]
    public async Task Move_never_overwrites()
    {
        await _host.AssertProblemAsync(await _host.Move("a.txt", "sub", "needle.txt"), HttpStatusCode.Conflict);
        Assert.Equal("12345", File.ReadAllText(Physical("a.txt")));
        Assert.Equal("xx", File.ReadAllText(Physical("sub/needle.txt")));
    }

    [Fact]
    public async Task A_folder_cannot_go_into_itself()
    {
        await _host.AssertProblemAsync(await _host.Move("sub", "sub/deeper"), HttpStatusCode.BadRequest);
        await _host.AssertProblemAsync(await _host.Copy("sub", "sub"), HttpStatusCode.BadRequest);
        Assert.True(Directory.Exists(Physical("sub/deeper")));
    }

    [Fact]
    public async Task A_new_name_is_a_bare_name_never_a_path()
    {
        var body = await _host.AssertProblemAsync(await _host.Move("a.txt", "", "sub/b.txt"), HttpStatusCode.BadRequest);
        Assert.Contains("can't contain", body);
        Assert.True(File.Exists(Physical("a.txt")));
        Assert.False(File.Exists(Physical("sub/b.txt")));
    }

    [Fact]
    public async Task A_case_only_rename_works_on_windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Case-insensitive names are a Windows property.");

        var response = await _host.Move("a.txt", "", "A.txt");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("A.txt", Directory.GetFiles(_host.Root).Select(Path.GetFileName));   // the name on disk changed
        AssertNoTempEntries();
    }

    [Fact]
    public async Task The_root_cannot_be_moved_or_copied()
    {
        // An empty path fails [Required]; "/" is the root spelled explicitly.
        await _host.AssertProblemAsync(await _host.Move("/", "sub"), HttpStatusCode.BadRequest);
        await _host.AssertProblemAsync(await _host.Copy("/", "sub"), HttpStatusCode.BadRequest);
    }

    // ---------- copy ----------

    [Fact]
    public async Task Copies_a_file_keeping_its_content_and_timestamp()
    {
        var response = await _host.Copy("a.txt", "sub");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<CopyResult>(Ct))!;
        Assert.Equal(("sub/a.txt", 0), (result.Entry.Path, result.Skipped));
        Assert.Equal("12345", File.ReadAllText(Physical("sub/a.txt")));
        Assert.Equal(File.GetLastWriteTimeUtc(Physical("a.txt")), File.GetLastWriteTimeUtc(Physical("sub/a.txt")));
        Assert.False(File.GetAttributes(Physical("sub/a.txt")).HasFlag(FileAttributes.Hidden) && OperatingSystem.IsWindows());
        AssertNoTempEntries();
    }

    [Fact]
    public async Task Copies_a_folder_but_only_what_is_shown_and_never_through_a_link()
    {
        HiddenFile("sub/.cache");
        _host.Tree.Link("root/sub/out", _host.Outside);

        var response = await _host.Copy("sub", "", "sub2");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<CopyResult>(Ct))!;
        Assert.Equal(("sub2", true, 2), (result.Entry.Path, result.Entry.IsDirectory, result.Skipped));
        Assert.Equal("xx", File.ReadAllText(Physical("sub2/needle.txt")));
        Assert.True(File.Exists(Physical("sub2/deeper/needle-deep.md")));
        Assert.True(Directory.Exists(Physical("sub2/needle-dir")));
        Assert.False(Path.Exists(Physical("sub2/.cache")));
        Assert.False(Path.Exists(Physical("sub2/out")));
        Assert.False(File.GetAttributes(Physical("sub2")).HasFlag(FileAttributes.Hidden) && OperatingSystem.IsWindows());
        _host.AssertOutsideUntouched();
        AssertNoTempEntries();
    }

    [Fact]
    public async Task Copy_never_overwrites()
    {
        await _host.AssertProblemAsync(await _host.Copy("a.txt", ""), HttpStatusCode.Conflict);   // same folder, same name
        AssertNoTempEntries();
    }
}

/// <summary>Mutations against a read-only host.</summary>
public sealed class MutationPolicyTests
{
    [Fact]
    public async Task Read_only_mode_refuses_delete_move_and_copy()
    {
        await using var host = await FileBrowserHost.StartAsync("ReadOnly=true");

        foreach (var response in new[] { await host.Delete("a.txt"), await host.Move("a.txt", "sub"), await host.Copy("a.txt", "sub") })
            Assert.Contains("read-only", await host.AssertProblemAsync(response, HttpStatusCode.Forbidden));

        Assert.True(File.Exists(host.Physical("a.txt")));
        Assert.False(File.Exists(host.Physical("sub/a.txt")));
    }
}
