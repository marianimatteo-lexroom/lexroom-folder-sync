# Lexroom Folder Sync (prototype)

A macOS menu bar app that watches the client folders a law firm picks (local disks or mounted network shares such as `Clienti/Rossi vs Bianchi`) and sends new or changed documents to Lexroom. This repo contains the sync client and a **mock ingestion server** so the whole flow can be demoed end to end. Extraction of parties, dates, deadlines and so on is out of scope.

> **Read-only guarantee.** The app never moves, renames, deletes, creates or writes anything inside a watched folder. Files are opened with `open(2)` and `O_RDONLY` through a single wrapper (`ReadOnlyFile`), directories are only listed and `lstat`-ed, and the bookmarks are created with `.securityScopeAllowOnlyReadAccess`. All local state (SQLite, temporary upload bodies) lives under `~/Library/Application Support/LexroomFolderSync/`. A unit test fails the build if a source file outside a small allowlist uses a mutating file API, and another test checks that a full sync leaves a folder identical (names, sizes, mtimes, hashes).

## Architecture

```
Sources/
  SyncCore/            platform independent (builds and is tested on Linux and macOS)
    FileFilter         which files are synced (extensions, hidden/temp/system files)
    ReadOnlyFile       the only way watched files are opened (O_RDONLY), plus lstat
    SHA256             streaming hash (CryptoKit on Apple, pure Swift elsewhere)
    Scanner            directory walk -> [path, size, mtime]
    StateStore         SQLite: files(root, path, hash, size, mtime, status, last_error, attempts, ...), one row per path
    Multipart          streams the upload body to a temp file
    HTTPUploader       POST {endpoint}/v1/ingest, Bearer token, Idempotency-Key = hash
    RetryPolicy        exponential backoff; sets the per-file cooldown after a failed upload
    SyncEngine         scan diff -> stability wait -> hash -> bounded per-path uploads; pause/resume; rescan timer
  LexroomFolderSync/   macOS only (#if os(macOS)): MenuBarExtra UI, Keychain, NSOpenPanel + bookmarks, FSEvents
  synccli/             runs SyncCore against folders on any OS (used for the Linux end-to-end test)
  CSQLite/             system library shim so SQLite links on Linux (macOS uses the SDK's SQLite3)
mock-server/           FastAPI mock of /v1/ingest + HTML viewer
docs/openapi.yaml      API contract
scripts/               e2e.sh (synccli <-> mock server), make-app.sh (wraps the app into a .app bundle)
```

How a file flows:

1. **Scan.** A full scan runs at start, when folders change, and every 5 minutes (fixed). FSEvents (file-level events) reports changes on local disks; its paths are re-checked with `lstat` and folders are re-scanned. Because FSEvents is unreliable on SMB/NFS/AFP shares, the periodic full rescan is the safety net.
2. **Diff.** New or changed files (different size or mtime than the database) become `pending`. Deleted files are dropped from the database (never from disk). If a root is unreachable (share unmounted), nothing is pruned.
3. **Stability.** A file is only hashed once its size and mtime have been unchanged for 5 seconds, and it is re-checked after hashing. A file still being copied is never uploaded half-written.
4. **Per-path upload.** Every (root, relative path) is uploaded with its own metadata. Only an unchanged path (same hash, size and mtime) is skipped. A copy of the same bytes at another path (another client or matter), a rename and a move are new paths and are sent; the server stores the bytes once and records each path as a source. The SHA-256 is also the `Idempotency-Key`.
5. **Upload.** Multipart HTTPS POST with 2-3 parallel workers (hard-capped at 3). There is one retry layer, the persisted per-file cooldown: a transient failure (network, 408/425/429/5xx) marks the file `error` and it is retried after 30s, 60s, ... up to 1 h, for 10 attempts. 4xx errors other than auth are permanent until the file changes or you press *Rescan now*. A 401/403 or missing settings blocks uploading entirely: no requests are made (the batch in flight stops, at most 3 requests already sent), the reason shows in the menu, and files are not penalised. The block clears on *Rescan now* or when the endpoint or token is saved.
6. **State.** SQLite at `~/Library/Application Support/LexroomFolderSync/state.sqlite`. Saving a different endpoint or a token in Settings (or removing the token) clears the uploaded state, so everything is sent again to the new server.

