#!/usr/bin/env python3
"""Local bridge: speaks the Folder Sync app's POST /v1/ingest contract and forwards each file into the
Lexroom private library (https://app.lexroom.ai/library).

Standard library only, Python 3.9+. Listens on 127.0.0.1 only.

Environment (secrets are only ever read from here, never from argv, and never logged):
  LEXROOM_EMAIL, LEXROOM_PASSWORD   Lexroom login used by the bridge itself
  LEXROOM_BRIDGE_TOKEN              token the Mac app must send (protects this local port only)
Optional:
  LEXROOM_APP_URL   default https://app.lexroom.ai     (web app, used for the Auth0 login)
  LEXROOM_API_URL   default https://api.lexroom.ai     (library API)
  (plain http is accepted for loopback hosts only, so tests can use a fake)
"""
import argparse
import base64
import hashlib
import hmac
import html.parser
import http.cookiejar
import json
import mimetypes
import os
import re
import shutil
import socketserver
import sqlite3
import sys
import tempfile
import threading
import time
import unicodedata
import urllib.error
import urllib.parse
import urllib.request
import uuid
from email.parser import BytesHeaderParser
from http.server import BaseHTTPRequestHandler, HTTPServer
from typing import Any, Dict, List, Optional, Tuple

DEFAULT_APP_URL = "https://app.lexroom.ai"
DEFAULT_API_URL = "https://api.lexroom.ai"
USER_AGENT = os.environ.get(
    "LEXROOM_BRIDGE_USER_AGENT",
    "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Safari/605.1.15",
)
MAX_BYTES = 600 * 1024 * 1024
MAX_FOLDER_DEPTH = 8
TOKEN_REFRESH_MARGIN = 300          # seconds before expiry at which the bridge logs in again
DEFAULT_TOKEN_LIFETIME = 50 * 60    # used when the access token is not a decodable JWT
FINAL_STATUSES = ("SUCCEEDED", "EXISTS", "EMPTY", "FAILED")
# Extensions the Mac app syncs that the library signed-URL API does not accept.
UNSUPPORTED_EXTENSIONS = {"heic"}
MIME_TYPES = {
    "pdf": "application/pdf",
    "docx": "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
    "doc": "application/msword",
    "eml": "message/rfc822",
    "msg": "application/vnd.ms-outlook",
    "jpg": "image/jpeg", "jpeg": "image/jpeg", "png": "image/png",
    "tif": "image/tiff", "tiff": "image/tiff",
}


def log(msg: str) -> None:
    print("%s %s" % (time.strftime("%H:%M:%S"), msg), file=sys.stderr, flush=True)


class BridgeError(Exception):
    """An error with the HTTP status the Mac app should see (see README for the mapping)."""

    def __init__(self, status: int, message: str, retry_after: Optional[int] = None):
        super().__init__(message)
        self.status = status
        self.message = message
        self.retry_after = retry_after


class LoginError(Exception):
    pass


# ---------------------------------------------------------------- URLs

def checked_base_url(raw: str, what: str) -> str:
    url = urllib.parse.urlsplit(raw.strip().rstrip("/"))
    loopback = (url.hostname or "").lower() in ("localhost", "127.0.0.1", "::1")
    if not url.hostname or not (url.scheme == "https" or (url.scheme == "http" and loopback)):
        raise SystemExit("%s must be an https URL (http only for localhost)" % what)
    return urllib.parse.urlunsplit((url.scheme, url.netloc, url.path.rstrip("/"), "", ""))


# ---------------------------------------------------------------- Auth0 web login

