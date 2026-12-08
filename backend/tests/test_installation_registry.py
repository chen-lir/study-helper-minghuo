import os
import secrets
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from uuid import uuid4

import pytest
from alembic import command
from alembic.config import Config
from fastapi.testclient import TestClient
from sqlalchemy import create_engine, func, make_url, select, text

from minghuo.api.app import create_app, database_url, load_pepper
from minghuo.api.registry import Registry, installations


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
