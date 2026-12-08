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
