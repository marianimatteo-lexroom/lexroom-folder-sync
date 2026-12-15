namespace FolderSync.Core;

/// <summary>Text for the tray menu (kept in Core so it is covered by the Linux tests).</summary>
public static class StatusText
{
    public static string State(SyncStats s)
    {
        if (s.Paused) return "Paused";
        if (s.GlobalError != null) return "Uploads blocked: " + s.GlobalError;
        if (s.UnreachableRoots.Count > 0) return "Folder unavailable: " + string.Join(", ", s.UnreachableRoots);
        if (s.Pending > 0) return "Syncing";
        return s.Errored > 0 ? "Idle, some files failed" : "Up to date";
    }

    public static string Counts(SyncStats s) =>
        $"Indexed {s.Indexed}  Pending {s.Pending}  Uploaded {s.Uploaded}  Errors {s.Errored}";
}