File types: `pdf docx doc eml msg jpg jpeg png tiff tif heic`. Skipped: any hidden file or folder (`.DS_Store`, `._*`, `.~lock*`, `.git`), `~$*` and `~*` Office temp files, `*.tmp`/`*.temp`, `Thumbs.db`, `desktop.ini`, partial downloads (`.crdownload .part .partial .download .opdownload .filepart`), and NAS system folders (`@eaDir`, `#recycle`, `$RECYCLE.BIN`). Symlinks are not followed.

## Build and test (Linux or macOS)

Requires Swift 5.9+ (tested with 6.0.3 on Ubuntu 24.04; on Ubuntu also `sudo apt install libsqlite3-dev`).

```bash
swift build
swift test            # 39 tests: filter, SHA-256 vectors, SQLite, backoff math, multipart, engine (per-path upload, credentials reset, token block, pause and removal mid-batch, unreadable folders), read-only guard
```

On Linux the `LexroomFolderSync` target compiles to a stub that prints a message; the real app only exists on macOS.

## Mock server

Requires Python 3.9+ (the Command Line Tools python3 works). Tested on 3.9 and 3.12.

```bash
cd mock-server
python3 -m venv .venv && .venv/bin/pip install -r requirements.txt
export LEXROOM_MOCK_TOKEN=demo-token-placeholder      # any placeholder; the server only accepts this value
.venv/bin/uvicorn app:app --port 8000
# open http://127.0.0.1:8000/  -> received documents grouped by client/matter
.venv/bin/pytest -q                                     # 6 server tests
```

Environment: `LEXROOM_MOCK_TOKEN` (required), `MOCK_DATA_DIR` (default `./data`: `files/<hash>` plus `index.json`), `MOCK_FAIL_FIRST=N` (return 503 for the first N attempts of every hash and path, to demo retries). Bytes are stored once per hash; every (root, path) sent is recorded as a source and the HTML page lists each source under its client/matter.

## Run the macOS app

```bash
swift run LexroomFolderSync                 # quick run: menu bar icon, no Dock icon (an unbundled binary has no ATS exception: prefer the .app for http://localhost)
# or build a proper .app bundle (LSUIElement, ATS exception for http://localhost):
scripts/make-app.sh && open dist/LexroomFolderSync.app
```

Point it at the mock server:

1. Start the mock server as above (`LEXROOM_MOCK_TOKEN=demo-token-placeholder`, port 8000).
2. Menu bar icon -> **Open settings...**
3. Endpoint URL: `http://localhost:8000` -> **Save endpoint** (plain HTTP is accepted only for localhost/127.0.0.1; everything else must be `https://`). API token: `demo-token-placeholder` -> **Save token** (stored in the Keychain; the field is cleared and the token is never shown again or logged).
4. **Add folder...** and pick a folder, or a share mounted under `/Volumes` (the panel opens there).
5. Watch the counts in the menu, and refresh `http://localhost:8000/`.

Menu: Indexed / Pending / Uploaded / Errors counts, last sync time, Pause/Resume, Rescan now, Open settings, Quit. The icon changes when paused or when there are errors. Settings: endpoint (Save endpoint), token (Save token / Remove token), watched folders.

## End-to-end test without a Mac

`scripts/e2e.sh` starts the mock server (set to fail the first attempt of every path with 503), builds fixture folders (including junk files), runs `synccli` and checks: wrong token stores nothing; first scan uploads exactly the supported files; a rejected token stops uploads after at most 3 requests; a second scan sends nothing; the watched tree is unchanged by the sync; in watch mode a new file, a modified file, a rename and a copy at another path are all sent (6 unique documents, 8 sources on the server); the HTML page groups by matter.

```bash
swift build && (cd mock-server && python3 -m venv .venv && .venv/bin/pip install -r requirements.txt) && scripts/e2e.sh
```

`synccli` by hand:

```bash
LEXROOM_API_TOKEN=demo-token-placeholder .build/debug/synccli \
  --root "/path/to/Clienti" --endpoint http://127.0.0.1:8000 --state ~/synccli-state.sqlite   # add --once to exit after syncing; --state must be outside every --root (default: app support dir)
```

## API contract

Full spec: [`docs/openapi.yaml`](docs/openapi.yaml). Core of it:

```yaml
paths:
  /v1/ingest:
    post:
      security: [{ bearerAuth: [] }]            # Authorization: Bearer <token>
      parameters:
        - { in: header, name: Idempotency-Key, required: true, schema: { type: string } }   # = sha256 (identifies the bytes)
      requestBody:
        content:
          multipart/form-data:
            schema:
              required: [file, sha256, relative_path, root_folder, original_filename, size, mtime]
              properties:
                file:              { type: string, format: binary }
                sha256:            { type: string }                     # lowercase hex
                relative_path:     { type: string }                     # "Rossi vs Bianchi/Atti/citazione.pdf"
                root_folder:       { type: string }                     # "Clienti"
                client_or_matter:  { type: string }                     # first folder level; omitted for files in the root
                original_filename: { type: string }
                size:              { type: integer, format: int64 }
                mtime:             { type: string, format: date-time }
      responses:
        '201': { description: stored }                                  # {"status":"created","id":"..."}
        '200': { description: bytes already known; this path recorded as a source }   # {"status":"duplicate","id":"..."}
        '401': { description: bad token; client stops and surfaces it }
        '422': { description: hash/size mismatch; not retried }
        '429': { description: rate limited; retried with backoff }
        '503': { description: temporary; retried with backoff }
```

## Known limits

- **Not verified on Linux:** the SwiftUI menu bar UI, `NSOpenPanel`, security-scoped bookmarks, Keychain and FSEvents code (`Sources/LexroomFolderSync`) is guarded with `#if os(macOS)` and has never been compiled or run. SyncCore, the CLI, the mock server and the HTTP upload path are tested on Linux.
- Every path is uploaded in full, even when the server already has the bytes (a copy, rename or move re-sends the file; only the server-side storage is deduped). A metadata-only endpoint would avoid that (see next steps).
- The server keeps every source it was ever sent: after a rename, move or edit the old path stays listed until deletions are reported. If the server is down, every ready file is tried once per cooldown cycle (there is no circuit breaker).
- Deleted files are not reported to Lexroom (the client only ever adds).
- Hashing reads the whole file; very large files on slow shares are slow. Files over 500 MB are marked as errors. The upload body is staged in a temp file (disk space = largest in-flight file x 3).
- FSEvents on SMB/NFS may report nothing, so changes there appear only at the next periodic rescan. Files that change in the same size and mtime (rare, and some SMB servers have 1-2 s mtime granularity) are not noticed.
- Unicode normalisation differences between NFC and NFD file names across shares are not handled.
- No upload progress, no bandwidth throttling, no launch at login, no auto-update, no signing or notarisation (the app bundle is ad-hoc signed only).
- Linux/swift-corelibs quirk: a `401` response carrying a bare `WWW-Authenticate: Bearer` header (no realm) crashes `URLSession` in FoundationNetworking. The mock server sends `Bearer realm="..."`. This affects the Linux CLI only; it is expected not to affect macOS but that is not verified.
- Token and endpoint are global (one Lexroom account per install); the endpoint is stored in UserDefaults, the token only in the Keychain.

## Next steps

- Compile and test the macOS target on a Mac (the commands below), then add UI tests for add/remove folders and pause/resume.
- Sandbox the app with the read-only user-selected-files and network-client entitlements, then sign and notarise.
- Add a metadata-only endpoint (`PUT /v1/documents/{hash}/paths`) so copies, moves and renames can update paths without re-uploading, and a delete/tombstone signal.
- Chunked/resumable uploads for large files, per-folder include/exclude rules, bandwidth limits and a "sync log" window.
- Windows/Linux agent reusing SyncCore (it is already platform independent).

## Verify on a Mac

```bash
git clone <repo> && cd lexroom-folder-sync
swift build && swift test                                  # first compile of the macOS app target (SwiftUI/FSEvents/Keychain)
(cd mock-server && python3 -m venv .venv && .venv/bin/pip install -r requirements.txt && .venv/bin/pytest -q)
scripts/e2e.sh                                             # CLI end-to-end (same as on Linux)
# demo with the UI:
(cd mock-server && LEXROOM_MOCK_TOKEN=demo-token-placeholder .venv/bin/uvicorn app:app --port 8000) &
scripts/make-app.sh && open dist/LexroomFolderSync.app     # then follow "Run the macOS app" above
```

Checklist for the UI: menu icon appears (no Dock icon); Settings opens; token saves and the field clears; Add folder works for a local folder and a `/Volumes/...` share; drop a PDF in a watched folder and see it in the mock server page within seconds (local) or at the next rescan (share); Pause stops uploads; Rescan now retries errors; a wrong token blocks uploads (menu shows Blocked) until it is replaced or Rescan now; changing the endpoint or token re-sends everything; stopping the server shows errors and recovers after restart (cooldown); the watched folder never changes (check with `git status`/Finder).
