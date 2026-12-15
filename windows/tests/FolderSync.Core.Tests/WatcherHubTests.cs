using System.Diagnostics;

namespace FolderSync.Core.Tests;

public class WatcherHubTests
{
    [Fact]
    public async Task StartingWatchersNeverBlocksTheCaller()
    {
        using var rig = new Rig();
        var engine = rig.Engine(new MockUploader());
        await engine.ScanAllAsync();
        // An offline share makes the FileSystemWatcher constructor block for the SMB timeout.
        using var hub = new WatcherHub(engine, path => { Thread.Sleep(1500); return new FileSystemWatcher(path); });

        var clock = Stopwatch.StartNew();
        hub.SetRoots(new[] { rig.Root });
        hub.SetRoots(new[] { rig.Root });   // while the first start is still blocked
        hub.Refresh();
        Assert.True(clock.ElapsedMilliseconds < 500, $"SetRoots/Refresh took {clock.ElapsedMilliseconds} ms on the calling thread");

        await hub.WhenStartsCompleteAsync();
        Assert.False(engine.IsScanDue(), "a first successful start needs no extra rescan");
    }

    [Fact]
    public async Task AShareThatStaysOfflineDoesNotTriggerARescanEveryRefreshButRecoveryDoes()
    {
        using var rig = new Rig();
        var engine = rig.Engine(new MockUploader());
        await engine.ScanAllAsync();
        Assert.False(engine.IsScanDue());
        var offline = new WatchedRoot("off", "Offline", rig.Data.Full("share-offline"));
        using var hub = new WatcherHub(engine);

        hub.SetRoots(new[] { offline });
        await hub.WhenStartsCompleteAsync();
        for (var i = 0; i < 3; i++) { hub.Refresh(); await hub.WhenStartsCompleteAsync(); }
        Assert.False(engine.IsScanDue(), "failed watcher starts must not force a full rescan");

        Directory.CreateDirectory(offline.Path);   // the share is back
        hub.Refresh();
        await hub.WhenStartsCompleteAsync();
        Assert.True(engine.IsScanDue(), "a recovered watcher may have missed events: rescan once");
    }

    [Fact]
    public async Task EventsReachTheEngine()
    {
        using var rig = new Rig();
        var up = new MockUploader();
        var engine = rig.Engine(up);
        await engine.ScanAllAsync();
        using var hub = new WatcherHub(engine);
        hub.SetRoots(new[] { rig.Root });
        await hub.WhenStartsCompleteAsync();

        rig.Dir.Write("Rossi/new.pdf", "new");
        for (var i = 0; i < 100 && engine.Stats().Indexed == 0; i++) await Task.Delay(100);
        Assert.Equal(1, engine.Stats().Indexed);   // seen through the watcher: no full rescan was due
    }

    /// <summary>A watcher whose events a test can raise by hand, from any thread, even after it was disposed.</summary>
    private sealed class TestWatcher : FileSystemWatcher
    {
        public int DisposedCount;
        public readonly string Dir;
        public TestWatcher(string path) : base(path) { Dir = path; Disposed += (_, _) => Interlocked.Increment(ref DisposedCount); }
        public void RaiseError() => OnError(new ErrorEventArgs(new IOException("internal buffer overflow")));
        public void Raise(string name) => OnCreated(new FileSystemEventArgs(WatcherChangeTypes.Created, Dir, name));

        /// <summary>
        /// The hub's Created handler as it is right now. Dispose() clears a watcher's handlers, so this is how a test plays a
        /// callback that was already running (blocked on the hub lock) when the entry was discarded.
        /// </summary>
        public Action<string> CaptureCreatedHandler()
        {
            var field = typeof(FileSystemWatcher).GetField("_onCreatedHandler", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var handler = (FileSystemEventHandler?)field?.GetValue(this);
            Assert.True(handler != null, "could not capture the Created handler (runtime internals changed?)");
            return name => handler!(this, new FileSystemEventArgs(WatcherChangeTypes.Created, Dir, name));
        }
    }

    [Fact]
    public async Task ALateEventOnADiscardedWatcherDoesNothingInsteadOfCrashing()
    {
        using var rig = new Rig();
        var engine = rig.Engine(new MockUploader());
        var made = new List<TestWatcher>();
        using var hub = new WatcherHub(engine, path => { var w = new TestWatcher(path); lock (made) made.Add(w); return w; });
        hub.SetRoots(new[] { rig.Root });
        await hub.WhenStartsCompleteAsync();
        var watcher = made.Single();

        watcher.Raise("first.pdf");               // creates the debounce timer
        var inFlight = watcher.CaptureCreatedHandler();
        hub.SetRoots(Array.Empty<WatchedRoot>());  // the root is removed: entry and timer are disposed
        var late = Record.Exception(() => inFlight("late.pdf"));        // a callback that was blocked on the hub lock
        Assert.Null(late);
    }

