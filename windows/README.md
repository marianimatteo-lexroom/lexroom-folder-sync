# Lexroom Folder Sync for Windows (prototype)

A small Windows tray app that watches the client folders a law firm picks (local disks, mapped drives and UNC shares such as `\\server\share\Clienti`) and sends new or changed documents to Lexroom. It is the Windows counterpart of the macOS app on branch `cursor/folder-sync-prototype` and matches its behaviour: same file types and skip rules, SHA-256 hashing, SQLite state, and the same `POST /v1/ingest` contract (`docs/openapi.yaml` on that branch). Extraction of parties, dates and deadlines is out of scope.

> **Read-only.** The app never writes, moves, renames or deletes anything in a watched folder. Files are opened for reading only (`FileAccess.Read`, sharing allowed), folders are only listed and stat-ed. All app data (SQLite state, settings, the encrypted token, temporary upload bodies) lives in `%LOCALAPPDATA%\LexroomFolderSync\`, and the app refuses to watch a folder that contains it. A unit test fails the build if source files outside a short allowlist use a mutating file API, and another checks that a full sync leaves a folder identical (names, sizes, mtimes, hashes).

## Layout

```
windows/
  FolderSync.sln
  src/
    FolderSync.Core/    platform independent (net8.0): all sync logic, behind IFileSystem, IClock and IUploader
    FolderSync.Cli/     console app that runs Core against folders on any OS (Linux end-to-end test, debugging)
    FolderSync.Tray/    the Windows app (net8.0-windows, WinForms): tray icon, menu, two small dialogs, DPAPI token store
  tests/FolderSync.Core.Tests/   xUnit, runs on Linux
  scripts/e2e.sh        CLI <-> the Mac branch's mock server
```

Core: `FileFilter` (what is synced), `Scanner` (directory walk), `StateStore` (SQLite via Microsoft.Data.Sqlite), `SyncEngine` (diff, stability wait, hashing, bounded uploads, pause/resume, rescan timer), `HttpUploader` (multipart POST), `WatcherHub` (FileSystemWatcher per folder), `SettingsStore` (endpoint, folders, token through an `ISecretStore`), `RetryPolicy`.

## How a file flows

1. **Scan.** A full scan runs at start, when folders change and every **5 minutes** (a fixed constant, `SyncConfig.RescanInterval`; not a setting). `FileSystemWatcher` events (batched for 1 s) re-check single paths and re-scan folders. Watchers miss events on network shares and overflow on bulk copies, so the periodic full rescan is the safety net; a failed or broken watcher is restarted (every minute and on *Rescan now*), in the background, so an offline share never blocks the UI; a full rescan is requested only when a watcher recovers.
2. **Diff.** New or changed files (different size or mtime than the database) become `pending`. Files that disappeared are dropped from the database, never from disk. A folder that cannot be listed (an unreadable sub-folder) and an entry that was listed but cannot be stat-ed never cause their indexed files to be pruned, and a root that is unreachable (share offline) prunes nothing. A scan re-checks the root after walking it, so a share that drops mid-scan is treated as offline rather than empty; the hash step, the upload step and watcher delete events also leave files alone while their root is unreachable.
3. **Stability.** A file is hashed only after its size and mtime have been unchanged for 5 seconds, and re-checked after hashing. A file still being copied is not uploaded half-written.
4. **Per-path upload (decision A).** Every (folder, relative path) is uploaded with its own metadata. Only an unchanged path (same hash, size, mtime) is skipped. A copy, rename or move is a new path and is sent; the server stores the bytes once and records each path as a source. The SHA-256 is also the `Idempotency-Key`.
5. **Upload.** Multipart POST to `{endpoint}/v1/ingest` with `Authorization: Bearer <token>`, 2-3 parallel workers (hard cap 3). The body (fields `file, sha256, relative_path, root_folder, client_or_matter, original_filename, size, mtime`) is staged in a temporary file in the app data folder so it is sent with a known length. The folder path travels as metadata (`root_folder` is the watched folder's name, `relative_path` is `/` separated from that folder, `client_or_matter` is its first level).
6. **One retry policy (decision D).** There is no retry inside the HTTP client. A transient failure (network, 408/425/429/5xx, disk full or I/O error while staging) marks the file `error`, and it is retried by a persisted per-file cooldown: 30 s, 60 s, 120 s ... capped at 1 h, 10 attempts. Other 4xx responses are permanent until the file changes or *Rescan now*.
7. **Rejected token (decision C).** A 401/403 (or a missing endpoint/token) pauses all uploading: no further request is made (at most the 3 already in flight), the reason shows in the menu, and files are not penalised. It clears on *Rescan now* or when the endpoint or token is saved.
8. **State (decision B).** Saving a different endpoint or a different token resets the sync state: every known file is marked pending and sent again to the new server. Saving the same values does nothing.
9. **Stopping a batch.** Pause, removing a folder and a credentials change stop the running batch before the next file. A generation counter discards results of uploads still in flight when credentials change (they belong to the old server or token).

File types: `pdf docx doc eml msg jpg jpeg png tiff tif heic`. Skipped: any name starting with `.` (files and folders: `.git`, `._*`, `.~lock*`), `~$*` and `~*` Office temp files, `*.tmp *.temp`, `Thumbs.db`, `desktop.ini`, `ehthumbs.db`, partial downloads (`.crdownload .part .partial .download .opdownload .filepart .!ut .crswap .swp`), and system folders (`$RECYCLE.BIN`, `System Volume Information`, `@eaDir`, `#recycle`, `#snapshot`). Symlinks and junctions are not followed. As on macOS, skipping is by name only: the Windows "hidden" attribute is not consulted.

