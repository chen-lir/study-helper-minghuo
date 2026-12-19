import gzip
import json
from datetime import timedelta
from hashlib import sha256
from io import BytesIO
from typing import Annotated, Literal
from uuid import UUID

from pydantic import BaseModel, ConfigDict, Field, StringConstraints, model_validator
from sqlalchemy import func, select
from sqlalchemy.dialects.postgresql import insert
from sqlalchemy.exc import SQLAlchemyError

from .deletion_storage import tombstone, try_document_lock
from .documents import get_document
from .explanation_storage import evidence, revoked_epochs
from .explanation_storage import explanation_receipts as receipts
from .transfer import TransferError, assemble_source, read_index, scope

SpanId = Annotated[str, StringConstraints(pattern=r"^span-[1-9][0-9]{0,5}$")]


class Location(BaseModel):
    model_config = ConfigDict(extra="forbid")
    anchorId: str = Field(pattern=r"^(page|paragraph)-[1-9][0-9]{0,5}$")
    spanIds: list[SpanId] = Field(default_factory=list, max_length=6)


class HistoryMessage(BaseModel):
    model_config = ConfigDict(extra="forbid")
    role: Literal["user", "assistant"]
    text: str = Field(min_length=1, max_length=2000)


class ExplanationRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")
    requestId: UUID
    revision: int = Field(ge=1, le=999_999_999, strict=True)
    kind: Literal["summary", "detail", "question"]
    location: Location
    chatEpoch: UUID | None = None
    question: str | None = Field(default=None, max_length=2000)
    history: list[HistoryMessage] = Field(default_factory=list, max_length=6)

    @model_validator(mode="after")
    def check_question_fields(self):
        supplied = self.model_fields_set.intersection(
            ("question", "history", "chatEpoch")
        )
        if self.kind != "question":
            if supplied:
                raise ValueError("question fields require question kind")
            return self
        if (
            not self.question
            or not self.question.strip()
            or self.chatEpoch is None
            or self.chatEpoch.int == 0
        ):
            raise ValueError("a question and chat epoch are required")
        if sum(len(item.text) for item in self.history) > 6000 or any(
            not item.text.strip() for item in self.history
        ):
            raise ValueError("invalid history")
        self.question = self.question.strip()
        return self


def load_anchor(db, install_id, doc_id, request):
    package = read_index(db, install_id, doc_id, request.revision)
    try:
        length = package["byte_length"]
        if package["schema_version"] != 1 or not 0 < length <= 32 * 1024 * 1024:
            raise ValueError("index bounds")
        with gzip.GzipFile(fileobj=BytesIO(package["payload"])) as stream:
            raw = stream.read(length + 1)
        if len(raw) != length or sha256(raw).hexdigest() != package["digest"]:
            raise ValueError("index integrity")
        index = json.loads(raw)
        if index["docId"] != str(doc_id) or index["revision"] != request.revision:
            raise ValueError("index identity")
        anchor = next(
            (
                item
                for item in index["anchors"]
                if item["id"] == request.location.anchorId
            ),
            None,
        )
        wanted = list(dict.fromkeys(request.location.spanIds))
        available = [
            span["id"]
            for span in index["spans"]
            if span["anchorId"] == request.location.anchorId
        ]
    except (OSError, EOFError, ValueError, TypeError, KeyError) as exc:
        raise TransferError(503, "PARSER_UNAVAILABLE") from exc
    if anchor is None:
        raise TransferError(404, "ANCHOR_NOT_FOUND")
    if not available or any(item not in available for item in wanted):
        raise TransferError(422, "INVALID_LOCATION")
    return anchor, wanted or available[:6]


