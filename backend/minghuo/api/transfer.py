from hashlib import sha256
from hmac import compare_digest
from time import monotonic

from anyio import fail_after, from_thread
from sqlalchemy import func, select

from .deletion_storage import tombstone
from .documents import documents
from .pipeline_storage import PART_SIZE, jobs, packages, source_parts
from .registry import installations


class TransferError(Exception):
    def __init__(self, status: int, code: str):
        super().__init__(code)
        self.status = status
        self.code = code


def scope(table, install_id, doc_id):
    return (table.c.install_id == install_id) & (table.c.doc_id == doc_id)


def receive(db, install_id, doc_id, length, digest, stream):
    lock_key = int.from_bytes(install_id.bytes[:8], byteorder="big", signed=True)
    if not db.scalar(select(func.pg_try_advisory_xact_lock(lock_key))):
        raise TransferError(409, "REQUEST_IN_PROGRESS")
    path = scope(documents, install_id, doc_id)
    doc = (
        db.execute(select(documents).where(path).with_for_update(nowait=True))
        .mappings()
        .one_or_none()
    )
    if doc is None:
        if tombstone(db, install_id, doc_id) is not None:
            raise TransferError(410, "DOCUMENT_DELETED")
        raise TransferError(404, "DOCUMENT_NOT_FOUND")
    if doc["state"] == "deleting":
        raise TransferError(409, "DELETE_PENDING")
    if length != doc["validated_upload_size"] or digest != doc["sha256"]:
        raise TransferError(422, "DIGEST_MISMATCH")
    state = doc["state"]
    if state not in (
        "awaiting_upload",
        "queued",
        "parsing",
        "graphing",
        "ready",
        "failed",
    ):
        raise TransferError(409, "DOCUMENT_STATE_CONFLICT")

    replay = state != "awaiting_upload"
    hasher = sha256()
    pending = bytearray()
    position = total = 0
    deadline = monotonic() + 300

    async def read():
        remaining = deadline - monotonic()
        if remaining <= 0:
            raise TimeoutError
        with fail_after(min(30, remaining)):
            return await anext(stream, None)

    def write(data):
        nonlocal position
        db.execute(
            source_parts.insert().values(
                install_id=install_id,
                doc_id=doc_id,
                part_no=position,
                bytes=data,
            )
        )
        position += 1

    while (chunk := from_thread.run(read)) is not None:
        total += len(chunk)
        if total > length:
            raise TransferError(422, "DIGEST_MISMATCH")
        hasher.update(chunk)
        if replay:
            continue
        view = memoryview(chunk)
        while view:
            take = min(PART_SIZE - len(pending), len(view))
            pending.extend(view[:take])
            view = view[take:]
            if len(pending) == PART_SIZE:
                write(bytes(pending))
                pending.clear()
    if total != length or not compare_digest(hasher.hexdigest(), digest):
        raise TransferError(422, "DIGEST_MISMATCH")
    # Serialize final authorization with revocation without holding the installation lock during I/O.
    active = db.execute(
        select(installations.c.install_id)
        .where(
            installations.c.install_id == install_id,
            installations.c.revoked_at.is_(None),
        )
        .with_for_update(read=True)
    ).scalar_one_or_none()
    if active is None:
        raise TransferError(401, "INVALID_CREDENTIALS")
    if replay:
        return 200, state
    if pending:
        write(bytes(pending))
    db.execute(jobs.insert().values(install_id=install_id, doc_id=doc_id, revision=1))
    db.execute(
        documents.update()
        .where(path)
        .values(state="queued", stage="queued", updated_at=func.now())
    )
    return 202, "queued"


def assemble_source(db, doc):
    parts = db.execute(
        select(source_parts.c.part_no, source_parts.c.bytes)
        .where(scope(source_parts, doc["install_id"], doc["doc_id"]))
        .order_by(source_parts.c.part_no)
    )
    source = bytearray()
    for ordinal, row in enumerate(parts):
        if (
            row.part_no != ordinal
            or len(source) + len(row.bytes) > doc["validated_upload_size"]
        ):
            raise TransferError(503, "SOURCE_CORRUPT")
        source.extend(row.bytes)
    if (
        len(source) != doc["validated_upload_size"]
        or sha256(source).hexdigest() != doc["sha256"]
    ):
        raise TransferError(503, "SOURCE_CORRUPT")
    return bytes(source)


def read_index(db, install_id, doc_id, revision):
    doc = db.execute(
        select(documents.c.state, documents.c.revision).where(
            scope(documents, install_id, doc_id)
        )
    ).one_or_none()
    if doc is None:
        if tombstone(db, install_id, doc_id) is not None:
            raise TransferError(410, "DOCUMENT_DELETED")
        raise TransferError(404, "DOCUMENT_NOT_FOUND")
    if doc.state == "deleting":
        raise TransferError(409, "DELETE_PENDING")
    if doc.state != "ready":
        raise TransferError(409, "INDEX_NOT_READY")
    if revision != doc.revision:
        raise TransferError(409, "STALE_REVISION")
    package = (
        db.execute(
            select(packages).where(
                scope(packages, install_id, doc_id), packages.c.revision == revision
            )
        )
        .mappings()
        .one_or_none()
    )
    if package is None:
        raise TransferError(409, "INDEX_NOT_READY")
    return package
