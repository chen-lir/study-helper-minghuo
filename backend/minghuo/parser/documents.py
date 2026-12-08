from collections.abc import Iterator
from dataclasses import dataclass

MAX_SOURCE_BYTES = 50 * 1024 * 1024
MAX_TEXT_CHARS = 2_000_000
MAX_PDF_PAGES = 500
MAX_DOCX_PARAGRAPHS = 10_000
MAX_DOCX_ENTRIES = 10_000
MAX_DOCX_BYTES = 200 * 1024 * 1024


class ParseError(Exception):
    def __init__(self, code: str) -> None:
        super().__init__(code)
        self.code = code


@dataclass(frozen=True)
class Anchor:
    id: str
    ordinal: int
    kind: str
    filePage: int | None = None
    printedLabel: str | None = None
    sectionPath: tuple[str, ...] | None = None
    paragraphOrdinal: int | None = None
    anchorText: str | None = None


@dataclass(frozen=True)
class Span:
    id: str
    anchorId: str
    ordinal: int
    text: str


class Extraction:
    def __init__(self) -> None:
        self.anchors: list[Anchor] = []
        self.spans: list[Span] = []
        self.warnings: list[dict[str, str]] = []
        self._characters = 0

    def add(self, anchor: Anchor, text: str) -> None:
        self.anchors.append(anchor)
        self._characters += len(text)
        if self._characters > MAX_TEXT_CHARS:
            raise ParseError("LIMIT_EXCEEDED")
        for chunk in split_text(text):
            ordinal = len(self.spans) + 1
            self.spans.append(Span(f"span-{ordinal}", anchor.id, ordinal, chunk))

    def validate(self) -> None:
        if not self.spans:
            raise ParseError("INVALID_DOCUMENT")


def split_text(text: str) -> Iterator[str]:
    text = text.strip()
    start = 0
    while len(text) - start > 900:
        boundary = max(
            text.rfind(char, start + 300, start + 900) for char in "。！？.!?\n"
        )
        end = boundary + 1 if boundary != -1 else start + 900
        if chunk := text[start:end].strip():
            yield chunk
        start = end
    if chunk := text[start:].strip():
        yield chunk
