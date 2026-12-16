"""Fake Lexroom (Auth0 login pages, library API and storage) for the bridge tests. Never talks to the network.

One loopback server plays three hosts: the web app (http://localhost:PORT), Auth0 (http://127.0.0.1:PORT) and the
API/storage (both). The bridge decides "login finished" by the host name, so app and auth use different names.
"""
import base64
import json
import threading
import time
import urllib.parse
import uuid
from http.server import BaseHTTPRequestHandler, HTTPServer
from socketserver import ThreadingMixIn
from typing import Any, Callable, Dict, List, Optional

SUPPORTED = ("pdf", "docx", "doc", "eml", "msg", "jpg", "jpeg", "png", "tif", "tiff")


def make_jwt(ttl: float) -> str:
    def b64(d: Dict[str, Any]) -> str:
        return base64.urlsafe_b64encode(json.dumps(d).encode()).decode().rstrip("=")
    return "%s.%s.%s" % (b64({"alg": "none"}), b64({"exp": time.time() + ttl, "jti": uuid.uuid4().hex}), "sig")


class FakeLexroom:
    def __init__(self, email: str = "user@example.test", password: str = "fake-password-for-tests", token_ttl: float = 3600):
        self.email, self.password, self.token_ttl = email, password, token_ttl
        self.calls: List[Dict[str, Any]] = []          # every API/storage request, in order
        self.logins = 0
        self.valid_tokens: set = set()
        self.puts: List[Dict[str, Any]] = []
        self.uploads: List[Dict[str, Any]] = []
        self.upload_headers: Optional[Dict[str, str]] = None
        self.storage_status = 200
        self.status_for: Callable[[str, int], str] = lambda cid, n: "PROCESSING" if n == 0 else "SUCCEEDED"
        self._polls: Dict[str, int] = {}
        self._sessions: Dict[str, str] = {}
        self._objects: Dict[str, bytes] = {}
        self.lock = threading.Lock()
        self.status_extra: Callable[[str, str], Any] = lambda cid, st: {cid: {"status": st}}
        outer = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *a: Any) -> None:
                pass

            def _body(self) -> bytes:
                return self.rfile.read(int(self.headers.get("Content-Length") or 0))

            def _reply(self, status: int, body: Any = b"", headers: Optional[Dict[str, str]] = None, ctype: str = "application/json") -> None:
                if not isinstance(body, bytes):
                    body = json.dumps(body).encode()
                self.send_response(status)
                self.send_header("Content-Type", ctype)
                self.send_header("Content-Length", str(len(body)))
                for k, v in (headers or {}).items():
                    self.send_header(k, v)
                self.end_headers()
                self.wfile.write(body)

            def do_GET(self) -> None:
                outer.get(self)

            def do_POST(self) -> None:
                outer.post(self)

            def do_PUT(self) -> None:
                outer.put(self)

        class Srv(ThreadingMixIn, HTTPServer):
            daemon_threads = True

        self.httpd = Srv(("127.0.0.1", 0), Handler)
        self.port = self.httpd.server_address[1]
        self.app_url = "http://localhost:%d" % self.port
        self.auth_url = "http://127.0.0.1:%d" % self.port
        self.api_url = "http://127.0.0.1:%d" % self.port
        threading.Thread(target=self.httpd.serve_forever, kwargs={"poll_interval": 0.02}, daemon=True).start()

    def close(self) -> None:
        self.httpd.shutdown()
        self.httpd.server_close()

    def revoke_tokens(self) -> None:
        self.valid_tokens.clear()

    def api_calls(self, path: str) -> List[Dict[str, Any]]:
        return [c for c in self.calls if c["path"] == path]

    # ----- web app + Auth0
    def get(self, h: Any) -> None:
        url = urllib.parse.urlsplit(h.path)
        q = urllib.parse.parse_qs(url.query)
        if url.path == "/api/auth/login":
            h._reply(302, headers={"Location": self.auth_url + "/authorize?state=S1"})
        elif url.path == "/authorize":
            h._reply(302, headers={"Location": "/u/login/identifier?state=S1"})
        elif url.path == "/u/login/identifier":
            page = ('<html><body><form method="post" action="/u/login/identifier?state=S1">'
                    '<input type="hidden" name="state" value="S1"><input type="text" name="username" value="">'
                    '<button type="submit" name="action" value="default">Continue</button></form>'
                    '<form method="post" action="/u/login/identifier?state=S1"><input type="hidden" name="state" value="S1">'
                    '<button type="submit" name="action" value="pick-social">Google</button></form></body></html>')
            h._reply(200, page.encode(), ctype="text/html")
        elif url.path == "/u/login/password":
            h._reply(200, self._password_page(), ctype="text/html")
        elif url.path == "/api/auth/callback":
            sid = uuid.uuid4().hex
            with self.lock:
                self.logins += 1
                token = make_jwt(self.token_ttl)
                self.valid_tokens.add(token)
                self._sessions[sid] = token
            h._reply(302, headers={"Location": "/", "Set-Cookie": "appSession=%s; Path=/" % sid})
        elif url.path == "/api/auth/session":
            sid = ""
            for part in (h.headers.get("Cookie") or "").split(";"):
                k, _, v = part.strip().partition("=")
                if k == "appSession":
                    sid = v
            token = self._sessions.get(sid)
            h._reply(200, {"user": {"email": self.email, "accessToken": token}} if token else {})
        elif url.path == "/":
            h._reply(200, b"<html>home</html>", ctype="text/html")
        else:
            h._reply(404, {"detail": "not found"})

    def _password_page(self) -> bytes:
        return ('<html><body><form method="post" action="/u/login/password?state=S1">'
                '<input type="hidden" name="state" value="S1"><input type="hidden" name="username" value="%s">'
                '<input type="password" name="password"><button type="submit" name="action" value="default">Continue</button>'
                '</form></body></html>' % self.email).encode()

    def post(self, h: Any) -> None:
        url = urllib.parse.urlsplit(h.path)
        raw = h._body()
        if url.path == "/u/login/identifier":
            form = urllib.parse.parse_qs(raw.decode())
            if form.get("action") != ["default"] or form.get("username") != [self.email]:
                h._reply(400, b"bad identifier")
                return
            h._reply(302, headers={"Location": "/u/login/password?state=S1"})
        elif url.path == "/u/login/password":
            form = urllib.parse.parse_qs(raw.decode())
            if form.get("password") == [self.password] and form.get("username") == [self.email]:
                h._reply(302, headers={"Location": self.app_url + "/api/auth/callback?code=C1&state=S1"})
            else:
                h._reply(200, self._password_page(), ctype="text/html")
        elif url.path.startswith("/v1/library/"):
            self._library(h, url.path, raw)
        else:
            h._reply(404, {"detail": "not found"})

    def _library(self, h: Any, path: str, raw: bytes) -> None:
        auth = h.headers.get("Authorization") or ""
        payload = json.loads(raw.decode()) if raw else {}
        with self.lock:
            self.calls.append({"path": path, "auth": auth, "client_type": h.headers.get("X-Client-Type"),
                               "content_type": h.headers.get("Content-Type"), "payload": payload})
        if auth[7:] not in self.valid_tokens:
            h._reply(401, {"detail": "invalid token"})
            return
        if path == "/v1/library/document_signed_uri":
            urls, rejected = {}, []
            for doc in payload["documents"]:
                if doc.rsplit(".", 1)[-1].lower() in SUPPORTED:
                    obj = "obj-%s-%s" % (uuid.uuid4().hex[:8], doc)
                    entry: Dict[str, Any] = {"signed_url": "%s/storage/%s" % (self.api_url, urllib.parse.quote(obj)), "object_name": obj}
                    if self.upload_headers:
                        entry["upload_headers"] = self.upload_headers
                    urls[doc] = entry
                else:
                    rejected.append(doc)
            if not urls:
                h._reply(415, {"detail": "unsupported_file_type", "rejected": rejected})
            else:
                h._reply(200, {"url": urls, "rejected": rejected})
        elif path == "/v1/library/upload":
            obj = payload["document"]["filename"]
            if obj not in self._objects:
                h._reply(400, {"detail": "object not uploaded"})
                return
            with self.lock:
                self.uploads.append(payload)
            h._reply(200, {"ok": True})
        elif path == "/v1/library/upload_status":
            cid = payload["correlation_ids"][0]
            with self.lock:
                n = self._polls.get(cid, 0)
                self._polls[cid] = n + 1
            h._reply(200, self.status_extra(cid, self.status_for(cid, n)))
        else:
            h._reply(404, {"detail": "not found"})

    def put(self, h: Any) -> None:
        body = h._body()
        name = urllib.parse.unquote(urllib.parse.urlsplit(h.path).path[len("/storage/"):])
        with self.lock:
            self.puts.append({"name": name, "headers": {k: v for k, v in h.headers.items()}, "size": len(body)})
            self.calls.append({"path": "PUT", "auth": h.headers.get("Authorization")})
            if self.storage_status == 200:
                self._objects[name] = body
        h._reply(self.storage_status, b"")

    def object_bytes(self, name: str) -> bytes:
        return self._objects[name]
