import os
import re
from contextlib import asynccontextmanager
from uuid import UUID, uuid4

from fastapi import FastAPI, Request, Response
from fastapi.responses import JSONResponse
from sqlalchemy import create_engine, make_url
from sqlalchemy.exc import SQLAlchemyError
from starlette.concurrency import run_in_threadpool

from .registry import Registry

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


def credentials(request: Request, path_id: str) -> tuple[UUID, bytes] | None:
    ids = request.headers.getlist("x-installation-id")
    auth = request.headers.getlist("authorization")
    if ids != [path_id] or len(auth) != 1:
        return None
    scheme, _, value = auth[0].partition(" ")
    if scheme.casefold() != "bearer" or HEX_SECRET.fullmatch(value) is None:
        return None
    try:
        install_id = UUID(path_id)
    except ValueError:
        return None
    if str(install_id) != path_id or install_id.int == 0:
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


def create_app() -> FastAPI:
    pepper = load_pepper()
    engine = create_engine(
        database_url(),
        hide_parameters=True,
        pool_pre_ping=True,
        pool_timeout=5,
        connect_args={"connect_timeout": 3},
    )
    registry = Registry(engine, pepper)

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

    return app
