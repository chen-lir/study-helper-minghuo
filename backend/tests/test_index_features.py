import json
from pathlib import Path

from minghuo.worker.analysis import features


def test_shared_norm_v1_examples():
    path = Path(__file__).resolve().parents[2] / "contracts" / "fixtures" / "norm-v1.json"
    for example in json.loads(path.read_text(encoding="utf-8")):
        assert set(features(example["text"])) == set(example["features"])
