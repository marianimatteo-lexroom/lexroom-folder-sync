"""Bridge tests against a fake Lexroom (see fake_lexroom.py). Standard library only:

    cd bridge && python3 -m unittest -v
"""
import hashlib
import http.client
import io
import json
import os
import shutil
import tempfile
import threading
import time
import unittest
import uuid

import fake_lexroom
import lexroom_bridge as lb

LOCAL_TOKEN = "local-bridge-token-for-tests"
PDF = b"%PDF-1.4 fake pdf bytes"


def multipart(fields, content, filename="a.pdf", boundary="lexroom-test-boundary"):
    out = io.BytesIO()
    for k, v in fields:
        out.write(("--%s\r\nContent-Disposition: form-data; name=\"%s\"\r\n\r\n%s\r\n" % (boundary, k, v)).encode())
    out.write(("--%s\r\nContent-Disposition: form-data; name=\"file\"; filename=\"%s\"\r\nContent-Type: application/pdf\r\n\r\n" % (boundary, filename)).encode())
    out.write(content)
    out.write(("\r\n--%s--\r\n" % boundary).encode())
    return out.getvalue(), "multipart/form-data; boundary=%s" % boundary


class BridgeCase(unittest.TestCase):
    wait_seconds = 10
    token_ttl = 3600

    def setUp(self):
        self.fake = fake_lexroom.FakeLexroom(token_ttl=self.token_ttl)
        self.dir = tempfile.mkdtemp()
        self.start_bridge()

    def start_bridge(self, state_dir=None, **kw):
        self.session = lb.LexroomSession(self.fake.app_url, self.fake.email, self.fake.password)
        self.state = lb.State(os.path.join(state_dir or self.dir, "state.sqlite"))
        tmp = os.path.join(self.dir, "tmp")
        os.makedirs(tmp, exist_ok=True)
        opts = dict(wait_seconds=self.wait_seconds, poll_interval=0.05)
        opts.update(kw)
        self.bridge = lb.Bridge(lb.LibraryClient(self.fake.api_url, self.session), self.state, tmp, **opts)
        self.server = lb.make_server(self.bridge, LOCAL_TOKEN, 0)
        self.port = self.server.server_address[1]
        threading.Thread(target=self.server.serve_forever, kwargs={"poll_interval": 0.02}, daemon=True).start()

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.fake.close()
        shutil.rmtree(self.dir, ignore_errors=True)

    def post(self, content=PDF, rel="Rossi vs Bianchi/Atti/citazione.pdf", root="Clienti", token=LOCAL_TOKEN, digest=None,
             key=None, size=None, extra_fields=()):
        digest = digest or hashlib.sha256(content).hexdigest()
        fields = [("relative_path", rel), ("root_folder", root), ("sha256", digest), ("size", str(len(content) if size is None else size)),
                  ("mtime", "2026-01-01T00:00:00.000Z"), ("original_filename", rel.split("/")[-1])] + list(extra_fields)
        body, ctype = multipart(fields, content, rel.split("/")[-1])
        headers = {"Content-Type": ctype, "Idempotency-Key": key or digest}
        if token:
            headers["Authorization"] = "Bearer " + token
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=30)
        conn.request("POST", "/v1/ingest", body=body, headers=headers)
        r = conn.getresponse()
        data = r.read()
        conn.close()
        return r.status, (json.loads(data) if data else {}), r.getheader("Retry-After")

    def library_calls(self):
        return [c for c in self.fake.calls if c["path"].startswith("/v1/library")]