class _FormParser(html.parser.HTMLParser):
    """Collects <form>s with their inputs and named submit buttons."""

    def __init__(self) -> None:
        super().__init__(convert_charrefs=True)
        self.forms: List[Dict[str, Any]] = []
        self._cur: Optional[Dict[str, Any]] = None

    def handle_starttag(self, tag: str, attrs: List[Tuple[str, Optional[str]]]) -> None:
        a = {k: (v if v is not None else "") for k, v in attrs}
        if tag == "form":
            self._cur = {"action": a.get("action", ""), "method": a.get("method", "get").lower(), "inputs": [], "buttons": []}
            self.forms.append(self._cur)
        elif self._cur is not None and tag == "input":
            kind = a.get("type", "text").lower()
            if kind == "submit":
                if a.get("name"):
                    self._cur["buttons"].append((a["name"], a.get("value", "")))
            elif a.get("name") and kind not in ("checkbox", "radio", "button", "image", "file"):
                self._cur["inputs"].append((a["name"], a.get("value", ""), kind))
        elif self._cur is not None and tag == "button":
            if a.get("name") and a.get("type", "submit").lower() == "submit":
                self._cur["buttons"].append((a["name"], a.get("value", "")))

    def handle_endtag(self, tag: str) -> None:
        if tag == "form":
            self._cur = None


class LexroomSession:
    """Logs in through the web Auth0 flow and keeps a fresh access token."""

    def __init__(self, app_url: str, email: str, password: str):
        self.app_url = app_url
        self._email = email
        self._password = password
        self._lock = threading.Lock()
        self._token: Optional[str] = None
        self._expires_at = 0.0

    def token(self, force: bool = False) -> str:
        with self._lock:
            if force or not self._token or time.time() >= self._expires_at - TOKEN_REFRESH_MARGIN:
                self._token, self._expires_at = self._login()
            return self._token

    def invalidate(self, bad_token: str) -> None:
        with self._lock:
            if self._token == bad_token:
                self._token = None

    def _login(self) -> Tuple[str, float]:
        jar = http.cookiejar.CookieJar()
        opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(jar))
        opener.addheaders = [("User-Agent", USER_AGENT), ("Accept", "text/html,application/json;q=0.9,*/*;q=0.8")]
        app_host = urllib.parse.urlsplit(self.app_url).netloc

        def fetch(target: Any) -> Any:
            try:
                return opener.open(target, timeout=30)
            except urllib.error.HTTPError as e:
                # An error page from the app itself after the redirect chain still carries the session cookie.
                if urllib.parse.urlsplit(e.geturl()).netloc == app_host:
                    return e
                raise

        try:
            resp = fetch(self.app_url + "/api/auth/login")
            submitted_password = False
            for _ in range(6):
                if urllib.parse.urlsplit(resp.geturl()).netloc == app_host:
                    break
                form = self._pick_form(resp.read(2 * 1024 * 1024).decode("utf-8", "replace"))
                names = set(n for n, _, _ in form["inputs"])
                if "password" in names:
                    if submitted_password:
                        raise LoginError("Lexroom rejected the email/password")
                    submitted_password = True
                data = self._fill(form)
                target = urllib.parse.urljoin(resp.geturl(), form["action"] or resp.geturl())
                req = urllib.request.Request(target, data=urllib.parse.urlencode(data).encode("ascii"), method="POST")
                resp = fetch(req)
            else:
                raise LoginError("login flow did not complete (captcha or changed login pages?)")
            if urllib.parse.urlsplit(resp.geturl()).netloc != app_host:
                raise LoginError("login flow did not return to the Lexroom app")
            resp.read()
            with opener.open(self.app_url + "/api/auth/session", timeout=30) as s:
                session = json.loads(s.read(1024 * 1024).decode("utf-8"))
        except LoginError:
            raise
        except urllib.error.HTTPError as e:
            raise LoginError("login failed with HTTP %d" % e.code)
        except (urllib.error.URLError, OSError, ValueError) as e:
            raise LoginError("login failed: %s" % type(e).__name__)
        token = find_access_token(session)
        if not token:
            raise LoginError("no access token in the Lexroom session (wrong credentials?)")
        return token, token_expiry(token)

    @staticmethod
    def _pick_form(page: str) -> Dict[str, Any]:
        parser = _FormParser()
        parser.feed(page)
        for form in parser.forms:
            if any(n in ("username", "password", "email") for n, _, _ in form["inputs"]):
                return form
        if parser.forms:
            return parser.forms[0]
        raise LoginError("unexpected login page (captcha or changed login flow?)")

    def _fill(self, form: Dict[str, Any]) -> List[Tuple[str, str]]:
        data = []
        for name, value, _kind in form["inputs"]:
            if name == "password":
                value = self._password
            elif name in ("username", "email", "login", "identifier"):
                value = self._email
            data.append((name, value))
        buttons = form["buttons"]
        pick = next((b for b in buttons if b[1] == "default"), buttons[0] if buttons else None)
        if pick:
            data.append(pick)
        return data


