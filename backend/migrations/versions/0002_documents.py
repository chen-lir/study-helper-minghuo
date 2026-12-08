"""Create installation-scoped document reservations."""

import sqlalchemy as sa
from alembic import op

revision = "0002_documents"
down_revision = "0001_installations"
branch_labels = None
depends_on = None


def upgrade():
    op.create_table(
        "documents",
        sa.Column(
            "install_id",
            sa.Uuid(),
            sa.ForeignKey("installations.install_id"),
            primary_key=True,
        ),
        sa.Column("doc_id", sa.Uuid(), primary_key=True),
        sa.Column("format", sa.String(4), nullable=False),
        sa.Column("validated_upload_size", sa.Integer(), nullable=False),
        sa.Column("sha256", sa.String(64), nullable=False),
        sa.Column("display_name", sa.String(255), nullable=False),
        sa.Column(
            "state", sa.String(32), nullable=False, server_default="awaiting_upload"
        ),
        sa.Column(
            "stage", sa.String(32), nullable=False, server_default="awaiting_upload"
        ),
        sa.Column("revision", sa.Integer(), nullable=False, server_default="0"),
        sa.Column("fence", sa.Integer(), nullable=False, server_default="0"),
        sa.Column("error_code", sa.String(64)),
        sa.Column(
            "created_at",
            sa.DateTime(timezone=True),
            nullable=False,
            server_default=sa.func.now(),
        ),
        sa.Column(
            "updated_at",
            sa.DateTime(timezone=True),
            nullable=False,
            server_default=sa.func.now(),
        ),
        sa.Column("consent_version", sa.String(64), nullable=False),
        sa.Column(
            "consented_at",
            sa.DateTime(timezone=True),
            nullable=False,
            server_default=sa.func.now(),
        ),
        sa.CheckConstraint("format IN ('pdf', 'docx')", name="ck_documents_format"),
        sa.CheckConstraint(
            "validated_upload_size BETWEEN 1 AND 52428800",
            name="ck_documents_upload_size",
        ),
        sa.CheckConstraint("sha256 ~ '^[0-9a-f]{64}$'", name="ck_documents_sha256"),
    )


def downgrade():
    op.drop_table("documents")
