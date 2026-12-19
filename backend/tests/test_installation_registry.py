import asyncio
import gzip
import io
import json
import os
import secrets
from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
from pathlib import Path
from threading import Event, Thread
from time import monotonic, sleep
from uuid import uuid4

import pytest
from alembic import command
from alembic.config import Config
from fastapi.testclient import TestClient
from PIL import Image, ImageDraw, ImageFont
from sqlalchemy import create_engine, func, make_url, select, text
from starlette.requests import ClientDisconnect
from test_parser import docx_bytes, pdf_bytes

from minghuo.api import app as api
from minghuo.api.app import create_app, database_url, load_pepper
from minghuo.api.deletion import purge_deletions
from minghuo.api.deletion_storage import deleted_documents, try_document_lock
from minghuo.api.documents import documents
from minghuo.api.explanation_storage import (
    evidence,
    explanation_receipts,
    revoked_epochs,
)
from minghuo.api.pipeline_storage import jobs, packages, retry_receipts, source_parts
from minghuo.api.registry import Registry, installations
from minghuo.worker import analysis
from minghuo.worker.__main__ import clean_in_background
from minghuo.worker.analysis import AnalysisError, claim, finish, run_one


@pytest.fixture
def registry_db(monkeypatch):
    value = os.environ.get("MINGHUO_TEST_DATABASE_URL")
    if not value:
        pytest.skip(
            "MINGHUO_TEST_DATABASE_URL must point to a PostgreSQL 16 test instance"
        )
    url = make_url(value)
    root = create_engine(url, hide_parameters=True)
    schema = f"minghuo_test_{uuid4().hex}"
    assert root.dialect.name == "postgresql"
    with root.begin() as db:
        db.execute(text(f"CREATE SCHEMA {schema}"))
    scoped = url.update_query_dict({"options": f"-csearch_path={schema}"})
    monkeypatch.setenv("DATABASE_URL", scoped.render_as_string(hide_password=False))
    monkeypatch.setenv("TOKEN_PEPPER", secrets.token_hex(32))
    config = Config(str(Path(__file__).resolve().parents[1] / "alembic.ini"))

    engine = create_engine(database_url(), hide_parameters=True)
    try:
        with TestClient(create_app()) as client:
            assert client.get("/v1/health/live").status_code == 200
            assert client.get("/v1/health/ready").status_code == 503
        command.upgrade(config, "head")
        command.upgrade(config, "head")
        yield engine
    finally:
        engine.dispose()
        with root.begin() as db:
            db.execute(text(f"DROP SCHEMA {schema} CASCADE"))
        root.dispose()


def headers(install_id, secret):
    return {"X-Installation-Id": str(install_id), "Authorization": f"Bearer {secret}"}


