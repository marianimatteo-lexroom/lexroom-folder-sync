using System.Text.Json;

namespace FolderSync.Core;

/// <summary>Where the API token is kept. The tray app uses Windows DPAPI (current user); tests use memory.</summary>
public interface ISecretStore
{
    string? Load();
    void Save(string? secret);
}

/// <summary>
/// Endpoint and watched folders (settings.json) plus the token (through <see cref="ISecretStore"/>), all in the app's own
/// data folder. The token is never written to settings.json.
/// </summary>
public sealed class SettingsStore
{
    private sealed class Data
    {
        public string? Endpoint { get; set; }
        public List<string> Folders { get; set; } = new();
    }

    private readonly string file;
    private readonly ISecretStore secrets;
    private readonly object gate = new();
    private Data data;

    /// <param name="directory">The app data folder (e.g. %LOCALAPPDATA%\LexroomFolderSync). The state DB lives here too.</param>
    public SettingsStore(string directory, ISecretStore secrets)
    {
        DataDirectory = directory;
        this.secrets = secrets;
        file = Path.Combine(directory, "settings.json");
        data = Read();
    }

    public string DataDirectory { get; }

    public string? Endpoint { get { lock (gate) return data.Endpoint; } }
    public string? Token { get { lock (gate) return secrets.Load(); } }
    public IReadOnlyList<WatchedRoot> Roots { get { lock (gate) return data.Folders.Select(PathUtil.ToRoot).ToList(); } }

    /// <summary>Returns true when the endpoint differs from the stored one (the caller then resets the sync state).</summary>
    public bool SetEndpoint(string raw)
    {
        IngestEndpoint.IngestUri(raw);
        var normalized = IngestEndpoint.Normalize(raw);
        lock (gate)
        {
            if (data.Endpoint == normalized) return false;
            data.Endpoint = normalized;
            Write();
            return true;
        }
    }

    /// <summary>Returns true when the token differs from the stored one (the caller then resets the sync state).</summary>
    public bool SetToken(string token)
    {
        token = token.Trim();
        if (token.Length == 0) throw new ArgumentException("Token is empty");
        if (!HttpUploader.IsValidToken(token)) throw new ArgumentException("The token contains characters that cannot be sent in an HTTP header (spaces, line breaks or non-ASCII characters). Paste it again.");
        lock (gate)
        {
            if (secrets.Load() == token) return false;
            secrets.Save(token);
            return true;
        }
    }

    /// <summary>Adds a local path, mapped drive or UNC share. Returns an error message, or null on success.</summary>
    public string? AddFolder(string path)
    {
        path = path.Trim().Trim('"');
        if (path.Length == 0) return "Enter a folder path.";
        string full;
        try { full = Path.GetFullPath(path); } catch (Exception) { return "That is not a valid path."; }
        if (!Directory.Exists(full)) return "That folder cannot be reached.";
        if (RealFileSystem.IsLink(full))
            return "That folder is a shortcut (symbolic link or junction), which the app does not follow. Choose the folder it points to.";
        if (PathUtil.IsSameOrInside(DataDirectory, full))
            return "That folder contains the app's own data folder (" + DataDirectory + "). Choose a folder that does not.";
        lock (gate)
        {
            if (data.Folders.Any(f => f.TrimEnd('/', '\\').Equals(full.TrimEnd('/', '\\'), PathUtil.Comparison))) return null;
            data.Folders.Add(full);
            Write();
            return null;
        }
    }

    public void RemoveFolder(string id)
    {
        lock (gate)
        {
            data.Folders.RemoveAll(f => PathUtil.RootId(f) == id);
            Write();
        }
    }

    private Data Read()
    {
        try { return JsonSerializer.Deserialize<Data>(File.ReadAllText(file)) ?? new Data(); }
        catch (Exception e) when (e is IOException or JsonException) { return new Data(); }
    }

    private void Write()
    {
        Directory.CreateDirectory(DataDirectory);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, file, overwrite: true);
    }
}
