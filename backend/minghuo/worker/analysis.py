import gzip
import json
import logging
import re
import subprocess
import sys
import unicodedata
from collections import defaultdict
from datetime import timedelta
from hashlib import sha256
from pathlib import Path
from threading import Event, Thread

from sqlalchemy import and_, func, or_, select
from sqlalchemy.exc import SQLAlchemyError

from minghuo.api.deletion_storage import acquire_reader
from minghuo.api.documents import documents
from minghuo.api.explanation_storage import evidence
from minghuo.api.pipeline_storage import jobs, packages
from minghuo.api.registry import installations
from minghuo.api.transfer import TransferError, assemble_source, scope
from minghuo.parser.process import parser_environment

logger = logging.getLogger(__name__)

MAX_ATTEMPTS = 4
LEASE = timedelta(seconds=90)
PARSE_ROOT = Path(__file__).resolve().parents[2]
WORD = re.compile(r"[a-z0-9]+|[\u3400-\u4dbf\u4e00-\u9fff\U00020000-\U000323af]+")
ASCII_LOWER = str.maketrans("ABCDEFGHIJKLMNOPQRSTUVWXYZ", "abcdefghijklmnopqrstuvwxyz")


class AnalysisError(Exception):
    def __init__(self, code, *, retryable=False):
        super().__init__(code)
        self.retryable = retryable
        self.code = code


def claim(engine):
    with engine.begin() as db:
        job = (
            db.execute(
                select(jobs)
                .where(
                    or_(
                        and_(
                            jobs.c.state == "queued",
                            jobs.c.next_run_at <= func.clock_timestamp(),
                        ),
                        and_(
                            jobs.c.state == "running",
                            jobs.c.lease_until <= func.clock_timestamp(),
                        ),
                    )
                )
                .order_by(jobs.c.next_run_at, jobs.c.install_id, jobs.c.doc_id)
                .limit(1)
                .with_for_update(skip_locked=True)
            )
            .mappings()
            .one_or_none()
        )
        if job is None:
            return None
        key = dict(job)
        job_filter, document = filters(key)
        if not installation_active(db, key):
            db.execute(
                jobs.update()
                .where(job_filter)
                .values(state="cancelled", lease_until=None)
            )
            return None
        if job["attempt"] >= MAX_ATTEMPTS:
            db.execute(
                jobs.update().where(job_filter).values(state="failed", lease_until=None)
            )
            db.execute(
                documents.update()
                .where(
                    document,
                    documents.c.state.in_(("queued", "parsing")),
                    documents.c.fence == key["claim_fence"],
                )
                .values(
                    state="failed",
                    stage="failed",
                    error_code="ANALYSIS_RETRY_EXHAUSTED",
                    updated_at=func.now(),
                )
            )
            return None
        key["claim_fence"] += 1
        key["attempt"] += 1
        changed = db.execute(
            documents.update()
            .where(
                document,
                documents.c.state.in_(("queued", "parsing")),
                documents.c.revision == key["revision"] - 1,
            )
            .values(
                state="parsing",
                stage="parsing",
                fence=key["claim_fence"],
                updated_at=func.now(),
            )
        )
        if changed.rowcount != 1:
            db.execute(
                jobs.update()
                .where(job_filter)
                .values(state="cancelled", lease_until=None)
            )
            return None
        db.execute(
            jobs.update()
            .where(job_filter)
            .values(
                state="running",
                attempt=key["attempt"],
                claim_fence=key["claim_fence"],
                lease_until=func.clock_timestamp() + LEASE,
            )
        )
        return key


def filters(key):
    install_id, doc_id = key["install_id"], key["doc_id"]
    return (
        scope(jobs, install_id, doc_id) & (jobs.c.revision == key["revision"]),
        scope(documents, install_id, doc_id),
    )


def installation_active(db, key):
    return (
        db.execute(
            select(installations.c.install_id)
            .where(
                installations.c.install_id == key["install_id"],
                installations.c.revoked_at.is_(None),
            )
            .with_for_update(read=True)
        ).scalar_one_or_none()
        is not None
    )


def active_job(key):
    job_filter, _ = filters(key)
    return (
        job_filter
        & (jobs.c.state == "running")
        & (jobs.c.claim_fence == key["claim_fence"])
        & (jobs.c.lease_until > func.clock_timestamp())
    )


def renew(engine, key, stopped):
    while not stopped.wait(20):
        try:
            with engine.begin() as db:
                changed = db.execute(
                    jobs.update()
                    .where(active_job(key))
                    .values(lease_until=func.clock_timestamp() + LEASE)
                )
                if changed.rowcount != 1:
                    return
        except SQLAlchemyError:
            logger.warning("Analysis lease renewal failed")


def load_source(engine, key):
    _, document = filters(key)
    with engine.connect() as db:
        doc = (
            db.execute(
                select(documents).where(
                    document,
                    documents.c.state == "parsing",
                    documents.c.fence == key["claim_fence"],
                )
            )
            .mappings()
            .one_or_none()
        )
        if doc is None:
            raise AnalysisError("DOCUMENT_STATE_CONFLICT")
        try:
            return doc["format"], assemble_source(db, doc)
        except TransferError as exc:
            raise AnalysisError("DIGEST_MISMATCH") from exc