## Tray menu

Status lines (state, `Indexed / Pending / Uploaded / Errors`, last sync), then: **Pause / Resume**, **Rescan now**, **Choose folders...** (add a local or mapped-drive folder with the folder picker, or type a UNC path with *Add network path...*; remove), **Set endpoint/token...**, **Quit**. The icon shows a warning when uploads are blocked or files failed. The token is stored encrypted with DPAPI (current user) in `%LOCALAPPDATA%\LexroomFolderSync\token.dat`, is never shown again after saving (leave the field blank to keep it), and is never logged. Plain `http://` is accepted only for `localhost`/`127.0.0.1`; everything else must be `https://`. A token must be visible ASCII (no spaces or line breaks). A symbolic link or junction cannot be chosen as a watched folder.

## Build, test and run

Requires the .NET 8 SDK.

```bash
# Linux, macOS or Windows
cd windows
dotnet build                                   # Core, CLI, tests and the tray app
dotnet test tests/FolderSync.Core.Tests        # 155 test cases, no Windows needed
```

The tray project sets `EnableWindowsTargeting`, so it also compiles on Linux and macOS (this was tried: it builds and cross-publishes). It can only run on Windows.

On Windows:

```powershell
cd windows
dotnet run --project src\FolderSync.Tray -c Release            # quick run
dotnet publish src\FolderSync.Tray -c Release -r win-x64 --self-contained -o publish   # ~160 MB folder, needs nothing installed
dotnet publish src\FolderSync.Tray -c Release -r win-x64 --self-contained false -o publish-fd   # ~2.5 MB, needs the .NET 8 Desktop Runtime
# then run publish\LexroomFolderSync.exe
```

The app is unsigned: Windows SmartScreen shows "Windows protected your PC" on first run (More info -> Run anyway). Use `-r win-arm64` for ARM devices. Only one instance runs at a time.

## Mock server (from the Mac branch)

The mock server is not copied into this branch. Export it from the macOS branch into a temp folder and run it:

```bash
git fetch origin cursor/folder-sync-prototype
tmp="$(mktemp -d)" && git archive origin/cursor/folder-sync-prototype mock-server | tar -x -C "$tmp"
cd "$tmp/mock-server" && python3 -m venv .venv && .venv/bin/pip install -r requirements.txt
export LEXROOM_MOCK_TOKEN=demo-token-placeholder        # any placeholder; the server only accepts this value
.venv/bin/uvicorn app:app --port 8000                    # http://127.0.0.1:8000/ lists received documents per client/matter
```

Options: `MOCK_FAIL_FIRST=N` returns 503 for the first N attempts of every path (to see retries), `MOCK_DATA_DIR` for the storage folder. To use it from the tray app: *Set endpoint/token...* -> endpoint `http://localhost:8000`, token `demo-token-placeholder`, then *Choose folders...*. (On Windows use `.venv\Scripts\uvicorn` and `set` instead of `export`.)

## End-to-end check on Linux

`scripts/e2e.sh` exports `mock-server/` from `origin/cursor/folder-sync-prototype` into a temp dir (nothing is committed), creates a venv, starts the server (set to fail the first attempt of every path with 503), builds `foldersync-cli`, and checks:

