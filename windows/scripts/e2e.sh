#!/usr/bin/env bash
# End-to-end check on Linux/macOS: foldersync-cli (FolderSync.Core) -> the Mac branch's mock ingestion server.
# The mock server is NOT part of this branch: it is exported from origin/cursor/folder-sync-prototype into a temp dir.
# Requires: dotnet 8 SDK, git, python3 (with venv + pip access). Uses only a placeholder token.
set -euo pipefail
cd "$(dirname "$0")/../.."
REPO="$PWD"
MAC_BRANCH="${MAC_BRANCH:-origin/cursor/folder-sync-prototype}"

PORT="${PORT:-8766}"
export LEXROOM_MOCK_TOKEN="demo-token-placeholder"
export MOCK_FAIL_FIRST=1            # first attempt of every path returns 503: exercises the retry/backoff
WORK="$(mktemp -d)"
export MOCK_DATA_DIR="$WORK/server-data"
ROOT="$WORK/Clienti"
STATE="$WORK/state/state.sqlite"
SERVER_LOG="$WORK/server.log"
trap 'kill ${SERVER_PID:-} ${WATCH_PID:-} 2>/dev/null || true; rm -rf "$WORK"' EXIT

step() { printf '\n== %s\n' "$*"; }
fail() { echo "E2E FAILED: $*" >&2; echo "--- server log"; tail -20 "$SERVER_LOG" 2>/dev/null || true; exit 1; }
docs() { curl -s -H "Authorization: Bearer $LEXROOM_MOCK_TOKEN" "http://127.0.0.1:$PORT/v1/documents"; }
count() { docs | python3 -c 'import json,sys; print(len(json.load(sys.stdin)))'; }
sources() { docs | python3 -c 'import json,sys; print(sum(len(d["sources"]) for d in json.load(sys.stdin).values()))'; }
has_source() { docs | python3 -c 'import json,sys; p=sys.argv[1]; print(any(s["relative_path"]==p for d in json.load(sys.stdin).values() for s in d["sources"]))' "$1"; }
tree_sum() { (cd "$1" && find . -type f -print0 | sort -z | xargs -0 sha256sum 2>/dev/null; find . -printf '%p %s %T@\n' | sort) | sha256sum | cut -d' ' -f1; }
wait_for() { for _ in $(seq 60); do [ "$("$1")" = "$2" ] && return 0; sleep 0.5; done; return 1; }

step "export mock-server/ from $MAC_BRANCH into a temp dir (not committed)"
git -C "$REPO" archive "$MAC_BRANCH" mock-server | tar -x -C "$WORK"
python3 -m venv "$WORK/venv"
"$WORK/venv/bin/pip" install -q -r "$WORK/mock-server/requirements.txt"

step "build foldersync-cli"
dotnet build "$REPO/windows/src/FolderSync.Cli" -c Release -o "$WORK/cli" 2>&1 | tail -3
CLI=("$WORK/cli/foldersync-cli")
[ -x "${CLI[0]}" ] || CLI=(dotnet "$WORK/cli/foldersync-cli.dll")

step "start mock server on :$PORT (fails the first attempt per path with 503)"
"$WORK/venv/bin/uvicorn" --app-dir "$WORK/mock-server" app:app --port "$PORT" --log-level info >"$SERVER_LOG" 2>&1 &
SERVER_PID=$!
for _ in $(seq 40); do curl -sf "http://127.0.0.1:$PORT/healthz" >/dev/null && break; sleep 0.25; done
curl -sf "http://127.0.0.1:$PORT/healthz" >/dev/null || fail "mock server did not start"

step "create fixture folders (including junk that must be skipped)"
mkdir -p "$ROOT/Rossi vs Bianchi/Atti" "$ROOT/Verdi SRL" "$ROOT/.hidden" "$ROOT/\$RECYCLE.BIN"
printf 'atto di citazione %s' "$RANDOM" >"$ROOT/Rossi vs Bianchi/Atti/citazione.pdf"
printf 'memoria difensiva'   >"$ROOT/Rossi vs Bianchi/memoria.docx"
printf 'From: a@example.com' >"$ROOT/Verdi SRL/email.eml"
printf 'scan'                >"$ROOT/Verdi SRL/scan.png"
printf 'perizia'             >"$ROOT/Verdi SRL/perizia è già pronta.pdf"
printf 'x' >"$ROOT/Verdi SRL/.DS_Store"; printf 'x' >"$ROOT/Verdi SRL/~\$memo.docx"; printf 'x' >"$ROOT/Verdi SRL/bozza.tmp"
printf 'x' >"$ROOT/Verdi SRL/._scan.png"; printf 'x' >"$ROOT/Verdi SRL/Thumbs.db"; printf 'x' >"$ROOT/Verdi SRL/desktop.ini"; printf 'x' >"$ROOT/Verdi SRL/note.txt"
printf 'x' >"$ROOT/.hidden/secret.pdf"; printf 'x' >"$ROOT/\$RECYCLE.BIN/deleted.pdf"
BEFORE="$(tree_sum "$ROOT")"

