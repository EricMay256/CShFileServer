using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TestProject.Configuration;
using TestProject.FileSystem;

namespace TestProject.Hosting;

/// <summary>
/// Keeps <see cref="FolderStats"/> current in the background: loads the saved totals (shown at once), re-verifies every
/// folder, then follows changes made outside the app through a file watcher. Saves a few seconds after the totals
/// change, and on shutdown, but only a fully scanned tree (a half-scanned one would load as "complete").
/// </summary>
public sealed class FolderStatsWorker(FolderStats stats, PathGuard guard, FolderStatsOptions options, ILogger<FolderStatsWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!options.Enabled) return;
        await Task.Yield();                       // return to the host at once: startup must not wait for disk

        stats.Load();
        using var watcher = TryWatch(ct);
        // Saved numbers can't prove themselves: a file edited while the app was down doesn't change its folder's
        // timestamp. So every folder is recounted (direct entries only), in the background.
        stats.InvalidateAll();

        var saving = SaveWhenChangedAsync(ct);
        try
        {
            await stats.RunAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        await saving;
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        TrySave();
    }

    private async Task SaveWhenChangedAsync(CancellationToken ct)
    {
        var saved = -1L;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(options.SaveDelay, ct);
                if (stats.Version != saved && stats.IsIdle)
                {
                    saved = stats.Version;
                    TrySave();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void TrySave()
    {
        if (!stats.Enabled || !stats.IsIdle) return;
        try { stats.Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Folder stats: couldn't save {Path}: {Message}", stats.StatePath, e.Message);
        }
    }

    /// <summary>A watcher on the whole root; every event becomes a rescan of the folder that changed.</summary>
    private FileSystemWatcher? TryWatch(CancellationToken stopping)
    {
        try
        {
            var watcher = new FileSystemWatcher(guard.Root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Created += (_, e) => Changed(e.FullPath);
            watcher.Deleted += (_, e) => Changed(e.FullPath);
            watcher.Changed += (_, e) => Changed(e.FullPath);
            watcher.Renamed += (_, e) => { Changed(e.OldFullPath); Changed(e.FullPath); };
            // Events were lost (buffer overflow): only a full recount can be trusted now.
            watcher.Error += (_, e) =>
            {
                // Shutting down: nothing is left to recount, and the logger may already be disposed. This runs on a
                // background thread, where an exception would end the process.
                if (stopping.IsCancellationRequested) return;
                log.LogWarning("Folder stats: file watcher lost events ({Message}); recounting everything.", e.GetException().Message);
                stats.InvalidateAll();
            };
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception e) when (e is IOException or ArgumentException or PlatformNotSupportedException)
        {
            log.LogWarning("Folder stats: no file watcher ({Message}); totals follow only this app's own changes.", e.Message);
            return null;
        }
    }

    private void Changed(string fullPath)
    {
        var relative = Path.GetRelativePath(guard.Root, fullPath);
        if (relative == ".") { stats.Invalidate(""); return; }
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(relative)) return;
        var virtualPath = relative.Replace(Path.DirectorySeparatorChar, '/');
        var slash = virtualPath.LastIndexOf('/');
        stats.Invalidate(slash < 0 ? "" : virtualPath[..slash]);            // the folder the entry is in
        if (Directory.Exists(fullPath)) stats.Invalidate(virtualPath);       // a folder whose own contents changed
    }
}