1. a wrong token stops uploads after at most 3 requests (8 files, nothing stored);
2. the first scan uploads exactly the supported files (junk, hidden and `$RECYCLE.BIN` files skipped, an accented file name is stored), retrying the 503s;
3. a second scan sends nothing (the server sees no request) and the watched tree is byte-for-byte and mtime-for-mtime unchanged;
4. in watch mode, with the full rescan pushed out to 300 s so only `FileSystemWatcher` can notice: a new file, a rename, a copy at another folder and a modified file are sent (7 unique documents, 9 sources on the server);
5. no stray files appear in the watched folder, and the state DB is outside it.

```bash
windows/scripts/e2e.sh     # needs git, python3 with venv, and the Mac branch fetched as origin/cursor/folder-sync-prototype
```

By hand:

```bash
LEXROOM_API_TOKEN=demo-token-placeholder dotnet run --project windows/src/FolderSync.Cli -- \
  --root "/path/to/Clienti" --endpoint http://127.0.0.1:8000 --state ~/foldersync-state.sqlite --once
# --once exits after syncing (exit code 1 on errors or a rejected token); without it the CLI watches. --state must be outside every --root.
```

## Verify on Windows (not verified here)

Nothing in `FolderSync.Tray` has been run. On a Windows 10/11 machine:

1. Build/publish as above and start `LexroomFolderSync.exe`: a tray icon appears (check the hidden-icons chevron), no taskbar window.
2. Start the mock server, then *Set endpoint/token...* with `http://localhost:8000` and `demo-token-placeholder`. Reopen the dialog: the token field is empty (placeholder says saved).
3. *Choose folders...* -> *Add folder...* for a local folder, again for a mapped drive, and *Add network path...* with a `\\server\share\...` path. Adding `C:\Users\<you>\AppData\Local` (or a parent of it) is refused.
4. Drop a PDF in each folder: local and mapped folders appear in the mock server page within seconds; on the UNC share it may take until the next 5 minute rescan (or press *Rescan now*). Counts in the menu update.
5. *Pause* stops uploads mid-batch (copy ~30 files first); *Resume* continues. Removing a folder stops it and the files stay on disk.
6. Save a wrong token: the menu shows "Uploads blocked: Server rejected the API token (HTTP 401)" and the mock log shows no more requests; fixing the token (or *Rescan now*) resumes.
7. Change the endpoint or token to a different value: everything is sent again; saving the same values does not.
8. Disconnect the network share: the menu shows "Folder unavailable"; nothing is removed from the state; reconnect and it recovers.
9. Check `%LOCALAPPDATA%\LexroomFolderSync\` holds `state.sqlite`, `settings.json`, `token.dat` and a `staging` folder that is empty when idle, and that no file in a watched folder changed (e.g. `git status` on a repo, or compare timestamps).

## Not verified

- The whole tray app: tray icon, menu, dialogs, folder picker, DPAPI token store, single-instance mutex. It compiles and cross-publishes on Linux, nothing more.
- `FileSystemWatcher` on Windows, mapped drives and UNC shares (only inotify on Linux was exercised), long paths (> 260 characters), and cloud placeholder files (OneDrive "online-only" files are regular files to the app, so reading one downloads it).
- The cross-published `win-x64` build was never started. `win-arm64` was not built.
- `Path` handling for `\` separators is covered by string-level unit tests, but the `RealFileSystem` code paths for UNC/drive letters ran only on Linux.
- Real Lexroom backend: only the mock server (the contract in `docs/openapi.yaml`) was used.

## Known limits

- Every path is uploaded in full, even when the server already has the bytes (a copy, rename or move re-sends the file; only storage is deduped). A metadata-only endpoint would avoid that.
- Deleted, renamed and moved files are not reported to Lexroom (the client only adds); the server keeps old paths as sources.
- Files over 500 MB are marked as errors. Hashing reads the whole file (slow on slow shares). The upload body is staged on the local disk, so free space of roughly 3 times the largest in-flight file is needed under `%LOCALAPPDATA%`.
- File changes that keep the same size and mtime are not noticed (some SMB servers have coarse mtime granularity). Files with the same path differing only by case are one path on Windows.
- Watchers can miss events on network shares; changes there show up at the next 5 minute rescan. There is no circuit breaker: if the server is down, every ready file is tried once per cooldown cycle.
- Nested or overlapping watched folders (adding `Clienti` and `Clienti\Rossi`) upload files under both. Unicode normalisation differences in file names across shares are not handled.
- Token and endpoint are global (one Lexroom account per install). Removing a saved token is not offered in the UI.
- No log file, no recent-errors window (decision D), no rescan-interval setting, no launch at login, no auto-update, no installer, no signing.
- A fixed 30 minute overall HTTP timeout per upload; a stalled connection holds a worker until then.
- One `http://` exception: only `localhost`, `127.0.0.1` and `::1`.