def test_document_deletion_waits_for_readers_and_is_scoped(registry_db):
    install_id, other_id, doc_id = uuid4(), uuid4(), uuid4()
    auth = headers(install_id, secrets.token_hex(32))
    outsider = headers(other_id, secrets.token_hex(32))
    source = docx_bytes("<w:p><w:r><w:t>Synthetic evidence</w:t></w:r></w:p>")
    digest = sha256(source).hexdigest()
    path = f"/v1/documents/{doc_id}"
    metadata = {
        "displayName": "synthetic.docx",
        "format": "docx",
        "sizeBytes": len(source),
        "sha256": digest,
        "consentVersion": "v1",
    }
    model_started, model_finished = Event(), Event()

    async def blocked_summary(texts):
        model_started.set()
        assert await asyncio.to_thread(model_finished.wait, 10)
        return [{"text": "Synthetic summary", "evidenceSpanIds": [next(iter(texts))]}]

    with TestClient(create_app(summary_model=blocked_summary)) as client:
        assert (
            client.put(f"/v1/installations/{install_id}", headers=auth).status_code
            == 201
        )
        assert (
            client.put(f"/v1/installations/{other_id}", headers=outsider).status_code
            == 201
        )
        assert client.put(path, headers=auth, json=metadata).status_code == 201
        assert (
            client.put(
                path + "/source",
                headers={**auth, "X-Content-SHA256": digest},
                content=source,
            ).status_code
            == 202
        )
        assert run_one(registry_db)
        index = path + "/index?revision=1"
        preview = path + "/anchors/paragraph-1/preview?revision=1"
        status = path + "/deletion"
        assert client.get(index, headers=auth).status_code == 200
        assert client.delete(path, headers=outsider).status_code == 404
        assert client.get(status, headers=auth).status_code == 404
        with ThreadPoolExecutor(max_workers=1) as executor:
            explanation = executor.submit(
                client.post,
                path + "/explanations",
                headers=auth,
                json={
                    "requestId": str(uuid4()),
                    "kind": "summary",
                    "revision": 1,
                    "location": {"anchorId": "paragraph-1"},
                },
            )
            try:
                assert model_started.wait(5)
                accepted = client.delete(path, headers=auth)
                assert accepted.status_code == 202
                pending = accepted.json()
                assert pending["state"] == "deleting"
                assert client.delete(path, headers=auth).json() == pending
                purge_deletions(registry_db)
                assert client.get(status, headers=auth).json() == pending
                assert client.get(status, headers=outsider).status_code == 404
                for endpoint in (path, index, preview):
                    assert client.get(endpoint, headers=auth).status_code == 409
                listing = client.get("/v1/documents", headers=auth).json()
                assert not listing["items"]
                assert client.put(path, headers=auth, json=metadata).status_code == 409
            finally:
                model_finished.set()
            assert explanation.result(timeout=5).status_code == 409

        with registry_db.begin() as db:
            db.execute(text("ALTER TABLE deleted_documents ADD CHECK (false)"))
        purge_deletions(registry_db)
        assert client.get(status, headers=auth).json() == {
            **pending,
            "errorCode": "DELETION_RETRY_PENDING",
        }
        with registry_db.begin() as db:
            assert db.scalar(select(func.count()).select_from(source_parts)) > 0
            assert (
                db.scalar(select(func.count()).select_from(explanation_receipts)) == 1
            )
            db.execute(
                text(
                    "ALTER TABLE deleted_documents DROP CONSTRAINT deleted_documents_check"
                )
            )
        purge_deletions(registry_db)
        result = client.get(status, headers=auth).json()
        assert result["state"] == "deleted"
        assert result["receiptId"] == pending["operationId"]
        assert result["completedAt"] < result["expiresAt"]
        again = client.delete(path, headers=auth)
        assert again.status_code == 200
        assert again.json() == result
        for endpoint in (path, index, preview):
            assert client.get(endpoint, headers=auth).status_code == 410
            assert client.get(endpoint, headers=outsider).status_code == 404
        assert client.put(path, headers=auth, json=metadata).status_code == 410

        with registry_db.connect() as db:
            for table in (
                documents,
                source_parts,
                jobs,
                packages,
                retry_receipts,
                evidence,
                explanation_receipts,
                revoked_epochs,
            ):
                assert db.scalar(select(func.count()).select_from(table)) == 0
            row = db.execute(select(deleted_documents)).mappings().one()
            assert (row["expires_at"] - row["completed_at"]).days >= 7


def reserve_batch(client, auth, count):
    source = docx_bytes("<w:p><w:r><w:t>Synthetic deletion sample</w:t></w:r></w:p>")
    metadata = {
        "displayName": "sample.docx",
        "format": "docx",
        "sizeBytes": len(source),
        "sha256": sha256(source).hexdigest(),
        "consentVersion": "v1",
    }
    installation = auth["X-Installation-Id"]
    assert (
        client.put(f"/v1/installations/{installation}", headers=auth).status_code == 201
    )
    paths = [f"/v1/documents/{uuid4()}" for _ in range(count)]
    for path in paths:
        assert client.put(path, headers=auth, json=metadata).status_code == 201
    return paths, source


def test_cleanup_advances_past_a_full_page_of_busy_readers(registry_db):
    owner = uuid4()
    auth = headers(owner, secrets.token_hex(32))
    with TestClient(create_app()) as client:
        paths, _ = reserve_batch(client, auth, 21)
        with registry_db.begin() as reader:
            for path in paths[:-1]:
                assert try_document_lock(
                    reader, owner, api.parse_id(path.rsplit("/", 1)[1]), shared=True
                )
            for path in paths:
                assert client.delete(path, headers=auth).status_code == 202
            purge_deletions(registry_db)
            assert client.get(paths[-1], headers=auth).status_code == 410
            assert reader.scalar(select(func.count()).select_from(documents)) == 20
        purge_deletions(registry_db)
        with registry_db.connect() as db:
            assert db.scalar(select(func.count()).select_from(deleted_documents)) == 21