def find_access_token(session: Any) -> Optional[str]:
    if not isinstance(session, dict):
        return None
    for holder in (session, session.get("user") if isinstance(session.get("user"), dict) else {}):
        for key in ("accessToken", "access_token", "token"):
            value = holder.get(key)
            if isinstance(value, str) and value:
                return value
    return None


def token_expiry(token: str) -> float:
    """Expiry from the JWT `exp` claim (not verified, only used to schedule a refresh)."""
    try:
        payload = token.split(".")[1]
        claims = json.loads(base64.urlsafe_b64decode(payload + "=" * (-len(payload) % 4)).decode("utf-8"))
        return float(claims["exp"])
    except Exception:
        return time.time() + DEFAULT_TOKEN_LIFETIME


# ---------------------------------------------------------------- Lexroom library API

class LibraryClient:
    def __init__(self, api_url: str, session: LexroomSession):
        self.api_url = api_url
        self.session = session

    def _request(self, req: urllib.request.Request, timeout: float = 60) -> Tuple[int, bytes]:
        try:
            with urllib.request.urlopen(req, timeout=timeout) as r:
                return r.status, r.read(8 * 1024 * 1024)
        except urllib.error.HTTPError as e:
            return e.code, e.read(64 * 1024)
        except (urllib.error.URLError, OSError) as e:
            raise BridgeError(503, "cannot reach Lexroom: %s" % type(e).__name__)

    def api(self, path: str, payload: Dict[str, Any]) -> Dict[str, Any]:
        """POST JSON to the library API; logs in again once on a 401."""
        body = json.dumps(payload).encode("utf-8")
        for attempt in (0, 1):
            try:
                token = self.session.token()
            except LoginError as e:
                raise BridgeError(503, "bridge cannot log in to Lexroom: %s" % e, retry_after=60)
            req = urllib.request.Request(self.api_url + path, data=body, method="POST", headers={
                "Authorization": "Bearer " + token, "X-Client-Type": "app_lex",
                "Content-Type": "application/json", "Accept": "application/json", "User-Agent": USER_AGENT})
            status, raw = self._request(req)
            if status == 401 and attempt == 0:
                self.session.invalidate(token)
                continue
            return self._interpret(path, status, raw)
        raise AssertionError("unreachable")

    @staticmethod
    def _interpret(path: str, status: int, raw: bytes) -> Dict[str, Any]:
        if 200 <= status < 300:
            try:
                data = json.loads(raw.decode("utf-8")) if raw.strip() else {}
            except ValueError:
                raise BridgeError(502, "Lexroom %s returned invalid JSON" % path)
            return data if isinstance(data, dict) else {"_": data}
        detail = raw[:200].decode("utf-8", "replace").replace("\n", " ")
        if status == 401:
            raise BridgeError(503, "Lexroom rejected the bridge login (HTTP 401)", retry_after=60)
        if status in (408, 425, 429) or status >= 500:
            raise BridgeError(429 if status == 429 else 502, "Lexroom %s: HTTP %d %s" % (path, status, detail))
        if status == 403:
            raise BridgeError(502, "Lexroom %s: HTTP 403 (account not allowed to use the library?) %s" % (path, detail))
        if status in (413, 415):
            raise BridgeError(status, "Lexroom %s: HTTP %d %s" % (path, status, detail))
        raise BridgeError(422, "Lexroom %s: HTTP %d %s" % (path, status, detail))

    def signed_url(self, key: str) -> Tuple[str, str, Optional[Dict[str, str]]]:
        data = self.api("/v1/library/document_signed_uri", {"documents": [key]})
        entry = (data.get("url") or {}).get(key)
        if not isinstance(entry, dict) or not entry.get("signed_url") or not entry.get("object_name"):
            raise BridgeError(415, "Lexroom does not accept this file type (rejected: %s)" % json.dumps(data.get("rejected"))[:200])
        headers = entry.get("upload_headers")
        return entry["signed_url"], entry["object_name"], headers if isinstance(headers, dict) and headers else None

    def put_file(self, signed_url: str, path: str, size: int, headers: Optional[Dict[str, str]], content_type: str) -> None:
        """PUT the bytes to storage. The Lexroom Authorization header is never sent here."""
        parts = urllib.parse.urlsplit(signed_url)
        if parts.scheme != "https" and not (parts.scheme == "http" and (parts.hostname or "") in ("localhost", "127.0.0.1", "::1")):
            raise BridgeError(502, "Lexroom returned a storage URL that is not https")
        send = dict(headers) if headers else {"Content-Type": content_type}
        send["Content-Length"] = str(size)
        with open(path, "rb") as fh:
            req = urllib.request.Request(signed_url, data=fh, method="PUT", headers=send)
            status, raw = self._request(req, timeout=600)
        if not 200 <= status < 300:
            raise BridgeError(502, "storage rejected the upload (HTTP %d)" % status)

    def register(self, object_name: str, folder_path: str, correlation_id: str) -> None:
        payload: Dict[str, Any] = {
            "document": {"document_type": "MISC", "filename": object_name, "download_filename": object_name},
            "correlation_id": correlation_id,
        }
        if folder_path:
            payload["folder_path"] = folder_path
        self.api("/v1/library/upload", payload)

    def status(self, correlation_id: str) -> Optional[str]:
        data = self.api("/v1/library/upload_status", {"correlation_ids": [correlation_id]})
        found = extract_status(data, correlation_id)
        return found.upper() if found else None


