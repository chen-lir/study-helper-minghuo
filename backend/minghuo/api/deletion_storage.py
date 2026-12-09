from hashlib import sha256

from sqlalchemy import Column, DateTime, Table, Uuid, func, select

from .pipeline_storage import scope
from .registry import metadata

deleted_documents = Table(
    "deleted_documents",
    metadata,
    *scope(),
    Column("operation_id", Uuid, nullable=False),
    Column("completed_at", DateTime(timezone=True), nullable=False),
    Column("expires_at", DateTime(timezone=True), nullable=False),
)


def document_lock_key(install_id, doc_id):
    key = sha256(b"minghuo/document/" + install_id.bytes + doc_id.bytes).digest()
    return int.from_bytes(key[:8], "big", signed=True)


def try_document_lock(db, install_id, doc_id, *, shared):
    key = document_lock_key(install_id, doc_id)
    lock = (
        func.pg_try_advisory_xact_lock_shared
        if shared
        else func.pg_try_advisory_xact_lock
    )
    return db.scalar(select(lock(key)))


def acquire_reader(engine, install_id, doc_id):
    connection = engine.connect()
    try:
        if try_document_lock(connection, install_id, doc_id, shared=True):
            return connection
    except BaseException:
        connection.close()
        raise
    connection.close()
    return None


def tombstone(db, install_id, doc_id):
    table = deleted_documents.c
    return (
        db.execute(
            select(deleted_documents).where(
                table.install_id == install_id,
                table.doc_id == doc_id,
                table.expires_at > func.clock_timestamp(),
            )
        )
        .mappings()
        .one_or_none()
    )
