using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using TestProject.Configuration;
using TestProject.Contracts;

namespace TestProject.FileSystem;

/// <summary>
/// Recursive totals (bytes, files, folders) for every visible folder under the root, kept current incrementally.
/// <list type="bullet">
/// <item>A tree of nodes: each holds its own direct counts and its totals (own + all descendants).</item>
/// <item>Changes the app makes itself arrive as exact deltas (<see cref="FileAdded"/>, <see cref="FolderMoved"/>, …) and
/// update the node and its ancestors at once: O(depth), no disk access.</item>
/// <item>Anything else (the file watcher, startup verification) queues a rescan of one folder's DIRECT entries; the
/// difference is propagated up. A rescan is idempotent, so seeing the same change twice costs nothing.</item>
/// <item>Same visibility as the listing: hidden and system entries aren't counted and links are never followed.</item>
/// </list>
/// One lock guards the tree. Disk reads happen outside it; a scan result is applied only if its folder is still there.
/// </summary>
public sealed class FolderStats(PathGuard guard, FolderStatsOptions options, ILogger<FolderStats> log)
{
    private const FileAttributes NotShown = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;
    private static readonly StringComparer Names = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly object _gate = new();
    private readonly Node _root = NewRoot();
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly HashSet<string> _queued = new(Names);   // de-duplicates bursts (a watcher fires many events per change)
    private int _nodeCount = 1;
    private int _scanning;                                    // rescans taken off the queue and not finished yet
    private readonly Dictionary<string, int> _holds = new(Names);   // folders the app is changing right now
    private bool _unavailable;                                // too many folders: switched off
    private long _version;                                    // bumped on every change; the saver compares it

    public bool Enabled => options.Enabled && !_unavailable;

    /// <summary>Changes since start; the worker saves when this moves.</summary>
    public long Version => Interlocked.Read(ref _version);

    // ---------- reads ----------

    /// <summary>Totals for a folder, or null if it's unknown (not a folder, not discovered yet, or stats are off).</summary>
    public FolderTotals? Get(string virtualPath)
    {
        if (!Enabled) return null;
        lock (_gate)
        {
            var node = Find(virtualPath);
            return node is null ? null : new FolderTotals(node.TotalBytes, node.TotalFiles, node.TotalFolders, node.Unscanned == 0);
        }
    }

    // ---------- exact deltas for changes the app made itself ----------

    /// <summary>
    /// Marks folders the app is about to change. Keep the result until the disk operation AND its exact delta are both
    /// done: while a folder is held, rescans skip it. Otherwise a watcher-triggered rescan could land between the two,
    /// and the change would be counted twice (or a moved folder's node dropped before it could be re-attached).
    /// Holds are counted, so two changes to the same folder can overlap. Null when the totals are off.
    /// </summary>
    public IDisposable? Hold(params string[] folders)
    {
        if (!Enabled) return null;
        lock (_gate)
            foreach (var folder in folders) _holds[folder] = _holds.GetValueOrDefault(folder) + 1;
        return new Held(this, folders);
    }

