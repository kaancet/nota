"""value.* nodes: one constant each, wired into params of other nodes (protocol 1.9)."""

import polars as pl
from helpers import covers

from nota.core import Graph, node, run


@node("test.with_null", "Test")
def _with_null() -> pl.LazyFrame:
    return pl.LazyFrame({"v": [1.0, None, 3.0]})


@covers("value.float")
def test_number_feeds_two_filters():
    g = Graph().add("src", "test.with_null").add("t", "value.float", {"value": 2.0})
    g.add("hi", "simple.filter", {"column": "v", "operator": ">", "value": "0"})
    g.add("lo", "simple.filter", {"column": "v", "operator": "<", "value": "0"})
    for f in ("hi", "lo"):
        g.connect("src", f, "frame").connect("t", f, "value")
    out = run(g)
    assert out["t"] == 2.0
    assert out["hi"].collect()["v"].to_list() == [3.0]
    assert out["lo"].collect()["v"].to_list() == [1.0]


@covers("value.int")
def test_integer_feeds_a_row_count():
    g = Graph().add("src", "test.with_null").add("n", "value.int", {"value": 2})
    g.add("h", "LazyFrame.head", {"n": 99}).connect("src", "h", "self").connect("n", "h", "n")
    assert run(g)["h"].collect().height == 2


@covers("value.text")
def test_text_feeds_a_dropdown():
    g = Graph().add("src", "test.with_null").add("op", "value.text", {"value": "<="})
    g.add("f", "simple.filter", {"column": "v", "operator": ">", "value": "1"})
    g.connect("src", "f", "frame").connect("op", "f", "operator")
    assert run(g)["f"].collect()["v"].to_list() == [1.0]


@covers("value.bool")
def test_bool_feeds_a_checkbox():
    g = Graph().add("src", "test.with_null").add("b", "value.bool", {"value": True})
    g.add("f", "simple.filter", {"column": "v", "operator": ">", "value": "2"})
    g.connect("src", "f", "frame").connect("b", "f", "keep_missing")
    assert run(g)["f"].collect()["v"].to_list() == [None, 3.0]
