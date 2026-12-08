import argparse
from pathlib import Path
from time import sleep

from sqlalchemy import create_engine
from sqlalchemy.exc import SQLAlchemyError

from minghuo.api.app import database_url

from .analysis import run_one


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
    try:
        while True:
            try:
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
        engine.dispose()


if __name__ == "__main__":
    raise SystemExit(main())