def extract_status(data: Any, cid: str) -> Optional[str]:
    """The exact upload_status response shape is not verified; accept the plausible ones."""
    if isinstance(data, dict):
        if cid in data:
            v = data[cid]
            if isinstance(v, str):
                return v
            if isinstance(v, dict) and isinstance(v.get("status"), str):
                return v["status"]
        if data.get("correlation_id") == cid and isinstance(data.get("status"), str):
            return data["status"]
        for v in data.values():
            if isinstance(v, (dict, list)):
                found = extract_status(v, cid)
                if found:
                    return found
    elif isinstance(data, list):
        for item in data:
            found = extract_status(item, cid)
            if found:
                return found
    return None


# ---------------------------------------------------------------- paths

def library_target(relative_path: str, root_folder: str, include_root: bool) -> Tuple[str, str]:
    """(file name, folder_path) for the library. folder_path is the directory part of relative_path."""
    norm = unicodedata.normalize("NFC", relative_path.replace("\x00", ""))
    if norm.startswith("/") or any(ord(c) < 32 for c in norm):
        raise BridgeError(400, "invalid relative_path")
    parts = [p for p in norm.split("/") if p not in ("", ".")]
    if not parts or ".." in parts:
        raise BridgeError(400, "invalid relative_path")
    name, dirs = parts[-1], parts[:-1]
    if include_root:
        root = unicodedata.normalize("NFC", root_folder).strip().replace("/", "_")
        if root not in ("", ".", ".."):
            dirs = [root] + dirs
    if len(dirs) > MAX_FOLDER_DEPTH:
        log("folder depth %d exceeds the library maximum of %d; using the first %d levels" % (len(dirs), MAX_FOLDER_DEPTH, MAX_FOLDER_DEPTH))
        dirs = dirs[:MAX_FOLDER_DEPTH]
    return name, "/".join(dirs)


def extension_of(name: str) -> str:
    return name.rsplit(".", 1)[-1].lower() if "." in name else ""


# ---------------------------------------------------------------- local state

