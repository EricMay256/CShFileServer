using System.Net;
using Microsoft.Extensions.Options;
using TestProject.Hosting;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Api;

/// <summary>Bad configuration must stop the app before it serves anything, with a message that names the setting.</summary>
public sealed class StartupTests : IDisposable
{
    private readonly TempTree _t = new();
    private readonly string _app;   // the content root: "the application folder" for these tests
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public StartupTests() => _app = _t.Dir("app");

    public void Dispose() => _t.Dispose();

    /// <summary>
    /// Content root = an empty temp folder, so the app's own appsettings.json (which sets a RootPath) is not loaded:
    /// each test sees exactly the configuration it passes.
    /// </summary>
    private async Task<OptionsValidationException> FailsToStart(params string[] args)
        => await Assert.ThrowsAsync<OptionsValidationException>(async () =>
        {
            await using var app = Build(args);
            await app.StartAsync(Ct);   // Build() usually throws first; either way nothing is served
        });

    private Microsoft.AspNetCore.Builder.WebApplication Build(params string[] args)
        => FileBrowserApp.Build([.. args, $"--contentRoot={_app}", $"--FolderStats:StateDirectory={_t.Dir("state")}",
            "--urls=http://127.0.0.1:0", "--Logging:LogLevel:Default=None"]);

    [Fact]
    public async Task Missing_root_setting()
        => Assert.Contains("The RootPath field is required.", (await FailsToStart()).Message);

    [Fact]
    public async Task Blank_root_is_not_silently_the_app_folder()
        => Assert.Contains("The RootPath field is required.", (await FailsToStart("--FileBrowser:RootPath=")).Message);

    [Fact]
    public async Task Nonexistent_root()
        => Assert.Contains("must be an existing directory",
            (await FailsToStart($"--FileBrowser:RootPath={Path.Combine(_t.Root, "missing")}")).Message);

    [Fact]
    public async Task Root_that_is_a_file()
        => Assert.Contains("must be an existing directory",
            (await FailsToStart($"--FileBrowser:RootPath={_t.File("file.txt")}")).Message);

    [Fact]
    public async Task Out_of_range_limit()
    {
        var ex = await FailsToStart($"--FileBrowser:RootPath={_t.Dir("root")}", "--FileBrowser:MaxSearchResults=10001");
        Assert.Contains("MaxSearchResults", ex.Message);
    }

    // ---------- the root must not overlap the application ----------

    [Theory]
    [InlineData(".")]               // the application folder itself: its binaries and appsettings.json
    [InlineData("Controllers")]     // a source folder: an uploaded .cs would be compiled by the next build
    [InlineData("wwwroot")]         // the web root: an uploaded page would be served live from our origin
    public async Task A_root_inside_the_application_is_refused(string folder)
    {
        _t.Dir("app/Controllers");
        _t.Dir("app/wwwroot");
        var ex = await FailsToStart($"--FileBrowser:RootPath={Path.GetFullPath(Path.Combine(_app, folder))}");
        Assert.Contains("is inside the application folder", ex.Message);
        Assert.Empty(Directory.GetFiles(_app, "*.probe", SearchOption.AllDirectories));   // refused before the write probe
    }

    [Fact]
    public async Task A_root_containing_the_application_is_refused()
        => Assert.Contains("contains the application folder", (await FailsToStart($"--FileBrowser:RootPath={_t.Root}")).Message);

    [Fact]
    public async Task A_link_to_the_application_is_refused()
    {
        _t.Link("alias", _app);
        var ex = await FailsToStart($"--FileBrowser:RootPath={Path.Combine(_t.Root, "alias")}");
        Assert.Contains("is inside the application folder", ex.Message);
    }

    [Fact]
    public async Task A_root_containing_the_running_binaries_is_refused()
    {
        // Under `dotnet run` the binaries are inside the content root; published, they are the content root.
        var binaries = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!;
        var ex = await FailsToStart($"--FileBrowser:RootPath={binaries}");
        Assert.Contains("contains the application folder", ex.Message);
    }

    [Theory]
    [InlineData("Content")]
    [InlineData("SampleContent")]
    [InlineData("SampleContent/nested")]   // anywhere inside a data folder
    public async Task The_data_folders_inside_the_application_are_allowed(string folder)
    {
        _t.File($"app/{folder}/hello.txt", "hi");

        await using var app = Build($"--FileBrowser:RootPath={folder}");   // relative: resolved against the content root
        await app.StartAsync(Ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        var response = await http.GetAsync("api/files/download?path=hello.txt", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("hi", await response.Content.ReadAsStringAsync(Ct));
        Assert.NotEqual(Path.GetFullPath(_app), Path.GetFullPath(Directory.GetCurrentDirectory()));   // not the working directory
    }
}
