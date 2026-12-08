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
