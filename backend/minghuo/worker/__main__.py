import argparse
import logging
from pathlib import Path
from threading import Event, Thread
from time import sleep

from sqlalchemy import create_engine
from sqlalchemy.exc import SQLAlchemyError

from minghuo.api.app import database_url
from minghuo.api.deletion import purge_deletions
from minghuo.api.explanations import reap_receipts

from .analysis import run_one

logger = logging.getLogger(__name__)


def clean_in_background(engine, stopping):
    while not stopping.is_set():
        try:
            reap_receipts(engine)
        except SQLAlchemyError:
            logger.warning("Explanation receipt cleanup unavailable")
        try:
            purge_deletions(engine)
        except SQLAlchemyError:
            logger.warning("Document cleanup unavailable")
        stopping.wait(15)


def main():
    parser = argparse.ArgumentParser(
        description="Run the Minghuo document-analysis worker."
    )
    parser.add_argument("--once", action="store_true")
    parser.add_argument("--tesseract", type=Path)
    args = parser.parse_args()
    engine = create_engine(
        database_url(),
        pool_pre_ping=True,
        hide_parameters=True,
        connect_args={"connect_timeout": 3},
    )
    stopping = Event()
    cleaner = None
    if not args.once:
        cleaner = Thread(
            target=clean_in_background, args=(engine, stopping), daemon=True
        )
        cleaner.start()
    try:
        while True:
            try:
                if args.once:
                    reap_receipts(engine)
                    purge_deletions(engine)
                worked = run_one(
                    engine, args.tesseract.resolve() if args.tesseract else None
                )
            except SQLAlchemyError:
                if args.once:
                    return 1
                worked = False
            if args.once:
                return 0
            if not worked:
                sleep(2)
    except KeyboardInterrupt:
        return 0
    finally:
        stopping.set()
        if cleaner is not None:
            cleaner.join()
        engine.dispose()


if __name__ == "__main__":
    raise SystemExit(main())
