namespace FolderSync.Core.Tests;

public class SettingsTests
{
    [Fact]
    public void EndpointAndTokenReportWhetherTheyChanged()
    {
        using var dir = new TestDir();
        var secrets = new MemorySecretStore();
        var settings = new SettingsStore(dir.Full("app"), secrets);

        Assert.True(settings.SetEndpoint("https://api.example.com/"));
        Assert.False(settings.SetEndpoint("https://api.example.com"));      // same endpoint: keep the sync state
        Assert.True(settings.SetEndpoint("https://other.example.com"));     // different endpoint: reset

        Assert.True(settings.SetToken("token-one-placeholder"));
        Assert.False(settings.SetToken("token-one-placeholder"));
        Assert.True(settings.SetToken("token-two-placeholder"));
        Assert.Equal("token-two-placeholder", settings.Token);
    }

    [Fact]
    public void RejectsInsecureOrEmptyValues()
    {
        using var dir = new TestDir();
        var settings = new SettingsStore(dir.Full("app"), new MemorySecretStore());
        Assert.Throws<UploadException>(() => settings.SetEndpoint("http://api.example.com"));
        Assert.Throws<ArgumentException>(() => settings.SetToken("  "));
        Assert.Null(settings.Endpoint);
    }

    [Fact]
    public void PersistsEndpointAndFoldersButNeverTheToken()
    {
        using var dir = new TestDir();
        using var watched = new TestDir();
        var secrets = new MemorySecretStore();
        var settings = new SettingsStore(dir.Full("app"), secrets);
        settings.SetEndpoint("https://api.example.com");
        settings.SetToken("secret-placeholder-value");
        Assert.Null(settings.AddFolder(watched.Path));

        var json = File.ReadAllText(dir.Full("app/settings.json"));
        Assert.DoesNotContain("secret-placeholder-value", json);

        var again = new SettingsStore(dir.Full("app"), secrets);
        Assert.Equal("https://api.example.com", again.Endpoint);
        Assert.Equal(watched.Path, again.Roots.Single().Path);
    }

    [Fact]
    public void AddFolderRejectsMissingFoldersAndFoldersContainingTheAppData()
    {
        using var root = new TestDir();
        var settings = new SettingsStore(root.Full("LexroomFolderSync"), new MemorySecretStore());
        Assert.NotNull(settings.AddFolder(root.Full("nope")));
        Assert.NotNull(settings.AddFolder(""));
        Assert.NotNull(settings.AddFolder(root.Path));                    // contains the state DB
        Assert.NotNull(settings.AddFolder(root.Full("LexroomFolderSync")));
        Directory.CreateDirectory(root.Full("Clienti"));
        Assert.Null(settings.AddFolder(root.Full("Clienti")));
        Assert.Null(settings.AddFolder(root.Full("Clienti") + Path.DirectorySeparatorChar));   // duplicate: ignored
        Assert.Single(settings.Roots);
    }

    [Fact]
    public void RemoveFolderForgetsOnlyThatFolder()
    {
        using var root = new TestDir();
        var settings = new SettingsStore(root.Full("app"), new MemorySecretStore());
        Directory.CreateDirectory(root.Full("A"));
        Directory.CreateDirectory(root.Full("A-b"));
        settings.AddFolder(root.Full("A"));
        settings.AddFolder(root.Full("A-b"));
        settings.RemoveFolder(PathUtil.RootId(root.Full("A")));
        Assert.Equal(new[] { root.Full("A-b") }, settings.Roots.Select(r => r.Path));
    }

    [Fact]
    public void RejectsATokenThatCannotBeSentInAHeader()
    {
        using var dir = new TestDir();
        var secrets = new MemorySecretStore();
        var settings = new SettingsStore(dir.Full("app"), secrets);
        Assert.Throws<ArgumentException>(() => settings.SetToken("abc\ndef"));
        Assert.Throws<ArgumentException>(() => settings.SetToken("tök€n"));
        Assert.Null(secrets.Secret);
    }

    [Fact]
    public void AddFolderRejectsASymlinkOrJunction()
    {
        if (OperatingSystem.IsWindows()) return;   // creating links needs elevated rights there
        using var root = new TestDir();
        Directory.CreateDirectory(root.Full("real"));
        Directory.CreateSymbolicLink(root.Full("link"), root.Full("real"));
        var settings = new SettingsStore(root.Full("app"), new MemorySecretStore());
        var error = settings.AddFolder(root.Full("link"));
        Assert.NotNull(error);
        Assert.Contains("shortcut", error);
        Assert.Null(settings.AddFolder(root.Full("real")));
        Assert.Single(settings.Roots);
    }
}

public class CredentialsSaverTests
{
    private sealed class FailingSecretStore : ISecretStore
    {
        public string? Load() => null;
        public void Save(string? secret) => throw new System.Security.Cryptography.CryptographicException("DPAPI is not available");
    }

    [Fact]
    public async Task ASavedEndpointResetsTheSyncStateEvenWhenTheTokenStepFails()
    {
        using var rig = new Rig();
        using var data = new TestDir();
        rig.Dir.Write("Rossi/a.pdf", "a");
        var engine = rig.Engine(new MockUploader());
        await engine.RunUntilSettledAsync();
        Assert.Equal(1, engine.Stats().Uploaded);

        var settings = new SettingsStore(data.Full("app"), new FailingSecretStore());
        Assert.Throws<System.Security.Cryptography.CryptographicException>(
            () => CredentialsSaver.Save(settings, engine, "https://new.example.com", "valid-token-placeholder"));

        Assert.Equal("https://new.example.com", settings.Endpoint);   // the endpoint did change...
        var s = engine.Stats();
        Assert.Equal((0, 1), (s.Uploaded, s.Pending));                // ...so everything is queued for the new server
    }

    [Fact]
    public async Task SavingTheSameValuesOrBlankFieldsChangesNothing()
    {
        using var rig = new Rig();
        using var data = new TestDir();
        rig.Dir.Write("Rossi/a.pdf", "a");
        var engine = rig.Engine(new MockUploader());
        await engine.RunUntilSettledAsync();
        var settings = new SettingsStore(data.Full("app"), new MemorySecretStore());
        Assert.True(CredentialsSaver.Save(settings, engine, "https://api.example.com", "token-placeholder"));
        await engine.RunUntilSettledAsync();
        Assert.False(CredentialsSaver.Save(settings, engine, "https://api.example.com/", "token-placeholder"));
        Assert.False(CredentialsSaver.Save(settings, engine, "", "  "));
        Assert.Equal(1, engine.Stats().Uploaded);
    }
}

public class StatusTextTests
{
    [Fact]
    public void DescribesTheState()
    {
        Assert.Equal("Up to date", StatusText.State(new SyncStats()));
        Assert.Equal("Paused", StatusText.State(new SyncStats { Paused = true, GlobalError = "x" }));
        Assert.StartsWith("Uploads blocked", StatusText.State(new SyncStats { GlobalError = "Server rejected the API token (HTTP 401)" }));
        Assert.Equal("Syncing", StatusText.State(new SyncStats { Pending = 2 }));
        Assert.Equal("Folder unavailable: Clienti", StatusText.State(new SyncStats { UnreachableRoots = { "Clienti" } }));
        Assert.Equal("Indexed 4  Pending 1  Uploaded 2  Errors 1", StatusText.Counts(new SyncStats { Indexed = 4, Pending = 1, Uploaded = 2, Errored = 1 }));
    }
}