@pytest.mark.skipif(
    os.getenv("MINGHUO_DELETE_TIMING") != "1", reason="opt-in deletion timing run"
)
def test_deletion_latency_under_load(registry_db, monkeypatch):
    auth = headers(uuid4(), secrets.token_hex(32))
    release, stopping = Event(), Event()
    parsing, previewing, generating = Event(), Event(), Event()

    def hold_result(operation, entered):
        def wrapped(*args, **kwargs):
            result = operation(*args, **kwargs)
            entered.set()
            assert release.wait(30)
            return result

        return wrapped

    async def model(texts):
        generating.set()
        assert await asyncio.to_thread(release.wait, 30)
        return [{"text": "Synthetic summary", "evidenceSpanIds": [next(iter(texts))]}]

    with (
        TestClient(create_app(summary_model=model)) as client,
        ThreadPoolExecutor(max_workers=3) as pool,
    ):
        paths, source = reserve_batch(client, auth, 24)
        upload = {**auth, "X-Content-SHA256": sha256(source).hexdigest()}
        for path in paths:
            assert (
                client.put(path + "/source", headers=upload, content=source).status_code
                == 202
            )
            if path != paths[-1]:
                assert run_one(registry_db)

        monkeypatch.setattr(analysis, "parse", hold_result(analysis.parse, parsing))
        monkeypatch.setattr(
            api, "render_preview", hold_result(api.render_preview, previewing)
        )
        worker = pool.submit(run_one, registry_db)
        preview = pool.submit(
            client.get,
            paths[0] + "/anchors/paragraph-1/preview?revision=1",
            headers=auth,
        )
        summary = pool.submit(
            client.post,
            paths[1] + "/explanations",
            headers=auth,
            json={
                "requestId": str(uuid4()),
                "kind": "summary",
                "revision": 1,
                "location": {"anchorId": "paragraph-1"},
            },
        )
        cleaner = Thread(target=clean_in_background, args=(registry_db, stopping))
        cleaner.start()
        try:
            assert all(event.wait(10) for event in (parsing, previewing, generating))
            started = {}
            operations = {}
            for path in paths:
                started[path] = monotonic()
                accepted = client.delete(path, headers=auth)
                assert accepted.status_code == 202
                operations[path] = accepted.json()["operationId"]
            # Simulate losing the DELETE response and retrying over a new client.
            with TestClient(create_app()) as reconnect:
                replay = reconnect.delete(paths[2], headers=auth)
                assert replay.json()["operationId"] == operations[paths[2]]
            release.set()
            assert worker.result(timeout=5)
            assert preview.result(timeout=5).status_code == 409
            assert summary.result(timeout=5).status_code == 409
            pending = set(paths)
            durations = []
            while pending:
                assert monotonic() - min(started.values()) < 90, "Deletion timed out"
                for path in list(pending):
                    reply = client.get(path + "/deletion", headers=auth)
                    assert reply.status_code == 200
                    status = reply.json()
                    assert status["operationId"] == operations[path]
                    if status["state"] == "deleted":
                        durations.append(monotonic() - started[path])
                        pending.remove(path)
                if pending:
                    sleep(0.5)
        finally:
            release.set()
            stopping.set()
            cleaner.join(timeout=5)
        assert not cleaner.is_alive()
        with registry_db.connect() as db:
            for table in (
                documents,
                jobs,
                source_parts,
                packages,
                evidence,
                explanation_receipts,
                retry_receipts,
                revoked_epochs,
            ):
                assert db.scalar(select(func.count()).select_from(table)) == 0
            assert db.scalar(
                select(func.count()).select_from(deleted_documents)
            ) == len(paths)
        assert len(durations) == len(paths)
        p95 = sorted(durations)[-2]  # nearest rank for 24 observations
        print(f"Deletion samples={len(paths)} p95={p95:.3f}s max={max(durations):.3f}s")
        assert p95 <= 60


def test_registration_replay_scope_and_revocation(registry_db):
    first, second = uuid4(), uuid4()
    first_secret, second_secret = secrets.token_hex(32), secrets.token_hex(32)
    path = f"/v1/installations/{first}"
    with TestClient(create_app()) as client:
        assert client.get("/v1/health/ready").status_code == 200
        created = client.put(path, headers=headers(first, first_secret))
        assert created.status_code == 201
        assert created.content == b""
        assert created.headers["x-request-id"]
        assert client.put(path, headers=headers(first, first_secret)).status_code == 200
        assert (
            client.put(
                f"/v1/installations/{second}", headers=headers(second, second_secret)
            ).status_code
            == 201
        )
        rejected = client.put(path, headers=headers(first, second_secret))
        assert rejected.status_code == 401
        assert rejected.json()["requestId"] == rejected.headers["x-request-id"]
        assert rejected.headers["cache-control"] == "no-store"
        assert (
            client.put(path, headers=headers(second, second_secret)).status_code == 401
        )
        assert (
            client.put(
                path, headers=headers(first, first_secret), content=b"x"
            ).status_code
            == 400
        )

        store = Registry(registry_db, load_pepper())
        assert store.authenticate(first, bytes.fromhex(first_secret))
        assert not store.authenticate(first, bytes.fromhex(second_secret))
        with registry_db.begin() as db:
            row = db.execute(
                select(installations).where(installations.c.install_id == first)
            ).one()
            assert len(row.secret_digest) == 32
            assert bytes(row.secret_digest) != bytes.fromhex(first_secret)
            db.execute(
                installations.update()
                .where(installations.c.install_id == first)
                .values(revoked_at=func.now())
            )
        assert not store.authenticate(first, bytes.fromhex(first_secret))
        assert client.put(path, headers=headers(first, first_secret)).status_code == 401
        assert store.authenticate(second, bytes.fromhex(second_secret))


