from sqlalchemy import func, select

from .documents import RETRYABLE_ANALYSIS_ERRORS, documents
from .pipeline_storage import jobs, retry_receipts
from .registry import installations
from .transfer import TransferError, scope


def retry_analysis(db, install_id, doc_id, request_id):
    # Keep the worker lock order for a document that already has a job.
    job_path = scope(jobs, install_id, doc_id)
    job = (
        db.execute(
            select(jobs)
            .where(job_path)
            .order_by(jobs.c.revision.desc())
            .limit(1)
            .with_for_update()
        )
        .mappings()
        .one_or_none()
    )
    document_path = scope(documents, install_id, doc_id)
    document = (
        db.execute(select(documents).where(document_path).with_for_update())
        .mappings()
        .one_or_none()
    )
    active = db.scalar(
        select(installations.c.install_id)
        .where(
            installations.c.install_id == install_id,
            installations.c.revoked_at.is_(None),
        )
        .with_for_update(read=True)
    )
    if active is None:
        raise TransferError(401, "INVALID_CREDENTIALS")
    if document is None:
        raise TransferError(404, "DOCUMENT_NOT_FOUND")
    if document["state"] == "deleted":
        raise TransferError(410, "DOCUMENT_DELETED")
    if document["state"] == "deleting":
        raise TransferError(409, "DOCUMENT_STATE_CONFLICT")

    prior = db.scalar(
        select(retry_receipts.c.result).where(
            scope(retry_receipts, install_id, doc_id),
            retry_receipts.c.request_id == request_id,
        )
    )
    if prior is not None:
        return prior

    if document["state"] == "awaiting_upload":
        remember(db, install_id, doc_id, request_id, "awaiting_upload")
        return "awaiting_upload"
    if (
        document["state"] != "failed"
        or document["error_code"] not in RETRYABLE_ANALYSIS_ERRORS
        or job is None
        or job["state"] != "failed"
        or job["revision"] != document["revision"] + 1
    ):
        raise TransferError(409, "DOCUMENT_STATE_CONFLICT")

    db.execute(
        jobs.update()
        .where(job_path, jobs.c.revision == job["revision"])
        .values(
            state="queued",
            attempt=0,
            lease_until=None,
            next_run_at=func.clock_timestamp(),
        )
    )
    db.execute(
        documents.update()
        .where(document_path)
        .values(
            state="queued",
            stage="queued",
            error_code=None,
            updated_at=func.clock_timestamp(),
        )
    )
    remember(db, install_id, doc_id, request_id, "queued")
    return "queued"


def remember(db, install_id, doc_id, request_id, state):
    db.execute(
        retry_receipts.insert().values(
            install_id=install_id,
            doc_id=doc_id,
            request_id=request_id,
            result=state,
        )
    )
