import argparse
import json
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor
from dataclasses import asdict
from functools import partial
from pathlib import Path

from .documents import MAX_SOURCE_BYTES, ParseError
from .docx import extract_docx
from .pdf import extract_pdf, render_pdf

MAX_OCR_BYTES = 1024 * 1024


def run_ocr(process: subprocess.Popen, png: bytes) -> bytes:
    assert process.stdin is not None
    assert process.stdout is not None

    def feed_image() -> None:
        try:
            with process.stdin as stream:
                stream.write(png)
        except BrokenPipeError:
            # A child that rejects its input exits before consuming the full image.
            pass

    def read_text() -> bytes:
        output = process.stdout.read(MAX_OCR_BYTES + 1)
        if len(output) > MAX_OCR_BYTES:
            process.kill()
            raise ParseError("LIMIT_EXCEEDED")
        return output

    with ThreadPoolExecutor(max_workers=2) as io_tasks:
        writer = io_tasks.submit(feed_image)
        reader = io_tasks.submit(read_text)
        try:
            exit_code = process.wait(timeout=30)
        except subprocess.TimeoutExpired as exc:
            process.kill()
            process.wait()
            raise ParseError("PARSER_TIMEOUT") from exc
        output = reader.result()
        writer.result()
    if exit_code:
        raise ParseError("OCR_UNAVAILABLE")
    return output


def recognize(executable: Path, png: bytes) -> str:
    try:
        with subprocess.Popen(
            [str(executable), "stdin", "stdout", "-l", "chi_sim+eng"],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
        ) as process:
            output = run_ocr(process, png)
    except OSError as exc:
        raise ParseError("OCR_UNAVAILABLE") from exc
    return output.decode("utf-8", errors="replace")


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Extract or render a bounded local document."
    )
    parser.add_argument("format", choices=("pdf", "docx"))
    parser.add_argument("source", type=Path)
    parser.add_argument(
        "--file-page", type=int, help="Write one PDF physical page as PNG to stdout."
    )
    parser.add_argument(
        "--tesseract", type=Path, help="Path to the local Tesseract executable."
    )
    parser.add_argument(
        "--paragraph", type=int, help="Write a DOCX paragraph preview as JSON."
    )
    args = parser.parse_args()
    if args.format != "docx" and args.paragraph is not None:
        parser.error("Paragraph previews require the docx format.")
    if args.format == "docx" and (args.file_page is not None or args.tesseract):
        parser.error("PDF options require the pdf format.")

    try:
        if args.source == Path("-"):
            source = sys.stdin.buffer.read(MAX_SOURCE_BYTES + 1)
        else:
            with args.source.open("rb") as stream:
                source = stream.read(MAX_SOURCE_BYTES + 1)
        if len(source) > MAX_SOURCE_BYTES:
            raise ParseError("LIMIT_EXCEEDED")
        if args.file_page is not None:
            sys.stdout.buffer.write(render_pdf(source, args.file_page))
            return 0

        ocr = partial(recognize, args.tesseract.resolve()) if args.tesseract else None
        extracted = (
            extract_pdf(source, ocr) if args.format == "pdf" else extract_docx(source)
        )
        if args.paragraph is not None:
            if not 1 <= args.paragraph <= len(extracted.anchors):
                raise ParseError("INVALID_DOCUMENT")
            anchor = extracted.anchors[args.paragraph - 1]
            chunks = (
                span.text for span in extracted.spans if span.anchorId == anchor.id
            )
            text = "\n".join(chunks)
            preview = {
                "paragraphOrdinal": anchor.paragraphOrdinal,
                "sectionPath": anchor.sectionPath,
                "text": text[:8192],
                "truncated": len(text) > 8192,
            }
            sys.stdout.buffer.write(
                json.dumps(preview, ensure_ascii=False).encode("utf-8")
            )
            return 0
        response = {
            "anchors": [asdict(anchor) for anchor in extracted.anchors],
            "spans": [asdict(span) for span in extracted.spans],
            "warnings": extracted.warnings,
            "counts": {
                "anchors": len(extracted.anchors),
                "spans": len(extracted.spans),
            },
        }
        if args.format == "pdf" and ocr is None and extracted.warnings:
            response["warnings"].append({"code": "OCR_UNAVAILABLE"})
        sys.stdout.buffer.write(
            json.dumps(response, ensure_ascii=False).encode("utf-8") + b"\n"
        )
    except ParseError as exc:
        print(json.dumps({"code": exc.code}), file=sys.stderr)
        return 1
    except OSError:
        print(json.dumps({"code": "INVALID_DOCUMENT"}), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
