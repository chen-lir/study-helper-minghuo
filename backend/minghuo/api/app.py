import json
import os
import re
from contextlib import asynccontextmanager
from hashlib import sha256
from threading import BoundedSemaphore
from uuid import UUID, uuid4

from anyio import CancelScope, fail_after
from fastapi import FastAPI, Request, Response
from fastapi.responses import JSONResponse
from pydantic import ValidationError
from sqlalchemy import create_engine, make_url
from sqlalchemy.exc import SQLAlchemyError
from starlette.concurrency import run_in_threadpool
from starlette.requests import ClientDisconnect

from minghuo.worker.analysis import AnalysisError, parse

from . import documents as docs
from .deletion import deletion_status, request_deletion
from .deletion_storage import acquire_reader, tombstone, try_document_lock
from .explanations import (
    ExplanationRequest,
    clear_chat_epoch,
    ensure_epoch_current,
    finish_explanation,
    mark_retryable_failure,
    reserve_explanation,
)
from .ollama_summary import OllamaSummary, validate_bullets, validate_sections
from .preview import preview_anchor, render_preview
from .registry import Registry
from .retry import retry_analysis
from .transfer import TransferError, read_index, receive

HEX_SECRET = re.compile(r"[a-f0-9]{64}")


def database_url():
    try:
        url = make_url(os.environ["DATABASE_URL"])
    except (KeyError, SQLAlchemyError):
        raise RuntimeError("DATABASE_URL must identify a PostgreSQL database") from None
    if url.drivername != "postgresql+psycopg":
        raise RuntimeError("DATABASE_URL must use postgresql+psycopg")
    return url


def load_pepper() -> bytes:
    value = os.environ.get("TOKEN_PEPPER", "")
    if HEX_SECRET.fullmatch(value) is None:
        raise RuntimeError("TOKEN_PEPPER must contain 32 lowercase hex-encoded bytes")
    return bytes.fromhex(value)


def parse_id(value: str) -> UUID | None:
    try:
        identifier = UUID(value)
    except ValueError:
        return None
    return identifier if str(identifier) == value and identifier.int else None


def credentials(
    request: Request, path_id: str | None = None
) -> tuple[UUID, bytes] | None:
    ids = request.headers.getlist("x-installation-id")
    auth = request.headers.getlist("authorization")
    if len(ids) != 1 or len(auth) != 1 or (path_id is not None and ids[0] != path_id):
        return None
    scheme, _, value = auth[0].partition(" ")
    if scheme.casefold() != "bearer" or HEX_SECRET.fullmatch(value) is None:
        return None
    install_id = parse_id(ids[0])
    if install_id is None:
        return None
    return install_id, bytes.fromhex(value)


def problem(request: Request, status: int, code: str, title: str, retryable=False):
    return JSONResponse(
        {
            "type": "about:blank",
            "title": title,
            "status": status,
            "code": code,
            "retryable": retryable,
            "requestId": request.state.request_id,
        },
        status_code=status,
        media_type="application/problem+json",
        headers={"WWW-Authenticate": "Bearer"} if status == 401 else None,
    )


