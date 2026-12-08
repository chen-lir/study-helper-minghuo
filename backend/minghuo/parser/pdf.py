from contextlib import closing, contextmanager
from io import BytesIO

import pypdfium2 as pdfium
from pypdf import PdfReader
from pypdf.errors import PyPdfError
from pypdfium2 import PdfiumError

from .documents import MAX_PDF_PAGES, Anchor, Extraction, ParseError


@contextmanager
def open_pdf(source: bytes):
    if not source.startswith(b"%PDF-"):
        raise ParseError("INVALID_DOCUMENT")
    try:
        reader = PdfReader(BytesIO(source), strict=True)
        if reader.is_encrypted:
            raise ParseError("ENCRYPTED_DOCUMENT")
        page_count = len(reader.pages)
        if page_count > MAX_PDF_PAGES:
            raise ParseError("LIMIT_EXCEEDED")
        if page_count == 0:
            raise ParseError("INVALID_DOCUMENT")
        with closing(pdfium.PdfDocument(source)) as document:
            if len(document) != page_count:
                raise ParseError("INVALID_DOCUMENT")
            yield reader, document
    except (PyPdfError, PdfiumError, ValueError, OverflowError) as exc:
        raise ParseError("INVALID_DOCUMENT") from exc


def extract_pdf(source: bytes, recognize=None) -> Extraction:
    result = Extraction()
    with open_pdf(source) as (reader, document):
        labels = reader.page_labels if "/PageLabels" in reader.root_object else None
        for index in range(len(document)):
            page_number = index + 1
            anchor_id = f"page-{page_number}"
            label = labels[index] if labels else None
            with closing(document[index]) as page:
                with closing(page.get_textpage()) as text_page:
                    text = text_page.get_text_bounded().strip()
                # Keep sparse text when OCR returns no better evidence.
                if sum(char.isalnum() for char in text) < 12:
                    recognized = (
                        recognize(render_page(page, 3500, 300)).strip()
                        if recognize
                        else ""
                    )
                    if len(recognized) > len(text):
                        text = recognized
                    if sum(char.isalnum() for char in text) < 12:
                        result.warnings.append(
                            {"anchorId": anchor_id, "code": "TEXT_LIMITED"}
                        )
            result.add(
                Anchor(
                    anchor_id,
                    page_number,
                    "page",
                    filePage=page_number,
                    printedLabel=label if label and len(label) <= 80 else None,
                ),
                text,
            )
    result.validate()
    return result


def render_pdf(source: bytes, file_page: int) -> bytes:
    with open_pdf(source) as (_, document):
        if not 1 <= file_page <= len(document):
            raise ParseError("INVALID_DOCUMENT")
        with closing(document[file_page - 1]) as page:
            return render_page(page, 1600, None)


def render_page(page, max_edge: int, max_dpi: int | None) -> bytes:
    longest = max(page.get_size())
    if longest <= 0 or min(page.get_size()) <= 0:
        raise ParseError("INVALID_DOCUMENT")
    scale = max_edge / longest
    if max_dpi is not None:
        scale = min(scale, max_dpi / 72)
    with closing(page.render(scale=scale)) as bitmap, bitmap.to_pil() as image:
        output = BytesIO()
        image.save(output, format="PNG")
        return output.getvalue()
