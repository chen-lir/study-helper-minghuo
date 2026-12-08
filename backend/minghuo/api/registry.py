from hmac import compare_digest, digest
from uuid import UUID

from sqlalchemy import (
    Column,
    DateTime,
    LargeBinary,
    MetaData,
    Table,
    Uuid,
    func,
    select,
)
from sqlalchemy.dialects.postgresql import insert
from sqlalchemy.engine import Engine

metadata = MetaData()
installations = Table(
    "installations",
    metadata,
    Column("install_id", Uuid, primary_key=True),
    Column("secret_digest", LargeBinary, nullable=False),
    Column(
        "created_at", DateTime(timezone=True), nullable=False, server_default=func.now()
    ),
    Column(
        "last_seen_at",
        DateTime(timezone=True),
        nullable=False,
        server_default=func.now(),
    ),
    Column("revoked_at", DateTime(timezone=True)),
)


class Registry:
    def __init__(self, engine: Engine, pepper: bytes):
        self.engine = engine
        self.pepper = pepper

    def digest(self, install_id: UUID, secret: bytes) -> bytes:
        return digest(self.pepper, install_id.bytes + secret, "sha256")

    def register(self, install_id: UUID, secret: bytes) -> int:
        candidate = self.digest(install_id, secret)
        with self.engine.begin() as db:
            created = db.execute(
                insert(installations)
                .values(install_id=install_id, secret_digest=candidate)
                .on_conflict_do_nothing(index_elements=[installations.c.install_id])
                .returning(installations.c.install_id)
            ).scalar_one_or_none()
            if created is not None:
                return 201
            return 200 if self._verify(db, install_id, candidate) else 401

    def authenticate(self, install_id: UUID, secret: bytes) -> bool:
        with self.engine.begin() as db:
            return self.authenticate_in_transaction(db, install_id, secret)

    def authenticate_in_transaction(self, db, install_id: UUID, secret: bytes) -> bool:
        return self._verify(db, install_id, self.digest(install_id, secret))

    def _verify(self, db, install_id: UUID, candidate: bytes) -> bool:
        scope = installations.c.install_id == install_id
        row = db.execute(
            select(installations.c.secret_digest, installations.c.revoked_at)
            .where(scope)
            .with_for_update()
        ).one_or_none()
        expected = bytes(row.secret_digest) if row else bytes(32)
        matches = compare_digest(expected, candidate)
        if not matches or row is None or row.revoked_at is not None:
            return False
        db.execute(installations.update().where(scope).values(last_seen_at=func.now()))
        return True

    def ready(self) -> None:
        with self.engine.connect() as db:
            db.execute(select(installations.c.install_id).limit(0))
