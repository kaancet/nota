"""Every shipped example must run clean (no node errors). Skips until examples exist."""

import json
import random
import re
from pathlib import Path

import polars as pl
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


# question templates (examples/templates): graphs with {slot} blanks, filled in by the app
_TEMPLATES = sorted((Path(__file__).parents[1] / "examples" / "templates").glob("*.json"))


@pytest.mark.parametrize("path", _TEMPLATES, ids=lambda p: p.name)
def test_template_runs(path, tmp_path):
    text = path.read_text(encoding="utf-8")
    template = json.loads(text)
    picks = {s["name"]: s["pick"] for s in template["slots"]}
    assert set(re.findall(r"\{(\w+)\}", text)) == set(picks), "every blank needs a slot, every slot a blank"
    levels = next((s["min"] for s in template["slots"] if s["pick"] == "groups"), 3)
    rows = [(subject, level) for level in range(levels) for subject in range(8)]
    rng = random.Random(0)
    make = {
        "number": lambda: [10 + 3 * level + rng.gauss(0, 1) for _, level in rows],
        "groups": lambda: [f"level {level}" for _, level in rows],
        "subject": lambda: [f"s{subject}" for subject, _ in rows],
        "order": lambda: [8 - subject for subject, _ in rows],   # backwards: the template has to sort
        "columns": lambda: [float(subject) for subject, _ in rows],
    }
    csv = tmp_path / "data.csv"
    data = {f"my {name}": make[pick]() for name, pick in picks.items()}
    # an unrelated all-blank column (real files have them) must not cost any rows
    pl.DataFrame({**data, "unused": [None] * len(rows)}).write_csv(csv)
    for name in picks:   # column names with spaces on purpose
        text = text.replace("{%s}" % name, f"my {name}")
    doc = json.loads(text)
    next(n for n in doc["nodes"] if n["id"] == "src")["params"] = {"path": str(csv)}

    result = handle({"id": 1, "method": "run_graph", "params": {"graph": nota_to_graph_doc(doc)}})["result"]

    assert not {nid: p["error"] for nid, p in result.items() if "error" in p}
    headline = result[template["result"]]
    if next(n["kind"] for n in doc["nodes"] if n["id"] == template["result"]).startswith("pg."):
        assert headline["columns"][-1] == "apa" and headline["rows"][0][-1]
    else:
        assert headline["type"] == "html" or headline["rows"]
    if "order" in picks.values():
        assert [r[0] for r in result["sort"]["rows"]] == list(range(1, 9))


def test_compare_groups_has_exactly_one_template_per_case():
    templates = [json.loads(p.read_text(encoding="utf-8")) for p in _TEMPLATES]
    for blanks in ({"value", "group"}, {"value", "group", "subject"}):
        for count in range(2, 21):
            found = [t for t in templates if t["button"] == "Compare groups"
                     and {s["name"] for s in t["slots"]} == blanks
                     and all(s["min"] <= count <= s["max"] for s in t["slots"] if s["pick"] == "groups")]
            assert len(found) == 1, f"{sorted(blanks)} with {count} groups: {len(found)} templates"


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
