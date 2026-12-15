import hashlib
import importlib

import pytest
from fastapi.testclient import TestClient

TOKEN = "test-token-placeholder"


@pytest.fixture()
def client(tmp_path, monkeypatch):
    monkeypatch.setenv("LEXROOM_MOCK_TOKEN", TOKEN)
    monkeypatch.setenv("MOCK_DATA_DIR", str(tmp_path))
    monkeypatch.delenv("MOCK_FAIL_FIRST", raising=False)
    import app
    importlib.reload(app)
    return TestClient(app.app)


def post(client, content=b"hello", token=TOKEN, path="Rossi/a.pdf", matter="Rossi", digest=None, key=None):
    digest = digest or hashlib.sha256(content).hexdigest()
    headers = {"Idempotency-Key": key or digest}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    data = {"sha256": digest, "relative_path": path, "root_folder": "Clienti", "original_filename": path.split("/")[-1],
            "size": str(len(content)), "mtime": "2026-01-01T00:00:00Z"}
    if matter:
        data["client_or_matter"] = matter
    return client.post("/v1/ingest", data=data, files={"file": ("a.pdf", content, "application/pdf")}, headers=headers)


def test_auth(client):
    assert post(client, token=None).status_code == 401
    assert post(client, token="wrong").status_code == 401
    assert post(client).status_code == 201


def test_dedupe_by_hash_and_html_grouping(client):
    assert post(client).json()["status"] == "created"
    assert post(client, path="Bianchi/copy.pdf", matter="Bianchi").json()["status"] == "duplicate"
    assert post(client, content=b"other", path="Verdi/x.pdf", matter="Verdi").status_code == 201
    page = client.get("/").text
    assert "Clienti / Rossi" in page and "Clienti / Verdi" in page
    assert "2 unique document(s)" in page
    docs = client.get("/v1/documents", headers={"Authorization": f"Bearer {TOKEN}"}).json()
    assert len(docs) == 2
    assert len(docs[hashlib.sha256(b"hello").hexdigest()]["sources"]) == 2


def test_rejects_bad_hash_and_mismatched_idempotency_key(client):
    assert post(client, digest="0" * 64).status_code == 422
    assert post(client, key="1" * 64).status_code == 400


def test_html_escapes_and_fail_first(client, monkeypatch):
    post(client, content=b"x", path="<script>alert(1)</script>/a.pdf", matter="<script>")
    assert "<script>alert" not in client.get("/").text
    monkeypatch.setenv("MOCK_FAIL_FIRST", "2")
    assert post(client, content=b"flaky", path="F/f.pdf", matter="F").status_code == 503
    assert post(client, content=b"flaky", path="F/f.pdf", matter="F").status_code == 503
    assert post(client, content=b"flaky", path="F/f.pdf", matter="F").status_code == 201


def test_same_bytes_at_another_path_appends_source_and_resend_updates_it(client):
    assert post(client).status_code == 201
    assert post(client, path="Bianchi/copy.pdf", matter="Bianchi").status_code == 200
    assert post(client, path="Bianchi/moved.pdf", matter="Bianchi").status_code == 200
    # same path again (e.g. only mtime changed): still one source for that path
    assert post(client, path="Bianchi/moved.pdf", matter="Bianchi").status_code == 200
    digest = hashlib.sha256(b"hello").hexdigest()
    docs = client.get("/v1/documents", headers={"Authorization": f"Bearer {TOKEN}"}).json()
    assert len(docs) == 1
    assert sorted(s["relative_path"] for s in docs[digest]["sources"]) == ["Bianchi/copy.pdf", "Bianchi/moved.pdf", "Rossi/a.pdf"]
    page = client.get("/").text
    assert "Clienti / Rossi" in page and "Clienti / Bianchi" in page
    assert "1 unique document(s)" in page


def test_fail_first_is_per_path(client, monkeypatch):
    monkeypatch.setenv("MOCK_FAIL_FIRST", "1")
    assert post(client, content=b"same", path="A/a.pdf", matter="A").status_code == 503
    assert post(client, content=b"same", path="B/b.pdf", matter="B").status_code == 503
    assert post(client, content=b"same", path="A/a.pdf", matter="A").status_code == 201
    assert post(client, content=b"same", path="B/b.pdf", matter="B").status_code == 200
