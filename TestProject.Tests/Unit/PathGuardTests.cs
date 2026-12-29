using TestProject.FileSystem;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Unit;

/// <summary>The containment boundary: one or two representative inputs per rule.</summary>
public sealed class PathGuardTests : IDisposable
{
    private readonly TempTree _t = new();
    private readonly string _data;
    private PathGuard? _guardInstance;
    private PathGuard _guard => _guardInstance ??= new PathGuard(_data);   // lazy: a throwing ctor must not skip Dispose

    public PathGuardTests()
    {
        _data = _t.Dir("data");
        _t.Dir("data/sub/deeper");
        _t.File("data/sub/f.txt");
        var outside = _t.Dir("data2");                         // sibling that shares the "data" prefix
        _t.File("data2/secret.txt");
        _t.Link("data/escape", outside);                       // link pointing OUT of the root
        _t.Link("data/inner", Path.Combine(_data, "sub"));     // link pointing back INSIDE (still refused by policy)
    }

    public void Dispose() => _t.Dispose();

    [Fact]
    public void Root_is_canonical()
        => Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_data)), _guard.Root);

    [Theory]
    [InlineData(null, "")]
    [InlineData("/", "")]
    [InlineData("a\\b", "a/b")]                       // both separators
    [InlineData("/a/b/", "a/b")]                      // leading/trailing slashes ignored
    [InlineData("a/./b", "a/b")]
    [InlineData("sub/../sub", "sub")]                 // ".." that stays inside is fine
    [InlineData("..foo", "..foo")]                    // a legal name, not traversal
    [InlineData("//srv/share", "srv/share")]          // not UNC: root-relative, stays inside
    public void Accepts_paths_inside_root(string? input, string expectedVirtual)
    {
        var r = _guard.Resolve(input);

        Assert.Equal(expectedVirtual, r.Virtual);
        var expectedPhysical = expectedVirtual.Length == 0
            ? _guard.Root
            : Path.Combine(_guard.Root, expectedVirtual.Replace('/', Path.DirectorySeparatorChar));
        Assert.Equal(expectedPhysical, r.Physical, ignoreCase: OperatingSystem.IsWindows());
    }

    [Theory]
    [InlineData("C:/Windows")]                        // drive
    [InlineData("sub/f.txt::$DATA")]                  // NTFS stream
    [InlineData(@"\\?\C:\Windows")]                   // device path
    [InlineData("trailing.")]                         // Windows strips a trailing dot: two names, one file
    [InlineData("trailing /x")]                       // ... and a trailing space
    [InlineData("...")]                               // not traversal: a name ending with '.'
    [InlineData("a\0b")]                              // control chars: first of 0-31 (NUL) ...
    [InlineData("sub/\u001fx")]                       // ... and last
    [InlineData("sub/LPT1/x")]                        // reserved device name (rule: ReservedDeviceNamesTests)
    public void Rejects_malformed_input(string input)
        => Assert.Throws<InvalidPathException>(() => _guard.Resolve(input));

    [Theory]
    [InlineData("..")]
    [InlineData("../data2/secret.txt")]               // the StartsWith-without-separator bug
    [InlineData(@"..\data2")]                         // backslash traversal
    [InlineData("/../data2")]                         // leading slash is trimmed, ".." still applies
    [InlineData("sub/deeper/../../../data2")]
    public void Rejects_traversal_outside_root(string input)
        => Assert.Throws<OutsideRootException>(() => _guard.Resolve(input));

    [Theory]
    [InlineData("escape/secret.txt")]                 // a link out of the root
    [InlineData("inner/f.txt")]                       // a link back inside: refused too (simplest safe policy)
    public void Rejects_paths_through_links(string input)
        => Assert.Throws<OutsideRootException>(() => _guard.Resolve(input));

    [Fact]
    public void Rejects_a_link_named_in_another_case_on_windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Case-insensitive names are a Windows (NTFS) property.");
        Assert.Throws<OutsideRootException>(() => _guard.Resolve("Escape/secret.txt"));
    }

    [Theory]
    [InlineData("%2e%2e/data2")]                      // already URL-decoded once by ASP.NET: now just a name
    [InlineData("\uFF0E\uFF0E/data2")]                // fullwidth dots are not '.'
    public void Lookalikes_stay_inside_as_plain_names(string input)
        => Assert.Equal(input, _guard.Resolve(input).Virtual);

    [Fact]
    public void Ctor_rejects_relative_root()
        => Assert.ThrowsAny<ArgumentException>(() => new PathGuard("relative/dir"));

    [Fact]
    public void Ctor_rejects_missing_root()
        => Assert.Throws<DirectoryNotFoundException>(() => new PathGuard(Path.Combine(_t.Root, "nope")));

    [Fact]
    public void Drive_or_filesystem_root_works()      // the "root + separator" bug rejects everything here
    {
        var fsRoot = Path.GetPathRoot(Path.GetTempPath())!;
        var guard = new PathGuard(fsRoot);
        var name = "no-such-dir-" + Guid.NewGuid().ToString("N");

        var r = guard.Resolve(name + "/x");

        Assert.Equal(name + "/x", r.Virtual);
        Assert.Equal(Path.Combine(fsRoot, name, "x"), r.Physical, ignoreCase: OperatingSystem.IsWindows());
    }
}
