## Lexroom Folder Sync for Windows (prototype)

A light Windows counterpart of the macOS app (branch `cursor/folder-sync-prototype`, not merged and not touched by this branch). Everything is under `windows/`. See `windows/README.md` for the full description, commands and limits.

### What was built

- **`FolderSync.Core`** (net8.0, platform independent): all sync logic behind `IFileSystem`, `IClock` and `IUploader`. Scanner, file filter (same types and skip rules as the Mac), SHA-256, SQLite state (Microsoft.Data.Sqlite), `SyncEngine`, `HttpUploader` (`POST /v1/ingest`, multipart, Bearer token, `Idempotency-Key` = sha256, folder path as metadata: `root_folder`, `relative_path`, `client_or_matter`), `WatcherHub` (FileSystemWatcher), `SettingsStore`.
- **`FolderSync.Tray`** (net8.0-windows, WinForms): tray icon with state and counts, Pause/Resume, Rescan now, Choose folders (local, mapped drive, UNC), Set endpoint/token (token encrypted with DPAPI), Quit.
- **`FolderSync.Cli`**: console runner for the Linux end-to-end check.
- **`FolderSync.Core.Tests`**: xUnit, runs on Linux.
- **`scripts/e2e.sh`**: exports `mock-server/` from the Mac branch into a temp dir and checks the CLI against it.
- Watching = `FileSystemWatcher` plus a periodic full rescan every 5 minutes (a constant, `SyncConfig.RescanInterval`, not a setting). The app is read-only on disk; app data (SQLite, settings, token, staging) is under `%LOCALAPPDATA%\LexroomFolderSync\` and the app refuses to watch a folder that contains it.

### Decisions (Matteo)

- **A.** Every path is uploaded with its own metadata; the server dedupes the bytes. Only an unchanged path (same hash, size, mtime) is skipped; copies, renames and moves are sent.
- **B.** Changing the endpoint or the token resets the sync state (everything is sent again). Saving the same value does not.
- **C.** A 401 (or 403, or a missing endpoint/token) pauses all uploads: no new request, files not penalised, reason shown in the menu. It lifts on a token/endpoint change or *Rescan now*.
- **D.** No recent-errors window, no rescan-interval setting, a single retry layer (the persisted per-file cooldown 30 s ... 1 h, 10 attempts; none in the HTTP client).

### Review fixes carried over from the Mac version

- Pause, removing a folder and a credentials change stop the running batch before the next file; a generation counter discards results of uploads still in flight after a credentials change.
- An unreadable sub-folder never causes its indexed files to be pruned (and a failed sub-folder listing no longer marks the whole root unreachable).
- Disk full and I/O errors while staging an upload body are transient (retried later), not crashes.
- The state DB is outside the watched folders (`%LOCALAPPDATA%`); adding a folder that contains it is refused (also enforced by the CLI for `--state`).
- Path-prefix queries are done in SQL with exact matching: `A` never matches `A-b`, `AA`, `A%` or `A_` (covered by tests).

### Test results (Linux VM, .NET SDK 8.0.428)

- `dotnet build` (solution: Core, Cli, Tray, tests): 0 warnings, 0 errors. The Tray project builds on Linux thanks to `EnableWindowsTargeting=true` in its csproj; `dotnet publish -r win-x64 --self-contained` also succeeds from Linux and produces a PE32+ GUI exe with `e_sqlite3.dll`.
- `dotnet test tests/FolderSync.Core.Tests`: **125 passed, 0 failed** (66 test methods, theories expanded), stable over repeated runs. Covers the file filter, SHA-256 vectors, SQLite state and exact prefix matching, backoff math, the upload contract (headers, fields, status classification, token never in errors), staging failures, engine behaviour (per-path upload, rename/copy, stability wait, retries, token block, rescan, credentials reset, pause/remove/credentials mid-batch, unreadable folders, symlinks, concurrency cap, fixed rescan interval), settings, and the read-only guard.
- Mutation check: removing each of the generation check, the unreadable-folder guard, the exact prefix query, the transient staging classification and the Pause batch stop makes the matching tests fail.
- `windows/scripts/e2e.sh` against the Mac branch's mock server: **passed**. Wrong token: 3 requests for 8 files, then uploads paused, nothing stored. First scan: 5 documents uploaded (junk skipped, accented file name stored, the 503 on every first attempt retried). Second scan: no requests at all. Watched folder unchanged byte for byte and mtime for mtime. Watch mode (rescan 300 s, so only FileSystemWatcher): new file, rename, copy elsewhere and edit all sent (7 unique documents, 9 sources). State DB outside the watched folder.

### Verify on Windows

Nothing in the tray app has been run. On Windows 10/11 with the .NET 8 SDK:

```powershell
cd windows
dotnet test tests\FolderSync.Core.Tests
dotnet publish src\FolderSync.Tray -c Release -r win-x64 --self-contained -o publish
publish\LexroomFolderSync.exe
```

Then follow the checklist in `windows/README.md` ("Verify on Windows"): endpoint/token against the mock server, add a local folder, a mapped drive and a `\\server\share` path, drop a PDF in each, Pause/Resume mid-batch, wrong token (blocked, then fixed), changing endpoint/token re-sends everything, disconnect a share, and confirm nothing in the watched folders changed.

### Not verified

- The tray UI, folder picker, DPAPI store and single-instance mutex (compiled only); the published win-x64 build was never started.
- `FileSystemWatcher` on Windows, mapped drives and UNC shares (only inotify on Linux), long paths, OneDrive online-only files (reading one downloads it).
- Anything against a real Lexroom backend: only the mock server was used.

### Known limits

Every path is sent in full even if the server has the bytes; deletions, renames and moves are not reported; files over 500 MB are errors; same-size-and-mtime edits and coarse SMB timestamps are missed; watchers can miss events on shares until the next 5 minute rescan; no circuit breaker if the server is down; overlapping watched folders upload twice; no log file, installer, signing, launch at login or auto-update; token removal is not in the UI. Full list in `windows/README.md`.

### Notes for the reviewer

- This PR was **not opened by the agent** (PR creation is blocked by repo permissions); this file is the description to paste.
- `windows/PR_BODY.md` itself can be dropped before merge.
- No files outside `windows/` are changed; the Mac branch was only read (`git fetch` / `git archive` into a temp dir).
