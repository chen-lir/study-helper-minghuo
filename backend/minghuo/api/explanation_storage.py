from sqlalchemy import (
    JSON,
    Column,
    DateTime,
    ForeignKeyConstraint,
    Integer,
    String,
    Table,
    Text,
    Uuid,
)

from .pipeline_storage import REF, scope
from .registry import metadata

evidence = Table(
    "explanation_evidence",
    metadata,
    *scope(),
    Column("revision", Integer, primary_key=True),
    Column("span_id", String(80), primary_key=True),
    Column("anchor_id", String(80), nullable=False),
    Column("ordinal", Integer, nullable=False),
    Column("text", Text, nullable=False),
    ForeignKeyConstraint(("install_id", "doc_id"), REF, ondelete="CASCADE"),
)

explanation_receipts = Table(
    "explanation_receipts",
    metadata,
    *scope(),
    Column("request_id", Uuid, primary_key=True),
    Column("fingerprint", String(64), nullable=False),
    Column("expires_at", DateTime(timezone=True), nullable=False),
    Column("result", JSON),
    Column("chat_epoch", Uuid),
    ForeignKeyConstraint(("install_id", "doc_id"), REF, ondelete="CASCADE"),
)


revoked_epochs = Table(
    "revoked_chat_epochs",
    metadata,
    *scope(),
    Column("epoch", Uuid, primary_key=True),
    Column("expires_at", DateTime(timezone=True), nullable=False),
    ForeignKeyConstraint(("install_id", "doc_id"), REF, ondelete="CASCADE"),
)
