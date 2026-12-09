import unicodedata
from datetime import UTC
from typing import Literal
from uuid import UUID

from pydantic import BaseModel, ConfigDict, Field, field_validator
from sqlalchemy import (
    CheckConstraint,
    Column,
    DateTime,
    ForeignKey,
    Integer,
    String,
    Table,
    Uuid,
    func,
    select,
)
from sqlalchemy.dialects.postgresql import insert

from .registry import metadata

MAX_FILE_BYTES = 50 * 1024 * 1024
RETRYABLE_ANALYSIS_ERRORS = frozenset(
    ("PARSER_TIMEOUT", "OCR_UNAVAILABLE", "ANALYSIS_RETRY_EXHAUSTED")
)
documents = Table(
    "documents",
    metadata,
    Column(
        "install_id", Uuid, ForeignKey("installations.install_id"), primary_key=True
    ),
    Column("doc_id", Uuid, primary_key=True),
    Column("format", String(4), nullable=False),
    Column("validated_upload_size", Integer, nullable=False),
    Column("sha256", String(64), nullable=False),
    Column("display_name", String(255), nullable=False),
    Column("state", String(32), nullable=False, server_default="awaiting_upload"),
    Column("stage", String(32), nullable=False, server_default="awaiting_upload"),
    Column("revision", Integer, nullable=False, server_default="0"),
    Column("fence", Integer, nullable=False, server_default="0"),
    Column("error_code", String(64)),
    Column("deletion_id", Uuid),
    Column(
        "created_at", DateTime(timezone=True), nullable=False, server_default=func.now()
    ),
    Column(
        "updated_at", DateTime(timezone=True), nullable=False, server_default=func.now()
    ),
    Column("consent_version", String(64), nullable=False),
    Column(
        "consented_at",
        DateTime(timezone=True),
        nullable=False,
        server_default=func.now(),
    ),
    CheckConstraint("format IN ('pdf', 'docx')", name="ck_documents_format"),
    CheckConstraint(
        "validated_upload_size BETWEEN 1 AND 52428800", name="ck_documents_upload_size"
    ),
    CheckConstraint("sha256 ~ '^[0-9a-f]{64}$'", name="ck_documents_sha256"),
)


class Reservation(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True)

    displayName: str = Field(max_length=1024)
    format: Literal["pdf", "docx"]
    sizeBytes: int = Field(ge=1, le=MAX_FILE_BYTES)
    sha256: str = Field(pattern=r"^[0-9a-f]{64}$")
    consentVersion: str = Field(pattern=r"^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}$")

    @field_validator("displayName")
    @classmethod
    def normalize_name(cls, value: str) -> str:
        name = (
            unicodedata.normalize("NFKC", value)
            .replace(chr(92), "/")
            .rsplit("/", 1)[-1]
        )
        name = "".join(
            char for char in name if not unicodedata.category(char).startswith("C")
        ).strip()
        return name[:255] if name and name not in (".", "..") else "未命名文档"

    def database_values(self):
        return {
            "format": self.format,
            "validated_upload_size": self.sizeBytes,
            "sha256": self.sha256,
            "display_name": self.displayName,
            "consent_version": self.consentVersion,
        }


def get_document(db, install_id: UUID, doc_id: UUID):
    return (
        db.execute(
            select(documents).where(
                documents.c.install_id == install_id, documents.c.doc_id == doc_id
            )
        )
        .mappings()
        .one_or_none()
    )


def reserve_document(db, install_id: UUID, doc_id: UUID, reservation: Reservation):
    values = reservation.database_values()
    created = (
        db.execute(
            insert(documents)
            .values(install_id=install_id, doc_id=doc_id, **values)
            .on_conflict_do_nothing(
                index_elements=[documents.c.install_id, documents.c.doc_id]
            )
            .returning(documents)
        )
        .mappings()
        .one_or_none()
    )
    if created is not None:
        return 201, summary(created)
    existing = get_document(db, install_id, doc_id)
    if existing is None or any(existing[key] != value for key, value in values.items()):
        return 409, None
    return 200, summary(existing)


def list_documents(db, install_id: UUID, limit: int, after: UUID | None):
    query = select(documents).where(
        documents.c.install_id == install_id, documents.c.state != "deleting"
    )
    if after is not None:
        query = query.where(documents.c.doc_id > after)
    rows = (
        db.execute(query.order_by(documents.c.doc_id).limit(limit + 1)).mappings().all()
    )
    return {
        "items": [summary(row) for row in rows[:limit]],
        "nextCursor": str(rows[limit - 1]["doc_id"]) if len(rows) > limit else None,
    }


def summary(row):
    return {
        "id": str(row["doc_id"]),
        "displayName": row["display_name"],
        "format": row["format"],
        "state": row["state"],
        "stage": row["stage"],
        "revision": row["revision"],
        "errorCode": row["error_code"],
        "warnings": [],
        "retryable": row["state"] == "failed"
        and row["error_code"] in RETRYABLE_ANALYSIS_ERRORS,
        "updatedAt": row["updated_at"]
        .astimezone(UTC)
        .isoformat()
        .replace("+00:00", "Z"),
    }