def parse(source_format, source, tesseract, timeout=900):
    command = [sys.executable, "-m", "minghuo.parser", source_format, "-"]
    if source_format == "pdf" and tesseract:
        command += ["--tesseract", str(tesseract)]
    try:
        result = subprocess.run(
            command,
            check=False,
            input=source,
            capture_output=True,
            cwd=PARSE_ROOT,
            env=parser_environment(),
            timeout=timeout,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise AnalysisError("PARSER_TIMEOUT", retryable=True) from exc
    if result.returncode:
        try:
            code = json.loads(result.stderr.splitlines()[-1])["code"]
        except (ValueError, IndexError, KeyError, TypeError):
            code = "INVALID_DOCUMENT"
        if code not in (
            "INVALID_DOCUMENT",
            "ENCRYPTED_DOCUMENT",
            "LIMIT_EXCEEDED",
            "PARSER_TIMEOUT",
            "OCR_UNAVAILABLE",
        ):
            code = "INVALID_DOCUMENT"
        raise AnalysisError(
            code, retryable=code in ("PARSER_TIMEOUT", "OCR_UNAVAILABLE")
        )
    try:
        return json.loads(result.stdout)
    except ValueError as exc:
        raise AnalysisError("INVALID_DOCUMENT") from exc


def features(text):
    normalized = unicodedata.normalize("NFKC", text).translate(ASCII_LOWER)
    words = WORD.findall(normalized)
    values = set()
    previous = None
    for word in words:
        if word.isascii():
            values.add(word)
            if previous:
                values.add(previous + " " + word)
            previous = word
        else:
            values.update(word[i : i + 2] for i in range(len(word) - 1))
            previous = None
    return sorted(values)


def index(key, parsed):
    postings = defaultdict(list)
    spans = []
    for span in parsed["spans"]:
        terms = features(span["text"])
        for term in terms:
            postings[term].append(span["ordinal"])
        spans.append(
            {
                "id": span["id"],
                "anchorId": span["anchorId"],
                "ordinal": span["ordinal"],
                "features": terms,
            }
        )
    if not postings:
        raise AnalysisError("INVALID_DOCUMENT")
    anchors = [
        {field: value for field, value in anchor.items() if field != "anchorText"}
        for anchor in parsed["anchors"]
    ]
    raw = json.dumps(
        {
            "schemaVersion": 1,
            "normVersion": "norm-v1",
            "docId": str(key["doc_id"]),
            "revision": key["revision"],
            "anchors": anchors,
            "spans": spans,
            "postings": postings,
            "warnings": parsed["warnings"],
        },
        ensure_ascii=False,
        separators=(",", ":"),
    ).encode()
    if len(raw) > 32 * 1024 * 1024:
        raise AnalysisError("LIMIT_EXCEEDED")
    return gzip.compress(raw, mtime=0), sha256(raw).hexdigest(), len(raw)


def finish(engine, key, package=None, error=None, source_spans=()):
    job_filter, document = filters(key)
    with engine.begin() as db:
        if (
            db.execute(
                select(jobs.c.doc_id).where(active_job(key)).with_for_update()
            ).scalar_one_or_none()
            is None
        ):
            return False
        changed = db.execute(
            select(documents.c.doc_id)
            .where(
                document,
                documents.c.fence == key["claim_fence"],
                documents.c.state == "parsing",
                documents.c.revision == key["revision"] - 1,
            )
            .with_for_update()
        ).scalar_one_or_none()
        if changed is None or not installation_active(db, key):
            db.execute(
                jobs.update()
                .where(job_filter)
                .values(state="cancelled", lease_until=None)
            )
            return False
        if error is None:
            payload, digest, length = package
            db.execute(
                packages.insert().values(
                    install_id=key["install_id"],
                    doc_id=key["doc_id"],
                    revision=key["revision"],
                    payload=payload,
                    digest=digest,
                    byte_length=length,
                    schema_version=1,
                )
            )
            if source_spans:
                db.execute(
                    evidence.insert(),
                    [
                        {
                            "install_id": key["install_id"],
                            "doc_id": key["doc_id"],
                            "revision": key["revision"],
                            "span_id": span["id"],
                            "anchor_id": span["anchorId"],
                            "ordinal": span["ordinal"],
                            "text": span["text"],
                        }
                        for span in source_spans
                    ],
                )
            state, code, revision = "ready", None, key["revision"]
        else:
            state = (
                "queued"
                if error.retryable and key["attempt"] < MAX_ATTEMPTS
                else "failed"
            )
            code, revision = (
                (None if state == "queued" else error.code),
                key["revision"] - 1,
            )
        delay = (2, 10, 30)[min(key["attempt"] - 1, 2)] if state == "queued" else 0
        db.execute(
            jobs.update()
            .where(job_filter)
            .values(
                state=state,
                lease_until=None,
                next_run_at=func.clock_timestamp() + timedelta(seconds=delay),
            )
        )
        db.execute(
            documents.update()
            .where(document)
            .values(
                state=state,
                stage=state,
                revision=revision,
                error_code=code,
                updated_at=func.now(),
            )
        )
        return True


def run_one(engine, tesseract=None):
    key = claim(engine)
    if key is None:
        return False
    reader = acquire_reader(engine, key["install_id"], key["doc_id"])
    if reader is None:
        return True
    stopped = Event()
    heartbeat = Thread(target=renew, args=(engine, key, stopped), daemon=True)
    heartbeat.start()
    try:
        source_format, source = load_source(engine, key)
        parsed = parse(source_format, source, tesseract)
        result = index(key, parsed)
    except AnalysisError as error:
        finish(engine, key, error=error)
    else:
        finish(engine, key, package=result, source_spans=parsed["spans"])
    finally:
        stopped.set()
        heartbeat.join()
        reader.close()
    return True
