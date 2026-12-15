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

### Round-1 review fixes

Blocking:

1. **A share that drops mid-scan no longer prunes state.** The scanner records entries that were listed but cannot be stat-ed (`Unstatable`) and re-stats the root after walking it (`Reachable=false` if it is no longer a directory). `Apply` skips pruning paths equal to or under an unstatable entry. The hash step, the "missing" upload result and watcher delete events only forget a file when the root is still a reachable directory (checked once per root per batch). Tests: share drops after the first root stat (nothing pruned, nothing re-sent when it returns), unstatable file/folder with the root up, hash step, upload step and watcher delete with the root down, and a genuinely deleted file is still pruned.
2. **The tray UI no longer freezes with an offline share.** `WatcherHub.SetRoots`/`Refresh` return immediately; watchers are built on the thread pool, outside the hub lock, and swapped in under the lock only if still wanted. The watcher factory is injectable for tests. Tests: a 1.5 s watcher constructor does not block the caller.

Cheap fixes:

- A watcher that fails to start no longer requests a rescan every minute; `ScanSoon()` is called only when a watcher recovers (or on a watcher error event). Test: repeated failed refreshes request nothing, recovery requests once.
- Quit no longer hangs: Core awaits use `ConfigureAwait(false)` and the tray runs `StopAsync` via `Task.Run`. Test: `StopAsync().Wait()` completes on a thread whose synchronization context never runs posted work.
- Credentials: new `CredentialsSaver.Save` (Core) calls `CredentialsChanged()` in a `finally` when the endpoint or token changed, so a failing token step after a saved endpoint still resets the state (decision B). The dialog also shows `CryptographicException` and `UnauthorizedAccessException`. Test: endpoint saved, token store throws, state is reset.
- The upload re-stats the file (size, mtime) after copying it into staging and fails as transient if it changed, so an edit mid-copy is never sent under the old sha256 / Idempotency-Key.
- `StateStore.SetHash` only writes when size and mtime still match the row (an observed change while hashing no longer receives the old content's hash).
- `UnauthorizedAccessException` is permanent only when opening the source file; on the staging file it is transient.
- A token with characters invalid in a header is a token error (`NotConfigured`, blocks uploads with a clear message) instead of a transient one; it is also rejected when saved.
- `RealFileSystem` checks `FileAttributes.ReparsePoint` before reading `LinkTarget` (no extra SMB round trip per entry). `AddFolder` rejects a symlink or junction as a watched folder with a clear message.

### Round-2 review fixes

- **Discarded watcher entries (`WatcherHub`).** `Entry` has a `Disposed` flag set in `Dispose()`; `Queue` checks it under the hub lock, so a callback that was blocked on the lock when its entry was discarded (root removed, watcher replaced after an overflow) does nothing. `Timer.Change` is also wrapped in a `try/catch (ObjectDisposedException)`, and the entry discarded by `StartOne` is disposed under the lock. Note: on .NET 8 `Timer.Change` on a disposed timer returns `false` instead of throwing, so the crash described in the review does not reproduce on this runtime; the real effect of the old code was a leaked timer on a dead entry feeding stale events to the engine. The tests cover that effect (the flag test fails when the check is removed); the `ObjectDisposedException` catch is defensive and not separately testable here.
- `StartOne` has a `finally` that always removes the id from `starting`; an unexpected exception from `Build` leaves an entry without a watcher that `Refresh` retries. `Build` disposes a `FileSystemWatcher` that fails to enable. (Not testable on Linux: inotify does not throw when enabling on a vanished folder.)
- `ScanAllAsync` schedules the next scan when the scan starts, so a `ScanSoon()` requested during a scan is no longer overwritten.
- The hash batch remembers only "root is down" per root; an "up" answer is re-checked for each missing file, so a share dropping partway through a batch is not read as deletes.

### Open review notes

Known and deliberately not fixed in this prototype:

- `Apply` holds the engine lock during a big first scan, so the tray `Stats()` call stalls until it finishes.
- A case-only folder rename leaves duplicate rows until the next rescan.
- A directory `Changed` event rescans its whole subtree.
- The watcher debounce never flushes on a constantly busy folder; the periodic rescan covers it.
- Overlapping roots are allowed.
- Unexpected exceptions in the hash worker fault the batch with no backoff.
- The `Changed` handler calls `GetMeta` on a network path while holding the engine lock (`SyncEngine.cs`, the `Changed` case of the upload result handler). It is a narrow window in which a share drop can freeze `Stats()`.
- A watcher delete treats any null stat as a delete while the root is up (access denied, delete pending). It can cost a re-upload, never data.
- Pause does not cancel up to 3 uploads already in flight.
- `FileSystemWatcher.Dispose` may block on a dead SMB handle on the UI thread.
- **Contract question for the real ingest API:** `Idempotency-Key = sha256` could make a server replay the first response for duplicate content and skip the second path's metadata, which conflicts with decision A (every path with its own metadata). Confirm when the real API is designed; consider keying by sha256 plus root plus relative path. The mock server does not dedupe on the header, so it is not visible there.
- **Back-to-back rescans.** If a scan plus its upload batch takes longer than 5 minutes (big NAS), the next scan starts right away with no idle gap. Fix later with `nextScan = max(nextScan, now + Rescan)` at scan end, unless `ScanSoon` was requested.
- **Deleting or renaming a large folder.** The watcher-delete path (`SyncEngine.cs`, `HandleChangesAsync`) calls `Forget` once per row under the engine lock without a transaction, so the tray can stall. Fix later by wrapping it in `store.Transaction`.
- **`FileSystemWatcher.Dispose` under the hub lock.** `WatcherHub` disposes entries while holding its lock (`SetRoots`, `Refresh`, `StartOne`, `Dispose`), so a dead SMB handle can block the UI and other roots' callbacks. Fix later by disposing after the lock is released.
- Minor:
  - `Refresh` only walks `entries`, so a remove/re-add race can leave a root unwatched until the next `SetRoots`.
  - `WatcherHub.Build`'s catch filter is narrow.
  - `DpapiSecretStore.Load` does not catch `UnauthorizedAccessException`.
  - `AddFolder`'s `Directory.Exists` blocks the dialog on an offline UNC path.

### Test results (Linux VM, .NET SDK 8.0.428)

- `dotnet build` (solution: Core, Cli, Tray, tests): 0 warnings, 0 errors. The Tray project builds on Linux thanks to `EnableWindowsTargeting=true` in its csproj; `dotnet publish -r win-x64 --self-contained` also succeeds from Linux and produces a PE32+ GUI exe with `e_sqlite3.dll`.
- `dotnet test tests/FolderSync.Core.Tests`: **155 passed, 0 failed** (92 test methods, theories expanded; 125 before the round-1 fixes, 148 before round 2), stable over repeated runs. Covers the file filter, SHA-256 vectors, SQLite state and exact prefix matching, backoff math, the upload contract (headers, fields, status classification, token never in errors), staging failures, engine behaviour (per-path upload, rename/copy, stability wait, retries, token block, rescan, credentials reset, pause/remove/credentials mid-batch, unreadable folders, symlinks, concurrency cap, fixed rescan interval), settings, and the read-only guard.
- Mutation check: removing each of the generation check, the unreadable-folder guard, the exact prefix query, the transient staging classification and the Pause batch stop makes the matching tests fail. The same was done for every round-1 and round-2 fix below (all caught; the one exception is noted in round 2).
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
- The round-1 UI fixes (no freeze with an offline share, Quit not hanging, the credentials dialog) are covered on Linux only through an injected slow watcher factory, a blocking synchronization context and `CredentialsSaver`; they have not been seen working in the real tray on Windows.
- `FileSystemWatcher` on Windows, mapped drives and UNC shares (only inotify on Linux), long paths, OneDrive online-only files (reading one downloads it).
- Anything against a real Lexroom backend: only the mock server was used.

### Known limits

Every path is sent in full even if the server has the bytes; deletions, renames and moves are not reported; files over 500 MB are errors; same-size-and-mtime edits and coarse SMB timestamps are missed; watchers can miss events on shares until the next 5 minute rescan; no circuit breaker if the server is down; overlapping watched folders upload twice; no log file, installer, signing, launch at login or auto-update; token removal is not in the UI. Full list in `windows/README.md`.

### Notes for the reviewer

- This PR was **not opened by the agent** (PR creation is blocked by repo permissions); this file is the description to paste.
- `windows/PR_BODY.md` itself can be dropped before merge.
- No files outside `windows/` are changed; the Mac branch was only read (`git fetch` / `git archive` into a temp dir).