def reserve_explanation(db, install_id, doc_id, request):
    ensure_epoch_current(db, install_id, doc_id, request.chatEpoch)
    anchor, ids = load_anchor(db, install_id, doc_id, request)
    now = db.scalar(select(func.clock_timestamp()))
    document = scope(receipts, install_id, doc_id)
    key = document & (receipts.c.request_id == request.requestId)
    excluded = (
        set() if request.kind == "question" else {"chatEpoch", "question", "history"}
    )
    fingerprint = sha256(request.model_dump_json(exclude=excluded).encode()).hexdigest()
    db.execute(receipts.delete().where(document, receipts.c.expires_at <= now))
    current = db.execute(select(receipts).where(key)).mappings().one_or_none()
    if current:
        if current["fingerprint"] != fingerprint:
            raise TransferError(409, "REPLAY_MISMATCH")
        if current["result"] is None:
            raise TransferError(409, "REQUEST_IN_PROGRESS")
        if current["result"] != {"retryableFailure": True}:
            return current["result"], None
        # Authentication serializes reservations for this installation.
        db.execute(receipts.delete().where(key))

    texts = dict(
        db.execute(
            select(evidence.c.span_id, evidence.c.text).where(
                scope(evidence, install_id, doc_id),
                evidence.c.revision == request.revision,
                evidence.c.anchor_id == request.location.anchorId,
                evidence.c.span_id.in_(ids),
            )
        ).all()
    )
    legacy = None
    if not texts:
        doc = get_document(db, install_id, doc_id)
        if (
            doc is None
            or doc["state"] != "ready"
            or doc["revision"] != request.revision
        ):
            raise TransferError(409, "STALE_REVISION")
        legacy = (doc["format"], assemble_source(db, doc))
    elif set(texts) != set(ids):
        raise TransferError(503, "PARSER_UNAVAILABLE")
    expires = now + timedelta(seconds=35 if request.kind == "summary" else 60)
    db.execute(
        receipts.insert().values(
            install_id=install_id,
            doc_id=doc_id,
            request_id=request.requestId,
            fingerprint=fingerprint,
            chat_epoch=request.chatEpoch,
            expires_at=expires,
        )
    )
    return None, (key, expires, anchor, ids, texts, legacy)


def mark_retryable_failure(engine, key, expires):
    try:
        with engine.begin() as db:
            db.execute(
                receipts.update()
                .where(
                    key, receipts.c.expires_at == expires, receipts.c.result.is_(None)
                )
                .values(result={"retryableFailure": True})
            )
    except SQLAlchemyError:
        # The original reservation will expire if the database is unavailable.
        return


def finish_explanation(db, key, expires, result):
    condition = (
        key
        & (receipts.c.expires_at == expires)
        & (receipts.c.expires_at > func.clock_timestamp())
    )
    updated = db.execute(
        receipts.update()
        .where(condition)
        .values(
            result=result,
            expires_at=func.clock_timestamp() + timedelta(minutes=14),
        )
    )
    if updated.rowcount != 1:
        raise TransferError(409, "REQUEST_IN_PROGRESS")


def ensure_epoch_current(db, install_id, doc_id, epoch):
    if (
        epoch is not None
        and db.scalar(
            select(revoked_epochs.c.epoch).where(
                scope(revoked_epochs, install_id, doc_id),
                revoked_epochs.c.epoch == epoch,
                revoked_epochs.c.expires_at > func.clock_timestamp(),
            )
        )
        is not None
    ):
        raise TransferError(409, "CHAT_EPOCH_REVOKED")


def clear_chat_epoch(db, install_id, doc_id, epoch):
    if not try_document_lock(db, install_id, doc_id, shared=True):
        raise TransferError(409, "DELETE_PENDING")
    document = get_document(db, install_id, doc_id)
    if document is None:
        if tombstone(db, install_id, doc_id) is not None:
            return
        raise TransferError(404, "DOCUMENT_NOT_FOUND")
    if document["state"] in ("deleting", "deleted"):
        return
    values = {
        "install_id": install_id,
        "doc_id": doc_id,
        "epoch": epoch,
        "expires_at": func.clock_timestamp() + timedelta(days=7),
    }
    db.execute(insert(revoked_epochs).values(**values).on_conflict_do_nothing())
    db.execute(
        receipts.delete().where(
            scope(receipts, install_id, doc_id), receipts.c.chat_epoch == epoch
        )
    )


def reap_receipts(engine):
    with engine.begin() as db:
        db.execute(
            receipts.delete().where(receipts.c.expires_at <= func.clock_timestamp())
        )
        db.execute(
            revoked_epochs.delete().where(
                revoked_epochs.c.expires_at <= func.clock_timestamp()
            )
        )
