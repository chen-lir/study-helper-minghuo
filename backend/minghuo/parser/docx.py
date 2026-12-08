from io import BytesIO
from pathlib import PurePosixPath
from xml.etree.ElementTree import Element
from xml.etree.ElementTree import ParseError as XmlError
from zipfile import ZIP_DEFLATED, ZIP_STORED, BadZipFile, ZipFile

from defusedxml.common import DefusedXmlException
from defusedxml.ElementTree import fromstring

from .documents import (
    MAX_DOCX_BYTES,
    MAX_DOCX_ENTRIES,
    MAX_DOCX_PARAGRAPHS,
    Anchor,
    Extraction,
    ParseError,
)

WORD = "{http://schemas.openxmlformats.org/wordprocessingml/2006/main}"
MATH = "{http://schemas.openxmlformats.org/officeDocument/2006/math}"
TYPES = "{http://schemas.openxmlformats.org/package/2006/content-types}"
MAX_XML_BYTES = 32 * 1024 * 1024
MAIN_TYPE = (
    "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"
)


def extract_docx(source: bytes) -> Extraction:
    if not source.startswith(b"PK\x03\x04"):
        raise ParseError("INVALID_DOCUMENT")
    try:
        with ZipFile(BytesIO(source)) as archive:
            validate_archive(archive)
            content_types = read_xml(archive, "[Content_Types].xml")
            validate_content_types(content_types)
            root = read_xml(archive, "word/document.xml")
            styles = (
                read_xml(archive, "word/styles.xml")
                if "word/styles.xml" in archive.namelist()
                else None
            )
            return extract_body(root, heading_levels(styles))
    except (
        BadZipFile,
        DefusedXmlException,
        KeyError,
        NotImplementedError,
        XmlError,
    ) as exc:
        raise ParseError("INVALID_DOCUMENT") from exc


def validate_archive(archive: ZipFile) -> None:
    entries = archive.infolist()
    if (
        len(entries) > MAX_DOCX_ENTRIES
        or sum(entry.file_size for entry in entries) > MAX_DOCX_BYTES
    ):
        raise ParseError("LIMIT_EXCEEDED")

    seen: set[str] = set()
    for entry in entries:
        name = entry.orig_filename
        parts = PurePosixPath(name).parts
        canonical = name.casefold().rstrip("/")
        if (
            not parts
            or name.startswith("/")
            or "\\" in name
            or ":" in name
            or "\x00" in name
            or any(part in ("", ".", "..") for part in name.rstrip("/").split("/"))
            or canonical in seen
            or entry.compress_type not in (ZIP_DEFLATED, ZIP_STORED)
            or entry.flag_bits & 1
            or any("vbaproject" in part.casefold() for part in parts)
        ):
            raise ParseError("INVALID_DOCUMENT")
        seen.add(canonical)


def read_xml(archive: ZipFile, name: str) -> Element:
    if archive.getinfo(name).file_size > MAX_XML_BYTES:
        raise ParseError("LIMIT_EXCEEDED")
    with archive.open(name) as stream:
        content = stream.read(MAX_XML_BYTES + 1)
    if len(content) > MAX_XML_BYTES:
        raise ParseError("LIMIT_EXCEEDED")
    return fromstring(
        content, forbid_dtd=True, forbid_entities=True, forbid_external=True
    )


def validate_content_types(root: Element) -> None:
    if root.tag != TYPES + "Types":
        raise ParseError("INVALID_DOCUMENT")
    allowed_main = False
    for entry in root:
        content_type = entry.get("ContentType", "")
        if (
            "macroenabled" in content_type.casefold()
            or "vbaproject" in content_type.casefold()
        ):
            raise ParseError("INVALID_DOCUMENT")
        if (
            entry.tag == TYPES + "Override"
            and entry.get("PartName") == "/word/document.xml"
        ):
            if allowed_main or content_type != MAIN_TYPE:
                raise ParseError("INVALID_DOCUMENT")
            allowed_main = True
    if not allowed_main:
        raise ParseError("INVALID_DOCUMENT")


