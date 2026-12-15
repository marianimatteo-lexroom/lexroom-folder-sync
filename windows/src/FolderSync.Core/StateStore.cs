using Microsoft.Data.Sqlite;

namespace FolderSync.Core;

/// <summary>
/// SQLite-backed local state, one row per (root, path). The database lives in the app's own data folder
/// (%LOCALAPPDATA%), never inside a watched folder. One connection, serialised by a lock.
/// </summary>
public sealed class StateStore : IDisposable
{
    private readonly SqliteConnection db;
    private readonly object gate = new();

    private const string Columns = "root_id, rel_path, hash, size, mtime, status, last_error, attempts, next_attempt_at, updated_at";
    private const string Eligible = "(status='pending' OR (status='error' AND attempts < $max AND next_attempt_at <= $now))";

    public StateStore(string path)
    {
        if (path != ":memory:") Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        Run("PRAGMA busy_timeout=5000");
        if (path != ":memory:") Run("PRAGMA journal_mode=WAL");
        Run("""
            CREATE TABLE IF NOT EXISTS files (
                root_id TEXT NOT NULL, rel_path TEXT NOT NULL, hash TEXT,
                size INTEGER NOT NULL, mtime INTEGER NOT NULL,
                status TEXT NOT NULL, last_error TEXT,
                attempts INTEGER NOT NULL DEFAULT 0, next_attempt_at REAL NOT NULL DEFAULT 0,
                updated_at REAL NOT NULL, PRIMARY KEY (root_id, rel_path));
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            """);
    }

    public void Dispose() { lock (gate) db.Dispose(); }

    // Writes

    /// <summary>Records a new or changed file. Clears the hash so it is re-hashed once stable.</summary>
    public void UpsertObserved(string root, string rel, long size, long mtimeTicks, double now) => Run("""
        INSERT INTO files (root_id, rel_path, hash, size, mtime, status, last_error, attempts, next_attempt_at, updated_at)
        VALUES ($root, $rel, NULL, $size, $mtime, 'pending', NULL, 0, 0, $now)
        ON CONFLICT(root_id, rel_path) DO UPDATE SET hash=NULL, size=$size, mtime=$mtime, status='pending',
            last_error=NULL, attempts=0, next_attempt_at=0, updated_at=$now
        """, ("$root", root), ("$rel", rel), ("$size", size), ("$mtime", mtimeTicks), ("$now", now));

    /// <summary>Stores a hash only if the row still describes the file that was hashed (same size and mtime);
    /// a change observed while hashing must not get the old content's hash.</summary>
    public void SetHash(string root, string rel, string hash, long size, long mtimeTicks, double now) =>
        Run("UPDATE files SET hash=$hash, updated_at=$now WHERE root_id=$root AND rel_path=$rel AND size=$size AND mtime=$mtime",
            ("$root", root), ("$rel", rel), ("$hash", hash), ("$size", size), ("$mtime", mtimeTicks), ("$now", now));

    /// <summary>Marks one path as uploaded, provided it still has the hash that was sent (a change in between resets it).</summary>
    public void MarkFileUploaded(string root, string rel, string hash, double now) =>
        Run("UPDATE files SET status='uploaded', last_error=NULL, updated_at=$now WHERE root_id=$root AND rel_path=$rel AND hash=$hash",
            ("$root", root), ("$rel", rel), ("$hash", hash), ("$now", now));

    /// <summary>Records a failure that happened before upload (hashing problems, oversize files).</summary>
    public void MarkFileError(string root, string rel, string message, int attempts, double nextAttemptAt, double now) => Run("""
        UPDATE files SET status='error', last_error=$msg, attempts=$attempts, next_attempt_at=$next, updated_at=$now
        WHERE root_id=$root AND rel_path=$rel
        """, ("$root", root), ("$rel", rel), ("$msg", message), ("$attempts", attempts), ("$next", nextAttemptAt), ("$now", now));

    /// <summary>Records an upload failure for one path, provided it still has the hash that was sent.</summary>
    public void MarkUploadError(string root, string rel, string hash, string message, int attempts, double nextAttemptAt, double now) => Run("""
        UPDATE files SET status='error', last_error=$msg, attempts=$attempts, next_attempt_at=$next, updated_at=$now
        WHERE root_id=$root AND rel_path=$rel AND hash=$hash
        """, ("$root", root), ("$rel", rel), ("$hash", hash), ("$msg", message), ("$attempts", attempts), ("$next", nextAttemptAt), ("$now", now));

    /// <summary>Endpoint or token changed: every known file is sent again to the new server.</summary>
    public void ResetUploaded() =>
        Run("UPDATE files SET status='pending', last_error=NULL, attempts=0, next_attempt_at=0");

