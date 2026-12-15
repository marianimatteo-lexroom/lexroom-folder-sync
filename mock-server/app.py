"""Mock Lexroom ingestion server for the Folder Sync prototype.

POST /v1/ingest   multipart upload, Bearer auth; bytes deduped by SHA-256, every path recorded as a source
GET  /            HTML page listing received documents grouped by client/matter
GET  /v1/documents  JSON index
GET  /healthz

Config (environment):
  LEXROOM_MOCK_TOKEN   required. The bearer token the server accepts.
  MOCK_DATA_DIR        where files and index.json are stored (default ./data)
  MOCK_FAIL_FIRST      fail the first N attempts of every (hash, root, path) with HTTP 503 (to demo client retries)
"""
import hashlib
import hmac
import html
import json
import os
import shutil
import tempfile
import threading
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Optional

from fastapi import Depends, FastAPI, File, Form, Header, HTTPException, UploadFile
from fastapi.responses import HTMLResponse, JSONResponse

DATA_DIR = Path(os.environ.get("MOCK_DATA_DIR", "./data"))
FILES_DIR = DATA_DIR / "files"
INDEX_PATH = DATA_DIR / "index.json"

app = FastAPI(title="Lexroom mock ingestion server", version="0.1.0")
_lock = threading.Lock()
_attempts: dict[str, int] = defaultdict(int)


def _load_index() -> dict:
    if INDEX_PATH.exists():
        return json.loads(INDEX_PATH.read_text())
    return {}


def _save_index(index: dict) -> None:
    DATA_DIR.mkdir(parents=True, exist_ok=True)
    tmp = INDEX_PATH.with_suffix(".tmp")
    tmp.write_text(json.dumps(index, indent=2, ensure_ascii=False))
    tmp.replace(INDEX_PATH)


def require_token(authorization: Optional[str] = Header(default=None)) -> None:
    expected = os.environ.get("LEXROOM_MOCK_TOKEN")
    if not expected:
        raise HTTPException(500, "server misconfigured: LEXROOM_MOCK_TOKEN is not set")
    scheme, _, supplied = (authorization or "").partition(" ")
    if scheme.lower() != "bearer" or not hmac.compare_digest(supplied.encode(), expected.encode()):
        raise HTTPException(401, "invalid or missing bearer token", headers={"WWW-Authenticate": 'Bearer realm="lexroom-mock"'})


@app.get("/healthz")
def healthz() -> dict:
    return {"ok": True}


@app.post("/v1/ingest", dependencies=[Depends(require_token)])
async def ingest(
    file: UploadFile = File(...),
    sha256: str = Form(...),
    relative_path: str = Form(...),
    root_folder: str = Form(...),
    original_filename: str = Form(...),
    size: int = Form(...),
    mtime: str = Form(...),
    client_or_matter: Optional[str] = Form(default=None),
    idempotency_key: Optional[str] = Header(default=None),
):
    sha256 = sha256.lower()
    attempt_key = f"{sha256}|{root_folder}|{relative_path}"
    if idempotency_key is not None and idempotency_key.lower() != sha256:
        raise HTTPException(400, "Idempotency-Key must equal the sha256 field")

    fail_first = int(os.environ.get("MOCK_FAIL_FIRST", "0"))
    with _lock:
        _attempts[attempt_key] += 1
        attempt = _attempts[attempt_key]
    if attempt <= fail_first:
        raise HTTPException(503, f"simulated outage (attempt {attempt} of {fail_first})", headers={"Retry-After": "1"})

    # Stream to a temp file while hashing; trust the bytes, not the client's claim.
    digest = hashlib.sha256()
    total = 0
    DATA_DIR.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=DATA_DIR, delete=False) as tmp:
        while chunk := await file.read(1 << 20):
            digest.update(chunk)
            total += len(chunk)
            tmp.write(chunk)
    tmp_path = Path(tmp.name)
    try:
        if digest.hexdigest() != sha256 or total != size:
            raise HTTPException(422, "sha256 or size does not match the uploaded bytes")

        entry_path = {"root_folder": root_folder, "relative_path": relative_path, "client_or_matter": client_or_matter,
                      "original_filename": original_filename, "mtime": mtime}
        with _lock:
            index = _load_index()
            doc = index.get(sha256)
            if doc is not None:
                # Same bytes, possibly another client/matter or path: keep one copy, record every source.
                same = [i for i, src in enumerate(doc["sources"])
                        if (src["root_folder"], src["relative_path"]) == (root_folder, relative_path)]
                if same:
                    doc["sources"][same[0]] = entry_path
                else:
                    doc["sources"].append(entry_path)
                _save_index(index)
                return JSONResponse({"status": "duplicate", "id": sha256}, status_code=200)
            stored = FILES_DIR / sha256[:2] / sha256
            stored.parent.mkdir(parents=True, exist_ok=True)
            shutil.move(tmp_path, stored)
            index[sha256] = {
                "id": sha256, "size": total, "stored_at": str(stored.relative_to(DATA_DIR)),
                "received_at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
                "sources": [entry_path],
            }
            _save_index(index)
        return JSONResponse({"status": "created", "id": sha256}, status_code=201)
    finally:
        tmp_path.unlink(missing_ok=True)


@app.get("/v1/documents", dependencies=[Depends(require_token)])
def documents() -> dict:
    with _lock:
        return _load_index()


@app.get("/", response_class=HTMLResponse)
def home() -> str:
    with _lock:
        index = _load_index()
    groups: dict[tuple[str, str], list[tuple[dict, dict]]] = defaultdict(list)
    for doc in index.values():
        for src in doc["sources"]:
            groups[(src["root_folder"], src.get("client_or_matter") or "(files in root)")].append((doc, src))
    esc = html.escape
    body = []
    for (root, matter), items in sorted(groups.items()):
        rows = "".join(
            f"<tr><td>{esc(src['relative_path'])}</td><td>{doc['size']:,}</td><td><code>{doc['id'][:12]}</code></td>"
            f"<td>{esc(doc['received_at'])}</td><td>{len(doc['sources'])}</td></tr>"
            for doc, src in sorted(items, key=lambda x: x[1]["relative_path"])
        )
        body.append(f"<h2>{esc(root)} / {esc(matter)} <small>({len(items)})</small></h2>"
                    f"<table><tr><th>Path</th><th>Bytes</th><th>SHA-256</th><th>Received (UTC)</th><th>Sources</th></tr>{rows}</table>")
    empty = "" if body else "<p>No documents received yet.</p>"
    return f"""<!doctype html><html><head><meta charset="utf-8"><title>Lexroom mock ingestion</title>
<style>body{{font:14px system-ui;margin:2rem;max-width:960px}}table{{border-collapse:collapse;width:100%;margin-bottom:1.5rem}}
td,th{{border-bottom:1px solid #ddd;padding:4px 8px;text-align:left}}small{{color:#888;font-weight:normal}}</style></head>
<body><h1>Received documents</h1><p>{len(index)} unique document(s). Mock server: nothing is analysed.</p>{empty}{''.join(body)}</body></html>"""
