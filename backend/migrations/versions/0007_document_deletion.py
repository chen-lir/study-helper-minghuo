"""Add durable document deletion state and minimal tombstones."""

import sqlalchemy as sa
from alembic import op

revision = "0007_document_deletion"
down_revision = "0006_chat_epoch_revocation"
branch_labels = None
depends_on = None


def upgrade():
    op.add_column("documents", sa.Column("deletion_id", sa.Uuid(), nullable=True))
    op.create_index("ix_documents_deletion", "documents", ["state", "updated_at"])
    op.create_table(
        "deleted_documents",
        sa.Column("install_id", sa.Uuid(), primary_key=True),
        sa.Column("doc_id", sa.Uuid(), primary_key=True),
        sa.Column("operation_id", sa.Uuid(), nullable=False),
        sa.Column("completed_at", sa.DateTime(timezone=True), nullable=False),
        sa.Column("expires_at", sa.DateTime(timezone=True), nullable=False),
    )
    op.create_index("ix_deleted_documents_expiry", "deleted_documents", ["expires_at"])


def downgrade():
    op.drop_table("deleted_documents")
    op.drop_index("ix_documents_deletion", table_name="documents")
    op.drop_column("documents", "deletion_id")
