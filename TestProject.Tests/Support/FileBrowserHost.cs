using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using TestProject.Hosting;
using Xunit;

namespace TestProject.Tests.Support;

/// <summary>
/// The real app (<see cref="FileBrowserApp.Build"/>) on a random loopback port, serving a hostile fixture tree:
/// <code>
/// root/                         outside/              (sibling of root: must never be reachable)
///   a.txt "12345"                 needle-outside.txt
///   page.html, image.svg          secret.txt
///   weird; name=x.txt
///   sub/needle.txt "xx", sub/needle-dir/, sub/deeper/needle-deep.md
///   .secret.txt                 hidden (dot on Unix, + Hidden attribute on Windows)
///   .hidden-dir/needle-in-hidden.txt
///   sys.txt                     System attribute (Windows only)
///   escapejunction -> outside   junction/symlink out of the root (8.3 short name ESCAPE~1 where enabled)
///   inner -> root/sub           link back inside (still refused)
/// </code>
/// </summary>
internal sealed class FileBrowserHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    public TempTree Tree { get; }
    public string Root { get; }
    public string Outside { get; }
    public HttpClient Http { get; }

    private FileBrowserHost(TempTree tree, string root, string outside, WebApplication app)
    {
        Tree = tree;
        Root = root;
        Outside = outside;
        _app = app;
        Http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
    }

    /// <param name="settings">Extra FileBrowser settings, e.g. "ReadOnly=true".</param>
    public static async Task<FileBrowserHost> StartAsync(params string[] settings)
    {
        var tree = new TempTree();
        var root = tree.Dir("root");
        tree.File("root/a.txt", "12345");
        tree.File("root/page.html", "<script>alert(1)</script>");
        tree.File("root/image.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"/>");
        tree.File("root/weird; name=x.txt", "w");
        tree.File("root/sub/needle.txt", "xx");
        tree.Dir("root/sub/needle-dir");
        tree.File("root/sub/deeper/needle-deep.md", "deep");
        Hide(tree.File("root/.secret.txt", "top secret"));
        tree.File("root/.hidden-dir/needle-in-hidden.txt", "h");
        Hide(Path.Combine(root, ".hidden-dir"));
        if (OperatingSystem.IsWindows())
        {
            var sys = tree.File("root/sys.txt", "s");
            File.SetAttributes(sys, File.GetAttributes(sys) | FileAttributes.System);
        }

        var outside = tree.Dir("outside");
        tree.File("outside/needle-outside.txt", "o");
        tree.File("outside/secret.txt", "outside secret");
        tree.Link("root/escapejunction", outside);
        tree.Link("root/inner", Path.Combine(root, "sub"));

        string[] args =
        [
            // Content root = an empty folder beside the root (never containing it: that is refused at startup), so the
            // app's own appsettings*.json, copied into this project's output, is never loaded.
            $"--contentRoot={tree.Dir("app")}",
            $"--FileBrowser:RootPath={root}",
            $"--FolderStats:StateDirectory={tree.Dir("state")}",   // never the user's real app-data folder
            "--FolderStats:SaveDelay=00:00:00.200",
            "--urls=http://127.0.0.1:0",
            "--Logging:LogLevel:Default=Warning",
            .. settings.Select(s => $"--FileBrowser:{s}"),
        ];
        var app = FileBrowserApp.Build(args);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new FileBrowserHost(tree, root, outside, app);
    }

    public static void Hide(string path)
    {
        if (OperatingSystem.IsWindows()) File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        // Stop first, as Run() does. Disposing alone doesn't wait for background work, and the file watcher would still be
        // running when its folder is deleted below.
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        Tree.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string Q(string value) => Uri.EscapeDataString(value);

    public Task<HttpResponseMessage> List(string? path) => Http.GetAsync($"api/files?path={Q(path ?? "")}", Ct);

    public Task<HttpResponseMessage> Search(string? path, string q, string? limit = null)
        => Http.GetAsync($"api/files/search?path={Q(path ?? "")}&q={Q(q)}" + (limit is null ? "" : $"&limit={Q(limit)}"), Ct);

    public Task<HttpResponseMessage> Download(string path) => Http.GetAsync($"api/files/download?path={Q(path)}", Ct);

    public Task<HttpResponseMessage> Zip(string? path) => Http.GetAsync("api/files/zip" + (path is null ? "" : $"?path={Q(path)}"), Ct);

    public Task<HttpResponseMessage> Upload(string? path, string? fileName, string content = "uploaded")
        => Upload(path, FilePart(fileName, content));

    public Task<HttpResponseMessage> Upload(string? path, HttpContent body)
        => Http.PostAsync($"api/files/upload?path={Q(path ?? "")}", body, Ct);

    public Task<HttpResponseMessage> Delete(string? path, bool recursive = false)
        => Http.DeleteAsync($"api/files?path={Q(path ?? "")}" + (recursive ? "&recursive=true" : ""), Ct);

    public Task<HttpResponseMessage> Move(string? path, string? destination, string? name = null)
        => Http.PostAsJsonAsync("api/files/move", new { path, destination, name }, Ct);

    public Task<HttpResponseMessage> Copy(string? path, string? destination, string? name = null)
        => Http.PostAsJsonAsync("api/files/copy", new { path, destination, name }, Ct);

    public string Physical(string virtualPath) => Path.Combine(Root, virtualPath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// A multipart body whose file name reaches the server byte-for-byte: RFC 5987 filename* carries any character
    /// (quotes, NUL, control chars), which is what a hostile client would use. null => no filename at all.
    /// </summary>
    public static HttpContent FilePart(string? fileName, string content, string field = "file")
    {
        var form = new MultipartFormDataContent();
        var part = new StringContent(content);
        part.Headers.Remove("Content-Disposition");
        var disposition = $"form-data; name=\"{field}\"";
        if (fileName is not null) disposition += $"; filename=\"upload\"; filename*=UTF-8''{Q(fileName)}";
        part.Headers.TryAddWithoutValidation("Content-Disposition", disposition);
        form.Add(part);
        return form;
    }

    /// <summary>Every error is ProblemDetails, carries nosniff, and never mentions a physical path.</summary>
    public async Task<string> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == expected,
            $"Expected {(int)expected} but got {(int)response.StatusCode}: {body}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        AssertNoSniff(response);
        AssertNoPhysicalPaths(body);
        return body;
    }

    public static void AssertNoSniff(HttpResponseMessage response)
        => Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));

    public void AssertNoPhysicalPaths(string body)
    {
        foreach (var path in new[] { Tree.Root, Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar) })
        {
            Assert.DoesNotContain(path, body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(path.Replace("\\", "\\\\"), body, StringComparison.OrdinalIgnoreCase); // JSON-escaped
        }
    }

    /// <summary>Every file under a directory, including hidden/system ones, without following links.</summary>
    public static string[] AllFiles(string directory) => Directory.GetFiles(directory, "*", new EnumerationOptions
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    });

    /// <summary>The outside directory is exactly as the fixture created it.</summary>
    public void AssertOutsideUntouched()
    {
        var names = AllFiles(Outside).Select(Path.GetFileName).Order().ToArray();
        Assert.Equal(["needle-outside.txt", "secret.txt"], names);
        Assert.Equal("outside secret", File.ReadAllText(Path.Combine(Outside, "secret.txt")));
    }
}

/// <summary>One host shared by a test class whose tests never write.</summary>
public sealed class SharedHost : IAsyncLifetime
{
    internal FileBrowserHost Host { get; private set; } = null!;
    public async ValueTask InitializeAsync() => Host = await FileBrowserHost.StartAsync("MaxSearchResults=50");
    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}
