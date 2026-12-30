using System.Net;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Api;

/// <summary>
/// Every endpoint × one representative path per attack category. The rules themselves are tested in
/// Unit/PathGuardTests; this proves each endpoint routes through them. A new endpoint joins <see cref="Endpoints"/>.
/// </summary>
public sealed class PathAttackTests(SharedHost shared) : IClassFixture<SharedHost>
{
    private FileBrowserHost Host => shared.Host;

    // "move-to"/"copy-to" put the attack path in the destination folder instead of the source.
    public static readonly string[] Endpoints = ["list", "search", "download", "upload", "delete", "move", "move-to", "copy", "copy-to"];

    public static TheoryData<string, string, HttpStatusCode> Cases()
    {
        (string Path, HttpStatusCode Expected)[] representatives =
        [
            ("../outside/secret.txt", HttpStatusCode.Forbidden),       // traversal
            ("escapejunction/secret.txt", HttpStatusCode.Forbidden),   // through a link out of the root
            ("inner", HttpStatusCode.Forbidden),                       // a link back inside: refused too
            ("a.txt::$DATA", HttpStatusCode.BadRequest),               // malformed (NTFS stream)
            (".secret.txt", HttpStatusCode.NotFound),                  // hidden: unreachable, not just unlisted
            ("%2e%2e/outside", HttpStatusCode.NotFound),               // lookalike: a literal name that doesn't exist
        ];
        var data = new TheoryData<string, string, HttpStatusCode>();
        foreach (var endpoint in Endpoints)
            foreach (var (path, expected) in representatives)
                data.Add(endpoint, path, expected);
        return data;
    }

    [Theory, MemberData(nameof(Cases))]
    public Task Every_endpoint_enforces_containment(string endpoint, string path, HttpStatusCode expected)
        => Expect(endpoint, path, expected);

    [Theory]
    [InlineData("list", "ESCAPEJUNCTION", HttpStatusCode.Forbidden)]              // case variant of a link
    [InlineData("download", "ESCAPE~1/secret.txt", HttpStatusCode.Forbidden)]     // 8.3 short name of a link
    [InlineData("download", "sys.txt", HttpStatusCode.NotFound)]                  // System attribute
    public async Task Windows_name_aliases_and_attributes(string endpoint, string path, HttpStatusCode expected)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Case-insensitivity, 8.3 names and System are Windows properties.");
        Assert.SkipWhen(path.Contains('~') && !Path.Exists(Path.Combine(Host.Root, "ESCAPE~1")),
            "Needs 8.3 short-name generation on the temp volume.");
        await Expect(endpoint, path, expected);
    }

    /// <summary>Raw query strings, exactly as they appear on the wire (the framework decodes them once).</summary>
    [Theory]
    [InlineData("path=%2e%2e%2foutside", HttpStatusCode.Forbidden)]
    [InlineData("path=%252e%252e%252foutside", HttpStatusCode.NotFound)]    // decoded once: the literal name "%2e%2e%2f..."
    [InlineData("path=a%00b", HttpStatusCode.BadRequest)]
    [InlineData("path=..%2foutside&path=sub", HttpStatusCode.Forbidden)]    // duplicate keys can't smuggle a path
    public async Task Wire_level_encodings_are_decoded_once_and_then_checked(string query, HttpStatusCode expected)
    {
        var response = await Host.Http.GetAsync($"api/files?{query}", TestContext.Current.CancellationToken);
        await Host.AssertProblemAsync(response, expected);
    }

    private async Task Expect(string endpoint, string path, HttpStatusCode expected)
    {
        var response = endpoint switch
        {
            "list" => await Host.List(path),
            "search" => await Host.Search(path, "needle"),
            "download" => await Host.Download(path),
            "upload" => await Host.Upload(path, "probe.txt"),
            "delete" => await Host.Delete(path, recursive: true),
            "move" => await Host.Move(path, "sub"),
            "move-to" => await Host.Move("a.txt", path),
            "copy" => await Host.Copy(path, "sub"),
            "copy-to" => await Host.Copy("a.txt", path),
            _ => throw new ArgumentOutOfRangeException(nameof(endpoint)),
        };

        await Host.AssertProblemAsync(response, expected);

        if (endpoint is not ("list" or "search" or "download"))
        {
            // Writes were refused before touching anything: the shared tree is exactly as the fixture made it.
            Host.AssertOutsideUntouched();
            Assert.DoesNotContain(FileBrowserHost.AllFiles(Host.Tree.Root), f => Path.GetFileName(f) == "probe.txt");
            Assert.True(File.Exists(Host.Physical("a.txt")) && File.Exists(Host.Physical(".secret.txt")));
            Assert.False(File.Exists(Host.Physical("sub/a.txt")));
        }
    }
}
