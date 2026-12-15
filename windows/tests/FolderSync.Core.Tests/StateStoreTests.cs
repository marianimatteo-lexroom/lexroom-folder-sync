namespace FolderSync.Core.Tests;

public class StateStoreTests
{
    [Fact]
    public void PathsAreUploadedIndependentlyEvenWithSameHash()
    {
        using var s = new StateStore(":memory:");
        s.UpsertObserved("r", "Rossi/a.pdf", 5, 100, 1);
        s.UpsertObserved("r", "Verdi/copy.pdf", 5, 100, 1);
        s.SetHash("r", "Rossi/a.pdf", "h", 5, 100, 2);
        s.SetHash("r", "Verdi/copy.pdf", "h", 5, 100, 2);
        s.MarkFileUploaded("r", "Rossi/a.pdf", "h", 3);
        Assert.Equal(FileStatus.Uploaded, s.File("r", "Rossi/a.pdf")!.Status);
        Assert.Equal(FileStatus.Pending, s.File("r", "Verdi/copy.pdf")!.Status);
        Assert.Equal(new[] { "Verdi/copy.pdf" }, s.FilesReadyToUpload(10, 10).Select(f => f.RelPath));
    }

    [Fact]
    public void ChangedFileIsResetAndErrorBacksOff()
    {
        using var s = new StateStore(":memory:");
        s.UpsertObserved("r", "a.pdf", 5, 100, 1);
        s.SetHash("r", "a.pdf", "h", 5, 100, 2);
        s.MarkUploadError("r", "a.pdf", "h", "boom", 1, 50, 3);
        Assert.Empty(s.FilesReadyToUpload(10, 10));
        Assert.Single(s.FilesReadyToUpload(60, 10));
        s.UpsertObserved("r", "a.pdf", 6, 101, 70);
        var rec = s.File("r", "a.pdf")!;
        Assert.Null(rec.Hash);
        Assert.Equal(0, rec.Attempts);
        Assert.Equal(FileStatus.Pending, rec.Status);
    }

    [Fact]
    public void AnUploadResultForAnOldHashIsIgnored()
    {
        using var s = new StateStore(":memory:");
        s.UpsertObserved("r", "a.pdf", 5, 100, 1);
        s.SetHash("r", "a.pdf", "old", 5, 100, 2);
        s.UpsertObserved("r", "a.pdf", 6, 101, 3);
        s.SetHash("r", "a.pdf", "new", 6, 101, 4);
        s.MarkFileUploaded("r", "a.pdf", "old", 5);
        Assert.Equal(FileStatus.Pending, s.File("r", "a.pdf")!.Status);
    }

    [Fact]
    public void PersistsOnDisk()
    {
        using var dir = new TestDir();
        var path = dir.Full("db/state.sqlite");
        using (var s = new StateStore(path))
        {
            s.UpsertObserved("r", "a.pdf", 5, 123456789012345L, 1);
            s.SetMeta("k", "v");
        }
        using var again = new StateStore(path);
        Assert.Equal(123456789012345L, again.File("r", "a.pdf")!.MtimeTicks);
        Assert.Equal("v", again.Meta("k"));
    }

    [Fact]
    public void RelPathsPrefixIsAnExactFolderMatchDoneInSql()
    {
        using var s = new StateStore(":memory:");
        foreach (var rel in new[]
        {
            "A/1.pdf", "A/sub/2.pdf", "A-b/3.pdf", "AA/4.pdf", "A.b/5.pdf", "A0/6.pdf", "A 1/7.pdf", "a/8.pdf", "A%/9.pdf", "A_/10.pdf", "B/11.pdf", "A",
        })
            s.UpsertObserved("r", rel, 1, 1, 1);
        s.UpsertObserved("other", "A/other-root.pdf", 1, 1, 1);

        Assert.Equal(new[] { "A", "A/1.pdf", "A/sub/2.pdf" }, s.RelPaths("r", "A").OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(new[] { "A/sub/2.pdf" }, s.RelPaths("r", "A/sub"));
        Assert.Equal(new[] { "A%/9.pdf" }, s.RelPaths("r", "A%"));
        Assert.Equal(new[] { "A_/10.pdf" }, s.RelPaths("r", "A_"));
        Assert.Equal(new[] { "A-b/3.pdf" }, s.RelPaths("r", "A-b"));
        Assert.Equal(12, s.RelPaths("r", "").Count);
    }

    [Fact]
    public void ResetUploadedMakesEverythingPendingAgain()
    {
        using var s = new StateStore(":memory:");
        s.UpsertObserved("r", "a.pdf", 1, 1, 1);
        s.SetHash("r", "a.pdf", "h", 1, 1, 1);
        s.MarkFileUploaded("r", "a.pdf", "h", 1);
        s.ResetUploaded();
        Assert.Equal((1, 1, 0, 0), s.Counts());
        Assert.Equal("h", s.File("r", "a.pdf")!.Hash);
    }

    [Fact]
    public void SetHashIgnoresARowThatChangedWhileItWasBeingHashed()
    {
        using var s = new StateStore(":memory:");
        s.UpsertObserved("r", "a.pdf", 5, 100, 1);
        s.UpsertObserved("r", "a.pdf", 9, 200, 2);        // the file changed while the old content was hashed
        s.SetHash("r", "a.pdf", "hash-of-old-content", 5, 100, 3);
        Assert.Null(s.File("r", "a.pdf")!.Hash);
        s.SetHash("r", "a.pdf", "hash-of-new-content", 9, 200, 4);
        Assert.Equal("hash-of-new-content", s.File("r", "a.pdf")!.Hash);
    }
}
