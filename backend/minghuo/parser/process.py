from os import environ


def parser_environment():
    """Pass platform and OCR configuration to the isolated parser process."""
    allowed = {
        "SYSTEMROOT",
        "WINDIR",
        "PATH",
        "PATHEXT",
        "TEMP",
        "TMP",
        "TESSDATA_PREFIX",
        "LANG",
        "LC_ALL",
        "TZ",
    }
    return {name: value for name, value in environ.items() if name.upper() in allowed}
