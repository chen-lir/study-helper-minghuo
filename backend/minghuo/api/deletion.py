from datetime import timedelta
from uuid import uuid4

from sqlalchemy import func, select, text, tuple_
from sqlalchemy.dialects.postgresql import insert
from sqlalchemy.exc import SQLAlchemyError

from .deletion_storage import deleted_documents, tombstone, try_document_lock
from .documents import documents
from .explanation_storage import evidence, explanation_receipts, revoked_epochs
from .pipeline_storage import jobs, packages, retry_receipts, source_parts
from .registry import installations
from .transfer import TransferError, scope


def request_deletion(db, install_id, doc_id):
    path = scope(documents, install_id, doc_id)
    row = (
        db.execute(
            select(documents).where(path).with_for_update(key_share=True, nowait=True)
        )
        .mappings()
        .one_or_none()
    )
    if (
        db.scalar(
            select(installations.c.install_id).where(
                installations.c.install_id == install_id,
                installations.c.revoked_at.is_(None),
            )
        )
        is None
    ):
        raise TransferError(401, "INVALID_CREDENTIALS")
    if row is None:
        old = tombstone(db, install_id, doc_id)
        if old is None:
            raise TransferError(404, "DOCUMENT_NOT_FOUND")
        return 200, completed(old)
    operation = row["deletion_id"]
    if operation is None:
        operation = uuid4()
        db.execute(
            documents.update()
            .where(path)
            .values(
                deletion_id=operation,
                state="deleting",
                stage="deleting",
                fence=documents.c.fence + 1,
                error_code=None,
                updated_at=func.clock_timestamp(),
            )
        )
    return 202, pending(operation, row["error_code"] if row["deletion_id"] else None)


def deletion_status(db, install_id, doc_id):
    row = db.execute(
        select(documents.c.deletion_id, documents.c.error_code).where(
            scope(documents, install_id, doc_id)
        )
    ).one_or_none()
    if row is not None and row.deletion_id is not None:
        return pending(row.deletion_id, row.error_code)
    previous = tombstone(db, install_id, doc_id)
    if previous is not None:
        return completed(previous)
    raise TransferError(404, "DOCUMENT_NOT_FOUND")


def pending(operation, error):
    result = {"operationId": str(operation), "state": "deleting"}
    if error is not None:
        result["errorCode"] = error
    return result


def completed(row):
    return {
        "operationId": str(row["operation_id"]),
        "receiptId": str(row["operation_id"]),
        "state": "deleted",
        "completedAt": row["completed_at"].isoformat(),
        "expiresAt": row["expires_at"].isoformat(),
    }


def purge_deletions(engine):
    with engine.begin() as db:
        db.execute(
            deleted_documents.delete().where(
                deleted_documents.c.expires_at <= func.clock_timestamp()
            )
        )
        cutoff = db.scalar(select(func.clock_timestamp()))
    for install_id, doc_id in deletion_candidates(engine, cutoff):
        try:
            purge_document(engine, install_id, doc_id)
        except SQLAlchemyError as error:
            if getattr(getattr(error, "orig", None), "sqlstate", None) == "55P03":
                continue
            with engine.begin() as db:
                db.execute(text("SET LOCAL lock_timeout = '1500ms'"))
                db.execute(
                    documents.update()
                    .where(
                        scope(documents, install_id, doc_id),
                        documents.c.state == "deleting",
                    )
                    .values(error_code="DELETION_RETRY_PENDING", updated_at=func.now())
                )


def deletion_candidates(engine, cutoff):
    # Advance past busy readers without holding a connection during each purge.
    columns = documents.c
    order = (columns.updated_at, columns.install_id, columns.doc_id)
    query = (
        select(*order)
        .where(columns.state == "deleting", columns.updated_at <= cutoff)
        .order_by(*order)
        .limit(20)
    )
    cursor = None
    while True:
        page = query if cursor is None else query.where(tuple_(*order) > cursor)
        with engine.connect() as db:
            rows = db.execute(page).all()
        if not rows:
            return
        for row in rows:
            yield row.install_id, row.doc_id
        cursor = tuple(rows[-1])


def purge_document(engine, install_id, doc_id):
    with engine.begin() as db:
        db.execute(text("SET LOCAL lock_timeout = '1500ms'"))
        if not try_document_lock(db, install_id, doc_id, shared=False):
            return False
        # Workers lock jobs before accessing their documents.
        job_scope = scope(jobs, install_id, doc_id)
        db.execute(select(jobs.c.revision).where(job_scope).with_for_update()).all()
        doc_scope = scope(documents, install_id, doc_id)
        operation = db.scalar(
            select(documents.c.deletion_id)
            .where(
                doc_scope,
                documents.c.state == "deleting",
            )
            .with_for_update()
        )
        if operation is None:
            return False
        for table in (
            source_parts,
            jobs,
            packages,
            retry_receipts,
            evidence,
            explanation_receipts,
            revoked_epochs,
        ):
            db.execute(table.delete().where(scope(table, install_id, doc_id)))
        db.execute(
            deleted_documents.delete().where(
                scope(deleted_documents, install_id, doc_id),
                deleted_documents.c.expires_at <= func.clock_timestamp(),
            )
        )
        db.execute(
            insert(deleted_documents).values(
                install_id=install_id,
                doc_id=doc_id,
                operation_id=operation,
                completed_at=func.clock_timestamp(),
                expires_at=func.clock_timestamp() + timedelta(days=7),
            )
        )
        db.execute(documents.delete().where(doc_scope))
        return True
