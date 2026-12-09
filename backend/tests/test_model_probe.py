import asyncio
import json
import threading
from http.server import BaseHTTPRequestHandler, HTTPServer

import pytest

from minghuo.model_probe import parse_response, probe


def response_for(**changes):
    answer = {"bullets": ["三角形具有三条边。"], "evidenceSpanIds": ["synthetic-1"]}
    answer.update(changes)
    return json.dumps(
        {"done": True, "message": {"content": json.dumps(answer)}}
    ).encode()


@pytest.mark.parametrize(
    "changes",
    [
        {"evidenceSpanIds": ["unknown"]},
        {"bullets": []},
        {"bullets": ["   "]},
        {"bullets": ["x" * 181]},
        {"extra": "unexpected"},
    ],
)
def test_probe_rejects_invalid_structured_content(changes):
    with pytest.raises(ValueError):
        parse_response(response_for(**changes))


def test_probe_posts_schema_and_validates_reply():
    requests = []

    class Handler(BaseHTTPRequestHandler):
        def do_POST(self):
            requests.append(
                (
                    self.path,
                    json.loads(self.rfile.read(int(self.headers["Content-Length"]))),
                )
            )
            payload = response_for()
            self.send_response(200)
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

    with HTTPServer(("127.0.0.1", 0), Handler) as server:
        thread = threading.Thread(target=server.handle_request)
        thread.start()
        try:
            probe(f"http://127.0.0.1:{server.server_port}", "test-fixture")
        finally:
            thread.join(timeout=3)

    path, body = requests[0]
    assert path == "/api/chat"
    assert body["format"]["additionalProperties"] is False
    assert body["format"]["properties"]["evidenceSpanIds"]["items"]["enum"] == [
        "synthetic-1"
    ]
    assert body["stream"] is False


@pytest.mark.parametrize("detail", [False, True])
def test_summary_model_uses_structured_http_contract(detail):
    from minghuo.api.ollama_summary import (
        OllamaSummary,
        validate_bullets,
        validate_sections,
    )

    captured = []

    class LocalModel(BaseHTTPRequestHandler):
        def do_POST(self):
            payload = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            captured.append((self.path, payload))
            result = (
                {
                    "answerSections": [
                        {
                            "label": "sourceExplanation",
                            "text": "原文解释",
                            "evidenceSpanIds": ["span-1"],
                        }
                    ]
                }
                if detail
                else {"bullets": [{"text": "测试要点", "evidenceSpanIds": ["span-1"]}]}
            )
            body = json.dumps(
                {
                    "done": True,
                    "done_reason": "stop",
                    "message": {"content": json.dumps(result)},
                }
            ).encode()
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

    with HTTPServer(("127.0.0.1", 0), LocalModel) as local:
        local.timeout = 3
        thread = threading.Thread(target=local.handle_request)
        thread.start()
        texts = {"span-1": "合成模型验证资料"}
        try:
            bullets = asyncio.run(
                OllamaSummary(
                    f"http://127.0.0.1:{local.server_port}", "fixture", detail=detail
                )(texts)
            )
        finally:
            thread.join(timeout=4)
        validate = validate_sections if detail else validate_bullets
        assert validate(bullets, texts) == bullets
    path, payload = captured[0]
    assert path == "/api/chat"
    assert payload["stream"] is False
    assert "合成模型验证资料" in payload["messages"][1]["content"]