def outline_level(paragraph_properties: Element | None) -> int | None:
    if paragraph_properties is None:
        return None
    value = paragraph_properties.find(WORD + "outlineLvl")
    level = value.get(WORD + "val", "") if value is not None else ""
    return int(level) if level in "0123456789" and len(level) == 1 else None


def heading_levels(root: Element | None) -> dict[str, int]:
    if root is None:
        return {}
    definitions = {}
    for element in root.findall(WORD + "style"):
        if element.get(WORD + "type") != "paragraph":
            continue
        style = element.get(WORD + "styleId", "")
        parent = element.find(WORD + "basedOn")
        definitions[style] = (
            outline_level(element.find(WORD + "pPr")),
            parent.get(WORD + "val", "") if parent is not None else "",
        )

    levels: dict[str, int | None] = {}
    for style in definitions:
        current = style
        chain = set()
        while current in definitions and current not in chain and current not in levels:
            chain.add(current)
            level, parent = definitions[current]
            if level is not None:
                levels[current] = level
                break
            current = parent
        for name in chain:
            levels[name] = levels.get(current)
    return {name: level for name, level in levels.items() if level is not None}


def paragraphs(body: Element):
    containers = {
        WORD + name
        for name in ("tbl", "tr", "tc", "sdt", "sdtContent", "customXml", "ins")
    }
    iterator_stack = [iter(body)]
    while iterator_stack:
        for child in iterator_stack[-1]:
            if child.tag == WORD + "p":
                yield child
            elif child.tag in containers:
                iterator_stack.append(iter(child))
                break
        else:
            iterator_stack.pop()


def paragraph_content(paragraph: Element) -> tuple[str, bool]:
    fragments = []
    image = False
    excluded = {WORD + name for name in ("del", "moveFrom", "pPr", "rPr")}
    graphics = {WORD + name for name in ("drawing", "pict", "object")}
    breaks = {WORD + name for name in ("br", "cr", "tab")}
    pending = [paragraph]
    while pending:
        element = pending.pop()
        if element.tag in excluded:
            continue
        if element.tag in graphics:
            image = True
            continue
        if element.tag in (WORD + "t", MATH + "t"):
            fragments.append(element.text or "")
        elif element.tag in breaks:
            fragments.append(" ")
        else:
            pending.extend(reversed(element))
    return "".join(fragments).strip(), image


def extract_body(root: Element, styles: dict[str, int]) -> Extraction:
    body = root.find(WORD + "body")
    if root.tag != WORD + "document" or body is None:
        raise ParseError("INVALID_DOCUMENT")

    result = Extraction()
    headings: dict[int, str] = {}
    for ordinal, paragraph in enumerate(paragraphs(body), 1):
        if ordinal > MAX_DOCX_PARAGRAPHS:
            raise ParseError("LIMIT_EXCEEDED")
        text, image = paragraph_content(paragraph)
        properties = paragraph.find(WORD + "pPr")
        level = outline_level(properties)
        if level is None and properties is not None:
            style = properties.find(WORD + "pStyle")
            if style is not None:
                level = styles.get(style.get(WORD + "val", ""))
        if level is not None and level < 9 and text:
            headings = {
                depth: title for depth, title in headings.items() if depth < level
            }
            headings[level] = text[:160]
        anchor_id = f"paragraph-{ordinal}"
        result.add(
            Anchor(
                anchor_id,
                ordinal,
                "paragraph",
                sectionPath=tuple(headings.values()),
                paragraphOrdinal=ordinal,
                anchorText=text[:160] or None,
            ),
            text,
        )
        if image:
            result.warnings.append({"anchorId": anchor_id, "code": "UNPARSED_GRAPHICS"})
    result.validate()
    return result
