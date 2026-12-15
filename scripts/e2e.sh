#!/usr/bin/env bash
# End-to-end test: synccli (SyncCore) -> mock ingestion server. Works on Linux and macOS.
# Requires: swift, python3 with mock-server/.venv (see README). Uses only a placeholder token.
set -euo pipefail
cd "$(dirname "$0")/.."

PORT="${PORT:-8765}"
export LEXROOM_MOCK_TOKEN="demo-token-placeholder"
export MOCK_FAIL_FIRST=1            # first attempt of every document returns 503: exercises retry/backoff
WORK="$(mktemp -d)"
export MOCK_DATA_DIR="$WORK/server-data"
ROOT="$WORK/Clienti"
STATE="$WORK/state.sqlite"
SERVER_LOG="$WORK/server.log"
trap 'kill $SERVER_PID ${WATCH_PID:-} 2>/dev/null || true; rm -rf "$WORK"' EXIT

step() { printf '\n== %s\n' "$*"; }
fail() { echo "E2E FAILED: $*" >&2; echo "--- server log"; tail -20 "$SERVER_LOG"; exit 1; }
docs() { curl -s -H "Authorization: Bearer $LEXROOM_MOCK_TOKEN" "http://127.0.0.1:$PORT/v1/documents"; }
count() { docs | python3 -c 'import json,sys; print(len(json.load(sys.stdin)))'; }
sources() { docs | python3 -c 'import json,sys; print(sum(len(d["sources"]) for d in json.load(sys.stdin).values()))'; }
has_source() { docs | python3 -c 'import json,sys; p=sys.argv[1]; print(any(s["relative_path"]==p for d in json.load(sys.stdin).values() for s in d["sources"]))' "$1"; }
tree_sum() { (cd "$ROOT" && find . -type f -print0 | sort -z | xargs -0 sha256sum 2>/dev/null; find . -printf '%p %s %T@\n' | sort) | sha256sum | cut -d' ' -f1; }

step "build"
swift build --product synccli 2>&1 | tail -1
CLI=.build/debug/synccli

step "start mock server on :$PORT (fails the first attempt per path)"
mock-server/.venv/bin/uvicorn --app-dir mock-server app:app --port "$PORT" --log-level info >"$SERVER_LOG" 2>&1 &
SERVER_PID=$!
for _ in $(seq 40); do curl -sf "http://127.0.0.1:$PORT/healthz" >/dev/null && break; sleep 0.25; done

step "create fixture folders (including junk that must be skipped)"
mkdir -p "$ROOT/Rossi vs Bianchi/Atti" "$ROOT/Verdi SRL" "$ROOT/.hidden"
printf 'atto di citazione %s' "$RANDOM" >"$ROOT/Rossi vs Bianchi/Atti/citazione.pdf"
printf 'memoria difensiva'   >"$ROOT/Rossi vs Bianchi/memoria.docx"
printf 'From: a@example.com' >"$ROOT/Verdi SRL/email.eml"
printf 'scan'                >"$ROOT/Verdi SRL/scan.png"
printf 'x' >"$ROOT/Verdi SRL/.DS_Store"; printf 'x' >"$ROOT/Verdi SRL/~\$memo.docx"; printf 'x' >"$ROOT/Verdi SRL/bozza.tmp"
printf 'x' >"$ROOT/Verdi SRL/._scan.png"; printf 'x' >"$ROOT/Verdi SRL/Thumbs.db"; printf 'x' >"$ROOT/Verdi SRL/note.txt"
printf 'x' >"$ROOT/.hidden/secret.pdf"
BEFORE="$(tree_sum)"

step "1) wrong token is rejected and nothing is stored"
if LEXROOM_API_TOKEN=wrong "$CLI" --root "$ROOT" --endpoint "http://127.0.0.1:$PORT" --state "$WORK/bad.sqlite" --stability 1 --once; then
  fail "wrong token should exit non-zero"; fi
[ "$(count)" = "0" ] || fail "documents stored with a wrong token"
REJECTED="$(grep -c ' 401 ' "$SERVER_LOG" || true)"
[ "$REJECTED" -ge 1 ] && [ "$REJECTED" -le 3 ] || fail "a rejected token must stop uploads after at most 3 in-flight requests (saw $REJECTED)"
echo "server saw $REJECTED rejected request(s); the client stopped uploading"