def test_concurrent_registration_creates_one_record(registry_db):
    install_id = uuid4()
    secret = secrets.token_bytes(32)
    store = Registry(registry_db, load_pepper())
    with ThreadPoolExecutor(max_workers=6) as pool:
        statuses = list(
            pool.map(lambda _: store.register(install_id, secret), range(12))
        )
    assert sorted(statuses) == [200] * 11 + [201]
    with registry_db.connect() as db:
        assert db.scalar(select(func.count()).select_from(installations)) == 1


def test_document_reservation_is_scoped_and_idempotent(registry_db):
    first, second = uuid4(), uuid4()
    first_headers = headers(first, secrets.token_hex(32))
    second_headers = headers(second, secrets.token_hex(32))
    doc_id = uuid4()
    path = f"/v1/documents/{doc_id}"
    info = {
        "displayName": "/private/library/教材.pdf",
        "format": "pdf",
        "sizeBytes": 1234,
        "sha256": secrets.token_hex(32),
        "consentVersion": "v1",
    }
    with TestClient(create_app()) as client:
        assert (
            client.put(f"/v1/installations/{first}", headers=first_headers).status_code
            == 201
        )
        assert (
            client.put(
                f"/v1/installations/{second}", headers=second_headers
            ).status_code
            == 201
        )
        assert client.put(path, json=info).status_code == 401
        created = client.put(path, headers=first_headers, json=info)
        assert created.status_code == 201
        assert created.json()["displayName"] == "教材.pdf"
        assert created.json()["state"] == "awaiting_upload"
        replay = client.put(path, headers=first_headers, json=info)
        assert replay.status_code == 200
        assert replay.json() == created.json()
        assert (
            client.put(
                path, headers=first_headers, json=dict(info, sizeBytes=1)
            ).status_code
            == 409
        )
        assert client.get(path, headers=second_headers).status_code == 404
        assert client.get("/v1/documents", headers=second_headers).json()["items"] == []
        other = client.put(
            path, headers=second_headers, json=dict(info, displayName="另一份.pdf")
        )
        assert other.status_code == 201
        assert (
            client.get(path, headers=second_headers).json()["displayName"]
            == "另一份.pdf"
        )

        item = client.get(path, headers=first_headers)
        cached = client.get(
            path, headers=dict(first_headers, **{"If-None-Match": item.headers["ETag"]})
        )
        assert cached.status_code == 304
        assert cached.content == b""
        assert (
            client.put(
                f"/v1/documents/{uuid4()}", headers=first_headers, json=info
            ).status_code
            == 201
        )
        first_page = client.get("/v1/documents?limit=1", headers=first_headers).json()
        next_page = client.get(
            "/v1/documents",
            params={"limit": 1, "cursor": first_page["nextCursor"]},
            headers=first_headers,
        ).json()
        assert len(first_page["items"]) == len(next_page["items"]) == 1
        assert first_page["items"][0]["id"] != next_page["items"][0]["id"]
        assert next_page["nextCursor"] is None
        assert (
            client.get("/v1/documents?limit=51", headers=first_headers).status_code
            == 422
        )
        assert (
            client.put(
                path, headers=first_headers, content=b"x" * (256 * 1024 + 1)
            ).status_code
            == 413
        )
        assert (
            client.put(
                path, headers=first_headers, json=dict(info, sha256="invalid")
            ).status_code
            == 422
        )
        assert (
            client.get(path, headers=headers(first, secrets.token_hex(32))).status_code
            == 401
        )


