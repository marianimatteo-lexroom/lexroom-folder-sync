namespace FolderSync.Core;

public sealed class SyncConfig
{
    /// <summary>The periodic full rescan is a fixed 5 minutes (not a user setting). It is the safety net for
    /// FileSystemWatcher, which drops events on network shares.</summary>
    public static readonly TimeSpan RescanInterval = TimeSpan.FromMinutes(5);

    /// <summary>A file must keep the same size and mtime for this long before it is hashed.</summary>
    public TimeSpan StabilityWindow { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>Overridable only by tests and the CLI; the tray app always uses <see cref="RescanInterval"/>.</summary>
    public TimeSpan Rescan { get; set; } = RescanInterval;
    /// <summary>Parallel hash/upload workers (clamped to 1..3).</summary>
    public int Concurrency { get; set; } = 3;
    public long MaxFileSize { get; set; } = 500L * 1024 * 1024;
    public TimeSpan Tick { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>After this many failed attempts a file stays in "error" until Rescan now or until it changes.</summary>
    public int MaxAttempts { get; set; } = 10;
    /// <summary>Delay between retries of failed files, the only retry layer (30s, 60s, 120s ... up to 1h).</summary>
    public RetryPolicy Cooldown { get; set; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
}

/// <summary>
/// Scans, tracks stability, hashes and uploads. Durable state lives in the <see cref="StateStore"/>; the in-memory
/// <c>seen</c> map only tracks how long a file has been unchanged. All in-memory state and store writes that depend on it
/// happen under one lock that is never held across an await.
/// </summary>
public sealed class SyncEngine
{
    private readonly record struct Observation(long Size, long MtimeTicks, DateTimeOffset FirstSeen);

    private readonly SyncConfig config;
    private readonly StateStore store;
    private readonly IUploader uploader;
    private readonly IFileSystem fs;
    private readonly IClock clock;
    private readonly Action<string> log;
    private readonly FileFilter filter = new();

    private readonly object gate = new();
    private Dictionary<string, WatchedRoot> roots = new();
    private readonly Dictionary<string, Observation> seen = new();
    private readonly HashSet<string> unreachable = new();
    private bool paused, busy, scanning;
    private string? globalError;
    private DateTimeOffset nextScan = DateTimeOffset.MinValue;
    private int generation;
    private AbortFlag batchAbort = new();
    private CancellationTokenSource? loopCts;
    private Task? loopTask;
    private Action? onUpdate;

    public SyncEngine(SyncConfig config, StateStore store, IUploader uploader, IFileSystem fs, IClock clock, Action<string>? log = null)
    {
        this.config = config;
        this.store = store;
        this.uploader = uploader;
        this.fs = fs;
        this.clock = clock;
        this.log = log ?? (_ => { });
    }

    // Control

    public void SetRoots(IEnumerable<WatchedRoot> newRoots)
    {
        lock (gate)
        {
            var updated = newRoots.ToDictionary(r => r.Id);
            var changed = updated.Count != roots.Count || updated.Any(kv => !roots.TryGetValue(kv.Key, out var old) || old.Path != kv.Value.Path);
            roots = updated;
            if (changed) nextScan = DateTimeOffset.MinValue;
        }
    }

    /// <summary>Stops the running batch, then forgets the root (database only, never the disk).</summary>
    public void RemoveRoot(string id)
    {
        lock (gate)
        {
            roots.Remove(id);
            StopBatch();
            unreachable.Remove(id);
            foreach (var k in seen.Keys.Where(k => k.StartsWith(id + "\0", StringComparison.Ordinal)).ToList()) seen.Remove(k);
            store.DeleteRoot(id);
        }
        Notify();
    }

    /// <summary>Tells the running batch not to start further files; later batches get a fresh flag.</summary>
    private void StopBatch()
    {
        batchAbort.Set();
        batchAbort = new AbortFlag();
    }

    public bool IsScanDue() { lock (gate) return clock.UtcNow >= nextScan; }
    public void SetOnUpdate(Action? handler) { lock (gate) onUpdate = handler; }
    public void Pause() { lock (gate) { paused = true; StopBatch(); } Notify(); }
    public void Resume() { lock (gate) paused = false; Notify(); }

    /// <summary>Makes the next loop iteration do a full scan (used when a watcher overflows or restarts).</summary>
    public void ScanSoon() { lock (gate) nextScan = DateTimeOffset.MinValue; }

    public void Start()
    {
        lock (gate)
        {
            if (loopTask != null) return;
            loopCts = new CancellationTokenSource();
            var token = loopCts.Token;
            loopTask = Task.Run(() => LoopAsync(token));
        }
    }

    public async Task StopAsync()
    {
        Task? task;
        lock (gate) { loopCts?.Cancel(); task = loopTask; loopTask = null; }
        if (task != null) { try { await task.ConfigureAwait(false); } catch (OperationCanceledException) { } }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                bool run;
                lock (gate) run = !paused;
                if (run)
                {
                    if (IsScanDue()) await ScanAllAsync().ConfigureAwait(false);
                    await ProcessAsync(ct).ConfigureAwait(false);
                }
                await clock.Delay(config.Tick, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { log("sync loop error: " + e.Message); try { await clock.Delay(config.Tick, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; } }
        }
    }

    /// <summary>Endpoint or token changed: forget what was uploaded (everything is sent again) and lift a token block.
    /// The generation counter makes results of uploads still in flight (old server, old token) be dropped.</summary>
    public void CredentialsChanged()
    {
        lock (gate)
        {
            generation++;
            StopBatch();
            store.ResetUploaded();
            globalError = null;
        }
        Notify();
    }

    /// <summary>"Rescan now": retry failed files (including permanent errors), lift a token block, walk every root again.</summary>
    public async Task RescanNowAsync(CancellationToken ct = default)
    {
        lock (gate) { store.ResetErrors(); globalError = null; }
        await ScanAllAsync().ConfigureAwait(false);
        await ProcessAsync(ct).ConfigureAwait(false);
    }

    public SyncStats Stats()
    {
        lock (gate)
        {
            var s = new SyncStats();
            var c = store.Counts();
            (s.Indexed, s.Pending, s.Uploaded, s.Errored) = c;
            if (double.TryParse(store.Meta("last_sync"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var epoch))
                s.LastSync = DateTimeOffset.FromUnixTimeMilliseconds((long)(epoch * 1000));
            s.Paused = paused;
            s.GlobalError = globalError;
            s.UnreachableRoots = unreachable.Select(id => roots.TryGetValue(id, out var r) ? r.Name : null).OfType<string>().OrderBy(n => n).ToList();
            return s;
        }
    }

    /// <summary>Scans, then processes until nothing is runnable. Used by the CLI and tests.
    /// With <paramref name="waitForRetries"/>, files in their retry cooldown count as unsettled.</summary>
    public async Task<SyncStats> RunUntilSettledAsync(TimeSpan? timeout = null, bool waitForRetries = false, CancellationToken ct = default)
    {
        var deadline = clock.UtcNow + (timeout ?? TimeSpan.FromSeconds(120));
        await ScanAllAsync().ConfigureAwait(false);
        while (clock.UtcNow < deadline)
        {
            await ProcessAsync(ct).ConfigureAwait(false);
            var t = Epoch();
            var hashing = store.FilesNeedingHash(t, config.MaxAttempts).Count;
            var uploading = store.FilesReadyToUpload(t, config.MaxAttempts).Count;
            var waiting = waitForRetries ? store.AwaitingRetryCount(config.MaxAttempts) : 0;
            string? blocked;
            lock (gate) blocked = globalError;
            if ((hashing == 0 && uploading == 0 && waiting == 0) || blocked != null) break;
            await clock.Delay(TimeSpan.FromSeconds(Math.Min(0.5, config.Tick.TotalSeconds)), ct).ConfigureAwait(false);
        }
        return Stats();
    }

    // Scanning

    public async Task ScanAllAsync()
    {
        List<WatchedRoot> snapshot;
        lock (gate)
        {
            if (scanning) return;
            scanning = true;
            snapshot = roots.Values.ToList();
            // Scheduled when the scan starts, so a ScanSoon() requested while it runs is not overwritten.
            nextScan = clock.UtcNow + config.Rescan;
        }
        try
        {
            var anyReachable = false;
            foreach (var root in snapshot)
            {
                var result = await Task.Run(() => Scanner.Scan(fs, root.Path, "", filter)).ConfigureAwait(false);
                anyReachable |= Apply(result, root, "");
            }
            lock (gate)
            {
                if (anyReachable) store.SetMeta("last_sync", Epoch().ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        finally
        {
            lock (gate) scanning = false;
        }
        Notify();
    }

    /// <summary>Handles watcher events: absolute paths that changed (new, changed, renamed or deleted).</summary>
    public async Task HandleChangesAsync(string rootId, IEnumerable<string> paths)
    {
        WatchedRoot? root;
        lock (gate) roots.TryGetValue(rootId, out root);
        if (root == null) return;
        // If the whole root is away (share offline) a missing path means nothing: the periodic rescan sorts it out.
        if (fs.GetMeta(root.Path) is not { Kind: FileKind.Directory }) return;

        foreach (var abs in paths)
        {
            var rel = PathUtil.RelativeTo(root.Path, abs);
            if (rel == null) continue;
            var parts = rel.Split('/');
            if (parts[..^1].Any(p => !filter.ShouldDescend(p))) continue;
            var full = PathUtil.Join(root.Path, rel);
            var meta = fs.GetMeta(full);
            switch (meta?.Kind)
            {
                case FileKind.Directory:
                    if (filter.ShouldDescend(parts[^1]))
                    {
                        var result = await Task.Run(() => Scanner.Scan(fs, root.Path, rel, filter)).ConfigureAwait(false);
                        Apply(result, root, rel);
                    }
                    break;
                case FileKind.File:
                    if (filter.ShouldIncludeRelativePath(rel))
                        lock (gate) Observe(root, rel, meta.Value.Size, meta.Value.MtimeTicks);
                    break;
                case null:
                    // A null stat is only a deletion while the root itself is still there.
                    if (!RootIsUp(root)) continue;
                    lock (gate) foreach (var known in store.RelPaths(root.Id, rel)) Forget(root.Id, known);
                    break;
            }
        }
        Notify();
    }

    /// <summary>Returns false when the root could not be listed (nothing is pruned in that case).</summary>
    private bool Apply(ScanResult result, WatchedRoot root, string subpath)
    {
        lock (gate)
        {
            if (!roots.ContainsKey(root.Id)) return false;
            if (!result.Reachable)
            {
                if (unreachable.Add(root.Id)) log("folder unavailable: " + root.Name);
                return false;
            }
            unreachable.Remove(root.Id);
            var found = result.Files.Select(f => f.RelPath).ToHashSet(StringComparer.Ordinal);
            store.Transaction(() =>
            {
                foreach (var f in result.Files) Observe(root, f.RelPath, f.Size, f.MtimeTicks);
                foreach (var rel in store.RelPaths(root.Id, subpath))
                {
                    if (found.Contains(rel)) continue;
                    // A folder that failed to list, or an entry that could not be stat-ed, says nothing about its files.
                    if (result.UnreadableFolders.Any(u => rel.StartsWith(u + "/", StringComparison.Ordinal))) continue;
                    if (result.Unstatable.Any(u => rel == u || rel.StartsWith(u + "/", StringComparison.Ordinal))) continue;
                    Forget(root.Id, rel);
                }
            });
            return true;
        }
    }

    private void Observe(WatchedRoot root, string rel, long size, long mtimeTicks)
    {
        lock (gate)
        {
            if (!roots.ContainsKey(root.Id)) return;
            var rec = store.File(root.Id, rel);
            if (rec != null && rec.Size == size && rec.MtimeTicks == mtimeTicks) return;
            store.UpsertObserved(root.Id, rel, size, mtimeTicks, Epoch());
            seen[Key(root.Id, rel)] = new Observation(size, mtimeTicks, clock.UtcNow);
        }
    }

    private void Forget(string root, string rel)
    {
        lock (gate)
        {
            store.Delete(root, rel);
            seen.Remove(Key(root, rel));
        }
    }

    // Processing (stability, hashing, upload)

    public async Task ProcessAsync(CancellationToken ct = default)
    {
        AbortFlag abort;
        lock (gate)
        {
            if (paused || busy) return;
            busy = true;
            abort = batchAbort;
        }
        try
        {
            await HashStableFilesAsync(abort).ConfigureAwait(false);
            await UploadPendingAsync(abort, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                busy = false;
                // A rejected token aborted this batch's flag; later batches start clean.
                if (ReferenceEquals(batchAbort, abort) && abort.IsSet) batchAbort = new AbortFlag();
            }
        }
        Notify();
    }

    private int Limit => Math.Min(3, Math.Max(1, config.Concurrency));

    private abstract record Hashed;
    private sealed record HashOk(FileRecord Rec, string Hash) : Hashed;
    private sealed record HashChanged(FileRecord Rec) : Hashed;
    private sealed record HashFailed(FileRecord Rec, string Message) : Hashed;
    private sealed record HashSkipped : Hashed;

    private async Task HashStableFilesAsync(AbortFlag abort)
    {
        // Stat the candidates outside the lock: on a slow share this can take a while and must not block the UI.
        IReadOnlyList<FileRecord> candidates;
        Dictionary<string, WatchedRoot> rootsSnapshot;
        lock (gate)
        {
            rootsSnapshot = new Dictionary<string, WatchedRoot>(roots);
            candidates = store.FilesNeedingHash(Epoch(), config.MaxAttempts);
        }
        var rootsDown = new HashSet<string>();
        var statted = new List<(FileRecord Rec, WatchedRoot Root, string Abs, FileMeta? Meta, bool RootUp)>();
        foreach (var rec in candidates)
        {
            if (!rootsSnapshot.TryGetValue(rec.RootId, out var root)) continue;
            var abs = PathUtil.Join(root.Path, rec.RelPath);
            var meta = fs.GetMeta(abs);
            // Only "down" is remembered: an "up" answer goes stale if the share drops partway through a big batch.
            var up = true;
            if (meta == null)
            {
                up = !rootsDown.Contains(root.Id) && RootIsUp(root);
                if (!up) rootsDown.Add(root.Id);
            }
            statted.Add((rec, root, abs, meta, up));
        }

        var ready = new List<(FileRecord Rec, string Abs)>();
        lock (gate)
        {
            var t = clock.UtcNow;
            foreach (var (rec, root, abs, meta, rootUp) in statted)
            {
                if (!roots.ContainsKey(rec.RootId)) continue;
                if (meta is not { Kind: FileKind.File } m)
                {
                    if (rootUp) Forget(rec.RootId, rec.RelPath);   // an unreachable root says nothing about its files
                    continue;
                }
                if (m.Size != rec.Size || m.MtimeTicks != rec.MtimeTicks) { Observe(root, rec.RelPath, m.Size, m.MtimeTicks); continue; }
                var k = Key(rec.RootId, rec.RelPath);
                if (!seen.TryGetValue(k, out var obs) || obs.Size != m.Size || obs.MtimeTicks != m.MtimeTicks)
                {
                    seen[k] = new Observation(m.Size, m.MtimeTicks, t);
                    continue;
                }
                if (t - obs.FirstSeen < config.StabilityWindow) continue;
                if (m.Size > config.MaxFileSize)
                {
                    store.MarkFileError(rec.RootId, rec.RelPath, $"File larger than {config.MaxFileSize / 1_048_576} MB limit",
                        config.MaxAttempts, 0, Epoch());
                    continue;
                }
                ready.Add((rec, abs));
            }
        }

        await BoundedRun<(FileRecord Rec, string Abs), Hashed>(ready, Limit, item =>
        {
            if (abort.IsSet) return new HashSkipped();
            var (rec, abs) = item;
            try
            {
                var hash = Sha256Hasher.HexOfFile(fs, abs);
                // The file must be unchanged after hashing, otherwise the hash is stale.
                if (fs.GetMeta(abs) is not { } after || after.Size != rec.Size || after.MtimeTicks != rec.MtimeTicks) return new HashChanged(rec);
                return new HashOk(rec, hash);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return new HashFailed(rec, "Cannot read file: " + e.Message);
            }
        }, outcome =>
        {
            lock (gate)
            {
                var t = Epoch();
                switch (outcome)
                {
                    case HashOk ok: store.SetHash(ok.Rec.RootId, ok.Rec.RelPath, ok.Hash, ok.Rec.Size, ok.Rec.MtimeTicks, t); break;
                    case HashChanged ch: seen.Remove(Key(ch.Rec.RootId, ch.Rec.RelPath)); break;
                    case HashFailed f:
                        var attempts = f.Rec.Attempts + 1;
                        log($"cannot read {f.Rec.RelPath}: {f.Message}");
                        store.MarkFileError(f.Rec.RootId, f.Rec.RelPath, f.Message, attempts, t + config.Cooldown.Delay(attempts).TotalSeconds, t);
                        break;
                }
            }
        });
    }

    private abstract record UploadResult;
    private sealed record Done(FileRecord Rec, UploadOutcome Outcome) : UploadResult;
    private sealed record Failed(FileRecord Rec, UploadException Error) : UploadResult;
    private sealed record Changed(FileRecord Rec) : UploadResult;
    private sealed record Missing(FileRecord Rec) : UploadResult;
    private sealed record Skipped : UploadResult;

    /// <summary>Every path is uploaded with its own metadata; only an unchanged path (same hash, size, mtime) is skipped.
    /// The server dedupes the bytes.</summary>
    private async Task UploadPendingAsync(AbortFlag abort, CancellationToken ct)
    {
        IReadOnlyList<FileRecord> ready;
        Dictionary<string, WatchedRoot> rootsSnapshot;
        int batchGeneration;
        lock (gate)
        {
            if (globalError != null) return;
            batchGeneration = generation;
            rootsSnapshot = new Dictionary<string, WatchedRoot>(roots);
            ready = store.FilesReadyToUpload(Epoch(), config.MaxAttempts);
        }

        await BoundedRunAsync<FileRecord, UploadResult>(ready, Limit, async rec =>
        {
            if (abort.IsSet || !rootsSnapshot.TryGetValue(rec.RootId, out var root) || rec.Hash == null) return new Skipped();
            var abs = PathUtil.Join(root.Path, rec.RelPath);
            var current = fs.GetMeta(abs);
            if (current is not { Kind: FileKind.File } meta)
                return current == null && !RootIsUp(root) ? new Skipped() : new Missing(rec);
            if (meta.Size != rec.Size || meta.MtimeTicks != rec.MtimeTicks) return new Changed(rec);
            var request = new UploadRequest(abs, root.Name, rec.RelPath, RelativePaths.ClientOrMatter(rec.RelPath),
                rec.Hash, rec.Size, rec.MtimeTicks, rec.RelPath[(rec.RelPath.LastIndexOf('/') + 1)..]);
            try
            {
                return new Done(rec, await uploader.UploadAsync(request, ct).ConfigureAwait(false));
            }
            catch (UploadException e)
            {
                // A rejected token or missing configuration stops the rest of this batch too.
                if (e.Kind is UploadErrorKind.Unauthorized or UploadErrorKind.NotConfigured) abort.Set();
                return new Failed(rec, e);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new Skipped();
            }
            catch (Exception e)
            {
                return new Failed(rec, new UploadException(UploadErrorKind.Transient, e.Message, e));
            }
        }, result =>
        {
            lock (gate)
            {
                // Results from before a credentials change belong to the old server or token.
                if (batchGeneration != generation) return;
                var t = Epoch();
                switch (result)
                {
                    case Done d when d.Rec.Hash != null:
                        store.MarkFileUploaded(d.Rec.RootId, d.Rec.RelPath, d.Rec.Hash, t);
                        store.SetMeta("last_sync", t.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                        log($"uploaded {d.Rec.Hash[..12]} {d.Rec.RelPath} ({d.Outcome.ToString().ToLowerInvariant()})");
                        break;
                    case Failed f when f.Rec.Hash != null:
                        var hash = f.Rec.Hash;
                        switch (f.Error.Kind)
                        {
                            case UploadErrorKind.Unauthorized or UploadErrorKind.NotConfigured:
                                if (globalError == null) log("uploads blocked: " + f.Error.Message);
                                globalError = f.Error.Message;
                                break;
                            case UploadErrorKind.Permanent:
                                store.MarkUploadError(f.Rec.RootId, f.Rec.RelPath, hash, f.Error.Message, config.MaxAttempts, 0, t);
                                log($"rejected {f.Rec.RelPath}: {f.Error.Message}");
                                break;
                            default:
                                var attempts = f.Rec.Attempts + 1;
                                store.MarkUploadError(f.Rec.RootId, f.Rec.RelPath, hash, f.Error.Message, attempts, t + config.Cooldown.Delay(attempts).TotalSeconds, t);
                                log($"will retry {f.Rec.RelPath}: {f.Error.Message}");
                                break;
                        }
                        break;
                    case Changed c:
                        if (roots.TryGetValue(c.Rec.RootId, out var root) && fs.GetMeta(PathUtil.Join(root.Path, c.Rec.RelPath)) is { } meta)
                        {
                            seen.Remove(Key(c.Rec.RootId, c.Rec.RelPath));
                            Observe(root, c.Rec.RelPath, meta.Size, meta.MtimeTicks);
                        }
                        break;
                    case Missing m:
                        Forget(m.Rec.RootId, m.Rec.RelPath);
                        break;
                }
            }
        });
    }

    private bool RootIsUp(WatchedRoot root) => fs.GetMeta(root.Path) is { Kind: FileKind.Directory };

    private static string Key(string root, string rel) => root + "\0" + rel;
    private double Epoch() => clock.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    private void Notify() { Action? handler; lock (gate) handler = onUpdate; handler?.Invoke(); }

    /// <summary>Runs blocking work on the thread pool with at most <paramref name="limit"/> in flight; <paramref name="handle"/> runs serially.</summary>
    private static Task BoundedRun<I, O>(IReadOnlyList<I> items, int limit, Func<I, O> work, Action<O> handle) =>
        BoundedRunAsync(items, limit, item => Task.Run(() => work(item)), handle);

    private static async Task BoundedRunAsync<I, O>(IReadOnlyList<I> items, int limit, Func<I, Task<O>> work, Action<O> handle)
    {
        var running = new List<Task<O>>();
        var next = 0;
        while (next < items.Count && running.Count < limit) { var item = items[next++]; running.Add(Task.Run(() => work(item))); }
        while (running.Count > 0)
        {
            var done = await Task.WhenAny(running).ConfigureAwait(false);
            running.Remove(done);
            handle(await done.ConfigureAwait(false));
            if (next < items.Count) { var item = items[next++]; running.Add(Task.Run(() => work(item))); }
        }
    }
}

internal sealed class AbortFlag
{
    private volatile bool value;
    public bool IsSet => value;
    public void Set() => value = true;
}
