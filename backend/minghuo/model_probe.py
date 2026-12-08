"""Probe the Ollama structured-output contract using synthetic content."""

import argparse
import json
import sys
from urllib.parse import urlsplit, urlunsplit
from urllib.request import Request, urlopen

SPAN_ID = "synthetic-1"
SCHEMA = {
    "type": "object",
    "additionalProperties": False,
    "required": ["bullets", "evidenceSpanIds"],
    "properties": {
        "bullets": {
            "type": "array",
            "minItems": 1,
            "maxItems": 3,
            "items": {"type": "string", "minLength": 1, "maxLength": 180},
        },
        "evidenceSpanIds": {
            "type": "array",
            "minItems": 1,
            "maxItems": 1,
            "items": {"type": "string", "enum": [SPAN_ID]},
        },
    },
}


def parse_response(payload: bytes) -> None:
    response = json.loads(payload)
    if not isinstance(response, dict) or response.get("done") is not True:
        raise ValueError("incomplete response")
    if response.get("done_reason") not in (None, "stop"):
        raise ValueError("model response did not stop normally")
    message = response.get("message")
    if not isinstance(message, dict) or not isinstance(message.get("content"), str):
        raise TypeError("invalid message")
    answer = json.loads(message["content"])
    if not isinstance(answer, dict) or set(answer) != set(SCHEMA["required"]):
        raise ValueError("invalid response fields")
    bullets = answer["bullets"]
    if not isinstance(bullets, list) or not 1 <= len(bullets) <= 3:
        raise ValueError("invalid number of bullets")
    if any(
        not isinstance(bullet, str) or not bullet.strip() or len(bullet) > 180
        for bullet in bullets
    ):
        raise ValueError("invalid bullet")
    if answer["evidenceSpanIds"] != [SPAN_ID]:
        raise ValueError("invalid evidence")


def probe(base_url: str, model: str) -> None:
    url = urlsplit(base_url)
    if (
        url.scheme not in ("http", "https")
        or not url.hostname
        or url.username is not None
        or url.password is not None
        or url.path not in ("", "/")
        or url.query
        or url.fragment
    ):
        raise ValueError("invalid base URL")
    endpoint = urlunsplit((url.scheme, url.netloc, "/api/chat", "", ""))
    request = Request(
        endpoint,
        headers={"Content-Type": "application/json"},
        method="POST",
        data=json.dumps(
            {
                "model": model,
                "stream": False,
                "think": False,
                "format": SCHEMA,
                "options": {"temperature": 0, "num_ctx": 8192, "num_predict": 256},
                "messages": [
                    {
                        "role": "system",
                        "content": "根据测试片段生成一条中文要点，并填写给定的证据 ID。",
                    },
                    {"role": "user", "content": f"{SPAN_ID}：三角形具有三条边。"},
                ],
            }
        ).encode("utf-8"),
    )
    with urlopen(request, timeout=45) as response:
        output = response.read(64 * 1024 + 1)
    if len(output) > 64 * 1024:
        raise ValueError("response exceeds size limit")
    parse_response(output)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base-url", default="http://127.0.0.1:11434")
    parser.add_argument("--model", default="qwen3:14b")
    args = parser.parse_args()
    try:
        probe(args.base_url, args.model)
    except (TypeError, ValueError):
        print("INVALID_MODEL_RESPONSE", file=sys.stderr)
        return 1
    except OSError:
        print("MODEL_UNAVAILABLE", file=sys.stderr)
        return 1
    print("MODEL_SCHEMA_OK")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