class HappyPath(BridgeCase):
    def test_upload_flow_matches_contract(self):
        status, body, _ = self.post()
        self.assertEqual((status, body["status"]), (201, "created"))
        signed, = self.fake.api_calls("/v1/library/document_signed_uri")
        self.assertEqual(signed["payload"], {"documents": ["citazione.pdf"]})
        self.assertEqual(signed["client_type"], "app_lex")
        self.assertEqual(signed["content_type"], "application/json")
        self.assertTrue(signed["auth"].startswith("Bearer ") and len(signed["auth"]) > 20)
        put, = self.fake.puts
        self.assertEqual(self.fake.object_bytes(put["name"]), PDF)
        self.assertEqual(put["headers"]["Content-Type"], "application/pdf")
        self.assertNotIn("Authorization", put["headers"])
        up, = self.fake.uploads
        self.assertEqual(up["document"], {"document_type": "MISC", "filename": put["name"], "download_filename": put["name"]})
        self.assertEqual(up["folder_path"], "Rossi vs Bianchi/Atti")
        uuid.UUID(up["correlation_id"])
        self.assertGreaterEqual(len(self.fake.api_calls("/v1/library/upload_status")), 2)
        self.assertEqual(self.fake.logins, 1)

    def test_upload_headers_are_sent_exactly(self):
        self.fake.upload_headers = {"Content-Type": "application/octet-stream", "x-goog-meta-a": "b"}
        self.assertEqual(self.post()[0], 201)
        sent = {k.lower(): v for k, v in self.fake.puts[0]["headers"].items()}
        self.assertEqual(sent["content-type"], "application/octet-stream")
        self.assertEqual(sent["x-goog-meta-a"], "b")

    def test_file_in_root_has_no_folder_path(self):
        self.assertEqual(self.post(rel="memoria.pdf")[0], 201)
        self.assertNotIn("folder_path", self.fake.uploads[0])

    def test_binary_content_with_boundary_like_bytes_and_multi_chunk(self):
        content = os.urandom(3 * 1024 * 1024 + 17) + b"\r\n--lexroom-test-bound\r\n--\r\n\r\n" + os.urandom(1000)
        self.assertEqual(self.post(content=content)[0], 201)
        self.assertEqual(self.fake.object_bytes(self.fake.puts[0]["name"]), content)

    def test_unicode_names_are_normalised(self):
        rel = "Caffe\u0301/pe\u0301rizia.pdf"           # NFD, as macOS reports it
        self.assertEqual(self.post(rel=rel)[0], 201)
        self.assertEqual(self.fake.uploads[0]["folder_path"], "Caff\u00e9")
        self.assertEqual(self.fake.api_calls("/v1/library/document_signed_uri")[0]["payload"]["documents"], ["p\u00e9rizia.pdf"])


class Dedup(BridgeCase):
    def test_same_content_is_not_uploaded_twice(self):
        self.assertEqual(self.post()[0], 201)
        before = len(self.fake.calls)
        status, body, _ = self.post(rel="Verdi/copia.pdf")
        self.assertEqual((status, body["status"]), (200, "duplicate"))
        self.assertEqual(len(self.fake.calls), before)

    def test_dedup_survives_restart(self):
        self.assertEqual(self.post()[0], 201)
        self.server.shutdown(); self.server.server_close()
        self.start_bridge()
        self.assertEqual(self.post()[1]["status"], "duplicate")
        self.assertEqual(len(self.fake.uploads), 1)

    def test_concurrent_same_content_uploads_once(self):
        results = []
        threads = [threading.Thread(target=lambda i=i: results.append(self.post(rel="X/%d.pdf" % i)[0])) for i in range(4)]
        [t.start() for t in threads]; [t.join() for t in threads]
        self.assertTrue(all(r in (200, 201) for r in results), results)
        self.assertEqual(len(self.fake.uploads), 1)

    def test_exists_is_treated_as_duplicate(self):
        self.fake.status_for = lambda cid, n: "EXISTS"
        status, body, _ = self.post()
        self.assertEqual((status, body["status"]), (200, "duplicate"))
        self.assertEqual(self.post(rel="again.pdf")[1]["status"], "duplicate")
        self.assertEqual(len(self.fake.uploads), 1)


