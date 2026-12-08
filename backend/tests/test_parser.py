import io
import json
import secrets
import subprocess
import sys
from pathlib import Path
from zipfile import ZipFile

import pytest
from PIL import Image
from pypdf import PdfWriter
from pypdf.generic import DecodedStreamObject, DictionaryObject, NameObject

from minghuo.parser import docx
from minghuo.parser.documents import ParseError
from minghuo.parser.docx import extract_docx
from minghuo.parser.pdf import extract_pdf, render_pdf

CONTENT_TYPES = """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
<Override PartName="/word/document.xml"
ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
</Types>"""
WORD_NS = "http://schemas.openxmlformats.org/wordprocessingml/2006/main"


def docx_bytes(body, extras=None):
    xml = f'<w:document xmlns:w="{WORD_NS}"><w:body>{body}</w:body></w:document>'
    data = io.BytesIO()
    with ZipFile(data, "w") as archive:
        archive.writestr("[Content_Types].xml", CONTENT_TYPES)
        archive.writestr("word/document.xml", xml)
        for name, content in (extras or {}).items():
            archive.writestr(name, content)
    return data.getvalue()


def pdf_bytes(*, encrypted=False, has_text=True):
    writer = PdfWriter()
    page = writer.add_blank_page(200, 300)
    if has_text:
        font = DictionaryObject(
            {
                NameObject("/Type"): NameObject("/Font"),
                NameObject("/Subtype"): NameObject("/Type1"),
                NameObject("/BaseFont"): NameObject("/Helvetica"),
            }
        )
        page[NameObject("/Resources")] = DictionaryObject(
            {
                NameObject("/Font"): DictionaryObject({NameObject("/F1"): font}),
            }
        )
        stream = DecodedStreamObject()
        stream.set_data(b"BT /F1 12 Tf 20 150 Td (Synthetic example text) Tj ET")
        page.replace_contents(stream)
    writer.add_blank_page(200, 300)
    writer.set_page_label(0, 1, style="/r")
    if encrypted:
        writer.encrypt(secrets.token_hex(16))
    data = io.BytesIO()
    writer.write(data)
    return data.getvalue()


def test_docx_inherits_heading_and_keeps_table_order():
    styles = f"""<w:styles xmlns:w="{WORD_NS}">
    <w:style w:type="paragraph" w:styleId="Parent">
        <w:pPr><w:outlineLvl w:val="0"/></w:pPr>
    </w:style>
    <w:style w:type="paragraph" w:styleId="Section">
        <w:basedOn w:val="Parent"/>
    </w:style></w:styles>"""
    source = docx_bytes(
        """
    <w:p><w:pPr><w:pStyle w:val="Section"/></w:pPr><w:r><w:t>章节</w:t></w:r></w:p>
    <w:tbl><w:tr><w:tc><w:p><w:r><w:t>单元格</w:t></w:r></w:p></w:tc></w:tr></w:tbl>
    <w:p><w:r><w:t>正文</w:t><w:drawing/></w:r></w:p>""",
        {"word/styles.xml": styles},
    )
    result = extract_docx(source)
    assert [span.text for span in result.spans] == ["章节", "单元格", "正文"]
    assert [anchor.paragraphOrdinal for anchor in result.anchors] == [1, 2, 3]
    assert all(anchor.sectionPath == ("章节",) for anchor in result.anchors)
    assert result.warnings == [{"anchorId": "paragraph-3", "code": "UNPARSED_GRAPHICS"}]


@pytest.mark.parametrize(
    "filename", ["../local.xml", "/root.xml", "word/vbaProject.bin"]
)
def test_docx_rejects_unsuitable_zip_entries(filename):
    source = docx_bytes(
        "<w:p><w:r><w:t>Example</w:t></w:r></w:p>", {filename: "synthetic"}
    )
    with pytest.raises(ParseError, match="INVALID_DOCUMENT"):
        extract_docx(source)


def test_docx_does_not_load_dtd():
    source = docx_bytes("<w:p/>")
    rewritten = io.BytesIO()
    with ZipFile(io.BytesIO(source)) as original, ZipFile(rewritten, "w") as archive:
        for name in original.namelist():
            content = original.read(name)
            if name == "word/document.xml":
                content = b'<!DOCTYPE test [<!ENTITY label "synthetic">]>' + content
            archive.writestr(name, content)
    with pytest.raises(ParseError, match="INVALID_DOCUMENT"):
        extract_docx(rewritten.getvalue())


def test_docx_enforces_paragraph_limit(monkeypatch):
    monkeypatch.setattr(docx, "MAX_DOCX_PARAGRAPHS", 1)
    source = docx_bytes("<w:p/><w:p/>")
    with pytest.raises(ParseError, match="LIMIT_EXCEEDED"):
        extract_docx(source)


def test_pdf_text_page_label_and_blank_page():
    result = extract_pdf(pdf_bytes())
    assert [anchor.filePage for anchor in result.anchors] == [1, 2]
    assert [anchor.printedLabel for anchor in result.anchors] == ["i", "ii"]
    assert [span.text for span in result.spans] == ["Synthetic example text"]
    assert result.warnings == [{"anchorId": "page-2", "code": "TEXT_LIMITED"}]


def test_pdf_ocr_fallback_keeps_physical_order():
    inputs = []

    def fake_ocr(png):
        with Image.open(io.BytesIO(png)) as page:
            inputs.append(page.size)
        return "Synthetic OCR reading"

    result = extract_pdf(pdf_bytes(), fake_ocr)
    assert [span.anchorId for span in result.spans] == ["page-1", "page-2"]
    assert result.spans[1].text == "Synthetic OCR reading"
    assert len(inputs) == 1
    assert max(inputs[0]) <= 3500


def test_pdf_preview_and_physical_page_bounds():
    pdf = pdf_bytes()
    with Image.open(io.BytesIO(render_pdf(pdf, 2))) as image:
        assert image.format == "PNG"
        assert max(image.size) == 1600
    with pytest.raises(ParseError, match="INVALID_DOCUMENT"):
        render_pdf(pdf, 3)


@pytest.mark.parametrize(
    ("options", "code"),
    [
        ({"encrypted": True}, "ENCRYPTED_DOCUMENT"),
        ({"has_text": False}, "INVALID_DOCUMENT"),
    ],
)
def test_pdf_rejects_unreadable_sources(options, code):
    with pytest.raises(ParseError, match=code):
        extract_pdf(pdf_bytes(**options))


def test_cli_docx_json(tmp_path):
    source_path = tmp_path / "example.docx"
    source_path.write_bytes(docx_bytes("<w:p><w:r><w:t>原文</w:t></w:r></w:p>"))
    result = subprocess.run(
        [sys.executable, "-m", "minghuo.parser", "docx", str(source_path)],
        cwd=Path(__file__).resolve().parents[1],
        capture_output=True,
        timeout=10,
        check=True,
    )
    payload = json.loads(result.stdout)
    assert payload["counts"] == {"anchors": 1, "spans": 1}
    assert payload["spans"][0]["text"] == "原文"
