"""Add idempotency receipts for manual document-analysis retries."""

import sqlalchemy as sa
from alembic import op

revision = "0004_retry_receipts"
down_revision = "0003_pipeline"
branch_labels = None
depends_on = None


def upgrade():
    op.create_table(
        "analysis_retry_receipts",
        sa.Column("install_id", sa.Uuid(), primary_key=True),
        sa.Column("doc_id", sa.Uuid(), primary_key=True),
        sa.Column("request_id", sa.Uuid(), primary_key=True),
        sa.Column("result", sa.String(24), nullable=False),
        sa.ForeignKeyConstraint(
            ("install_id", "doc_id"),
            ("documents.install_id", "documents.doc_id"),
            ondelete="CASCADE",
        ),
    )


def downgrade():
    op.drop_table("analysis_retry_receipts")