@pytest.mark.parametrize(
    ("kind", "source"),
    [
        ("pdf", pdf_bytes()),
        ("pdf", None),
        (
            "docx",
            docx_bytes(
                "<w:p><w:r><w:t>学习资料 Example</w:t></w:r></w:p>",
                {"word/unused.bin": b"z" * (2 * 1024 * 1024)},
            ),
        ),
    ],
)
def test_upload_and_background_index(registry_db, kind, source):
    if source is None:
        font_path = os.environ.get("MINGHUO_TEST_OCR_FONT")
        if not font_path or not os.environ.get("MINGHUO_TEST_TESSERACT"):
            pytest.skip("Real Tesseract and a CJK font are required")
        with Image.new("RGB", (1700, 1000), "white") as image:
            ImageDraw.Draw(image).multiline_text(
                (100, 150),
                "Synthetic reading example\n明惑中文识别测试",
                fill="black",
                font=ImageFont.truetype(font_path, 64),
                spacing=60,
            )
            result = io.BytesIO()
            image.save(result, "PDF", resolution=200)
        source = result.getvalue()
    install_id, other_id, doc_id = uuid4(), uuid4(), uuid4()
    auth = headers(install_id, secrets.token_hex(32))
    outsider = headers(other_id, secrets.token_hex(32))
    path = f"/v1/documents/{doc_id}"
    source_digest = sha256(source).hexdigest()
    upload_headers = dict(auth, **{"X-Content-SHA256": source_digest})
    metadata = {
        "displayName": f"fixture.{kind}",
        "format": kind,
        "sizeBytes": len(source),
        "sha256": source_digest,
        "consentVersion": "v1",
    }
    with TestClient(create_app()) as client:
        assert (
            client.put(f"/v1/installations/{install_id}", headers=auth).status_code
            == 201
        )
        assert (
            client.put(f"/v1/installations/{other_id}", headers=outsider).status_code
            == 201
        )
        assert client.put(path, headers=auth, json=metadata).status_code == 201
        assert client.get(path + "/index?revision=1", headers=auth).status_code == 409
        bad = source[:-1] + bytes([source[-1] ^ 1])
        assert (
            client.put(
                path + "/source", headers=upload_headers, content=bad
            ).status_code
            == 422
        )
        with registry_db.connect() as db:
            assert db.scalar(select(func.count()).select_from(source_parts)) == 0
            assert db.scalar(select(func.count()).select_from(jobs)) == 0
        assert (
            client.put(
                path + "/source",
                headers=dict(outsider, **{"X-Content-SHA256": source_digest}),
                content=source,
            ).status_code
            == 404
        )

        def interrupted():
            yield source[: min(len(source) - 1, 1048576)]
            raise ClientDisconnect

        truncated = client.put(
            path + "/source",
            headers=dict(upload_headers, **{"Content-Length": str(len(source))}),
            content=interrupted(),
        )
        assert truncated.status_code == 408
        with registry_db.connect() as db:
            assert db.scalar(select(func.count()).select_from(source_parts)) == 0
            assert db.scalar(select(func.count()).select_from(jobs)) == 0

        chunks = (source[i : i + 16384] for i in range(0, len(source), 16384))
        streamed = dict(upload_headers, **{"Content-Length": str(len(source))})
        first = client.put(path + "/source", headers=streamed, content=chunks)
        assert first.status_code == 202, first.content
        assert (
            client.put(
                path + "/source", headers=upload_headers, content=source
            ).status_code
            == 200
        )
        assert client.get(path, headers=auth).json()["state"] == "queued"
        with registry_db.connect() as db:
            assert (
                db.scalar(select(func.count()).select_from(source_parts))
                == (len(source) + 1048575) // 1048576
            )
            assert db.scalar(select(func.count()).select_from(jobs)) == 1

        first_claim = claim(registry_db)
        assert first_claim is not None
        assert claim(registry_db) is None
        with registry_db.begin() as db:
            db.execute(jobs.update().values(lease_until=func.now()))
        assert run_one(registry_db, os.environ.get("MINGHUO_TEST_TESSERACT"))
        assert not finish(
            registry_db, first_claim, package=(b"stale", source_digest, 5)
        )

        response = client.get(path + "/index?revision=1", headers=auth)
        assert response.status_code == 200, response.content
        raw = gzip.decompress(response.content)
        assert response.headers["X-Index-SHA256"] == sha256(raw).hexdigest()
        index = json.loads(raw)
        assert index["docId"] == str(doc_id)
        assert index["revision"] == 1
        assert index["postings"]
        assert client.get(path, headers=auth).json()["state"] == "ready"
        assert (
            client.get(path + "/index?revision=1", headers=outsider).status_code == 404
        )
        assert client.get(path + "/index?revision=2", headers=auth).status_code == 409
        assert (
            client.get(
                path + "/index?revision=1",
                headers=dict(auth, **{"If-None-Match": response.headers["ETag"]}),
            ).status_code
            == 304
        )

        anchor = index["anchors"][0]
        assert "anchorText" not in anchor
        route = path + f"/anchors/{anchor['id']}/preview"
        assert client.get(route + "?revision=2", headers=auth).status_code == 409
        assert client.get(route + "?revision=1", headers=outsider).status_code == 404
        assert (
            client.get(
                path + "/anchors/page-999/preview?revision=1", headers=auth
            ).status_code
            == 404
        )
        preview = client.get(route + "?revision=1", headers=auth)
        assert preview.status_code == 200, preview.content
        assert preview.headers["Cache-Control"] == "no-store"
        assert preview.headers["X-Content-Type-Options"] == "nosniff"
        if kind == "pdf":
            assert preview.headers["Content-Type"] == "image/png"
            with Image.open(io.BytesIO(preview.content)) as image:
                assert max(image.size) == 1600
        else:
            assert preview.json()["paragraphOrdinal"] == 1
            assert preview.json()["text"] == "学习资料 Example"
            assert preview.json()["truncated"] is False

        with registry_db.begin() as db:
            db.execute(
                installations.update()
                .where(installations.c.install_id == install_id)
                .values(revoked_at=func.now())
            )
        assert client.get(route + "?revision=1", headers=auth).status_code == 401


