from sqlalchemy import (
    BigInteger,
    CheckConstraint,
    Column,
    DateTime,
    ForeignKeyConstraint,
    Integer,
    LargeBinary,
    String,
    Table,
    Uuid,
    func,
)

from .registry import metadata

PART_SIZE = 1024 * 1024
REF = ("documents.install_id", "documents.doc_id")


def scope():
    return (
        Column("install_id", Uuid, primary_key=True),
        Column("doc_id", Uuid, primary_key=True),
    )


source_parts = Table(
    "source_parts",
    metadata,
    *scope(),
    Column("part_no", Integer, primary_key=True),
    Column("bytes", LargeBinary, nullable=False),
    ForeignKeyConstraint(("install_id", "doc_id"), REF),
    CheckConstraint(
        "part_no >= 0 AND octet_length(bytes) BETWEEN 1 AND 1048576",
        name="ck_source_part",
    ),
)

jobs = Table(
    "analysis_jobs",
    metadata,
    *scope(),
    Column("revision", Integer, primary_key=True),
    Column("state", String(16), nullable=False, server_default="queued"),
    Column("claim_fence", BigInteger, nullable=False, server_default="0"),
    Column("lease_until", DateTime(timezone=True)),
    Column("attempt", Integer, nullable=False, server_default="0"),
    Column(
        "next_run_at",
        DateTime(timezone=True),
        nullable=False,
        server_default=func.now(),
    ),
    ForeignKeyConstraint(("install_id", "doc_id"), REF),
)

packages = Table(
    "index_packages",
    metadata,
    *scope(),
    Column("revision", Integer, primary_key=True),
    Column("payload", LargeBinary, nullable=False),
    Column("digest", String(64), nullable=False),
    Column("byte_length", Integer, nullable=False),
    Column("schema_version", Integer, nullable=False),
    ForeignKeyConstraint(("install_id", "doc_id"), REF),
)


retry_receipts = Table(
    "analysis_retry_receipts",
    metadata,
    *scope(),
    Column("request_id", Uuid, primary_key=True),
    Column("result", String(24), nullable=False),
    ForeignKeyConstraint(("install_id", "doc_id"), REF, ondelete="CASCADE"),
)
