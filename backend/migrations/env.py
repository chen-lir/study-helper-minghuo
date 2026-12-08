from alembic import context
from sqlalchemy import create_engine

from minghuo.api import documents, pipeline_storage
from minghuo.api.app import database_url

metadata = documents.metadata
assert pipeline_storage.metadata is metadata

if context.is_offline_mode():
    context.configure(url=database_url(), target_metadata=metadata, literal_binds=True)
    with context.begin_transaction():
        context.run_migrations()
else:
    engine = create_engine(database_url(), hide_parameters=True)
    with engine.connect() as connection:
        context.configure(connection=connection, target_metadata=metadata)
        with context.begin_transaction():
            context.run_migrations()
    engine.dispose()