step "2) first full scan with the right token"
export LEXROOM_API_TOKEN="$LEXROOM_MOCK_TOKEN"
"$CLI" --root "$ROOT" --endpoint "http://127.0.0.1:$PORT" --state "$STATE" --stability 1 --once
[ "$(count)" = "4" ] || fail "expected 4 documents, got $(count)"
[ "$(sources)" = "4" ] || fail "expected 4 sources, got $(sources)"

step "3) second scan: unchanged paths are not re-sent"
OUT="$("$CLI" --root "$ROOT" --endpoint "http://127.0.0.1:$PORT" --state "$STATE" --stability 1 --once)"; echo "$OUT"
echo "$OUT" | grep -q "uploaded " && fail "unexpected re-upload" || true
[ "$(count)" = "4" ] || fail "count changed"

step "3b) the sync client left the watched folder byte-for-byte and mtime-for-mtime unchanged"
[ "$(tree_sum)" = "$BEFORE" ] || fail "watched folder was modified by the client"
echo "unchanged ($BEFORE)"

step "4) watch mode: new file, rename, copy to another folder, modification (rescan every 3s)"
"$CLI" --root "$ROOT" --endpoint "http://127.0.0.1:$PORT" --state "$STATE" --stability 1 --poll 3 >"$WORK/watch.log" 2>&1 &
WATCH_PID=$!
sleep 4
printf 'nuovo documento' >"$ROOT/Verdi SRL/nuovo.pdf"
mv "$ROOT/Verdi SRL/email.eml" "$ROOT/Verdi SRL/email-rinominata.eml"
mkdir -p "$ROOT/Archivio" && cp "$ROOT/Rossi vs Bianchi/memoria.docx" "$ROOT/Archivio/memoria-copia.docx"
printf ' integrazione' >>"$ROOT/Rossi vs Bianchi/memoria.docx"
sleep 12
kill "$WATCH_PID"; WATCH_PID=
cat "$WORK/watch.log"
# Unique bytes: 4 initial + nuovo.pdf + modified memoria.docx = 6.
# Every path is sent: the rename and the copy add a source to existing bytes, so 4 + 4 = 8 sources.
[ "$(count)" = "6" ] || fail "expected 6 documents, got $(count)"
[ "$(sources)" = "8" ] || fail "expected 8 sources, got $(sources)"
[ "$(has_source 'Verdi SRL/email-rinominata.eml')" = "True" ] || fail "renamed path was not sent"
[ "$(has_source 'Archivio/memoria-copia.docx')" = "True" ] || fail "copy at another path was not sent"

step "5) server index grouped by client/matter (HTML page)"
curl -s "http://127.0.0.1:$PORT/" | python3 -c '
import re,sys
h=sys.stdin.read()
print(re.search(r"\d+ unique document", h).group(0))
for m in re.findall(r"<h2>(.*?) <small>\((\d+)\)", h): print("  ", m[0], "->", m[1], "path(s)")'

step "6) no stray files were created in the watched folder by the client"
find "$ROOT" -type f | sed "s|$ROOT/||" | sort >"$WORK/files.txt"
printf '%s\n' '.hidden/secret.pdf' 'Archivio/memoria-copia.docx' 'Rossi vs Bianchi/Atti/citazione.pdf' 'Rossi vs Bianchi/memoria.docx' \
  'Verdi SRL/._scan.png' 'Verdi SRL/.DS_Store' 'Verdi SRL/Thumbs.db' 'Verdi SRL/bozza.tmp' 'Verdi SRL/email-rinominata.eml' \
  'Verdi SRL/note.txt' 'Verdi SRL/nuovo.pdf' 'Verdi SRL/scan.png' 'Verdi SRL/~$memo.docx' | sort | diff - "$WORK/files.txt" && echo "file list is exactly what the test created"

echo; echo "simulated 503 responses seen by the server (client retried them): $(grep -c ' 503 ' "$SERVER_LOG" || true)"
echo "E2E PASSED"