def test_manual_analysis_retry_is_scoped_and_idempotent(registry_db):
    owner, outsider, doc_id = uuid4(), uuid4(), uuid4()
    auth = headers(owner, secrets.token_hex(32))
    other = headers(outsider, secrets.token_hex(32))
    source = pdf_bytes()
    digest = sha256(source).hexdigest()
    base = f"/v1/documents/{doc_id}"
    url = base + "/retry"
    pending_request = {"requestId": str(uuid4())}
    retry_request = {"requestId": str(uuid4())}
    with TestClient(create_app()) as client:
        assert client.put(f"/v1/installations/{owner}", headers=auth).status_code == 201
        assert (
            client.put(f"/v1/installations/{outsider}", headers=other).status_code
            == 201
        )
        assert (
            client.put(
                base,
                headers=auth,
                json={
                    "displayName": "fixture.pdf",
                    "format": "pdf",
                    "sizeBytes": len(source),
                    "sha256": digest,
                    "consentVersion": "v1",
                },
            ).status_code
            == 201
        )
        assert client.post(url, json=retry_request).status_code == 401
        assert (
            client.post(url, headers=auth, json={"requestId": "invalid"}).status_code
            == 422
        )
        assert client.post(url, headers=other, json=pending_request).status_code == 404
        response = client.post(url, headers=auth, json=pending_request)
        assert response.status_code == 202
        assert response.json() == {"state": "awaiting_upload"}
        assert (
            client.put(
                base + "/source",
                headers=dict(auth, **{"X-Content-SHA256": digest}),
                content=source,
            ).status_code
            == 202
        )

        with registry_db.begin() as db:
            db.execute(jobs.update().values(attempt=3))
        exhausted = claim(registry_db)
        assert exhausted is not None
        assert finish(
            registry_db,
            exhausted,
            error=AnalysisError("PARSER_TIMEOUT", retryable=True),
        )
        status = client.get(base, headers=auth).json()
        assert (status["state"], status["retryable"], status["errorCode"]) == (
            "failed",
            True,
            "PARSER_TIMEOUT",
        )
        assert client.post(url, headers=auth, json=pending_request).json() == {
            "state": "awaiting_upload"
        }
        assert client.get(base, headers=auth).json()["state"] == "failed"

        with ThreadPoolExecutor(max_workers=4) as pool:
            replies = list(
                pool.map(
                    lambda _: client.post(url, headers=auth, json=retry_request),
                    range(4),
                )
            )
        assert all(
            reply.status_code == 202 and reply.json() == {"state": "queued"}
            for reply in replies
        )
        assert (
            client.post(url, headers=auth, json={"requestId": str(uuid4())}).status_code
            == 409
        )
        assert not finish(registry_db, exhausted, package=(b"old", digest, 3))
        with registry_db.connect() as db:
            assert db.scalar(select(func.count()).select_from(jobs)) == 1
            assert db.scalar(select(jobs.c.attempt)) == 0
            assert db.scalar(select(source_parts.c.bytes)) == source

        claimed = claim(registry_db)
        assert claimed is not None and claimed["claim_fence"] > exhausted["claim_fence"]
        assert finish(registry_db, claimed, error=AnalysisError("INVALID_DOCUMENT"))
        status = client.get(base, headers=auth).json()
        assert status["retryable"] is False
        assert client.post(url, headers=auth, json=retry_request).json() == {
            "state": "queued"
        }
        assert (
            client.post(url, headers=auth, json={"requestId": str(uuid4())}).status_code
            == 409
        )
        assert client.get(base, headers=auth).json()["state"] == "failed"