step "1) wrong token: the first 401 pauses uploads (at most the 3 requests in flight), nothing is stored"
MANY="$WORK/Many"; mkdir -p "$MANY/Matter"
for i in 1 2 3 4 5 6 7 8; do printf 'doc %s' "$i" >"$MANY/Matter/doc$i.pdf"; done
if LEXROOM_API_TOKEN=wrong "${CLI[@]}" --root "$MANY" --endpoint "http://127.0.0.1:$PORT" --state "$WORK/bad/state.sqlite" --stability 1 --once; then
  fail "wrong token should exit non-zero"; fi
[ "$(count)" = "0" ] || fail "documents stored with a wrong token"
REJECTED="$(grep -c ' 401 ' "$SERVER_LOG" || true)"
[ "$REJECTED" -ge 1 ] && [ "$REJECTED" -le 3 ] || fail "a rejected token must stop uploads after at most 3 in-flight requests (saw $REJECTED of 8 files)"
echo "server saw $REJECTED rejected request(s) for 8 files; the client paused uploads"

step "2) first full scan with the right token (every first attempt gets a 503 and is retried)"
export LEXROOM_API_TOKEN="$LEXROOM_MOCK_TOKEN"
"${CLI[@]}" --root "$ROOT" --endpoint "http://127.0.0.1:$PORT" --state "$STATE" --stability 1 --once
[ "$(count)" = "5" ] || fail "expected 5 documents, got $(count)"
[ "$(sources)" = "5" ] || fail "expected 5 sources, got $(sources)"
[ "$(has_source 'Verdi SRL/perizia è già pronta.pdf')" = "True" ] || fail "accented file name was not stored"
echo "503 responses seen by the server (retried by the client): $(grep -c ' 503 ' "$SERVER_LOG" || true)"

step "3) second scan: unchanged paths are not re-sent"
OUT="$("${CLI[@]}" --root "$ROOT" --endpoint "http://127.0.0.1:$PORT" --state "$STATE" --stability 1 --once)"; echo "$OUT"
UPLOADS_BEFORE="$(grep -c 'POST /v1/ingest' "$SERVER_LOG")"
if echo "$OUT" | grep -q "uploaded "; then fail "unexpected re-upload"; fi
[ "$(count)" = "5" ] || fail "count changed"
"${CLI[@]}" --root "$ROOT" --endpoint "http://127.0.0.1:$PORT" --state "$STATE" --stability 1 --once >/dev/null
[ "$(grep -c 'POST /v1/ingest' "$SERVER_LOG")" = "$UPLOADS_BEFORE" ] || fail "the server received requests during an unchanged scan"

step "3b) the client left the watched folder byte-for-byte and mtime-for-mtime unchanged"
[ "$(tree_sum "$ROOT")" = "$BEFORE" ] || fail "watched folder was modified by the client"
echo "unchanged ($BEFORE)"

step "4) watch mode (FileSystemWatcher only: full rescan set to 300 s): new file, rename, copy, modification"
"${CLI[@]}" --root "$ROOT" --endpoint "http://127.0.0.1:$PORT" --state "$STATE" --stability 1 --poll 300 >"$WORK/watch.log" 2>&1 &
WATCH_PID=$!
sleep 3
printf 'nuovo documento' >"$ROOT/Verdi SRL/nuovo.pdf"
mv "$ROOT/Verdi SRL/email.eml" "$ROOT/Verdi SRL/email-rinominata.eml"
mkdir -p "$ROOT/Archivio" && cp "$ROOT/Rossi vs Bianchi/memoria.docx" "$ROOT/Archivio/memoria-copia.docx"
printf ' integrazione' >>"$ROOT/Rossi vs Bianchi/memoria.docx"
wait_for count 7 || fail "expected 7 documents after the changes, got $(count)"
wait_for sources 9 || fail "expected 9 sources after the changes, got $(sources)"
kill "$WATCH_PID"; WATCH_PID=
cat "$WORK/watch.log"
# Unique bytes: 5 initial + nuovo.pdf + modified memoria.docx = 7.
# Every path is sent: the rename and the copy add a source to existing bytes, so 5 + 4 = 9 sources.
[ "$(has_source 'Verdi SRL/email-rinominata.eml')" = "True" ] || fail "renamed path was not sent"
[ "$(has_source 'Archivio/memoria-copia.docx')" = "True" ] || fail "copy at another path was not sent"

step "5) no stray files were created in the watched folder by the client"
find "$ROOT" -type f | sed "s|$ROOT/||" | sort >"$WORK/files.txt"
printf '%s\n' '.hidden/secret.pdf' '$RECYCLE.BIN/deleted.pdf' 'Archivio/memoria-copia.docx' 'Rossi vs Bianchi/Atti/citazione.pdf' 'Rossi vs Bianchi/memoria.docx' \
  'Verdi SRL/._scan.png' 'Verdi SRL/.DS_Store' 'Verdi SRL/Thumbs.db' 'Verdi SRL/desktop.ini' 'Verdi SRL/bozza.tmp' 'Verdi SRL/email-rinominata.eml' \
  'Verdi SRL/note.txt' 'Verdi SRL/nuovo.pdf' 'Verdi SRL/perizia è già pronta.pdf' 'Verdi SRL/scan.png' 'Verdi SRL/~$memo.docx' | sort | diff - "$WORK/files.txt" && echo "file list is exactly what the test created"
[ -f "$STATE" ] && echo "state DB is outside the watched folder: $STATE"

echo; echo "E2E PASSED"
