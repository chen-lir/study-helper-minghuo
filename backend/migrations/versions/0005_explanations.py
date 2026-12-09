"""Persist published evidence and short-lived explanation receipts."""

import sqlalchemy as sa
from alembic import op

revision = "0005_explanations"
down_revision = "0004_retry_receipts"
branch_labels = None
depends_on = None


def scope():
    return (
        sa.Column("install_id", sa.Uuid(), primary_key=True),
        sa.Column("doc_id", sa.Uuid(), primary_key=True),
        sa.ForeignKeyConstraint(
            ("install_id", "doc_id"),
            ("documents.install_id", "documents.doc_id"),
            ondelete="CASCADE",
        ),
    )


def upgrade():
    op.create_table(
        "explanation_evidence",
        *scope(),
        sa.Column("revision", sa.Integer(), primary_key=True),
        sa.Column("span_id", sa.String(80), primary_key=True),
        sa.Column("anchor_id", sa.String(80), nullable=False),
        sa.Column("ordinal", sa.Integer(), nullable=False),
        sa.Column("text", sa.Text(), nullable=False),
    )
    op.create_index(
        "ix_explanation_evidence_anchor",
        "explanation_evidence",
        ["install_id", "doc_id", "revision", "anchor_id", "ordinal"],
    )
    op.create_table(
        "explanation_receipts",
        *scope(),
        sa.Column("request_id", sa.Uuid(), primary_key=True),
        sa.Column("fingerprint", sa.String(64), nullable=False),
        sa.Column("expires_at", sa.DateTime(timezone=True), nullable=False),
        sa.Column("result", sa.JSON()),
    )

    op.create_index(
        "ix_explanation_receipts_expiry", "explanation_receipts", ["expires_at"]
    )


def downgrade():
    op.drop_table("explanation_receipts")
    op.drop_table("explanation_evidence")