def test_summary_requires_authorized_position_and_valid_evidence(registry_db):
    owner, stranger, doc_id = uuid4(), uuid4(), uuid4()
    auth = headers(owner, secrets.token_hex(32))
    other = headers(stranger, secrets.token_hex(32))
    source = docx_bytes(
        "<w:p><w:r><w:t>原文要点和证据</w:t></w:r></w:p><w:p><w:r><w:t>不同段落内容</w:t></w:r></w:p>"
    )
    digest = sha256(source).hexdigest()
    base = f"/v1/documents/{doc_id}"
    request = {
        "requestId": str(uuid4()),
        "kind": "summary",
        "revision": 1,
        "location": {"anchorId": "paragraph-1"},
    }
    calls = []
    forged = False

    async def model(texts):
        calls.append(texts)
        return [
            {
                "text": "这是合成验证要点。",
                "evidenceSpanIds": ["span-2" if forged else next(iter(texts))],
            }
        ]

    async def detail_model(texts):
        return [
            {
                "label": "sourceExplanation",
                "text": "这是原文中的依据。",
                "evidenceSpanIds": [next(iter(texts))],
            },
            {
                "label": "supplement",
                "text": "这是补充背景。",
                "evidenceSpanIds": ["span-1"] if forged else [],
            },
        ]

    questions = []
    entered_model, release_model = Event(), Event()

    async def question_model(texts, *, question, history):
        questions.append((texts, question, history))
        if question == "等待中的合成问题":
            entered_model.set()
            assert await asyncio.to_thread(release_model.wait, 8)
        return [
            {
                "label": "sourceExplanation",
                "text": "合成追问回答",
                "evidenceSpanIds": [next(iter(texts))],
            }
        ]

    with TestClient(
        create_app(
            summary_model=model,
            detail_model=detail_model,
            question_model=question_model,
        )
    ) as client:
        for install, credentials in ((owner, auth), (stranger, other)):
            assert (
                client.put(
                    f"/v1/installations/{install}", headers=credentials
                ).status_code
                == 201
            )
        assert (
            client.put(
                base,
                headers=auth,
                json={
                    "displayName": "fixture.docx",
                    "format": "docx",
                    "sizeBytes": len(source),
                    "sha256": digest,
                    "consentVersion": "v1",
                },
            ).status_code
            == 201
        )
        assert (
            client.put(
                base + "/source",
                headers=dict(auth, **{"X-Content-SHA256": digest}),
                content=source,
            ).status_code
            == 202
        )
        assert run_one(registry_db)
        url = base + "/explanations"
        assert client.post(url, json=request).status_code == 401
        assert client.post(url, headers=other, json=request).status_code == 404
        assert (
            client.post(
                url, headers=auth, json=dict(request, question="local fixture")
            ).status_code
            == 422
        )
        assert (
            client.post(url, headers=auth, json=dict(request, revision=2)).status_code
            == 409
        )
        assert (
            client.post(
                url,
                headers=auth,
                json=dict(
                    request,
                    location={
                        "anchorId": "paragraph-1",
                        "spanIds": ["span-2"],
                    },
                ),
            ).status_code
            == 422
        )
        value = client.post(url, headers=auth, json=request)
        assert value.status_code == 200, value.content
        assert value.json()["references"][0]["quote"] == "原文要点和证据"
        assert value.json()["bullets"][0]["evidenceSpanIds"] == ["span-1"]
        assert client.post(url, headers=auth, json=request).json() == value.json()
        assert (
            client.post(
                url,
                headers=auth,
                json=dict(request, location={"anchorId": "paragraph-2"}),
            ).json()["code"]
            == "REPLAY_MISMATCH"
        )
        assert calls == [{"span-1": "原文要点和证据"}]

        forged = True
        failed_summary = dict(request, requestId=str(uuid4()))
        assert (
            client.post(url, headers=auth, json=failed_summary).json()["code"]
            == "INVALID_MODEL_RESPONSE"
        )

        forged = False
        changed = dict(failed_summary, location={"anchorId": "paragraph-2"})
        assert (
            client.post(url, headers=auth, json=changed).json()["code"]
            == "REPLAY_MISMATCH"
        )
        recovered = client.post(url, headers=auth, json=failed_summary)
        assert recovered.status_code == 200
        assert (
            client.post(url, headers=auth, json=failed_summary).json()
            == recovered.json()
        )
        with registry_db.begin() as db:
            db.execute(evidence.delete())
        assert (
            client.post(
                url, headers=auth, json=dict(request, requestId=str(uuid4()))
            ).status_code
            == 200
        )

        detail = dict(request, requestId=str(uuid4()), kind="detail")
        value = client.post(url, headers=auth, json=detail)
        assert value.status_code == 200, value.content
        assert value.json()["kind"] == "detail"
        assert value.json()["bullets"] == []
        assert [section["label"] for section in value.json()["answerSections"]] == [
            "sourceExplanation",
            "supplement",
        ]
        assert value.json()["references"][0]["anchorId"] == "paragraph-1"
        assert client.post(url, headers=auth, json=detail).json() == value.json()
        assert (
            client.post(url, headers=auth, json=dict(detail, kind="summary")).json()[
                "code"
            ]
            == "REPLAY_MISMATCH"
        )
        forged = True
        failed_detail = dict(detail, requestId=str(uuid4()))
        invalid = client.post(url, headers=auth, json=failed_detail)
        assert invalid.status_code == 503
        assert invalid.json()["code"] == "INVALID_MODEL_RESPONSE"
        forged = False
        assert client.post(url, headers=auth, json=failed_detail).status_code == 200

        history = [{"role": "user", "text": "之前的问题"}]
        question = dict(
            request,
            requestId=str(uuid4()),
            kind="question",
            question="这段讲了什么？",
            chatEpoch=str(uuid4()),
            history=history,
        )
        answer = client.post(url, headers=auth, json=question)
        assert answer.status_code == 200, answer.content
        assert answer.json()["kind"] == "question"
        assert answer.json()["references"][0]["anchorId"] == "paragraph-1"
        assert client.post(url, headers=auth, json=question).json() == answer.json()
        assert (
            client.post(
                url, headers=auth, json=dict(question, question="另一道题")
            ).json()["code"]
            == "REPLAY_MISMATCH"
        )
        assert (
            client.post(
                url, headers=auth, json=dict(question, chatEpoch=None)
            ).status_code
            == 422
        )
        too_long = [{"role": "user", "text": "x" * 1100}] * 6
        assert (
            client.post(
                url, headers=auth, json=dict(question, history=too_long)
            ).status_code
            == 422
        )
        assert (
            client.post(
                url,
                headers=auth,
                json=dict(question, history=[{"role": "system", "text": "fixture"}]),
            ).status_code
            == 422
        )
        assert client.post(url, headers=other, json=question).status_code == 404
        assert questions == [({"span-1": "原文要点和证据"}, "这段讲了什么？", history)]

        old_epoch = question["chatEpoch"]
        clear_url = base + f"/chat-receipts?epoch={old_epoch}"
        assert client.delete(clear_url, headers=other).status_code == 404
        assert (
            client.delete(
                base + "/chat-receipts?epoch=invalid", headers=auth
            ).status_code
            == 422
        )
        assert client.delete(clear_url, headers=auth).status_code == 204
        assert client.delete(clear_url, headers=auth).status_code == 204
        assert (
            client.post(url, headers=auth, json=question).json()["code"]
            == "CHAT_EPOCH_REVOKED"
        )
        assert client.post(url, headers=auth, json=request).status_code == 200

        waiting = dict(
            question,
            requestId=str(uuid4()),
            chatEpoch=str(uuid4()),
            question="等待中的合成问题",
        )
        with ThreadPoolExecutor(max_workers=1) as pool:
            task = pool.submit(client.post, url, headers=auth, json=waiting)
            try:
                assert entered_model.wait(5)
                assert (
                    client.delete(
                        base + f"/chat-receipts?epoch={waiting['chatEpoch']}",
                        headers=auth,
                    ).status_code
                    == 204
                )
            finally:
                release_model.set()
            assert task.result(timeout=8).json()["code"] == "CHAT_EPOCH_REVOKED"
        with registry_db.connect() as db:
            assert (
                db.scalar(
                    select(func.count())
                    .select_from(explanation_receipts)
                    .where(explanation_receipts.c.chat_epoch.is_not(None))
                )
                == 0
            )
        assert (
            client.post(
                url,
                headers=auth,
                json=dict(question, requestId=str(uuid4()), chatEpoch=str(uuid4())),
            ).status_code
            == 200
        )
