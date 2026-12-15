namespace FolderSync.Core;

/// <summary>
/// One FileSystemWatcher per watched root. Events are batched for a second and handed to the engine as absolute paths.
/// Watchers are best effort (they miss events on network shares, buffers overflow, shares go away): the engine's periodic
/// full rescan is the safety net, and <see cref="Refresh"/> re-creates watchers that failed to start or broke.
/// Creating a watcher touches the folder, which blocks for the SMB timeout when a share is offline, so it never happens on
/// the caller's thread or under the hub lock: <see cref="SetRoots"/> and <see cref="Refresh"/> return immediately.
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
        public volatile bool Broken;
        /// <summary>Set (under the hub lock) when the entry is discarded; late watcher callbacks must then do nothing.</summary>
        public bool Disposed;
        public void Dispose() { Disposed = true; Watcher?.Dispose(); Timer?.Dispose(); }
    }

    private readonly SyncEngine engine;
    private readonly Func<string, FileSystemWatcher> create;
    private readonly object gate = new();
    private readonly Dictionary<string, WatchedRoot> wanted = new();
    private readonly Dictionary<string, Entry> entries = new();
    private readonly HashSet<string> starting = new();
    private readonly List<Task> startTasks = new();
    private bool disposed;

    public WatcherHub(SyncEngine engine, Func<string, FileSystemWatcher>? create = null)
    {
        this.engine = engine;
        this.create = create ?? (path => new FileSystemWatcher(path));
    }

    public void SetRoots(IEnumerable<WatchedRoot> roots)
    {
        var toStart = new List<WatchedRoot>();
        lock (gate)
        {
            wanted.Clear();
            foreach (var r in roots) wanted[r.Id] = r;
            foreach (var id in entries.Keys.Where(id => !wanted.ContainsKey(id) || wanted[id].Path != entries[id].Root.Path).ToList())
            {
                entries[id].Dispose();
                entries.Remove(id);
            }
            toStart.AddRange(wanted.Values.Where(r => !entries.ContainsKey(r.Id)));
        }
        StartInBackground(toStart, recovering: false);
    }

    /// <summary>Restarts watchers that never started (share was offline) or reported an error.</summary>
    public void Refresh()
    {
        var toStart = new List<WatchedRoot>();
        lock (gate)
        {
            foreach (var id in entries.Keys.ToList())
            {
                var e = entries[id];
                if (e.Watcher != null && !e.Broken) continue;
                e.Dispose();
                entries.Remove(id);
                toStart.Add(e.Root);
            }
        }
        StartInBackground(toStart, recovering: true);
    }

    /// <summary>Completes when the watcher starts requested so far have finished (for tests).</summary>
    public Task WhenStartsCompleteAsync()
    {
        lock (gate) return Task.WhenAll(startTasks.ToArray());
    }

    private void StartInBackground(List<WatchedRoot> roots, bool recovering)
    {
        foreach (var root in roots)
        {
            lock (gate)
            {
                if (disposed || !starting.Add(root.Id)) continue;
                startTasks.RemoveAll(t => t.IsCompleted);
                startTasks.Add(Task.Run(() => StartOne(root, recovering)));
            }
        }
    }

    private void StartOne(WatchedRoot root, bool recovering)
    {
        Entry entry;
        var keep = false;
        try
        {
            // May block for a long time on an offline share: no lock held. A failure here must not strand the root,
            // so it becomes an entry without a watcher that Refresh will retry.
            try { entry = Build(root); }
            catch (Exception) { entry = new Entry { Root = root }; }
            lock (gate)
            {
                if (!disposed && wanted.TryGetValue(root.Id, out var w) && w.Path == root.Path && !entries.ContainsKey(root.Id))
                {
                    entries[root.Id] = entry;
                    keep = true;
                }
                else
                {
                    entry.Dispose();   // under the lock, so a callback already queued on it sees Disposed
                }
            }
        }
        finally
        {
            lock (gate) starting.Remove(root.Id);
        }
        // A watcher that comes back may have missed events while it was away. A watcher that merely failed to start
        // again must not trigger a full rescan every minute.
        if (keep && recovering && entry.Watcher != null) engine.ScanSoon();
    }

    private Entry Build(WatchedRoot root)
    {
        var entry = new Entry { Root = root };
        FileSystemWatcher? w = null;
        try
        {
            w = create(root.Path);
            w.IncludeSubdirectories = true;
            w.InternalBufferSize = 64 * 1024;
            w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime;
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
            w?.Dispose();
            entry.Watcher = null;
        }
        return entry;
    }

    private void Queue(Entry entry, string path)
    {
        lock (gate)
        {
            // A callback that was waiting for this lock may belong to an entry that was discarded meanwhile.
            if (disposed || entry.Disposed) return;
            entry.Pending.Add(path);
            try
            {
                entry.Timer ??= new Timer(_ => Flush(entry), null, Timeout.Infinite, Timeout.Infinite);
                entry.Timer.Change(Debounce, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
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
            try { await engine.HandleChangesAsync(entry.Root.Id, paths).ConfigureAwait(false); }
            catch (Exception) { engine.ScanSoon(); }
        });
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            foreach (var e in entries.Values) e.Dispose();
            entries.Clear();
        }
    }
}
