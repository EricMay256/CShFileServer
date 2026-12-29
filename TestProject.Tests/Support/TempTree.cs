using System.Diagnostics;

namespace TestProject.Tests.Support;

/// <summary>Disposable temp directory tree with helpers for files, dirs and directory links (junctions on Windows).</summary>
internal sealed class TempTree : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "testproject-tests-" + Guid.NewGuid().ToString("N"));

    public TempTree() => Directory.CreateDirectory(Root);

    public string Dir(string rel) => Directory.CreateDirectory(Path.Combine(Root, rel)).FullName;

    public string File(string rel, string content = "x")
    {
        var path = Path.Combine(Root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    /// <summary>Junction on Windows (no admin needed), symlink elsewhere.</summary>
    public void Link(string rel, string targetAbsolute)
    {
        var link = Path.Combine(Root, rel);
        if (OperatingSystem.IsWindows())
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{targetAbsolute}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            if (!Directory.Exists(link)) throw new InvalidOperationException($"mklink /J failed: {err}");
        }
        else
        {
            Directory.CreateSymbolicLink(link, targetAbsolute);
        }
    }

    // Directory.Delete(recursive) removes junctions WITHOUT following them, but on Windows it was observed to throw
    // UnauthorizedAccessException after removing the link; a retry then succeeds. Hence the loop.
    public void Dispose()
    {
        for (var attempt = 0; attempt < 5 && Directory.Exists(Root); attempt++)
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(50); }
        }
    }
}
