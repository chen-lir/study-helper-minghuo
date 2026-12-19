"""Windows desktop integration runner. Invoke through scripts/test-windows.ps1."""

import json
import os
import secrets
import socket
import ssl
import subprocess
import sys
from contextlib import contextmanager
from hashlib import sha256
from http.client import HTTPSConnection
from pathlib import Path
from tempfile import TemporaryDirectory
from time import monotonic, sleep

import psycopg
from PIL import Image, ImageDraw, ImageFont

BACKEND = Path(__file__).resolve().parents[1]
HOST = "127.0.0.1"


def free_port():
    with socket.socket() as listener:
        listener.bind((HOST, 0))
        return listener.getsockname()[1]


@contextmanager
def database(work, binaries):
    """Use only the cluster created here, regardless of the caller's database settings."""
    initdb = binaries / "initdb.exe"
    ctl = binaries / "pg_ctl.exe"
    if b" 16." not in subprocess.check_output([initdb, "--version"]):
        raise RuntimeError("PostgreSQL 16 is required")
    secret = secrets.token_hex(32)
    password_file = work / "init.pw"
    password_file.write_text(secret, encoding="ascii")
    try:
        subprocess.run(
            [
                initdb,
                "-D",
                "pg",
                "-U",
                "postgres",
                "--pwfile=init.pw",
                "--auth=scram-sha-256",
                "--no-locale",
                "-E",
                "UTF8",
            ],
            cwd=work,
            check=True,
            stdout=subprocess.DEVNULL,
            timeout=60,
        )
    finally:
        password_file.unlink()
    port = free_port()
    control = [ctl, "-D", "pg", "-w", "-t", "30"]
    subprocess.run(
        [*control, "-l", "postgres.log", "-o", f"-h {HOST} -p {port}", "start"],
        cwd=work,
        check=True,
    )
    try:
        yield f"postgresql://postgres:{secret}@{HOST}:{port}/postgres"
    finally:
        subprocess.run([*control, "-m", "fast", "stop"], cwd=work, check=True)


@contextmanager
def service(env, *args):
    with subprocess.Popen([sys.executable, "-m", *args], cwd=BACKEND, env=env) as child:
        try:
            yield child
        finally:
            if child.poll() is None:
                child.terminate()


def wait_ready(api, port, cert):
    context = ssl.create_default_context(cafile=str(cert))
    deadline = monotonic() + 20
    while api.poll() is None and monotonic() < deadline:
        connection = HTTPSConnection(HOST, port, timeout=2, context=context)
        try:
            connection.request("GET", "/v1/health/ready")
            if connection.getresponse().status == 200:
                return
        except (ConnectionRefusedError, TimeoutError):
            pass
        finally:
            connection.close()
        sleep(0.2)
    raise RuntimeError("Local HTTPS API failed readiness check")


def samples(work, font):
    sys.path.insert(0, str(BACKEND))
    from test_parser import docx_bytes, pdf_bytes

    pdf = work / "text.pdf"
    pdf.write_bytes(pdf_bytes())
    scan = work / "scan.pdf"
    with Image.new("RGB", (1700, 1000), "white") as image:
        ImageDraw.Draw(image).multiline_text(
            (100, 150),
            "Synthetic reading example\n明惑中文识别测试",
            fill="black",
            font=ImageFont.truetype(str(font), 64),
            spacing=60,
        )
        image.save(scan, "PDF", resolution=200)
    docx = work / "interrupt.docx"
    docx.write_bytes(
        docx_bytes(
            "<w:p><w:r><w:t>学习资料 Example</w:t></w:r></w:p>",
            {"word/unused.bin": b"z" * (2 * 1024 * 1024)},
        )
    )
    return [(pdf, "--live"), (scan, "--live"), (docx, "--live-interrupt")]


def main(output, dotnet, binaries, font):
    # Do not inherit libpq service/host overrides or an existing service configuration.
    for name in list(os.environ):
        if name.startswith(("PG", "OLLAMA_")) or name in {
            "DATABASE_URL",
            "TOKEN_PEPPER",
        }:
            del os.environ[name]
    cert = output / "loopback.pem"
    ocr = os.environ["MINGHUO_TEST_TESSERACT"]
    report = []
    with TemporaryDirectory(dir=output) as tmp:
        work = Path(tmp)
        cases = samples(work, font)
        with database(work, binaries) as url:
            env = dict(
                os.environ,
                DATABASE_URL=url.replace("postgresql:", "postgresql+psycopg:"),
                TESSDATA_PREFIX=os.environ["MINGHUO_TEST_TESSDATA"],
            )
            subprocess.run(
                [sys.executable, "-m", "alembic", "upgrade", "head"],
                cwd=BACKEND,
                env=env,
                timeout=30,
                check=True,
            )
            port = free_port()
            with (
                service(
                    dict(env, TOKEN_PEPPER=secrets.token_hex(32)),
                    "uvicorn",
                    "minghuo.api.app:create_app",
                    "--factory",
                    "--host",
                    HOST,
                    "--port",
                    str(port),
                    "--ssl-certfile",
                    cert,
                    "--ssl-keyfile",
                    output / "loopback.key",
                    "--no-access-log",
                ) as api,
                service(env, "minghuo.worker", "--tesseract", ocr) as worker,
            ):
                wait_ready(api, port, cert)
                for path, mode in cases:
                    if worker.poll() is not None:
                        raise RuntimeError("Worker exited before import")
                    digest = sha256(path.read_bytes()).hexdigest()
                    print(path.name, digest, flush=True)
                    start = monotonic()
                    subprocess.run(
                        [
                            dotnet,
                            "run",
                            "--project",
                            "desktop/tests/InstallationSmoke",
                            "-c",
                            "Release",
                            "--no-build",
                            "--",
                            mode,
                            work,
                            f"https://{HOST}:{port}",
                            cert,
                            path,
                        ],
                        cwd=BACKEND.parent,
                        check=True,
                        timeout=110,
                    )
                    report.append(
                        {
                            "sample": path.name,
                            "sha256": digest,
                            "interrupt": mode == "--live-interrupt",
                            "elapsedSeconds": round(monotonic() - start, 2),
                        }
                    )
            with psycopg.connect(url) as db:
                counts = db.execute(
                    """SELECT (SELECT count(*) FROM deleted_documents),
                              (SELECT count(*) FROM documents),
                              (SELECT count(*) FROM source_parts),
                              (SELECT count(*) FROM analysis_jobs),
                              (SELECT count(*) FROM index_packages),
                              (SELECT count(*) FROM explanation_evidence)"""
                ).fetchone()
                if counts != (len(cases), 0, 0, 0, 0, 0):
                    raise RuntimeError("Unexpected records after deletion")
    (output / "live-import.json").write_text(
        json.dumps({"passed": report, "deletionReceipts": counts[0]}, indent=2),
        encoding="utf-8",
    )
    print("All three desktop recovery and cloud deletion checks passed.")


if __name__ == "__main__":
    # Preserve ASCII drive aliases used by Windows builds of PostgreSQL.
    main(*(Path(arg).absolute() for arg in sys.argv[1:]))