class Rejections(BridgeCase):
    def test_wrong_local_token_is_401_and_touches_nothing(self):
        self.assertEqual(self.post(token="wrong")[0], 401)
        self.assertEqual(self.post(token=None)[0], 401)
        self.assertEqual(self.fake.calls, [])
        self.assertEqual(self.fake.logins, 0)

    def test_heic_is_permanent_415_without_calling_lexroom(self):
        status, body, _ = self.post(content=b"heic", rel="Foto/img.HEIC")
        self.assertEqual(status, 415)
        self.assertIn("not supported", body["message"])
        self.assertEqual(self.fake.calls, [])

    def test_type_rejected_by_lexroom_is_415(self):
        status, _, _ = self.post(content=b"x", rel="Foto/readme.xyz")
        self.assertEqual(status, 415)
        self.assertEqual(self.fake.uploads, [])

    def test_hash_and_size_mismatch(self):
        self.assertEqual(self.post(digest="0" * 64)[0], 422)
        self.assertEqual(self.post(size=3)[0], 422)
        self.assertEqual(self.post(key="1" * 64)[0], 400)
        self.assertEqual(self.post(content=b"", rel="e.pdf")[0], 422)
        self.assertEqual(self.fake.calls, [])
        self.assertEqual(os.listdir(os.path.join(self.dir, "tmp")), [])

    def test_bad_relative_paths(self):
        for rel in ("../x.pdf", "a/../../x.pdf", "/abs/x.pdf"):
            self.assertEqual(self.post(rel=rel)[0], 400, rel)

    def test_empty_and_failed_are_permanent(self):
        for st in ("EMPTY", "FAILED"):
            self.fake.status_for = lambda cid, n, st=st: st
            status, body, _ = self.post(content=st.encode(), rel="Z/%s.pdf" % st)
            self.assertEqual(status, 422, st)
        status, body, _ = self.post(content=b"EMPTY", rel="Z/again.pdf")
        self.assertEqual(status, 422)       # failures are not remembered as uploaded
        self.assertEqual(len(self.fake.uploads), 3)

    def test_failed_registration_is_not_remembered_as_submitted(self):
        real = self.bridge.library.register
        calls = []
        def flaky(*a):
            calls.append(1)
            if len(calls) == 1:
                raise lb.BridgeError(502, "boom")
            return real(*a)
        self.bridge.library.register = flaky
        self.assertEqual(self.post()[0], 502)
        self.assertIsNone(self.state.get(hashlib.sha256(PDF).hexdigest()))
        self.assertEqual(self.post()[0], 201)

    def test_non_https_storage_url_is_refused(self):
        with self.assertRaises(lb.BridgeError):
            self.bridge.library.put_file("http://example.com/x", __file__, 1, None, "application/pdf")

    def test_storage_failure_is_transient(self):
        self.fake.storage_status = 403
        self.assertEqual(self.post()[0], 502)
        self.assertEqual(self.fake.uploads, [])
        self.fake.storage_status = 200
        self.assertEqual(self.post()[0], 201)


class Auth(BridgeCase):
    def test_relogin_on_401(self):
        self.assertEqual(self.post()[0], 201)
        self.fake.revoke_tokens()
        self.assertEqual(self.post(content=b"%PDF second", rel="B/b.pdf")[0], 201)
        self.assertEqual(self.fake.logins, 2)

    def test_concurrent_401s_share_one_relogin(self):
        self.assertEqual(self.post()[0], 201)
        self.fake.revoke_tokens()
        results = []
        threads = [threading.Thread(target=lambda i=i: results.append(self.post(content=b"%%PDF %d" % i, rel="C/%d.pdf" % i)[0])) for i in range(3)]
        [t.start() for t in threads]; [t.join() for t in threads]
        self.assertEqual(results, [201, 201, 201])
        self.assertEqual(self.fake.logins, 2)

    def test_wrong_lexroom_password_is_transient_503_and_leaks_nothing(self):
        self.session = lb.LexroomSession(self.fake.app_url, self.fake.email, "wrong-password-xyz")
        self.bridge.library.session = self.session
        status, body, _ = self.post()
        self.assertEqual(status, 503)
        self.assertIn("cannot log in", body["message"])
        self.assertNotIn("wrong-password-xyz", json.dumps(body))
        self.assertNotIn(self.fake.email, json.dumps(body))
        self.assertEqual(self.fake.api_calls("/v1/library/document_signed_uri"), [])

    def test_persistent_401_gives_up_after_one_relogin(self):
        original = self.fake.valid_tokens
        class Never(set):
            def add(self, x): pass
        self.fake.valid_tokens = Never()
        status, _, _ = self.post()
        self.assertEqual(status, 503)
        self.assertEqual(len(self.fake.api_calls("/v1/library/document_signed_uri")), 2)

    def test_login_check_fails_for_bad_credentials(self):
        bad = lb.LexroomSession(self.fake.app_url, self.fake.email, "nope")
        with self.assertRaises(lb.LoginError):
            bad.token()


class ShortLivedTokens(BridgeCase):
    token_ttl = 200      # inside the 300 s refresh margin: every request logs in again

    def test_token_refreshed_before_expiry(self):
        self.assertEqual(self.post()[0], 201)
        self.assertEqual(self.post(content=b"%PDF other", rel="Q/q.pdf")[0], 201)
        self.assertGreater(self.fake.logins, 1)


