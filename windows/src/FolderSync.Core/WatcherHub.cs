namespace FolderSync.Core;

/// <summary>
/// One FileSystemWatcher per watched root. Events are batched for a second and handed to the engine as absolute paths.
/// Watchers are best effort (they miss events on network shares, buffers overflow, shares go away): the engine's periodic
/// full rescan is the safety net, and <see cref="Refresh"/> re-creates watchers that failed to start or broke.
/// </summary>
public sealed class WatcherHub : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(1);

    private sealed class Entry : IDisposable
    {
        public required WatchedRoot Root { get; init; }
        public FileSystemWatcher? Watcher;
        public readonly HashSet<string> Pending = new(StringComparer.Ordinal);
        public Timer? Timer;
        public bool Broken;
        public void Dispose() { Watcher?.Dispose(); Timer?.Dispose(); }
    }

    private readonly SyncEngine engine;
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new();

    public WatcherHub(SyncEngine engine) => this.engine = engine;

    public void SetRoots(IEnumerable<WatchedRoot> roots)
    {
        lock (gate)
        {
            var wanted = roots.ToDictionary(r => r.Id);
            foreach (var id in entries.Keys.Where(id => !wanted.ContainsKey(id) || wanted[id].Path != entries[id].Root.Path).ToList())
            {
                entries[id].Dispose();
                entries.Remove(id);
            }
            foreach (var root in wanted.Values.Where(r => !entries.ContainsKey(r.Id)))
                entries[root.Id] = Start(root);
        }
    }

    /// <summary>Restarts watchers that never started (share was offline) or reported an error.</summary>
    public void Refresh()
    {
        lock (gate)
        {
            foreach (var id in entries.Keys.ToList())
            {
                var e = entries[id];
                if (e.Watcher != null && !e.Broken) continue;
                e.Dispose();
                entries[id] = Start(e.Root);
            }
        }
    }

    private Entry Start(WatchedRoot root)
    {
        var entry = new Entry { Root = root };
        try
        {
            var w = new FileSystemWatcher(root.Path)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            w.Created += (_, e) => Queue(entry, e.FullPath);
            w.Changed += (_, e) => Queue(entry, e.FullPath);
            w.Deleted += (_, e) => Queue(entry, e.FullPath);
            w.Renamed += (_, e) => { Queue(entry, e.OldFullPath); Queue(entry, e.FullPath); };
            w.Error += (_, _) => { entry.Broken = true; engine.ScanSoon(); };
            w.EnableRaisingEvents = true;
            entry.Watcher = w;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            entry.Watcher = null;
            engine.ScanSoon();
        }
        return entry;
    }

    private void Queue(Entry entry, string path)
    {
        lock (gate)
        {
            entry.Pending.Add(path);
            entry.Timer ??= new Timer(_ => Flush(entry), null, Timeout.Infinite, Timeout.Infinite);
            entry.Timer.Change(Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void Flush(Entry entry)
    {
        string[] paths;
        lock (gate)
        {
            paths = entry.Pending.ToArray();
            entry.Pending.Clear();
        }
        if (paths.Length == 0) return;
        _ = Task.Run(async () =>
        {
            try { await engine.HandleChangesAsync(entry.Root.Id, paths); }
            catch (Exception) { engine.ScanSoon(); }
        });
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var e in entries.Values) e.Dispose();
            entries.Clear();
        }
    }
}
