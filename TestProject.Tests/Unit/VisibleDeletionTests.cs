using TestProject.FileSystem;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Unit;

/// <summary>
/// The deletion itself, without the check FileSystemService runs before it. So whatever is hidden or linked here stands
/// for an entry that appeared after that check.
/// </summary>
public sealed class VisibleDeletionTests : IDisposable
{
    private readonly TempTree _tree = new();
    private readonly string _folder;

    public VisibleDeletionTests()
    {
        _tree.File("folder/a.txt");
        _tree.File("folder/sub/deeper/b.txt");
        _tree.Dir("folder/empty");
        _folder = Path.Combine(_tree.Root, "folder");
    }

    public void Dispose() => _tree.Dispose();

    private void Delete() => VisibleDeletion.Delete(new ResolvedPath("folder", _folder));

    [Fact]
    public void Deletes_a_folder_with_everything_in_it()
    {
        Delete();
        Assert.False(Directory.Exists(_folder));
    }

    [Theory]
    [InlineData(FileAttributes.Hidden)]
    [InlineData(FileAttributes.System)]
    public void Keeps_a_file_that_is_not_shown_and_says_so(FileAttributes notShown)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "These attributes can only be set on Windows.");
        var late = _tree.File("folder/sub/deeper/late.txt", "keep me");
        File.SetAttributes(late, notShown);

        var error = Assert.Throws<FolderChangedException>(Delete);

        Assert.Contains("'/folder'", error.Message);      // the virtual path, never the one on disk
        Assert.DoesNotContain(_tree.Root, error.Message);
        Assert.Equal("keep me", File.ReadAllText(late));
    }

    [Fact]
    public void Keeps_a_hidden_folder_with_its_contents()
    {
        var inside = _tree.File("folder/sub/.late/inside.txt", "keep me");
        FileBrowserHost.Hide(Path.GetDirectoryName(inside)!);

        Assert.Throws<FolderChangedException>(Delete);

        Assert.Equal("keep me", File.ReadAllText(inside));
    }

    [Fact]
    public void Never_follows_a_link()
    {
        var outside = _tree.File("outside/precious.txt", "keep me");
        _tree.Link("folder/sub/link", Path.GetDirectoryName(outside)!);

        Assert.Throws<FolderChangedException>(Delete);

        Assert.Equal("keep me", File.ReadAllText(outside));
        Assert.True(Directory.Exists(Path.Combine(_folder, "sub", "link")));
    }
}
