"""Every shipped example must run clean (no node errors). Skips until examples exist."""

import json
from pathlib import Path

import pytest

from nota.cli import nota_to_graph_doc
from nota.server import handle

_EXAMPLES = sorted((Path(__file__).parents[1] / "examples").rglob("*.nota"))


def _run(path):
    doc = nota_to_graph_doc(json.loads(path.read_text(encoding="utf-8")))
    return handle({"id": 1, "method": "run_graph", "params": {"graph": doc}})["result"]


@pytest.mark.skipif(not _EXAMPLES, reason="no examples/*.nota yet")
@pytest.mark.parametrize("path", _EXAMPLES, ids=lambda p: p.name)
def test_example_runs(path):
    result = _run(path)
    errored = {nid: p["error"] for nid, p in result.items() if isinstance(p, dict) and "error" in p}
    assert not errored, f"{path.name}: {errored}"


# the stats examples must keep telling the same story: one headline line per result node
@pytest.mark.parametrize("name, node, line", [
    ("02_two_groups", "n7", "t(32.70) = 3.97, p < .001, d = 1.31, 95% CI [5.37, 16.66]"),
    ("02_two_groups", "n8", "U = 274, p = .002, RBC = .60"),
    ("03_before_after", "n7", "t(11) = 9.46, p < .001, d = 2.11, 95% CI [9.34, 15.00]"),
    ("03_before_after", "n8", "W = 0, p < .001, RBC = 1.00"),
    ("04_three_groups", "n6", "F(2, 33) = 13.00, p < .001, ηp² = .441"),
    ("04_three_groups", "n7", "H(2) = 16.07, p < .001"),
    ("05_across_sessions", "n4", "F(4, 44) = 21.80, p < .001, ηG² = .353"),
])
def test_stats_example_results(name, node, line):
    payload = _run(Path(__file__).parents[1] / "examples" / "stats" / f"{name}.nota")[node]
    assert payload["columns"][-1] == "apa" and payload["rows"][0][-1] == line