class SlowIndexing(BridgeCase):
    wait_seconds = 0.4

    def test_slow_indexing_returns_retryable_then_resumes_without_reupload(self):
        release = threading.Event()
        self.fake.status_for = lambda cid, n: "SUCCEEDED" if release.is_set() else "PROCESSING"
        status, body, retry = self.post()
        self.assertEqual((status, body["status"], retry), (503, "pending", "30"))
        release.set()
        time.sleep(0.5)
        status, body, _ = self.post()
        self.assertIn(status, (200, 201))
        self.assertEqual(len(self.fake.uploads), 1)
        self.assertEqual(len(self.fake.puts), 1)

    def test_resume_after_bridge_restart(self):
        release = threading.Event()
        self.fake.status_for = lambda cid, n: "SUCCEEDED" if release.is_set() else "PROCESSING"
        self.assertEqual(self.post()[0], 503)
        self.server.shutdown(); self.server.server_close()
        release.set()
        self.start_bridge()                                   # same state db, new process
        status, body, _ = self.post()
        self.assertIn(status, (200, 201))
        self.assertEqual(len(self.fake.uploads), 1)
        self.assertEqual(len(self.fake.api_calls("/v1/library/document_signed_uri")), 1)

    def test_failure_after_timeout_is_delivered_once(self):
        release = threading.Event()
        self.fake.status_for = lambda cid, n: "FAILED" if release.is_set() else "PROCESSING"
        self.assertEqual(self.post()[0], 503)
        release.set()
        time.sleep(0.5)
        self.assertEqual(self.post()[0], 422)
        self.assertEqual(len(self.fake.uploads), 1)


class Targets(unittest.TestCase):
    def test_library_target(self):
        self.assertEqual(lb.library_target("A/B/c.pdf", "Root", False), ("c.pdf", "A/B"))
        self.assertEqual(lb.library_target("A/B/c.pdf", "Root", True), ("c.pdf", "Root/A/B"))
        self.assertEqual(lb.library_target("c.pdf", "Root", False), ("c.pdf", ""))
        name, folder = lb.library_target("/".join("d%d" % i for i in range(12)) + "/c.pdf", "R", False)
        self.assertEqual(len(folder.split("/")), lb.MAX_FOLDER_DEPTH)
        for bad in ("", "..", "a/../b.pdf", "/etc/x.pdf", "a\x01/b.pdf"):
            with self.assertRaises(lb.BridgeError):
                lb.library_target(bad, "R", False)

    def test_extract_status_shapes(self):
        self.assertEqual(lb.extract_status({"c": {"status": "SUCCEEDED"}}, "c"), "SUCCEEDED")
        self.assertEqual(lb.extract_status({"statuses": {"c": "FAILED"}}, "c"), "FAILED")
        self.assertEqual(lb.extract_status({"results": [{"correlation_id": "c", "status": "EXISTS"}]}, "c"), "EXISTS")
        self.assertIsNone(lb.extract_status({"other": {"status": "SUCCEEDED"}}, "c"))

    def test_find_access_token(self):
        self.assertEqual(lb.find_access_token({"user": {"accessToken": "t"}}), "t")
        self.assertEqual(lb.find_access_token({"accessToken": "t"}), "t")
        self.assertIsNone(lb.find_access_token({}))

    def test_remote_endpoints_must_be_https(self):
        with self.assertRaises(SystemExit):
            lb.checked_base_url("http://api.lexroom.ai", "x")
        self.assertEqual(lb.checked_base_url("https://api.lexroom.ai/", "x"), "https://api.lexroom.ai")
        lb.checked_base_url("http://localhost:9", "x")


class Cli(unittest.TestCase):
    def test_missing_environment_is_reported_by_name_only(self):
        env = {k: v for k, v in os.environ.items() if not k.startswith("LEXROOM_")}
        old = os.environ.copy()
        os.environ.clear(); os.environ.update(env)
        os.environ["LEXROOM_PASSWORD"] = "secret-should-not-print"
        err = io.StringIO()
        import contextlib
        try:
            with contextlib.redirect_stderr(err):
                self.assertEqual(lb.main(["--port", "0"]), 2)
        finally:
            os.environ.clear(); os.environ.update(old)
        self.assertIn("LEXROOM_EMAIL", err.getvalue())
        self.assertIn("LEXROOM_BRIDGE_TOKEN", err.getvalue())
        self.assertNotIn("secret-should-not-print", err.getvalue())

    def test_binds_to_loopback_only(self):
        server = lb.make_server(None, "t", 0)
        try:
            self.assertEqual(server.server_address[0], "127.0.0.1")
        finally:
            server.server_close()


if __name__ == "__main__":
    unittest.main()
