using System.Collections.Concurrent;
using FolderSync.Core;

namespace FolderSync.Core.Tests;

public sealed class TestDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "foldersync-test-" + Guid.NewGuid().ToString("N"));

    public TestDir() => Directory.CreateDirectory(Path);

    public string Write(string rel, string content)
    {
        var full = System.IO.Path.Combine(Path, rel);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public string Full(string rel) => System.IO.Path.Combine(Path, rel);

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { }
    }

    /// <summary>Names, sizes, mtimes and hashes of everything below the folder.</summary>
    public string Snapshot() => string.Join("\n", Directory.EnumerateFileSystemEntries(Path, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal)
        .Select(p => File.Exists(p)
            ? $"{System.IO.Path.GetRelativePath(Path, p)} {new FileInfo(p).Length} {File.GetLastWriteTimeUtc(p).Ticks} {Sha256Hasher.Hex(File.ReadAllBytes(p))}"
            : $"{System.IO.Path.GetRelativePath(Path, p)}/ {Directory.GetLastWriteTimeUtc(p).Ticks}"));
}

/// <summary>A clock that only moves when told to; Delay advances it instead of sleeping.</summary>
public sealed class FakeClock : IClock
{
    private long ticks = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;
    public DateTimeOffset UtcNow => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
    public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    public Task Delay(TimeSpan delay, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Advance(delay);
        return Task.CompletedTask;
    }
}

/// <summary>Delegates to the real disk; tests override single behaviours.</summary>
public class PassthroughFileSystem : IFileSystem
{
    private readonly RealFileSystem inner;
    public PassthroughFileSystem(string stagingDirectory) => inner = new RealFileSystem(stagingDirectory);
    public virtual FileMeta? GetMeta(string path) => inner.GetMeta(path);
    public virtual IReadOnlyList<string>? ListNames(string directory) => inner.ListNames(directory);
    public virtual Stream OpenRead(string path) => inner.OpenRead(path);
    public virtual Stream CreateStagingFile() => inner.CreateStagingFile();
}

public sealed class FuncFileSystem : PassthroughFileSystem
{
    public Func<string, bool> DenyListing { get; set; } = _ => false;
    /// <summary>Makes stat fail for a path (a share that drops, an I/O error): the entry still exists as far as the listing says.</summary>
    public Func<string, bool> DenyMeta { get; set; } = _ => false;
    public Func<Stream?> StagingOverride { get; set; } = () => null;
    /// <summary>Runs after a watched file is opened for reading; may throw or modify the file.</summary>
    public Action<string>? OnOpenRead { get; set; }
    public FuncFileSystem(string staging) : base(staging) { }
    public override FileMeta? GetMeta(string path) => DenyMeta(path) ? null : base.GetMeta(path);
    public override Stream OpenRead(string path)
    {
        var stream = base.OpenRead(path);
        try { OnOpenRead?.Invoke(path); }
        catch { stream.Dispose(); throw; }
        return stream;
    }
    public override IReadOnlyList<string>? ListNames(string directory) => DenyListing(directory) ? null : base.ListNames(directory);
    public override Stream CreateStagingFile() => StagingOverride() ?? base.CreateStagingFile();
}

public sealed class ThrowingStream : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new IOException("There is not enough space on the disk.");
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        throw new IOException("There is not enough space on the disk.");
}

public sealed class MockUploader : IUploader
{
    private int calls;
    public int Calls => Volatile.Read(ref calls);
    public ConcurrentQueue<UploadRequest> Uploaded { get; } = new();
    public UploadException? Always { get; set; }
    public Exception? AlwaysRaw { get; set; }
    public int FailFirst { get; set; }

    public IReadOnlyList<string> Names => Uploaded.Select(u => u.RelPath).OrderBy(n => n, StringComparer.Ordinal).ToList();

    public Task<UploadOutcome> UploadAsync(UploadRequest request, CancellationToken ct)
    {
        var n = Interlocked.Increment(ref calls);
        if (AlwaysRaw != null) throw AlwaysRaw;
        if (Always != null) throw Always;
        if (n <= FailFirst) throw new UploadException(UploadErrorKind.Transient, "simulated outage");
        Uploaded.Enqueue(request);
        return Task.FromResult(UploadOutcome.Created);
    }
}

/// <summary>Runs a hook during the first upload (to pause, remove a folder or change credentials mid-batch).</summary>
public sealed class HookUploader : IUploader
{
    private readonly Action hook;
    private int calls;
    public int Calls => Volatile.Read(ref calls);
    public HookUploader(Action hook) => this.hook = hook;
    public Task<UploadOutcome> UploadAsync(UploadRequest request, CancellationToken ct)
    {
        if (Interlocked.Increment(ref calls) == 1) hook();
        return Task.FromResult(UploadOutcome.Created);
    }
}

public sealed class SlowUploader : IUploader
{
    private int inFlight, max;
    public int MaxInFlight => Volatile.Read(ref max);
    public async Task<UploadOutcome> UploadAsync(UploadRequest request, CancellationToken ct)
    {
        var now = Interlocked.Increment(ref inFlight);
        int seenMax;
        while (now > (seenMax = Volatile.Read(ref max))) Interlocked.CompareExchange(ref max, now, seenMax);
        await Task.Delay(30, ct);
        Interlocked.Decrement(ref inFlight);
        return UploadOutcome.Created;
    }
}

public sealed class MemorySecretStore : ISecretStore
{
    public string? Secret { get; private set; }
    public string? Load() => Secret;
    public void Save(string? secret) => Secret = secret;
}

/// <summary>Everything an engine test needs: a folder, a store, a fake clock and the real disk.</summary>
public sealed class Rig : IDisposable
{
    public TestDir Dir { get; } = new();
    public TestDir Data { get; } = new();
    public FakeClock Clock { get; } = new();
    public StateStore Store { get; } = new(":memory:");
    public FuncFileSystem Fs { get; }
    public WatchedRoot Root { get; }
    public SyncConfig Config { get; } = new() { StabilityWindow = TimeSpan.Zero, Cooldown = new RetryPolicy(TimeSpan.Zero, TimeSpan.Zero) };

    public Rig()
    {
        Fs = new FuncFileSystem(Data.Full("staging"));
        Root = new WatchedRoot("r1", "Clienti", Dir.Path);
    }

    public SyncEngine Engine(IUploader uploader)
    {
        var engine = new SyncEngine(Config, Store, uploader, Fs, Clock);
        engine.SetRoots(new[] { Root });
        return engine;
    }

    public void Dispose() { Store.Dispose(); Dir.Dispose(); Data.Dispose(); }
}