class State:
    """SQLite: one row per content hash. status 'submitted' (registered, waiting for indexing) or 'done'."""

    def __init__(self, path: str):
        os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
        self._db = sqlite3.connect(path, check_same_thread=False)
        self._lock = threading.Lock()
        with self._lock:
            self._db.execute("""CREATE TABLE IF NOT EXISTS uploads (
                sha256 TEXT PRIMARY KEY, status TEXT NOT NULL, correlation_id TEXT, object_name TEXT,
                folder_path TEXT, source_path TEXT, updated_at REAL NOT NULL)""")
            self._db.commit()

    def get(self, sha: str) -> Optional[Dict[str, Any]]:
        with self._lock:
            row = self._db.execute("SELECT status, correlation_id, updated_at FROM uploads WHERE sha256=?", (sha,)).fetchone()
        return {"status": row[0], "correlation_id": row[1], "updated_at": row[2]} if row else None

    def put(self, sha: str, status: str, correlation_id: Optional[str], object_name: str, folder_path: str, source_path: str) -> None:
        with self._lock:
            self._db.execute("INSERT OR REPLACE INTO uploads VALUES (?,?,?,?,?,?,?)",
                             (sha, status, correlation_id, object_name, folder_path, source_path, time.time()))
            self._db.commit()

    def delete(self, sha: str) -> None:
        with self._lock:
            self._db.execute("DELETE FROM uploads WHERE sha256=?", (sha,))
            self._db.commit()


# ---------------------------------------------------------------- upload jobs

class Job:
    def __init__(self) -> None:
        self.done = threading.Event()
        self.status = 0
        self.body: Dict[str, Any] = {}
        self.retry_after: Optional[int] = None
        self.delivered = False


class Bridge:
    def __init__(self, library: LibraryClient, state: State, tmp_dir: str, include_root: bool = False,
                 wait_seconds: float = 40, poll_interval: float = 1.5, job_timeout: float = 900):
        self.library = library
        self.state = state
        self.tmp_dir = tmp_dir
        self.include_root = include_root
        self.wait_seconds = wait_seconds
        self.poll_interval = poll_interval
        self.job_timeout = job_timeout
        self._jobs: Dict[str, Job] = {}
        self._lock = threading.Lock()

    def handle(self, sha: str, tmp_file: str, size: int, relative_path: str, root_folder: str) -> Tuple[int, Dict[str, Any], Optional[int]]:
        """Returns (status, json body, Retry-After). Takes ownership of tmp_file."""
        name, folder = library_target(relative_path, root_folder, self.include_root)
        if extension_of(name) in UNSUPPORTED_EXTENSIONS:
            _unlink(tmp_file)
            return 415, {"status": "unsupported", "message": "file type .%s is not supported by the Lexroom library" % extension_of(name)}, None
        with self._lock:
            job = self._jobs.get(sha)
            if job is not None and job.done.is_set():
                # Finished while no request was waiting. Deliver a failure once; otherwise start over.
                if job.delivered:
                    del self._jobs[sha]
                    job = None
            existing = self.state.get(sha)
            if job is None and existing and existing["status"] == "done":
                _unlink(tmp_file)
                return 200, {"status": "duplicate", "id": sha}, None
            if job is None:
                job = Job()
                self._jobs[sha] = job
                threading.Thread(target=self._run, args=(sha, job, tmp_file, size, name, folder, relative_path, existing), daemon=True).start()
            else:
                _unlink(tmp_file)
        if not job.done.wait(self.wait_seconds):
            return 503, {"status": "pending", "message": "Lexroom is still indexing this file; it will be picked up on the next retry"}, 30
        with self._lock:
            job.delivered = True
            if self._jobs.get(sha) is job:
                del self._jobs[sha]
        return job.status, job.body, job.retry_after

    def _run(self, sha: str, job: Job, tmp_file: str, size: int, name: str, folder: str, source: str, existing: Optional[Dict[str, Any]]) -> None:
        try:
            result = self._upload(sha, tmp_file, size, name, folder, source, existing)
            job.status, job.body = result
        except BridgeError as e:
            job.status, job.body, job.retry_after = e.status, {"status": "error", "message": e.message}, e.retry_after
            log("%s: %s -> HTTP %d: %s" % (source, sha[:12], e.status, e.message))
        except Exception as e:  # never leave the app waiting on a crashed job
            job.status, job.body = 500, {"status": "error", "message": "bridge error: %s" % type(e).__name__}
            log("%s: unexpected %s" % (source, type(e).__name__))
        finally:
            _unlink(tmp_file)
            job.done.set()
            # A job nobody is waiting for any more is dropped here; its outcome is already in the state DB.
            timer = threading.Timer(300, self._forget, args=(sha, job))
            timer.daemon = True
            timer.start()

    def _forget(self, sha: str, job: Job) -> None:
        with self._lock:
            if self._jobs.get(sha) is job:
                del self._jobs[sha]

    def _upload(self, sha: str, tmp_file: str, size: int, name: str, folder: str, source: str,
                existing: Optional[Dict[str, Any]]) -> Tuple[int, Dict[str, Any]]:
        cid = None
        object_name = name
        if existing and existing["status"] == "submitted" and time.time() - existing["updated_at"] < 3600:
            cid = existing["correlation_id"]
            log("%s: resuming indexing wait for an earlier submission" % source)
        if cid is None:
            key = name
            signed_url, object_name, headers = self.library.signed_url(key)
            self.library.put_file(signed_url, tmp_file, size, headers, MIME_TYPES.get(extension_of(name)) or mimetypes.guess_type(name)[0] or "application/octet-stream")
            cid = str(uuid.uuid4())
            self.library.register(object_name, folder, cid)
            self.state.put(sha, "submitted", cid, object_name, folder, source)
        deadline = time.time() + self.job_timeout
        interval = self.poll_interval
        while time.time() < deadline:
            status = self.library.status(cid)
            if status in FINAL_STATUSES:
                break
            time.sleep(interval)
            interval = min(interval * 1.5, 5)
        else:
            raise BridgeError(503, "Lexroom did not finish indexing within %d s" % self.job_timeout, retry_after=60)
        if status == "SUCCEEDED":
            self.state.put(sha, "done", cid, object_name, folder, source)
            log("%s: uploaded to the library (%s)" % (source, folder or "/"))
            return 201, {"status": "created", "id": sha}
        if status == "EXISTS":
            self.state.put(sha, "done", cid, object_name, folder, source)
            log("%s: library reports EXISTS; treated as already uploaded" % source)
            return 200, {"status": "duplicate", "id": sha}
        self.state.delete(sha)
        if status == "EMPTY":
            raise BridgeError(422, "Lexroom found no content in this document (EMPTY)")
        raise BridgeError(422, "Lexroom could not process this document (FAILED)")


