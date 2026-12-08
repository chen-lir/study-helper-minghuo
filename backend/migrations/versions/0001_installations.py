"""Create installation credential registry."""

import sqlalchemy as sa
from alembic import op

revision = "0001_installations"
down_revision = None
branch_labels = None
depends_on = None


def upgrade():
    op.create_table(
        "installations",
        sa.Column("install_id", sa.Uuid(), primary_key=True),
        sa.Column("secret_digest", sa.LargeBinary(), nullable=False),
        sa.Column(
            "created_at",
            sa.DateTime(timezone=True),
            nullable=False,
            server_default=sa.func.now(),
        ),
        sa.Column(
            "last_seen_at",
            sa.DateTime(timezone=True),
            nullable=False,
            server_default=sa.func.now(),
        ),
        sa.Column("revoked_at", sa.DateTime(timezone=True)),
        sa.CheckConstraint(
            "octet_length(secret_digest) = 32", name="ck_installations_digest_size"
        ),
    )


def downgrade():
    op.drop_table("installations")
