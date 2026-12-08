import os
import subprocess
import sys

import pytest

from minghuo.parser.__main__ import MAX_OCR_BYTES, run_ocr
from minghuo.parser.documents import ParseError


def test_ocr_output_limit():
    child = f"import sys; sys.stdout.buffer.write(b'x' * {MAX_OCR_BYTES + 1}); sys.stdout.flush()"
    with (
        subprocess.Popen(
            [sys.executable, "-c", child], stdin=subprocess.PIPE, stdout=subprocess.PIPE
        ) as process,
        pytest.raises(ParseError, match="LIMIT_EXCEEDED"),
    ):
        run_ocr(process, b"synthetic image bytes")


def test_ocr_process_reads_stdin():
    with subprocess.Popen(
        [
            sys.executable,
            "-c",
            "import sys; sys.stdout.buffer.write(sys.stdin.buffer.read())",
        ],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
    ) as process:
        assert run_ocr(process, b"synthetic image bytes") == b"synthetic image bytes"


def test_real_tesseract_scan(tmp_path):
    from pathlib import Path

    from PIL import Image, ImageDraw, ImageFont

    from minghuo.parser.__main__ import recognize
    from minghuo.parser.pdf import extract_pdf

    executable = os.environ.get("MINGHUO_TEST_TESSERACT")
    font = os.environ.get("MINGHUO_TEST_OCR_FONT")
    if not executable or not font:
        pytest.skip("Tesseract executable and CJK font paths are required")
    path = tmp_path / "synthetic-scan.pdf"
    with Image.new("RGB", (1700, 1000), "white") as image:
        draw = ImageDraw.Draw(image)
        draw.multiline_text(
            (100, 150),
            "Synthetic reading example\n明惑中文识别测试",
            fill="black",
            font=ImageFont.truetype(font, 64),
            spacing=60,
        )
        image.save(path, "PDF", resolution=200)
    result = extract_pdf(
        path.read_bytes(), lambda png: recognize(Path(executable), png)
    )
    text = result.spans[0].text
    assert "Synthetic reading example" in text
    assert "中文识别" in text.replace(" ", "")