def _unlink(path: str) -> None:
    try:
        os.unlink(path)
    except OSError:
        pass


# ---------------------------------------------------------------- multipart parsing (streaming)

def parse_multipart(rfile: Any, length: int, boundary: bytes, tmp_dir: str) -> Tuple[Dict[str, str], Optional[str], int, str]:
    """Reads a multipart/form-data body. Text fields are returned in a dict; the `file` part is streamed to a
    temp file while hashing. Returns (fields, file_path, file_size, file_sha256)."""
    delim = b"\r\n--" + boundary
    buf = bytearray(b"\r\n")             # so the first boundary also matches the delimiter
    remaining = length
    fields: Dict[str, str] = {}
    file_path: Optional[str] = None
    file_size = 0
    hasher = hashlib.sha256()
    state = "preamble"
    name = ""
    is_file = False
    value = bytearray()
    out = None
    try:
        while True:
            progressed = True
            while progressed:
                progressed = False
                if state == "preamble":
                    i = buf.find(delim)
                    if i >= 0 and len(buf) >= i + len(delim) + 2:
                        del buf[: i + len(delim)]
                        if buf[:2] == b"--":
                            state = "end"
                        elif buf[:2] == b"\r\n":
                            del buf[:2]
                            state = "headers"
                        else:
                            raise BridgeError(400, "malformed multipart body")
                        progressed = True
                    elif i < 0 and len(buf) > len(delim):
                        del buf[: len(buf) - len(delim)]
                elif state == "headers":
                    i = buf.find(b"\r\n\r\n")
                    if i >= 0:
                        msg = BytesHeaderParser().parsebytes(bytes(buf[:i]) + b"\r\n")
                        del buf[: i + 4]
                        name = msg.get_param("name", header="content-disposition") or ""
                        is_file = msg.get_param("filename", header="content-disposition") is not None
                        if isinstance(name, tuple):
                            name = name[2]
                        if is_file and name == "file":
                            fd, file_path = tempfile.mkstemp(dir=tmp_dir, suffix=".upload")
                            out = os.fdopen(fd, "wb")
                        value = bytearray()
                        state = "body"
                        progressed = True
                    elif len(buf) > 16384:
                        raise BridgeError(400, "malformed multipart headers")
                elif state == "body":
                    i = buf.find(delim)
                    end = i if i >= 0 else max(0, len(buf) - len(delim) + 1)
                    chunk = bytes(buf[:end])
                    del buf[:end]
                    if chunk:
                        if out is not None:
                            out.write(chunk)
                            hasher.update(chunk)
                            file_size += len(chunk)
                        elif not is_file:
                            value += chunk
                            if len(value) > 65536:
                                raise BridgeError(400, "form field too large")
                    if i >= 0:
                        if out is not None:
                            out.close()
                            out = None
                        elif not is_file:
                            fields[name] = value.decode("utf-8", "replace")
                        state = "preamble"
                        progressed = True
            if state == "end":
                break
            if remaining <= 0:
                raise BridgeError(400, "truncated multipart body")
            data = rfile.read(min(1 << 20, remaining))
            if not data:
                raise BridgeError(400, "truncated multipart body")
            remaining -= len(data)
            buf += data
        # drain anything after the closing boundary (epilogue)
        while remaining > 0:
            data = rfile.read(min(1 << 20, remaining))
            if not data:
                break
            remaining -= len(data)
    except BaseException:
        if out is not None:
            out.close()
        if file_path:
            _unlink(file_path)
        raise
    if file_path is None:
        raise BridgeError(400, "missing file part")
    return fields, file_path, file_size, hasher.hexdigest()


