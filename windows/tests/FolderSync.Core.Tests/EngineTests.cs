namespace FolderSync.Core.Tests;

public class EngineTests
{
    [Fact]
    public async Task FullScanUploadsOnlySupportedFilesWithMetadata()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi vs Bianchi/atto.pdf", "atto");
        rig.Dir.Write("Rossi vs Bianchi/Atti/sub/memoria.docx", "memoria");
        rig.Dir.Write("Verdi/mail.eml", "mail");
        rig.Dir.Write("loose.pdf", "loose");
        foreach (var junk in new[] { "Verdi/.DS_Store", "Verdi/~$mail.docx", "Verdi/draft.tmp", "Verdi/notes.txt", ".hidden/secret.pdf", "$RECYCLE.BIN/x.pdf", "Verdi/Thumbs.db" })
            rig.Dir.Write(junk, "x");
        var up = new MockUploader();
        var stats = await rig.Engine(up).RunUntilSettledAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new[] { "Rossi vs Bianchi/Atti/sub/memoria.docx", "Rossi vs Bianchi/atto.pdf", "Verdi/mail.eml", "loose.pdf" }, up.Names);
        Assert.Equal((4, 4, 0), (stats.Indexed, stats.Uploaded, stats.Errored));
        var memoria = up.Uploaded.Single(u => u.Filename == "memoria.docx");
        Assert.Equal("Rossi vs Bianchi", memoria.ClientOrMatter);
        Assert.Equal("Clienti", memoria.RootName);
        Assert.Equal(Sha256Hasher.Hex("memoria"u8.ToArray()), memoria.Sha256);
        Assert.Equal(7, memoria.Size);
        Assert.Null(up.Uploaded.Single(u => u.Filename == "loose.pdf").ClientOrMatter);
    }

    [Fact]
    public async Task UnchangedPathIsNotResentButRenameMoveAndCopyAreSentWithTheirOwnPath()
    {
        using var rig = new Rig();
        var original = rig.Dir.Write("Rossi/a.pdf", "same-content");
        var up = new MockUploader();
        var engine = rig.Engine(up);
        await engine.RunUntilSettledAsync();
        Assert.Equal(1, up.Calls);

        await engine.RunUntilSettledAsync();
        Assert.Equal(1, up.Calls);   // unchanged path: nothing sent

        File.Copy(original, rig.Dir.Full("Verdi.pdf"));                                   // copy at another path
        Directory.CreateDirectory(rig.Dir.Full("Verdi"));
        File.Move(original, rig.Dir.Full("Verdi/renamed.pdf"));                           // rename + move
        await engine.RunUntilSettledAsync();
        Assert.Equal(new[] { "Rossi/a.pdf", "Verdi.pdf", "Verdi/renamed.pdf" }, up.Names);
        Assert.Single(up.Uploaded.Select(u => u.Sha256).Distinct());   // same bytes: the server dedupes, the client sends each path
        Assert.Equal(2, (await Task.FromResult(engine.Stats())).Indexed);
    }

    [Fact]
    public async Task ModifiedFileIsUploadedAgain()
    {
        using var rig = new Rig();
        var path = rig.Dir.Write("Rossi/a.pdf", "v1");
        var up = new MockUploader();
        var engine = rig.Engine(up);
        await engine.RunUntilSettledAsync();
        File.WriteAllText(path, "version two");
        await engine.RunUntilSettledAsync();
        Assert.Equal(2, up.Calls);
        Assert.NotEqual(up.Uploaded.First().Sha256, up.Uploaded.Last().Sha256);
    }

    [Fact]
    public async Task WaitsForStabilityBeforeUploading()
    {
        using var rig = new Rig();
        rig.Config.StabilityWindow = TimeSpan.FromSeconds(5);
        var path = rig.Dir.Write("Rossi/copying.pdf", "part");
        var up = new MockUploader();
        var engine = rig.Engine(up);
        await engine.ScanAllAsync();
        await engine.ProcessAsync();
        Assert.Equal(0, up.Calls);

        rig.Clock.Advance(TimeSpan.FromSeconds(4));
        File.WriteAllText(path, "partial copy still growing");   // changes: the window restarts
        await engine.ProcessAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(4));
        await engine.ProcessAsync();
        Assert.Equal(0, up.Calls);

        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await engine.ProcessAsync();
        Assert.Equal(1, up.Calls);
        Assert.Equal(26, up.Uploaded.Single().Size);
    }

    [Fact]
    public async Task TransientFailuresBackOffThenSucceed()
    {
        using var rig = new Rig();
        rig.Config.Cooldown = new RetryPolicy(TimeSpan.FromSeconds(30), TimeSpan.FromHours(1));
        rig.Dir.Write("Rossi/a.pdf", "a");
        var up = new MockUploader { FailFirst = 2 };
        var engine = rig.Engine(up);
        await engine.ScanAllAsync();
        await engine.ProcessAsync();
        Assert.Equal(1, up.Calls);
        var rec = rig.Store.File("r1", "Rossi/a.pdf")!;
        Assert.Equal((FileStatus.Error, 1), (rec.Status, rec.Attempts));

        await engine.ProcessAsync();                       // still cooling down
        Assert.Equal(1, up.Calls);
        rig.Clock.Advance(TimeSpan.FromSeconds(31));
        await engine.ProcessAsync();
        Assert.Equal(2, up.Calls);
        Assert.Equal(2, rig.Store.File("r1", "Rossi/a.pdf")!.Attempts);

        rig.Clock.Advance(TimeSpan.FromSeconds(59));       // second delay is 60s
        await engine.ProcessAsync();
        Assert.Equal(2, up.Calls);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await engine.ProcessAsync();
        Assert.Equal(FileStatus.Uploaded, rig.Store.File("r1", "Rossi/a.pdf")!.Status);
    }

    [Fact]
    public async Task ExhaustedRetriesStayInErrorUntilRescanNow()
    {
        using var rig = new Rig();
        rig.Config.MaxAttempts = 3;
        rig.Dir.Write("Rossi/a.pdf", "a");
        var up = new MockUploader { Always = new UploadException(UploadErrorKind.Transient, "HTTP 503") };
        var engine = rig.Engine(up);
        var stats = await engine.RunUntilSettledAsync(waitForRetries: true);
        Assert.Equal(1, stats.Errored);
        Assert.Equal(3, up.Calls);
        Assert.Equal(3, rig.Store.File("r1", "Rossi/a.pdf")!.Attempts);

        up.Always = null;
        await engine.RescanNowAsync();
        Assert.Equal(1, engine.Stats().Uploaded);
    }

    [Fact]
    public async Task PermanentRejectionIsNotRetriedUntilRescanNow()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi/a.pdf", "a");
        var up = new MockUploader { Always = new UploadException(UploadErrorKind.Permanent, "HTTP 422") };
        var engine = rig.Engine(up);
        await engine.RunUntilSettledAsync(waitForRetries: true);
        var calls = up.Calls;
        for (var i = 0; i < 3; i++) await engine.ProcessAsync();
        Assert.Equal(calls, up.Calls);
        up.Always = null;
        await engine.RescanNowAsync();
        Assert.Equal(1, engine.Stats().Uploaded);
    }

    [Fact]
    public async Task DiskFullOrIoErrorsWhileStagingAreTransientNotCrashes()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi/a.pdf", "a");
        var accept = new StubHandler(201, """{"status":"created","id":"x"}""");
        var uploader = new HttpUploader(() => "http://localhost:9", () => "placeholder-token", rig.Fs, accept);
        rig.Fs.StagingOverride = () => new ThrowingStream();
        var engine = rig.Engine(uploader);

        await engine.ScanAllAsync();
        await engine.ProcessAsync();   // must not throw
        var rec = rig.Store.File("r1", "Rossi/a.pdf")!;
        Assert.Equal((FileStatus.Error, 1), (rec.Status, rec.Attempts));
        Assert.Contains("disk", rec.LastError!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(accept.Requests);
        Assert.Null(engine.Stats().GlobalError);

        rig.Fs.StagingOverride = () => null;   // space freed
        await engine.ProcessAsync();
        Assert.Equal(FileStatus.Uploaded, rig.Store.File("r1", "Rossi/a.pdf")!.Status);
    }

    [Fact]
    public async Task AnUnexpectedUploaderExceptionIsTreatedAsTransient()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi/a.pdf", "a");
        var up = new MockUploader { AlwaysRaw = new IOException("The network path was not found.") };
        var engine = rig.Engine(up);
        await engine.ScanAllAsync();
        await engine.ProcessAsync();
        Assert.Equal((FileStatus.Error, 1), (rig.Store.File("r1", "Rossi/a.pdf")!.Status, rig.Store.File("r1", "Rossi/a.pdf")!.Attempts));
    }

    [Fact]
    public async Task DeletedFilesLeaveStateButAnUnreachableRootDoesNot()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi/a.pdf", "a");
        var b = rig.Dir.Write("Rossi/b.pdf", "b");
        var engine = rig.Engine(new MockUploader());
        await engine.RunUntilSettledAsync();
        Assert.Equal(2, engine.Stats().Indexed);

        File.Delete(b);
        await engine.ScanAllAsync();
        Assert.Equal(1, engine.Stats().Indexed);

        Directory.Delete(rig.Dir.Path, true);   // share unmounted
        await engine.ScanAllAsync();
        var stats = engine.Stats();
        Assert.Equal(1, stats.Indexed);
        Assert.Equal(new[] { "Clienti" }, stats.UnreachableRoots);
        Directory.CreateDirectory(rig.Dir.Path);
    }

    [Fact]
    public async Task HandleChangesPicksUpNewFilesFoldersAndDeletions()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi/a.pdf", "a");
        var up = new MockUploader();
        var engine = rig.Engine(up);
        await engine.RunUntilSettledAsync();

        var fresh = rig.Dir.Write("Rossi/new.pdf", "n");
        rig.Dir.Write("Verdi/Atti/deep.docx", "d");
        await engine.HandleChangesAsync("r1", new[] { fresh, rig.Dir.Full("Verdi"), rig.Dir.Full(".hidden/x.pdf"), Path.Combine(Path.GetTempPath(), "elsewhere.pdf") });
        await engine.ProcessAsync();
        Assert.Equal(new[] { "Rossi/a.pdf", "Rossi/new.pdf", "Verdi/Atti/deep.docx" }, up.Names);

        File.Delete(fresh);
        Directory.Delete(rig.Dir.Full("Verdi"), true);
        await engine.HandleChangesAsync("r1", new[] { fresh, rig.Dir.Full("Verdi") });
        Assert.Equal(1, engine.Stats().Indexed);
    }

    [Fact]
    public async Task EventsForAFolderOnlyAffectThatFolderNotItsSiblingsWithTheSamePrefix()
    {
        using var rig = new Rig();
        rig.Dir.Write("A/1.pdf", "1");
        rig.Dir.Write("A-b/2.pdf", "2");
        rig.Dir.Write("AA/3.pdf", "3");
        var engine = rig.Engine(new MockUploader());
        await engine.RunUntilSettledAsync();
        Directory.Delete(rig.Dir.Full("A"), true);
        await engine.HandleChangesAsync("r1", new[] { rig.Dir.Full("A") });
        Assert.Equal(new[] { "A-b/2.pdf", "AA/3.pdf" }, rig.Store.RelPaths("r1", "").OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public async Task CredentialsChangedResendsEverythingToTheNewServer()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi/a.pdf", "a");
        rig.Dir.Write("Rossi/b.pdf", "b");
        var up = new MockUploader();
        var engine = rig.Engine(up);
        await engine.RunUntilSettledAsync();
        Assert.Equal(2, up.Calls);
        await engine.RunUntilSettledAsync();
        Assert.Equal(2, up.Calls);

        engine.CredentialsChanged();
        Assert.Equal(2, engine.Stats().Pending);
        await engine.RunUntilSettledAsync();
        Assert.Equal(4, up.Calls);
        Assert.Equal(2, engine.Stats().Uploaded);
    }

    [Fact]
    public async Task RejectedTokenStopsAllRequestsUntilRescanOrCredentialsChange()
    {
        using var rig = new Rig();
        for (var i = 0; i < 6; i++) rig.Dir.Write($"Rossi/f{i}.pdf", "content " + i);
        var up = new MockUploader { Always = new UploadException(UploadErrorKind.Unauthorized, "Server rejected the API token (HTTP 401)") };
        var engine = rig.Engine(up);

        var first = await engine.RunUntilSettledAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(first.GlobalError);
        var afterFirst = up.Calls;
        Assert.InRange(afterFirst, 1, 3);   // at most the requests already in flight when the first 401 arrived

        for (var i = 0; i < 5; i++) await engine.ProcessAsync();
        Assert.Equal(afterFirst, up.Calls);
        Assert.Equal(0, rig.Store.Counts().Errored);   // files are not penalised for a bad token

        await engine.RescanNowAsync();                  // Rescan now lifts the block and tries again
        Assert.True(up.Calls > afterFirst);
        Assert.NotNull(engine.Stats().GlobalError);

        up.Always = null;
        engine.CredentialsChanged();                    // fixing the token lifts it too
        Assert.Null(engine.Stats().GlobalError);
        await engine.RunUntilSettledAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(6, up.Uploaded.Count);
    }

    // A batch of one worker; the hook fires during the first upload.
    private static async Task<(HookUploader Up, SyncEngine Engine, Rig Rig)> BatchWithHook(int files, Action<SyncEngine> hook)
    {
        var rig = new Rig();
        rig.Config.Concurrency = 1;
        for (var i = 0; i < files; i++) rig.Dir.Write($"Rossi/f{i}.pdf", "content " + i);
        SyncEngine? engine = null;
        var up = new HookUploader(() => hook(engine!));
        engine = rig.Engine(up);
        await engine.ScanAllAsync();
        await engine.ProcessAsync();
        return (up, engine, rig);
    }

    [Fact]
    public async Task PauseStopsTheRunningBatchBeforeTheNextFile()
    {
        var (up, engine, rig) = await BatchWithHook(5, e => e.Pause());
        using var _ = rig;
        Assert.Equal(1, up.Calls);
        var s = engine.Stats();
        Assert.Equal((1, 4, true), (s.Uploaded, s.Pending, s.Paused));
        engine.Resume();
        await engine.ProcessAsync();
        Assert.Equal(5, engine.Stats().Uploaded);   // resume continues with a fresh batch
    }

    [Fact]
    public async Task RemovingAFolderStopsTheRunningBatchBeforeTheNextFile()
    {
        var (up, engine, rig) = await BatchWithHook(5, e => e.RemoveRoot("r1"));
        using var _ = rig;
        Assert.Equal(1, up.Calls);
        Assert.Equal(0, engine.Stats().Indexed);
        Assert.True(Directory.Exists(rig.Dir.Full("Rossi")), "removing a folder never touches the disk");
        Assert.Equal(5, Directory.GetFiles(rig.Dir.Full("Rossi")).Length);
    }

    [Fact]
    public async Task CredentialsChangeDuringABatchStopsItAndDropsTheStaleResult()
    {
        var (up, engine, rig) = await BatchWithHook(3, e => e.CredentialsChanged());
        using var _ = rig;
        Assert.Equal(1, up.Calls);
        var s = engine.Stats();
        Assert.Equal(0, s.Uploaded);   // the in-flight result belongs to the old server/token (generation counter)
        Assert.Equal(3, s.Pending);
    }

    [Fact]
    public async Task UnreadableSubfolderIsNotPrunedAsDeleted()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi/a.pdf", "a");
        rig.Dir.Write("Verdi/b.pdf", "b");
        rig.Dir.Write("Verdi/deep/c.pdf", "c");
        var engine = rig.Engine(new MockUploader());
        await engine.RunUntilSettledAsync();

        rig.Fs.DenyListing = dir => dir.EndsWith("Verdi", StringComparison.Ordinal);   // access denied / share hiccup
        await engine.ScanAllAsync();
        var s = engine.Stats();
        Assert.Equal(3, s.Indexed);                 // a folder that failed to list keeps its files
        Assert.Empty(s.UnreachableRoots);           // and the root as a whole is still reachable

        var scan = Scanner.Scan(rig.Fs, rig.Dir.Path, "", new FileFilter());
        Assert.Equal(new[] { "Verdi" }, scan.UnreadableFolders);
        Assert.Equal(new[] { "Rossi/a.pdf" }, scan.Files.Select(f => f.RelPath));
        Assert.True(scan.Reachable);

        // A watcher event for the unreadable folder does not prune either, nor does it flag the root as away.
        await engine.HandleChangesAsync("r1", new[] { rig.Dir.Full("Verdi") });
        s = engine.Stats();
        Assert.Equal(3, s.Indexed);
        Assert.Empty(s.UnreachableRoots);

        rig.Fs.DenyListing = _ => false;
        await engine.ScanAllAsync();
        Assert.Equal(3, engine.Stats().Indexed);
    }

    [Fact]
    public async Task SymlinksAreNotFollowed()
    {
        if (OperatingSystem.IsWindows()) return;   // creating symlinks needs elevated rights on Windows
        using var rig = new Rig();
        using var outside = new TestDir();
        outside.Write("secret.pdf", "secret");
        rig.Dir.Write("Rossi/a.pdf", "a");
        Directory.CreateSymbolicLink(rig.Dir.Full("link"), outside.Path);
        File.CreateSymbolicLink(rig.Dir.Full("Rossi/linked.pdf"), outside.Full("secret.pdf"));
        var up = new MockUploader();
        await rig.Engine(up).RunUntilSettledAsync();
        Assert.Equal(new[] { "Rossi/a.pdf" }, up.Names);
    }

    [Fact]
    public async Task RespectsConcurrencyLimit()
    {
        using var rig = new Rig();
        rig.Config.Concurrency = 10;
        for (var i = 0; i < 12; i++) rig.Dir.Write($"M/f{i}.pdf", "content-" + i);
        var up = new SlowUploader();
        var stats = await rig.Engine(up).RunUntilSettledAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(12, stats.Uploaded);
        Assert.InRange(up.MaxInFlight, 2, 3);
    }

    [Fact]
    public async Task SetRootsWithTheSameRootsDoesNotForceARescan()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi/a.pdf", "a");
        var engine = rig.Engine(new MockUploader());
        await engine.ScanAllAsync();
        Assert.False(engine.IsScanDue());
        engine.SetRoots(new[] { rig.Root with { Name = "Renamed" } });
        Assert.False(engine.IsScanDue());
        engine.SetRoots(new[] { rig.Root, new WatchedRoot("r2", "Other", rig.Dir.Path + "-other") });
        Assert.True(engine.IsScanDue());
    }

    [Fact]
    public async Task RescanIsDueAgainAfterTheFixedInterval()
    {
        using var rig = new Rig();
        rig.Config.Rescan = SyncConfig.RescanInterval;
        var engine = rig.Engine(new MockUploader());
        await engine.ScanAllAsync();
        rig.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.False(engine.IsScanDue());
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(engine.IsScanDue());
    }

    [Fact]
    public async Task RemovingARootDuringAScanDoesNotReinsertRows()
    {
        using var rig = new Rig();
        for (var i = 0; i < 300; i++) rig.Dir.Write($"Rossi/{i % 30}/f{i}.pdf", "x" + i);
        var engine = rig.Engine(new MockUploader());
        var scan = engine.ScanAllAsync();
        engine.RemoveRoot("r1");
        await scan;
        Assert.Equal(0, engine.Stats().Indexed);
    }

    [Fact]
    public async Task TheBackgroundLoopSyncsAndStops()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi/a.pdf", "a");
        var up = new MockUploader();
        var engine = rig.Engine(up);
        engine.Start();
        for (var i = 0; i < 200 && up.Calls == 0; i++) await Task.Delay(10);
        await engine.StopAsync();
        Assert.Equal(1, up.Calls);
    }

    [Fact]
    public async Task FilesOverTheSizeLimitAreMarkedAsErrors()
    {
        using var rig = new Rig();
        rig.Config.MaxFileSize = 10;
        rig.Dir.Write("big.pdf", "this is more than ten bytes");
        var up = new MockUploader();
        var stats = await rig.Engine(up).RunUntilSettledAsync(waitForRetries: true);
        Assert.Equal((0, 1), (up.Calls, stats.Errored));
    }

    [Fact]
    public async Task AFullSyncLeavesTheWatchedFolderUntouched()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi/a.pdf", "a");
        rig.Dir.Write("Verdi/Atti/b.docx", "b");
        rig.Dir.Write("Verdi/.DS_Store", "x");
        var before = rig.Dir.Snapshot();
        var handler = new StubHandler(201, """{"status":"created","id":"x"}""");
        var uploader = new HttpUploader(() => "http://localhost:9", () => "placeholder-token", rig.Fs, handler);
        var engine = rig.Engine(uploader);
        await engine.RunUntilSettledAsync();
        engine.CredentialsChanged();
        await engine.RunUntilSettledAsync();
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(before, rig.Dir.Snapshot());
        Assert.Empty(Directory.EnumerateFiles(rig.Data.Full("staging")));   // upload bodies are staged outside, and removed
    }

    // A share that drops: listings may still succeed while stat calls fail. None of that is a deletion.

    private static async Task<(Rig Rig, SyncEngine Engine, MockUploader Up)> SyncedRig(int files = 3)
    {
        var rig = new Rig();
        for (var i = 0; i < files; i++) rig.Dir.Write($"Rossi/f{i}.pdf", "content " + i);
        var up = new MockUploader();
        var engine = rig.Engine(up);
        await engine.RunUntilSettledAsync();
        Assert.Equal(files, engine.Stats().Uploaded);
        return (rig, engine, up);
    }

    /// <summary>Stat works for the root exactly once (the scan starts), then everything fails: the share dropped mid-walk.</summary>
    private static Func<string, bool> ShareDropsAfterFirstRootStat(Rig rig)
    {
        var rootStats = 0;
        return p => p == rig.Root.Path ? Interlocked.Increment(ref rootStats) > 1 : true;
    }

    [Fact]
    public async Task AShareThatDropsMidScanDoesNotPruneUploadedRowsOrCauseReuploads()
    {
        var (rig, engine, up) = await SyncedRig();
        using var _ = rig;
        rig.Fs.DenyMeta = ShareDropsAfterFirstRootStat(rig);
        await engine.ScanAllAsync();   // the listing succeeds, every child stat fails, the root is gone when re-checked
        var s = engine.Stats();
        Assert.Equal((3, 3), (s.Indexed, s.Uploaded));
        Assert.Equal(new[] { "Clienti" }, s.UnreachableRoots);

        rig.Fs.DenyMeta = _ => false;   // the share comes back
        await engine.RunUntilSettledAsync();
        Assert.Equal(3, up.Calls);       // nothing was forgotten, so nothing is re-sent
        Assert.Empty(engine.Stats().UnreachableRoots);
    }

    [Fact]
    public async Task EntriesThatCannotBeStatedAreKeptEvenWhenTheRootIsStillThere()
    {
        var (rig, engine, up) = await SyncedRig();
        using var _ = rig;
        rig.Fs.DenyMeta = p => p.EndsWith("f1.pdf", StringComparison.Ordinal);
        var scan = Scanner.Scan(rig.Fs, rig.Root.Path, "", new FileFilter());
        Assert.Equal(new[] { "Rossi/f1.pdf" }, scan.Unstatable);
        Assert.True(scan.Reachable);

        await engine.ScanAllAsync();
        Assert.Equal(3, engine.Stats().Indexed);

        rig.Fs.DenyMeta = p => p != rig.Root.Path && p.EndsWith("Rossi", StringComparison.Ordinal);   // a whole folder cannot be stat-ed
        await engine.ScanAllAsync();
        Assert.Equal(3, engine.Stats().Indexed);

        rig.Fs.DenyMeta = _ => false;
        await engine.RunUntilSettledAsync();
        Assert.Equal(3, up.Calls);
    }

    [Fact]
    public async Task AFileThatIsReallyGoneIsStillPrunedWhileTheRootIsUp()
    {
        var (rig, engine, _) = await SyncedRig();
        using var rigScope = rig;
        File.Delete(rig.Dir.Full("Rossi/f1.pdf"));
        await engine.ScanAllAsync();
        Assert.Equal(2, engine.Stats().Indexed);
    }

    [Fact]
    public async Task TheHashStepDoesNotForgetFilesWhenTheRootIsUnreachable()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi/a.pdf", "a");
        rig.Dir.Write("Rossi/b.pdf", "b");
        var up = new MockUploader();
        var engine = rig.Engine(up);
        await engine.ScanAllAsync();           // two rows without a hash yet

        rig.Fs.DenyMeta = _ => true;            // share offline
        await engine.ProcessAsync();
        Assert.Equal((2, 0), (engine.Stats().Indexed, up.Calls));

        rig.Fs.DenyMeta = _ => false;
        File.Delete(rig.Dir.Full("Rossi/a.pdf"));   // really deleted, root reachable: forgotten
        await engine.ProcessAsync();
        Assert.Equal(1, engine.Stats().Indexed);
        Assert.Equal(new[] { "Rossi/b.pdf" }, up.Names);
    }

    [Fact]
    public async Task TheUploadStepDoesNotForgetFilesWhenTheRootIsUnreachable()
    {
        var (rig, engine, up) = await SyncedRig(2);
        using var _ = rig;
        engine.CredentialsChanged();            // everything pending again, hashes kept
        rig.Fs.DenyMeta = p => true;
        await engine.ProcessAsync();
        var s = engine.Stats();
        Assert.Equal((2, 2, 2), (s.Indexed, s.Pending, up.Calls));

        rig.Fs.DenyMeta = p => false;
        File.Delete(rig.Dir.Full("Rossi/f0.pdf"));
        await engine.ProcessAsync();
        s = engine.Stats();
        Assert.Equal((1, 3), (s.Indexed, up.Calls));
    }

    [Fact]
    public async Task AWatcherDeleteEventDoesNotForgetFilesWhenTheRootDropsDuringHandling()
    {
        var (rig, engine, _) = await SyncedRig();
        using var _ = rig;
        rig.Fs.DenyMeta = ShareDropsAfterFirstRootStat(rig);   // root check at the top passes, then the share is gone
        await engine.HandleChangesAsync("r1", new[] { rig.Dir.Full("Rossi/f0.pdf") });
        Assert.Equal(3, engine.Stats().Indexed);
    }

    [Fact]
    public void StoppingTheEngineDoesNotNeedTheCallersSynchronizationContext()
    {
        using var rig = new Rig();
        var engine = new SyncEngine(rig.Config, rig.Store, new MockUploader(), rig.Fs, new SystemClock());
        engine.SetRoots(new[] { rig.Root });
        var finished = false;
#pragma warning disable xUnit1031   // deliberately blocking: this is what the UI thread does on Quit
        var thread = new Thread(() =>
        {
            // Like the WinForms UI thread: a context that never runs what is posted to it while the thread waits.
            SynchronizationContext.SetSynchronizationContext(new NeverRunsContext());
            engine.Start();
            finished = engine.StopAsync().Wait(TimeSpan.FromSeconds(3));
        });
#pragma warning restore xUnit1031
        thread.Start();
        thread.Join();
        Assert.True(finished, "Quit would hang: StopAsync continued on the caller's context");
    }

    private sealed class NeverRunsContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
        public override void Send(SendOrPostCallback d, object? state) { }
    }

    [Fact]
    public async Task AScanSoonRequestedWhileAScanRunsIsNotOverwrittenWhenItFinishes()
    {
        using var rig = new Rig();
        rig.Dir.Write("Rossi/a.pdf", "a");
        var engine = rig.Engine(new MockUploader());
        rig.Fs.DenyListing = _ => { engine.ScanSoon(); return false; };   // a watcher overflows during the walk
        await engine.ScanAllAsync();
        Assert.True(engine.IsScanDue(), "the next scan must not be pushed 5 minutes out");

        rig.Fs.DenyListing = _ => false;
        await engine.ScanAllAsync();
        Assert.False(engine.IsScanDue());
    }

    [Fact]
    public async Task AShareThatDropsPartWayThroughTheHashBatchDoesNotTurnTheRestIntoDeletes()
    {
        using var rig = new Rig();
        foreach (var name in new[] { "a", "b", "c" }) rig.Dir.Write($"Rossi/{name}.pdf", name);
        var engine = rig.Engine(new MockUploader());
        await engine.ScanAllAsync();            // three rows without a hash
        File.Delete(rig.Dir.Full("Rossi/a.pdf"));   // really gone, and the root is up when it is checked

        var rootChecks = 0;
        rig.Fs.DenyMeta = p =>
            p == rig.Root.Path ? Interlocked.Increment(ref rootChecks) > 1     // the first root check passes, then the share drops
            : p.EndsWith("b.pdf", StringComparison.Ordinal) || p.EndsWith("c.pdf", StringComparison.Ordinal);
        await engine.ProcessAsync();
        Assert.Equal(new[] { "Rossi/b.pdf", "Rossi/c.pdf" }, rig.Store.RelPaths("r1", "").OrderBy(x => x, StringComparer.Ordinal));
    }
}
