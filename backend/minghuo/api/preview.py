import gzip
import json
import subprocess
import sys
from hashlib import sha256
from io import BytesIO
from pathlib import Path

from minghuo.parser.process import parser_environment

from .deletion_storage import tombstone
from .documents import get_document
from .transfer import TransferError, assemble_source, read_index

PARSER_ROOT = Path(__file__).resolve().parents[2]
MAX_INDEX_BYTES = 32 * 1024 * 1024
MAX_PREVIEW_BYTES = 16 * 1024 * 1024
PNG = b"\x89PNG\r\n\x1a\n"


def preview_anchor(db, install_id, doc_id, revision, anchor_id):
    doc = get_document(db, install_id, doc_id)
    if doc is None:
        if tombstone(db, install_id, doc_id) is not None:
            raise TransferError(410, "DOCUMENT_DELETED")
        raise TransferError(404, "DOCUMENT_NOT_FOUND")
    if doc["state"] == "deleted":
        raise TransferError(410, "DOCUMENT_DELETED")
    package = read_index(db, install_id, doc_id, revision)
    try:
        if (
            package["schema_version"] != 1
            or not 0 < package["byte_length"] <= MAX_INDEX_BYTES
        ):
            raise ValueError("index bounds")
        with gzip.GzipFile(fileobj=BytesIO(package["payload"])) as stream:
            raw = stream.read(package["byte_length"] + 1)
        if (
            len(raw) != package["byte_length"]
            or sha256(raw).hexdigest() != package["digest"]
        ):
            raise ValueError("index integrity")
        index = json.loads(raw)
        if index["docId"] != str(doc_id) or index["revision"] != revision:
            raise ValueError("index identity")
        anchor = next(
            (item for item in index["anchors"] if item["id"] == anchor_id), None
        )
        if anchor is None:
            raise TransferError(404, "ANCHOR_NOT_FOUND")
    except (OSError, EOFError, ValueError, TypeError, KeyError) as exc:
        raise TransferError(503, "PARSER_UNAVAILABLE") from exc
    if doc["state"] != "ready" or doc["revision"] != revision:
        raise TransferError(409, "STALE_REVISION")
    if doc["format"] == "pdf" and anchor.get("kind") == "page":
        ordinal, option = anchor.get("filePage"), "--file-page"
    elif doc["format"] == "docx" and anchor.get("kind") == "paragraph":
        ordinal, option = anchor.get("paragraphOrdinal"), "--paragraph"
    else:
        raise TransferError(503, "PARSER_UNAVAILABLE")
    if type(ordinal) is not int or ordinal < 1:
        raise TransferError(503, "PARSER_UNAVAILABLE")
    source = assemble_source(db, doc)
    return doc["format"], ordinal, option, source


def render_preview(source_format, ordinal, option, source):
    command = [
        sys.executable,
        "-m",
        "minghuo.parser",
        source_format,
        "-",
        option,
        str(ordinal),
    ]
    try:
        result = subprocess.run(
            command,
            input=source,
            capture_output=True,
            cwd=PARSER_ROOT,
            env=parser_environment(),
            timeout=15,
            check=True,
        )
    except (OSError, subprocess.SubprocessError) as exc:
        raise TransferError(503, "PARSER_UNAVAILABLE") from exc
    payload = result.stdout
    if not payload or len(payload) > MAX_PREVIEW_BYTES:
        raise TransferError(503, "PARSER_UNAVAILABLE")
    if source_format == "pdf":
        if not payload.startswith(PNG):
            raise TransferError(503, "PARSER_UNAVAILABLE")
        return "image/png", payload
    try:
        data = json.loads(payload)
        if data["paragraphOrdinal"] != ordinal or not isinstance(data["text"], str):
            raise ValueError("preview identity")
    except (ValueError, TypeError, KeyError) as exc:
        raise TransferError(503, "PARSER_UNAVAILABLE") from exc
    return "application/json", payload