# ---------------------------------------------------------------- HTTP server

class Handler(BaseHTTPRequestHandler):
    server_version = "LexroomBridge/0.1"
    timeout = 120
    bridge: Bridge
    local_token: bytes

    def log_message(self, fmt: str, *args: Any) -> None:  # request lines contain no secrets, but keep the console quiet
        pass

    def _send(self, status: int, body: Dict[str, Any], retry_after: Optional[int] = None) -> None:
        data = json.dumps(body).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        if retry_after:
            self.send_header("Retry-After", str(retry_after))
        if status == 401:
            self.send_header("WWW-Authenticate", 'Bearer realm="lexroom-bridge"')
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(data)

    def _drain(self, length: int) -> None:
        """Read and discard the request body so the app sees our status instead of a reset connection."""
        while 0 < length <= 2 * MAX_BYTES:
            data = self.rfile.read(min(1 << 20, length))
            if not data:
                return
            length -= len(data)

    def _authorized(self) -> bool:
        scheme, _, supplied = (self.headers.get("Authorization") or "").partition(" ")
        return scheme.lower() == "bearer" and hmac.compare_digest(supplied.encode(), self.local_token)

    def do_GET(self) -> None:
        if self.path == "/healthz":
            self._send(200, {"ok": True})
        else:
            self._send(404, {"message": "not found"})

    def do_POST(self) -> None:
        if self.path.split("?")[0] != "/v1/ingest":
            self._send(404, {"message": "not found"})
            return
        if not self._authorized():
            try:
                self._drain(int(self.headers.get("Content-Length") or "0"))
            except (ValueError, OSError):
                pass
            self._send(401, {"message": "invalid or missing bridge token"})
            return
        tmp_file = None
        try:
            length = int(self.headers.get("Content-Length") or "-1")
            if length < 0:
                raise BridgeError(411, "Content-Length required")
            if length > MAX_BYTES + 1024 * 1024:
                raise BridgeError(413, "file too large for the bridge")
            ctype = self.headers.get("Content-Type") or ""
            m = re.match(r'multipart/form-data\s*;.*boundary="?([^";]+)"?', ctype, re.I)
            if not m:
                raise BridgeError(400, "multipart/form-data required")
            fields, tmp_file, size, digest = parse_multipart(self.rfile, length, m.group(1).encode("latin-1"), self.bridge.tmp_dir)
            sha = (fields.get("sha256") or "").lower()
            if not re.fullmatch(r"[0-9a-f]{64}", sha):
                raise BridgeError(400, "sha256 field missing or malformed")
            key = (self.headers.get("Idempotency-Key") or sha).lower()
            if key != sha:
                raise BridgeError(400, "Idempotency-Key must equal the sha256 field")
            if digest != sha or ("size" in fields and fields["size"] != str(size)):
                raise BridgeError(422, "sha256 or size does not match the uploaded bytes")
            if size == 0:
                raise BridgeError(422, "empty file")
            if size > MAX_BYTES:
                raise BridgeError(413, "file too large for the bridge")
            rel = fields.get("relative_path") or fields.get("original_filename") or ""
            owned, tmp_file = tmp_file, None
            status, body, retry = self.bridge.handle(sha, owned, size, rel, fields.get("root_folder", ""))
            self._send(status, body, retry)
        except BridgeError as e:
            self._send(e.status, {"status": "error", "message": e.message}, e.retry_after)
        except ValueError:
            self._send(400, {"status": "error", "message": "bad request"})
        except (ConnectionError, TimeoutError, OSError):
            pass
        finally:
            if tmp_file:
                _unlink(tmp_file)


