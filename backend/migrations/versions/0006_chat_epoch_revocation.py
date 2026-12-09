"""Track revoked chat epochs and associate question receipts with their epoch."""

import sqlalchemy as sa
from alembic import op

revision = "0006_chat_epoch_revocation"
down_revision = "0005_explanations"
branch_labels = None
depends_on = None


def upgrade():
    op.add_column(
        "explanation_receipts", sa.Column("chat_epoch", sa.Uuid(), nullable=True)
    )
    # Existing short-lived question receipts have no recoverable epoch.
    op.execute(
        "DELETE FROM explanation_receipts WHERE result IS NULL OR result->>'kind' = 'question'"
    )
    op.create_index(
        "ix_explanation_receipts_chat_epoch",
        "explanation_receipts",
        ["install_id", "doc_id", "chat_epoch"],
    )
    op.create_table(
        "revoked_chat_epochs",
        sa.Column("install_id", sa.Uuid(), primary_key=True),
        sa.Column("doc_id", sa.Uuid(), primary_key=True),
        sa.Column("epoch", sa.Uuid(), primary_key=True),
        sa.Column("expires_at", sa.DateTime(timezone=True), nullable=False),
        sa.ForeignKeyConstraint(
            ("install_id", "doc_id"),
            ("documents.install_id", "documents.doc_id"),
            ondelete="CASCADE",
        ),
    )
    op.create_index(
        "ix_revoked_chat_epochs_expiry", "revoked_chat_epochs", ["expires_at"]
    )


def downgrade():
    op.drop_table("revoked_chat_epochs")
    op.drop_index(
        "ix_explanation_receipts_chat_epoch", table_name="explanation_receipts"
    )
    op.drop_column("explanation_receipts", "chat_epoch")
