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
}
