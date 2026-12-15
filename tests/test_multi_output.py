"""Nodes with several outputs (_misc/MULTI-OUTPUT-PLAN.md, MASTER M3): a TypedDict return -> one port per field.

This module uses future annotations on purpose: the return annotation is then the string "Split".
"""

from __future__ import annotations

from typing import TypedDict

import polars as pl
import pytest

import helpers  # noqa: F401  -- test.source
import nota.nodes  # noqa: F401  -- sink.preview, io.input / io.output
from nota.core import REGISTRY, Graph, create_node, run
from nota.core.registry import node
from nota.server import handle


class Split(TypedDict):
    train: pl.LazyFrame
    test: pl.LazyFrame
    n: int


@node("test.split", "Test")
def _split(frame: pl.LazyFrame) -> Split:
    return {"train": frame.head(2), "test": frame.tail(1).select("v"), "n": 3}


@node("test.split_broken", "Test")
def _split_broken(frame: pl.LazyFrame) -> Split:
    return {"train": frame}


@node("test.count", "Test")
def _count() -> int:
    return 1


@node("test.mapping", "Test")
def _mapping() -> dict:
    return {}


def graph(kind="test.split", test_port="test") -> Graph:
    g = Graph().add("src", "test.source").add("sp", kind).add("a", "sink.preview").add("b", "sink.preview")
    g.connect("src", "sp", "frame")
    g.connect("sp", "a", "frame", out="train")
    g.connect("sp", "b", "frame", out=test_port)
    return g


def rpc(method: str, g: Graph, **params) -> dict:
    r = handle({"id": 1, "method": method, "params": {"graph": g.to_dict(), **params}})
    assert "error" not in r, r
    return r["result"]


def test_typed_dict_gives_one_port_per_field():
    outs = REGISTRY["test.split"].public()["outputs"]
    assert [(p["name"], p["type"]) for p in outs] == [("train", "frame"), ("test", "frame"), ("n", "scalar")]


def test_output_types_unknown_is_any_primitive_is_scalar():
    assert REGISTRY["test.count"].outputs[0].type == "scalar"
    assert REGISTRY["test.mapping"].outputs[0].type == "any"
    assert REGISTRY["LazyFrame.group_by"].outputs[0].type == "any"      # LazyGroupBy
    assert REGISTRY["LazyFrame.filter"].outputs[0].type == "frame"


def test_each_wire_gets_its_port():
    res = run(graph())
    assert res["a"]["rows"] == [["a", 1], ["b", 2]]
    assert res["b"]["rows"] == [[3]]


def test_composite_inside_and_as_result(tmp_path):
    inner = {"nodes": [
        {"id": "in", "kind": "io.input", "params": {}, "inputs": {}},
        {"id": "sp", "kind": "test.split", "params": {}, "inputs": {"frame": [["in", "out"]]}},
        {"id": "o", "kind": "io.output", "params": {}, "inputs": {"value": [["sp", "test"]]}},
    ]}
    for kind, output_node, rows in [("composite.mo_test", "o", [[3]]),             # wired from `test`
                                    ("composite.mo_primary", "sp", [["a", 1], ["b", 2]])]:  # result node: primary
        create_node({"name": kind, "kind": kind, "inputs": [{"name": "frame", "type": "frame"}],
                     "outputs": [{"name": "out", "type": "frame"}], "input_of": {"frame": "in"},
                     "output_node": output_node, "subgraph": inner}, tmp_path)
        g = Graph().add("src", "test.source").add("c", kind).add("pv", "sink.preview")
        g.connect("src", "c", "frame")
        g.connect("c", "pv", "frame")
        assert run(g)["pv"]["rows"] == rows


def test_run_graph_payload():
    res = rpc("run_graph", graph())
    sp = res["sp"]
    assert list(sp["outputs"]) == ["train", "test", "n"]
    assert {k: v for k, v in sp.items() if k not in ("outputs", "ms", "log")} == sp["outputs"]["train"]
    assert sp["outputs"]["test"]["columns"] == ["v"] and sp["outputs"]["n"]["value"] == 3
    assert res["b"]["rows"] == [[3]]
    assert "outputs" not in res["src"] and "outputs" not in res["a"]   # single output: unchanged


def test_missing_port_fails_node_and_downstream():
    res = rpc("run_graph", graph("test.split_broken"))
    assert res["sp"]["error"] == "ValueError: test.split_broken returned no 'test' output (got: train)"
    assert "upstream" in res["a"]["error"] and "upstream" in res["b"]["error"]


def test_wire_from_unknown_port_fails_its_target():
    res = rpc("run_graph", graph(test_port="nope"))
    assert "has no output 'nope'" in res["b"]["error"]
    assert "error" not in res["a"]


def test_preview_schema_columns_per_port():
    g = graph()
    assert rpc("preview", g, node_id="sp")["outputs"]["test"]["columns"] == ["v"]
    one = rpc("preview", g, node_id="sp", out="test")
    assert one["columns"] == ["v"] and "outputs" not in one
    assert rpc("schema", g, node_id="sp") == {"g": "String", "v": "Int64"}    # primary
    assert rpc("schema", g, node_id="sp", out="test") == {"v": "Int64"}
    g.add("kt", "simple.keep_columns").add("kp", "simple.keep_columns")   # column lists need a frame port
    g.connect("sp", "kt", "frame", out="test")
    g.connect("sp", "kp", "frame", out="train")
    assert rpc("columns", g, node_id="kt") == ["v"]
    assert rpc("columns", g, node_id="kp") == ["g", "v"]
    assert rpc("input_schema", g, node_id="kt") == {"frame": {"v": "Int64"}}


def test_imported_typed_dict(tmp_path):
    from nota.core import import_function

    f = tmp_path / "halves.py"
    f.write_text("import polars as pl\nfrom typing import TypedDict\n\n"
                 "class Halves(TypedDict):\n    first: pl.LazyFrame\n    second: pl.LazyFrame\n\n"
                 "def halves(frame: pl.LazyFrame) -> Halves:\n"
                 "    return {'first': frame.head(1), 'second': frame.tail(1)}\n")
    e = import_function(str(f))
    assert [p["name"] for p in e["outputs"]] == ["first", "second"]
    g = Graph().add("src", "test.source").add("h", e["kind"]).add("pv", "sink.preview")
    g.connect("src", "h", "frame")
    g.connect("h", "pv", "frame", out="second")
    assert run(g)["pv"]["rows"] == [["a", 3]]


@pytest.fixture(autouse=True)
def _drop_composites():
    yield
    for k in ("composite.mo_test", "composite.mo_primary"):
        REGISTRY.pop(k, None)