def create_app(summary_model=None, detail_model=None, question_model=None) -> FastAPI:
    pepper = load_pepper()
    engine = create_engine(
        database_url(),
        hide_parameters=True,
        pool_pre_ping=True,
        pool_timeout=5,
        connect_args={"connect_timeout": 3},
    )
    registry = Registry(engine, pepper)
    previews = BoundedSemaphore(2)
    explanations = BoundedSemaphore(2)
    model_url, model_name = (
        os.environ.get("OLLAMA_BASE_URL"),
        os.environ.get("OLLAMA_MODEL"),
    )
    summary = summary_model or OllamaSummary(model_url, model_name)
    detailed = detail_model or OllamaSummary(model_url, model_name, detail=True)
    questions = question_model or OllamaSummary(model_url, model_name, detail=True)

    @asynccontextmanager
    async def lifespan(_):
        try:
            yield
        finally:
            await run_in_threadpool(engine.dispose)

    app = FastAPI(lifespan=lifespan, docs_url=None, redoc_url=None, openapi_url=None)

    @app.middleware("http")
    async def identify_request(request: Request, call_next):
        request.state.request_id = str(uuid4())
        response = await call_next(request)
        response.headers["X-Request-Id"] = request.state.request_id
        response.headers["Cache-Control"] = "no-store"
        return response

    @app.get("/v1/health/live", response_class=Response)
    def live():
        return Response(status_code=200)

    @app.get("/v1/health/ready", response_class=Response)
    def ready():
        try:
            registry.ready()
            with engine.connect() as db:
                db.execute(docs.documents.select().limit(0))
        except SQLAlchemyError:
            return Response(status_code=503)
        return Response(status_code=200)

    @app.put("/v1/installations/{install_id}", status_code=201, response_class=Response)
    async def register(request: Request, install_id: str):
        registration = credentials(request, install_id)
        if registration is None:
            return problem(request, 401, "INVALID_CREDENTIALS", "Invalid credentials")
        async for chunk in request.stream():
            if chunk:
                return problem(
                    request, 400, "UNEXPECTED_BODY", "Expected an empty body"
                )
        try:
            status = await run_in_threadpool(registry.register, *registration)
        except SQLAlchemyError:
            return problem(
                request, 503, "SERVICE_UNAVAILABLE", "Service unavailable", True
            )
        if status == 401:
            return problem(request, 401, "INVALID_CREDENTIALS", "Invalid credentials")
        return Response(status_code=status)

    async def document_operation(request: Request, operation):
        authorization = credentials(request)
        if authorization is None:
            return problem(request, 401, "INVALID_CREDENTIALS", "Invalid credentials")

        def perform():
            install_id, secret = authorization
            with engine.begin() as db:
                if not registry.authenticate_in_transaction(db, install_id, secret):
                    return problem(
                        request, 401, "INVALID_CREDENTIALS", "Invalid credentials"
                    )
                return operation(db, install_id)

        try:
            return await run_in_threadpool(perform)
        except TransferError as exc:
            return problem(request, exc.status, exc.code, "Document request failed")
        except SQLAlchemyError:
            return problem(
                request, 503, "SERVICE_UNAVAILABLE", "Service unavailable", True
            )

    def authorized_reader(authorization, key):
        install_id, secret = authorization
        if not registry.authenticate(install_id, secret):
            raise TransferError(401, "INVALID_CREDENTIALS")
        if key is None:
            raise TransferError(404, "DOCUMENT_NOT_FOUND")
        reader = acquire_reader(engine, install_id, key)
        if reader is None:
            raise TransferError(409, "DELETE_PENDING")
        try:
            doc = docs.get_document(reader, install_id, key)
            if doc is None:
                if tombstone(reader, install_id, key) is not None:
                    raise TransferError(410, "DOCUMENT_DELETED")
                raise TransferError(404, "DOCUMENT_NOT_FOUND")
            if doc["state"] == "deleting":
                raise TransferError(409, "DELETE_PENDING")
        except BaseException:
            reader.close()
            raise
        return reader

    @app.put("/v1/documents/{doc_id}")
    async def reserve(request: Request, doc_id: str):
        key = parse_id(doc_id)
        body = bytearray()
        oversized = False
        if credentials(request) is not None and key is not None:
            async for chunk in request.stream():
                if len(body) + len(chunk) > 256 * 1024:
                    oversized = True
                    break
                body.extend(chunk)

        def operation(db, install_id):
            if key is None:
                return problem(request, 404, "DOCUMENT_NOT_FOUND", "Document not found")
            if oversized:
                return problem(request, 413, "LIMIT_EXCEEDED", "Request body too large")
            try:
                reservation = docs.Reservation.model_validate_json(body)
            except ValidationError:
                return problem(
                    request,
                    422,
                    "INVALID_DOCUMENT_METADATA",
                    "Invalid document metadata",
                )
            if not try_document_lock(db, install_id, key, shared=True):
                raise TransferError(409, "DELETE_PENDING")
            if tombstone(db, install_id, key) is not None:
                raise TransferError(410, "DOCUMENT_DELETED")
            prior = docs.get_document(db, install_id, key)
            if prior is not None and prior["state"] == "deleting":
                raise TransferError(409, "DELETE_PENDING")
            status, value = docs.reserve_document(db, install_id, key, reservation)
            if status == 409:
                return problem(
                    request, 409, "REPLAY_MISMATCH", "Reservation metadata differs"
                )
            return JSONResponse(value, status_code=status)

        return await document_operation(request, operation)

    @app.get("/v1/documents")
    async def list_reserved(request: Request):
        limit = request.query_params.get("limit", "50")
        cursor = request.query_params.get("cursor")
        after = parse_id(cursor) if cursor is not None else None

        def operation(db, install_id):
            if (
                re.fullmatch(r"[0-9]{1,2}", limit) is None
                or not 1 <= int(limit) <= 50
                or (cursor is not None and after is None)
            ):
                return problem(request, 422, "INVALID_PAGINATION", "Invalid pagination")
            return JSONResponse(docs.list_documents(db, install_id, int(limit), after))

        return await document_operation(request, operation)

    @app.get("/v1/documents/{doc_id}")
    async def get_reserved(request: Request, doc_id: str):
        key = parse_id(doc_id)

        def operation(db, install_id):
            row = docs.get_document(db, install_id, key) if key is not None else None
            if row is None:
                if key is not None and tombstone(db, install_id, key) is not None:
                    raise TransferError(410, "DOCUMENT_DELETED")
                return problem(request, 404, "DOCUMENT_NOT_FOUND", "Document not found")
            if row["state"] == "deleting":
                raise TransferError(409, "DELETE_PENDING")
            value = docs.summary(row)
            tag = (
                '"'
                + sha256(json.dumps(value, sort_keys=True).encode("utf-8")).hexdigest()
                + '"'
            )
            candidates = request.headers.get("if-none-match", "").split(",")
            headers = {"ETag": tag}
            if any(
                candidate.strip().removeprefix("W/") in ("*", tag)
                for candidate in candidates
            ):
                return Response(status_code=304, headers=headers)
            return JSONResponse(value, headers=headers)

        return await document_operation(request, operation)

    @app.put("/v1/documents/{doc_id}/source")
    async def upload_source(request: Request, doc_id: str):
        authorization = credentials(request)
        if authorization is None:
            return problem(request, 401, "INVALID_CREDENTIALS", "Invalid credentials")
        key = parse_id(doc_id)
        lengths = request.headers.getlist("content-length")
        digests = request.headers.getlist("x-content-sha256")
        stream = request.stream()

        def perform():
            install_id, secret = authorization
            if not registry.authenticate(install_id, secret):
                raise TransferError(401, "INVALID_CREDENTIALS")
            if key is None:
                raise TransferError(404, "DOCUMENT_NOT_FOUND")
            if len(lengths) != 1 or re.fullmatch(r"[0-9]{1,12}", lengths[0]) is None:
                raise TransferError(411, "CONTENT_LENGTH_REQUIRED")
            length = int(lengths[0])
            if not 1 <= length <= docs.MAX_FILE_BYTES:
                raise TransferError(413, "LIMIT_EXCEEDED")
            if len(digests) != 1 or HEX_SECRET.fullmatch(digests[0]) is None:
                raise TransferError(422, "DIGEST_MISMATCH")
            with engine.begin() as db:
                return receive(db, install_id, key, length, digests[0], stream)

        try:
            status, state = await run_in_threadpool(perform)
        except TransferError as exc:
            return problem(
                request,
                exc.status,
                exc.code,
                "Upload rejected",
                retryable=exc.code == "REQUEST_IN_PROGRESS",
            )
        except (TimeoutError, ClientDisconnect):
            return problem(
                request, 408, "UPLOAD_INTERRUPTED", "Upload interrupted", True
            )
        except SQLAlchemyError as exc:
            if getattr(getattr(exc, "orig", None), "sqlstate", None) == "55P03":
                return problem(
                    request, 409, "REQUEST_IN_PROGRESS", "Upload in progress", True
                )
            return problem(
                request, 503, "SERVICE_UNAVAILABLE", "Service unavailable", True
            )
        return JSONResponse(
            {"state": state},
            status_code=status,
            headers={"ETag": '"' + digests[0] + '"'},
        )

    @app.get("/v1/documents/{doc_id}/index")
    async def document_index(request: Request, doc_id: str):
        key = parse_id(doc_id)
        value = request.query_params.get("revision", "")
        revision = int(value) if re.fullmatch(r"[1-9][0-9]{0,8}", value) else None

        def operation(db, install_id):
            if key is None:
                raise TransferError(404, "DOCUMENT_NOT_FOUND")
            if revision is None:
                raise TransferError(422, "INVALID_REVISION")
            if not try_document_lock(db, install_id, key, shared=True):
                raise TransferError(409, "DELETE_PENDING")
            package = read_index(db, install_id, key, revision)
            tag = '"' + package["digest"] + '"'
            headers = {"ETag": tag, "X-Index-SHA256": package["digest"]}
            if any(
                candidate.strip().removeprefix("W/") in ("*", tag)
                for candidate in request.headers.get("if-none-match", "").split(",")
            ):
                return Response(status_code=304, headers=headers)
            return Response(
                package["payload"], media_type="application/gzip", headers=headers
            )

        return await document_operation(request, operation)

    @app.get("/v1/documents/{doc_id}/anchors/{anchor_id}/preview")
    async def document_preview(request: Request, doc_id: str, anchor_id: str):
        authorization = credentials(request)
        key = parse_id(doc_id)
        requested = request.query_params.get("revision", "")
        revision = (
            int(requested) if re.fullmatch(r"[1-9][0-9]{0,8}", requested) else None
        )

        def perform():
            if authorization is None:
                raise TransferError(401, "INVALID_CREDENTIALS")
            install_id, secret = authorization
            if not previews.acquire(blocking=False):
                raise TransferError(503, "PARSER_UNAVAILABLE")
            reader = None
            try:
                reader = authorized_reader(authorization, key)
                with engine.begin() as db:
                    if (
                        key is None
                        or re.fullmatch(r"(page|paragraph)-[1-9][0-9]{0,5}", anchor_id)
                        is None
                    ):
                        raise TransferError(404, "ANCHOR_NOT_FOUND")
                    if revision is None:
                        raise TransferError(422, "INVALID_REVISION")
                    source = preview_anchor(db, install_id, key, revision, anchor_id)

                media_type, payload = render_preview(*source)
                with engine.begin() as db:
                    if not registry.authenticate_in_transaction(db, install_id, secret):
                        raise TransferError(401, "INVALID_CREDENTIALS")
                    document = docs.get_document(db, install_id, key)
                    if document is None:
                        raise TransferError(404, "DOCUMENT_NOT_FOUND")
                    if document["state"] == "deleted":
                        raise TransferError(410, "DOCUMENT_DELETED")
                    if document["state"] != "ready" or document["revision"] != revision:
                        raise TransferError(409, "STALE_REVISION")
                return Response(
                    payload,
                    media_type=media_type,
                    headers={"X-Content-Type-Options": "nosniff"},
                )
            finally:
                if reader is not None:
                    reader.close()
                previews.release()

        try:
            return await run_in_threadpool(perform)
        except TransferError as exc:
            return problem(
                request, exc.status, exc.code, "Preview unavailable", exc.status == 503
            )
        except SQLAlchemyError:
            return problem(
                request, 503, "SERVICE_UNAVAILABLE", "Preview unavailable", True
            )

    @app.post("/v1/documents/{doc_id}/retry", status_code=202)
    async def retry_document(request: Request, doc_id: str):
        authorization = credentials(request)
        if authorization is None:
            return problem(request, 401, "INVALID_CREDENTIALS", "Invalid credentials")
        key = parse_id(doc_id)
        payload = bytearray()
        oversized = False
        async for chunk in request.stream():
            if len(payload) + len(chunk) > 2048:
                oversized = True
                break
            payload.extend(chunk)

        def perform():
            install_id, secret = authorization
            if not registry.authenticate(install_id, secret):
                raise TransferError(401, "INVALID_CREDENTIALS")
            if key is None:
                raise TransferError(404, "DOCUMENT_NOT_FOUND")
            if oversized:
                raise TransferError(413, "LIMIT_EXCEEDED")
            try:
                value = json.loads(payload)
                request_id = (
                    parse_id(value["requestId"])
                    if (
                        isinstance(value, dict)
                        and set(value) == {"requestId"}
                        and isinstance(value["requestId"], str)
                    )
                    else None
                )
            except (ValueError, RecursionError):
                request_id = None
            if request_id is None:
                raise TransferError(422, "INVALID_REQUEST_ID")
            with engine.begin() as db:
                return retry_analysis(db, install_id, key, request_id)

        try:
            state = await run_in_threadpool(perform)
        except TransferError as exc:
            return problem(request, exc.status, exc.code, "Retry unavailable")
        except SQLAlchemyError:
            return problem(
                request, 503, "SERVICE_UNAVAILABLE", "Retry unavailable", True
            )
        return JSONResponse({"state": state}, status_code=202)

    @app.post("/v1/documents/{doc_id}/explanations")
    async def explain(request: Request, doc_id: str):
        authorization = credentials(request)
        if authorization is None:
            return problem(request, 401, "INVALID_CREDENTIALS", "Invalid credentials")
        doc_id = parse_id(doc_id)
        payload = bytearray()
        async for chunk in request.stream():
            if len(payload) + len(chunk) > 64 * 1024:
                return problem(request, 413, "LIMIT_EXCEEDED", "Request body too large")
            payload.extend(chunk)
        try:
            description = ExplanationRequest.model_validate_json(payload)
            if description.requestId.int == 0:
                raise ValueError("empty request ID")
        except ValueError:
            return problem(
                request, 422, "INVALID_LOCATION", "Invalid explanation request"
            )
        if not explanations.acquire(blocking=False):
            return problem(
                request, 429, "RATE_LIMITED", "Explanation capacity exceeded", True
            )

        def prepare():
            install_id, secret = authorization
            with engine.begin() as db:
                if not registry.authenticate_in_transaction(db, install_id, secret):
                    raise TransferError(401, "INVALID_CREDENTIALS")
                if doc_id is None:
                    raise TransferError(404, "DOCUMENT_NOT_FOUND")
                return reserve_explanation(db, install_id, doc_id, description)

        def persist(key, expires, result):
            install_id, secret = authorization
            with engine.begin() as db:
                if not registry.authenticate_in_transaction(db, install_id, secret):
                    raise TransferError(401, "INVALID_CREDENTIALS")
                doc = docs.get_document(db, install_id, doc_id)
                if (
                    doc is None
                    or doc["state"] != "ready"
                    or doc["revision"] != description.revision
                ):
                    raise TransferError(409, "STALE_REVISION")
                ensure_epoch_current(db, install_id, doc_id, description.chatEpoch)
                finish_explanation(db, key, expires, result)

        reader = None
        pending = None
        try:
            reader = await run_in_threadpool(authorized_reader, authorization, doc_id)
            cached, pending = await run_in_threadpool(prepare)
            if cached is not None:
                return JSONResponse(cached)
            key, expires, anchor, ids, texts, legacy = pending
            detail = description.kind != "summary"
            with fail_after(45 if detail else 20):
                if legacy is not None:
                    parsed = await run_in_threadpool(
                        parse, *legacy, os.environ.get("PARSER_TESSERACT"), 4
                    )
                    texts = {
                        span["id"]: span["text"]
                        for span in parsed["spans"]
                        if span["id"] in ids and span["anchorId"] == anchor["id"]
                    }
                    if set(texts) != set(ids):
                        raise TransferError(503, "PARSER_UNAVAILABLE")
                payload_texts = {key: texts[key] for key in ids}
                if detail:
                    if description.kind == "question":
                        history = [item.model_dump() for item in description.history]
                        response = await questions(
                            payload_texts,
                            question=description.question,
                            history=history,
                        )
                    else:
                        response = await detailed(payload_texts)
                    sections = validate_sections(response, payload_texts)
                    bullets = []
                else:
                    sections = []
                    bullets = validate_bullets(
                        await summary(payload_texts), payload_texts
                    )
                references = [
                    {
                        "concept": "",
                        "anchorId": anchor["id"],
                        "label": f"文件第 {anchor['filePage']} 页"
                        if anchor["kind"] == "page"
                        else f"第 {anchor['paragraphOrdinal']} 段",
                        "quote": texts[id][:160],
                        "kind": "source",
                    }
                    for id in dict.fromkeys(
                        span
                        for item in (sections if detail else bullets)
                        for span in item["evidenceSpanIds"]
                    )
                ]
                result = {
                    "requestId": str(description.requestId),
                    "revision": description.revision,
                    "kind": description.kind,
                    "location": {"anchorId": anchor["id"], "spanIds": ids},
                    "bullets": bullets,
                    "answerSections": sections,
                    "references": references,
                    "warnings": [],
                }
                await run_in_threadpool(persist, key, expires, result)
            return JSONResponse(result)
        except TransferError as exc:
            if pending is not None and exc.status in (429, 503):
                await run_in_threadpool(mark_retryable_failure, engine, key, expires)
            return problem(
                request,
                exc.status,
                exc.code,
                "Explanation unavailable",
                exc.status in (429, 503) or exc.code == "REQUEST_IN_PROGRESS",
            )
        except (TimeoutError, AnalysisError):
            if pending is not None:
                await run_in_threadpool(mark_retryable_failure, engine, key, expires)
            return problem(
                request, 503, "PARSER_TIMEOUT", "Explanation unavailable", True
            )
        except SQLAlchemyError:
            return problem(
                request, 503, "SERVICE_UNAVAILABLE", "Explanation unavailable", True
            )
        finally:
            try:
                if reader is not None:
                    with CancelScope(shield=True):
                        await run_in_threadpool(reader.close)
            finally:
                explanations.release()

    @app.delete("/v1/documents/{doc_id}/chat-receipts", status_code=204)
    async def clear_chat(request: Request, doc_id: str):
        key = parse_id(doc_id)
        epochs = request.query_params.getlist("epoch")
        epoch = parse_id(epochs[0]) if len(epochs) == 1 else None

        def operation(db, install_id):
            if key is None:
                raise TransferError(404, "DOCUMENT_NOT_FOUND")
            if epoch is None:
                raise TransferError(422, "INVALID_CHAT_EPOCH")
            clear_chat_epoch(db, install_id, key, epoch)
            return Response(status_code=204)

        return await document_operation(request, operation)

    @app.delete("/v1/documents/{doc_id}")
    async def delete_document(request: Request, doc_id: str):
        authorization = credentials(request)
        key = parse_id(doc_id)

        def perform():
            if authorization is None or not registry.authenticate(*authorization):
                raise TransferError(401, "INVALID_CREDENTIALS")
            if key is None:
                raise TransferError(404, "DOCUMENT_NOT_FOUND")
            with engine.begin() as db:
                return request_deletion(db, authorization[0], key)

        try:
            status, value = await run_in_threadpool(perform)
            return JSONResponse(value, status_code=status)
        except TransferError as exc:
            return problem(request, exc.status, exc.code, "Deletion unavailable")
        except SQLAlchemyError as exc:
            if getattr(getattr(exc, "orig", None), "sqlstate", None) == "55P03":
                return problem(
                    request, 409, "REQUEST_IN_PROGRESS", "Deletion unavailable", True
                )
            return problem(
                request, 503, "SERVICE_UNAVAILABLE", "Deletion unavailable", True
            )

    @app.get("/v1/documents/{doc_id}/deletion")
    async def get_deletion(request: Request, doc_id: str):
        key = parse_id(doc_id)

        def operation(db, install_id):
            if key is None:
                raise TransferError(404, "DOCUMENT_NOT_FOUND")
            return JSONResponse(deletion_status(db, install_id, key))

        return await document_operation(request, operation)

    return app