class Server(socketserver.ThreadingMixIn, HTTPServer):
    daemon_threads = True
    allow_reuse_address = True


def make_server(bridge: Bridge, token: str, port: int) -> Server:
    handler = type("BoundHandler", (Handler,), {"bridge": bridge, "local_token": token.encode()})
    return Server(("127.0.0.1", port), handler)


def main(argv: Optional[List[str]] = None) -> int:
    ap = argparse.ArgumentParser(description="Local bridge from Lexroom Folder Sync to the Lexroom library")
    ap.add_argument("--port", type=int, default=8000)
    ap.add_argument("--state-dir", default=os.path.expanduser("~/.lexroom-bridge"))
    ap.add_argument("--include-root", action="store_true", help="prefix library folders with the watched root folder name")
    ap.add_argument("--wait-seconds", type=float, default=40, help="max time to hold an app request while Lexroom indexes (app times out at 60)")
    ap.add_argument("--skip-login-check", action="store_true")
    args = ap.parse_args(argv)

    email, password = os.environ.get("LEXROOM_EMAIL"), os.environ.get("LEXROOM_PASSWORD")
    token = os.environ.get("LEXROOM_BRIDGE_TOKEN")
    missing = [n for n, v in (("LEXROOM_EMAIL", email), ("LEXROOM_PASSWORD", password), ("LEXROOM_BRIDGE_TOKEN", token)) if not v]
    if missing:
        print("error: set %s in the environment" % ", ".join(missing), file=sys.stderr)
        return 2
    app_url = checked_base_url(os.environ.get("LEXROOM_APP_URL", DEFAULT_APP_URL), "LEXROOM_APP_URL")
    api_url = checked_base_url(os.environ.get("LEXROOM_API_URL", DEFAULT_API_URL), "LEXROOM_API_URL")

    session = LexroomSession(app_url, email or "", password or "")
    if not args.skip_login_check:
        try:
            session.token()
        except LoginError as e:
            print("error: cannot log in to Lexroom: %s" % e, file=sys.stderr)
            return 1
        log("logged in to Lexroom")
    os.makedirs(args.state_dir, mode=0o700, exist_ok=True)
    tmp_dir = os.path.join(args.state_dir, "tmp")
    shutil.rmtree(tmp_dir, ignore_errors=True)
    os.makedirs(tmp_dir, mode=0o700)
    bridge = Bridge(LibraryClient(api_url, session), State(os.path.join(args.state_dir, "state.sqlite")), tmp_dir,
                    include_root=args.include_root, wait_seconds=args.wait_seconds)
    server = make_server(bridge, token or "", args.port)
    log("bridge listening on http://127.0.0.1:%d (library %s)" % (server.server_address[1], api_url))
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