    [Fact]
    public async Task ALateEventOnAReplacedWatcherIsDroppedNotQueuedOnALeakedTimer()
    {
        using var rig = new Rig();
        var engine = rig.Engine(new MockUploader());
        await engine.ScanAllAsync();
        var made = new List<TestWatcher>();
        // The replacement watches an unrelated folder, so only a stale event could make the engine see the new file.
        using var hub = new WatcherHub(engine, path => { lock (made) { var w = new TestWatcher(made.Count == 0 ? path : rig.Data.Path); made.Add(w); return w; } });
        hub.SetRoots(new[] { rig.Root });
        await hub.WhenStartsCompleteAsync();
        var old = made.Single();
        var inFlight = old.CaptureCreatedHandler();   // no event so far: the old entry has no timer yet

        old.RaiseError();                              // buffer overflow: the watcher is replaced
        hub.Refresh();
        await hub.WhenStartsCompleteAsync();
        Assert.Equal(2, made.Count);

        rig.Dir.Write("Rossi/new.pdf", "new");         // nobody scanned: only a stale event could make the engine see it
        inFlight("Rossi/new.pdf");
        await Task.Delay(2500);                        // longer than the 1 s debounce
        Assert.Equal(0, engine.Stats().Indexed);
    }

    [Fact]
    public async Task EventsRacingWithRemovalAndRestartNeverThrow()
    {
        using var rig = new Rig();
        var engine = rig.Engine(new MockUploader());
        var made = new List<TestWatcher>();
        using var hub = new WatcherHub(engine, path => { var w = new TestWatcher(path); lock (made) made.Add(w); return w; });
        var stop = false;
        var raisers = Enumerable.Range(0, 2).Select(t => Task.Run(() =>
        {
            var errors = new List<Exception>();
            for (var i = 0; !Volatile.Read(ref stop); i++)
            {
                TestWatcher[] snapshot;
                lock (made) snapshot = made.ToArray();
                Thread.Yield();
                foreach (var w in snapshot)
                    try { w.Raise($"f{t}-{i}.pdf"); } catch (Exception e) { errors.Add(e); }
            }
            return errors;
        })).ToArray();

        for (var i = 0; i < 25; i++)
        {
            hub.SetRoots(new[] { rig.Root });
            await hub.WhenStartsCompleteAsync();
            hub.SetRoots(Array.Empty<WatchedRoot>());
        }
        Volatile.Write(ref stop, true);
        var all = (await Task.WhenAll(raisers)).SelectMany(e => e).ToList();
        Assert.True(all.Count == 0, "event callbacks threw: " + string.Join("; ", all.Select(e => e.GetType().Name).Distinct()));
    }

    [Fact]
    public async Task AWatcherBuiltForARootThatWasRemovedMeanwhileIsDisposed()
    {
        using var rig = new Rig();
        var engine = rig.Engine(new MockUploader());
        var made = new List<TestWatcher>();
        using var hub = new WatcherHub(engine, path => { Thread.Sleep(300); var w = new TestWatcher(path); lock (made) made.Add(w); return w; });
        hub.SetRoots(new[] { rig.Root });
        hub.SetRoots(Array.Empty<WatchedRoot>());   // removed while the watcher is still being built
        await hub.WhenStartsCompleteAsync();
        Assert.Equal(1, made.Single().DisposedCount);
    }

    [Fact]
    public async Task AnUnexpectedExceptionWhileBuildingDoesNotStrandTheRoot()
    {
        using var rig = new Rig();
        var engine = rig.Engine(new MockUploader());
        var calls = 0;
        using var hub = new WatcherHub(engine, path => Interlocked.Increment(ref calls) == 1 ? throw new InvalidOperationException("boom") : new FileSystemWatcher(path));
        hub.SetRoots(new[] { rig.Root });
        await hub.WhenStartsCompleteAsync();

        hub.Refresh();                              // retried: the id is not stuck in "starting"
        await hub.WhenStartsCompleteAsync();
        Assert.Equal(2, calls);
        hub.Refresh();                              // and now it has a working watcher: nothing more to do
        await hub.WhenStartsCompleteAsync();
        Assert.Equal(2, calls);
    }
}
