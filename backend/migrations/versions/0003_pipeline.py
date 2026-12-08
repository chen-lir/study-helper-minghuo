"""Add source chunks, analysis leases, and index packages."""

import sqlalchemy as sa
from alembic import op

revision = "0003_pipeline"
down_revision = "0002_documents"
branch_labels = None
depends_on = None


def scope():
    return (
        sa.Column("install_id", sa.Uuid(), primary_key=True),
        sa.Column("doc_id", sa.Uuid(), primary_key=True),
        sa.ForeignKeyConstraint(
            ("install_id", "doc_id"), ("documents.install_id", "documents.doc_id")
        ),
    )


def upgrade():
    op.create_table(
        "source_parts",
        *scope(),
        sa.Column("part_no", sa.Integer(), primary_key=True),
        sa.Column("bytes", sa.LargeBinary(), nullable=False),
        sa.CheckConstraint(
            "part_no >= 0 AND octet_length(bytes) BETWEEN 1 AND 1048576",
            name="ck_source_part",
        ),
    )
    op.create_table(
        "analysis_jobs",
        *scope(),
        sa.Column("revision", sa.Integer(), primary_key=True),
        sa.Column("state", sa.String(16), nullable=False, server_default="queued"),
        sa.Column("claim_fence", sa.BigInteger(), nullable=False, server_default="0"),
        sa.Column("lease_until", sa.DateTime(timezone=True)),
        sa.Column("attempt", sa.Integer(), nullable=False, server_default="0"),
        sa.Column(
            "next_run_at",
            sa.DateTime(timezone=True),
            nullable=False,
            server_default=sa.func.now(),
        ),
    )
    op.create_index(
        "ix_analysis_jobs_schedule",
        "analysis_jobs",
        ["state", "next_run_at", "lease_until"],
    )
    op.create_table(
        "index_packages",
        *scope(),
        sa.Column("revision", sa.Integer(), primary_key=True),
        sa.Column("payload", sa.LargeBinary(), nullable=False),
        sa.Column("digest", sa.String(64), nullable=False),
        sa.Column("byte_length", sa.Integer(), nullable=False),
        sa.Column("schema_version", sa.Integer(), nullable=False),
    )


def downgrade():
    op.drop_table("index_packages")
    op.drop_table("analysis_jobs")
    op.drop_table("source_parts")