    private sealed class Held(FolderStats stats, string[] folders) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) stats.Release(folders);
        }
    }

    /// <summary>
    /// Ends one hold on each folder, then queues a rescan of it. Rescans skipped during the hold aren't remembered, so
    /// this one picks up whatever else changed in the meantime. It recounts from disk, so after a correct delta it
    /// changes nothing. If another change still holds the folder, the rescan is skipped again and that hold's release
    /// queues the next one.
    /// </summary>
    private void Release(string[] folders)
    {
        lock (_gate)
            foreach (var folder in folders)
                if (--_holds[folder] == 0) _holds.Remove(folder);
        foreach (var folder in folders) Enqueue(folder);
    }

    public void FileAdded(string folderVirtual, long bytes) => AdjustOwn(folderVirtual, +1, bytes);

    public void FileRemoved(string folderVirtual, long bytes) => AdjustOwn(folderVirtual, -1, -bytes);

    /// <summary>A folder (and everything in it) is gone.</summary>
    public void FolderRemoved(string folderVirtual) => Mutate(() =>
    {
        if (Find(folderVirtual) is { Parent: not null } node) Detach(node);
    });

    /// <summary>A folder was moved or renamed: re-attach the same node under its new parent and name. No rescan.</summary>
    public void FolderMoved(string fromVirtual, string toVirtual) => Mutate(() =>
    {
        var node = Find(fromVirtual);
        var newParent = Find(ParentOf(toVirtual));
        if (node?.Parent is null) return;
        Detach(node);                                                       // also takes its nodes off the count
        if (newParent is null) return;                                      // destination unknown yet: a scan will find it
        node.Name = NameOf(toVirtual);
        _nodeCount += CountNodes(node);
        AttachReplacing(newParent, node);
    });

    /// <summary>
    /// A folder was copied. The copy holds exactly what the stats count (copies skip hidden and system entries and never
    /// follow links), so its totals are the source's: clone the subtree instead of scanning it.
    /// </summary>
    public void FolderCopied(string fromVirtual, string toVirtual) => Mutate(() =>
    {
        var source = Find(fromVirtual);
        var parent = Find(ParentOf(toVirtual));
        if (parent is null) return;
        if (source is null) { Enqueue(ParentOf(toVirtual)); return; }        // source not known yet: count the copy from disk
        var copy = Clone(source, NameOf(toVirtual));
        _nodeCount += CountNodes(copy);
        AttachReplacing(parent, copy);
        if (source.Unscanned > 0) Enqueue(toVirtual);                       // cloned a half-scanned subtree: finish it from disk
    });

    // ---------- rescans for everything else ----------

    /// <summary>Recount a folder's direct entries (e.g. after a watcher event). Unknown folders fall back to the nearest known ancestor.</summary>
    public void Invalidate(string folderVirtual) => Enqueue(folderVirtual);

    /// <summary>Re-verify every folder (startup, or a watcher that lost events).</summary>
    public void InvalidateAll()
    {
        if (!Enabled) return;
        List<string> paths;
        lock (_gate) paths = AllPaths(_root, "").ToList();
        foreach (var path in paths) Enqueue(path);
    }

    /// <summary>Process queued rescans until cancelled. Runs on one background task (see FolderStatsWorker).</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        await foreach (var path in _queue.Reader.ReadAllAsync(ct))
        {
            Take(path);
            try { Scan(path, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.LogDebug("Folder stats: couldn't scan '/{Path}': {Message}", path, e.Message);
            }
            finally
            {
                lock (_gate) _scanning--;
            }
        }
    }

    /// <summary>For tests: run every queued rescan (and the ones they queue) on the calling thread.</summary>
    public void RunUntilIdle()
    {
        while (_queue.Reader.TryRead(out var path))
        {
            Take(path);
            try { Scan(path, CancellationToken.None); }
            finally { lock (_gate) _scanning--; }
        }
    }

    /// <summary>True when nothing is queued or being scanned, and every known folder has been scanned at least once.</summary>
    public bool IsIdle
    {
        get { lock (_gate) return _queued.Count == 0 && _scanning == 0 && _root.Unscanned == 0; }
    }

    private void Take(string path)
    {
        lock (_gate)
        {
            _queued.Remove(path);
            _scanning++;
        }
    }

    private void Enqueue(string path)
    {
        if (!Enabled) return;
        lock (_gate)
        {
            // An unknown folder (e.g. a watcher event deep inside a folder not discovered yet): rescan the nearest known
            // ancestor instead; it will discover the rest.
            while (path.Length > 0 && Find(path) is null) path = ParentOf(path);
            if (!_queued.Add(path)) return;
        }
        _queue.Writer.TryWrite(path);
    }

    private void Scan(string path, CancellationToken ct)
    {
        Node? node;
        lock (_gate)
        {
            if (_holds.ContainsKey(path)) return;                           // the app is changing it; Release rescans it
            node = Find(path);
        }
        if (node is null) return;                                           // gone since it was queued

        var physical = path.Length == 0 ? guard.Root : Path.Join(guard.Root, path.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(physical))
        {
            Mutate(() => { if (Find(path) == node && node.Parent is not null && !_holds.ContainsKey(path)) Detach(node); });
            return;
        }

        // Read the folder's direct entries outside the lock: disk is slow, readers shouldn't wait for it.
        int files = 0;
        long bytes = 0;
        var folders = new List<string>();
        var entries = new FileSystemEnumerable<(string Name, bool IsDirectory, long Length)>(physical,
            (ref FileSystemEntry e) => (e.FileName.ToString(), e.IsDirectory, e.IsDirectory ? 0 : e.Length),
            new EnumerationOptions { AttributesToSkip = NotShown, IgnoreInaccessible = true })
        {
            ShouldIncludePredicate = (ref FileSystemEntry _) => { ct.ThrowIfCancellationRequested(); return true; },
        };
        foreach (var (name, isDirectory, length) in entries)
        {
            if (isDirectory) folders.Add(name);
            else { files++; bytes += length; }
        }

        Mutate(() =>
        {
            // Moved or removed while we read (its new place gets its own scan), or held by a change in progress.
            if (Find(path) != node || _holds.ContainsKey(path)) return;
            Adjust(node, files - node.OwnFiles, 0, bytes - node.OwnBytes, 0);
            node.OwnFiles = files;
            node.OwnBytes = bytes;

            var present = new HashSet<string>(folders, Names);
            foreach (var gone in node.Children.Values.Where(c => !present.Contains(c.Name)).ToList()) Detach(gone);
            foreach (var name in folders.Where(n => !node.Children.ContainsKey(n)))
            {
                if (++_nodeCount > options.MaxFolders) { SwitchOff(); return; }
                var child = new Node(name) { Unscanned = 1 };
                Attach(node, child);
                EnqueueLocked(PathOf(child));
            }
            if (!node.Scanned)
            {
                node.Scanned = true;
                Adjust(node, 0, 0, 0, -1);
            }
        });
    }

    private void EnqueueLocked(string path)
    {
        if (_queued.Add(path)) _queue.Writer.TryWrite(path);
    }

    private void SwitchOff()
    {
        _unavailable = true;
        _root.Children.Clear();
        log.LogWarning("Folder stats switched off: more than {Max} folders (FolderStats:MaxFolders).", options.MaxFolders);
    }

    // ---------- the tree ----------

    private sealed class Node(string name)
    {
        public string Name = name;
        public Node? Parent;
        public readonly Dictionary<string, Node> Children = new(Names);
        public int OwnFiles;
        public long OwnBytes;
        public int TotalFiles;        // own + descendants
        public long TotalBytes;
        public int TotalFolders;      // descendants only
        public int Unscanned;         // this node and descendants not scanned yet; 0 = totals complete
        public bool Scanned;
    }

    private static Node NewRoot() => new("") { Unscanned = 1 };

    private void Mutate(Action change)
    {
        if (!Enabled) return;
        lock (_gate)
        {
            change();
            _version++;
        }
    }

    private void AdjustOwn(string folderVirtual, int files, long bytes) => Mutate(() =>
    {
        if (Find(folderVirtual) is not { } node) return;
        node.OwnFiles += files;
        node.OwnBytes += bytes;
        Adjust(node, files, 0, bytes, 0);
    });

    /// <summary>Adds the given amounts to a node's totals and every ancestor's.</summary>
    private static void Adjust(Node? node, int files, int folders, long bytes, int unscanned)
    {
        for (; node is not null; node = node.Parent)
        {
            node.TotalFiles += files;
            node.TotalFolders += folders;
            node.TotalBytes += bytes;
            node.Unscanned += unscanned;
        }
    }

    private static void Attach(Node parent, Node child)
    {
        child.Parent = parent;
        parent.Children[child.Name] = child;
        Adjust(parent, child.TotalFiles, child.TotalFolders + 1, child.TotalBytes, child.Unscanned);
    }

    /// <summary>Attach, replacing a same-named child (e.g. one a scan discovered a moment before the exact delta arrived).</summary>
    private void AttachReplacing(Node parent, Node child)
    {
        if (parent.Children.TryGetValue(child.Name, out var existing)) Detach(existing);
        Attach(parent, child);
    }

    private void Detach(Node node)
    {
        var parent = node.Parent!;
        parent.Children.Remove(node.Name);
        node.Parent = null;
        Adjust(parent, -node.TotalFiles, -(node.TotalFolders + 1), -node.TotalBytes, -node.Unscanned);
        _nodeCount -= CountNodes(node);
    }

    private Node? Find(string virtualPath)
    {
        var node = _root;
        foreach (var segment in virtualPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (!node.Children.TryGetValue(segment, out node!)) return null;
        return node;
    }

    private static string PathOf(Node node)
    {
        var parts = new Stack<string>();
        for (var n = node; n.Parent is not null; n = n.Parent) parts.Push(n.Name);
        return string.Join('/', parts);
    }

    private static Node Clone(Node source, string name)
    {
        var copy = new Node(name)
        {
            OwnFiles = source.OwnFiles, OwnBytes = source.OwnBytes, Scanned = source.Scanned,
            TotalFiles = source.OwnFiles, TotalBytes = source.OwnBytes, Unscanned = source.Scanned ? 0 : 1,
        };
        foreach (var child in source.Children.Values) Attach(copy, Clone(child, child.Name));
        return copy;
    }

    private static int CountNodes(Node node) => 1 + node.Children.Values.Sum(CountNodes);

    private static IEnumerable<string> AllPaths(Node node, string path)
    {
        yield return path;
        foreach (var child in node.Children.Values)
            foreach (var p in AllPaths(child, path.Length == 0 ? child.Name : $"{path}/{child.Name}")) yield return p;
    }

    private static string ParentOf(string path) => path.LastIndexOf('/') is var i and >= 0 ? path[..i] : "";
    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    // ---------- persistence ----------

    private sealed record Saved(string Name, int Files, long Bytes, List<Saved>? Children);
    private sealed record SavedFile(int Version, string Root, DateTimeOffset SavedUtc, Saved Tree);
    private const int FormatVersion = 1;

    /// <summary>One file per root, so pointing the app at another folder never mixes their numbers.</summary>
    public string StatePath
    {
        get
        {
            var key = OperatingSystem.IsWindows() ? guard.Root.ToUpperInvariant() : guard.Root;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
            return Path.Join(options.StateDirectory, $"folder-stats-{hash}.json");
        }
    }

    /// <summary>Loads saved totals so they're shown at once (then re-verified). Any problem: start empty and scan.</summary>
    public void Load()
    {
        if (!Enabled || !File.Exists(StatePath)) return;
        try
        {
            using var stream = File.OpenRead(StatePath);
            var saved = JsonSerializer.Deserialize<SavedFile>(stream);
            if (saved is null || saved.Version != FormatVersion || !string.Equals(saved.Root, guard.Root, StringComparison.OrdinalIgnoreCase))
                return;
            Mutate(() =>
            {
                foreach (var child in saved.Tree.Children ?? []) Attach(_root, Restore(child));
                _root.OwnFiles = saved.Tree.Files;
                _root.OwnBytes = saved.Tree.Bytes;
                Adjust(_root, saved.Tree.Files, 0, saved.Tree.Bytes, 0);
                _root.Scanned = true;
                Adjust(_root, 0, 0, 0, -1);
                _nodeCount = CountNodes(_root);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            log.LogWarning("Folder stats: ignoring unreadable state file {Path}: {Message}", StatePath, e.Message);
        }
    }

    private static Node Restore(Saved saved)
    {
        var node = new Node(saved.Name) { OwnFiles = saved.Files, OwnBytes = saved.Bytes, Scanned = true, TotalFiles = saved.Files, TotalBytes = saved.Bytes };
        foreach (var child in saved.Children ?? []) Attach(node, Restore(child));
        return node;
    }

    /// <summary>Writes the totals atomically (temp file, then rename), so a crash never leaves half a file.</summary>
    public void Save()
    {
        if (!Enabled) return;
        SavedFile snapshot;
        lock (_gate) snapshot = new SavedFile(FormatVersion, guard.Root, DateTimeOffset.UtcNow, Snapshot(_root));
        Directory.CreateDirectory(options.StateDirectory);
        var temp = StatePath + ".tmp";
        using (var stream = File.Create(temp)) JsonSerializer.Serialize(stream, snapshot);
        File.Move(temp, StatePath, overwrite: true);
    }

    private static Saved Snapshot(Node node)
        => new(node.Name, node.OwnFiles, node.OwnBytes, node.Children.Count == 0 ? null : node.Children.Values.Select(Snapshot).ToList());
}