    /// <summary>Forgets every record of a root that is no longer watched (database only).</summary>
    public void DeleteRoot(string root) => Run("DELETE FROM files WHERE root_id=$root", ("$root", root));

    public void Delete(string root, string rel) =>
        Run("DELETE FROM files WHERE root_id=$root AND rel_path=$rel", ("$root", root), ("$rel", rel));

    /// <summary>Lets "Rescan now" retry everything that failed, including permanent errors.</summary>
    public void ResetErrors() => Run("UPDATE files SET attempts=0, next_attempt_at=0 WHERE status='error'");

    public void SetMeta(string key, string value) =>
        Run("INSERT INTO meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value=$v", ("$k", key), ("$v", value));

    public void Transaction(Action body)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            try { body(); tx.Commit(); }
            catch { tx.Rollback(); throw; }
        }
    }

    // Reads

    public FileRecord? File(string root, string rel) =>
        Query($"SELECT {Columns} FROM files WHERE root_id=$root AND rel_path=$rel", ToRecord, ("$root", root), ("$rel", rel)).FirstOrDefault();

    /// <summary>
    /// Relative paths of known files at <paramref name="prefix"/> or below it ("" means the whole root).
    /// Exact match in SQL: prefix "A" matches "A" and "A/x" but never "A-b/x" or "AA/x" ("0" is the character right after "/").
    /// </summary>
    public IReadOnlyList<string> RelPaths(string root, string prefix)
    {
        if (prefix.Length == 0)
            return Query("SELECT rel_path FROM files WHERE root_id=$root", r => r.GetString(0), ("$root", root));
        return Query("SELECT rel_path FROM files WHERE root_id=$root AND (rel_path=$p OR (rel_path>=$lo AND rel_path<$hi))",
            r => r.GetString(0), ("$root", root), ("$p", prefix), ("$lo", prefix + "/"), ("$hi", prefix + "0"));
    }

    /// <summary>Files that still need a content hash (not yet stable, or hashing failed earlier).</summary>
    public IReadOnlyList<FileRecord> FilesNeedingHash(double now, int maxAttempts) =>
        Query($"SELECT {Columns} FROM files WHERE hash IS NULL AND {Eligible} ORDER BY rel_path", ToRecord, ("$max", maxAttempts), ("$now", now));

    public IReadOnlyList<FileRecord> FilesReadyToUpload(double now, int maxAttempts) =>
        Query($"SELECT {Columns} FROM files WHERE hash IS NOT NULL AND {Eligible} ORDER BY updated_at, rel_path", ToRecord, ("$max", maxAttempts), ("$now", now));

    /// <summary>Files that failed but will be retried automatically (attempts left).</summary>
    public int AwaitingRetryCount(int maxAttempts) =>
        Query("SELECT COUNT(*) FROM files WHERE status='error' AND attempts < $max", r => (int)r.GetInt64(0), ("$max", maxAttempts)).First();

    public (int Indexed, int Pending, int Uploaded, int Errored) Counts()
    {
        int indexed = 0, pending = 0, uploaded = 0, errored = 0;
        foreach (var (status, n) in Query("SELECT status, COUNT(*) FROM files GROUP BY status", r => (r.GetString(0), (int)r.GetInt64(1))))
        {
            indexed += n;
            switch (status)
            {
                case "pending": pending = n; break;
                case "uploaded": uploaded = n; break;
                case "error": errored = n; break;
            }
        }
        return (indexed, pending, uploaded, errored);
    }

    public string? Meta(string key) =>
        Query("SELECT value FROM meta WHERE key=$k", r => r.GetString(0), ("$k", key)).FirstOrDefault();

    // SQLite plumbing

    private static FileRecord ToRecord(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt64(3), r.GetInt64(4),
        r.GetString(5) switch { "uploaded" => FileStatus.Uploaded, "pending" => FileStatus.Pending, _ => FileStatus.Error },
        r.IsDBNull(6) ? null : r.GetString(6), (int)r.GetInt64(7), r.GetDouble(8), r.GetDouble(9));

    private void Run(string sql, params (string Name, object Value)[] args)
    {
        lock (gate)
        {
            using var cmd = Command(sql, args);
            cmd.ExecuteNonQuery();
        }
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object Value)[] args)
    {
        lock (gate)
        {
            using var cmd = Command(sql, args);
            using var reader = cmd.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read()) rows.Add(map(reader));
            return rows;
        }
    }

    private SqliteCommand Command(string sql, (string Name, object Value)[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
}
