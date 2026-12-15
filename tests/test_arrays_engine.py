"""Labelled arrays in the engine (protocol 1.10): array ports, the 2-D view, the server's kept arrays."""

import json
import warnings

import numpy as np
import pytest
import xarray as xr
from helpers import _test_array  # noqa: F401  (registers test.array)

from nota.cli import _summary
from nota.core import Graph, node, run
from nota.core.preview import array_view, preview, schema_of
from nota.core.registry import REGISTRY
from nota.server import handle

ARRAY_KEYS = {"type", "name", "dtype", "dimensions", "shape", "view", "labels", "columns", "rows",
              "truncated", "columns_hidden", "schema"}


def _da():
    return _test_array()


@node("test.array_mean", "Test")
def _array_mean(array: xr.DataArray, *, dim: str = "time") -> xr.DataArray:
    return array.mean(dim)


def test_dataarray_annotations_give_array_ports():
    spec = REGISTRY["test.array_mean"]
    assert [p.type for p in spec.inputs] == ["array"] and spec.outputs[0].type == "array"


def test_no_reflected_polars_kind_has_an_array_port():
    with warnings.catch_warnings():
        warnings.simplefilter("ignore")
        bad = [k for k, s in REGISTRY.items() if getattr(getattr(s, "fn", None), "__module__", "").startswith("polars")
               and "array" in [p.type for p in (*s.inputs, *s.outputs)]]
    assert bad == []


def test_array_refused_by_table_port_and_param_but_previewed():
    g = Graph().add("a", "test.array").add("h", "LazyFrame.head").add("f", "simple.filter")
    with pytest.raises(ValueError, match="type mismatch"):
        g.connect("a", "h", "self")
    with pytest.raises(ValueError, match="takes a value, not a array"):
        g.connect("a", "f", "value")
    g2 = Graph().add("a", "test.array").add("pv", "sink.preview").connect("a", "pv")
    assert preview(run(g2)["pv"])["type"] == "array"


def test_default_view_first_two_dimensions_with_row_labels():
    v = array_view(_da())
    assert ARRAY_KEYS <= set(v) and v["type"] == "array" and v["name"] == "dff"
    assert v["view"] == {"rows": "trial", "columns": "neuron", "index": {"time": 0}, "at": {"time": "0.0"}}
    assert v["columns"] == ["trial", "opto", "0", "1"]
    assert v["rows"][1] == [1, False, 8.0, 12.0]
    assert v["labels"] == {"opto": ["trial"]} and v["shape"] == [3, 2, 4]
    json.dumps(v)  # JSON-safe


def test_any_pair_and_selector_position_clamped():
    v = array_view(_da(), rows="time", columns="trial", index={"neuron": 9})
    assert v["view"]["index"] == {"neuron": 1} and v["view"]["at"] == {"neuron": "1"}
    assert v["columns"] == ["time", "0", "1", "2"] and v["rows"][1] == [0.033, 5.0, 13.0, 21.0]


def test_same_dimension_twice_moves_columns_and_unknown_dimension_errors():
    assert array_view(_da(), rows="time", columns="time")["view"]["columns"] == "trial"
    with pytest.raises(ValueError, match="no dimension named 'cell'. Dimensions: trial, neuron, time"):
        array_view(_da(), rows="cell")


def test_column_labels_and_column_cap():
    da = _da().assign_coords(phase=("time", list("ppqq")))
    v = array_view(da, rows="trial", columns="time")
    assert v["column_labels"]["0.066"] == {"phase": "q"}
    wide = xr.DataArray(np.zeros((2, 600)), dims=("trial", "time"))
    w = array_view(wide)
    assert len(w["columns"]) == 1 + 500 and w["columns_hidden"] == 100


def test_row_limit_nan_1d_and_0d():
    da = xr.DataArray(np.array([1.0, np.nan, 3.0]), dims=("time",), coords={"time": [0, 1, 2]})
    v = array_view(da, n=2)
    assert v["columns"] == ["time", "value"] and v["rows"] == [[0, 1.0], [1, "nan"]] and v["truncated"]
    assert preview(xr.DataArray(4.5)) == {"type": "scalar", "value": 4.5, "dtype": "float64"}


def test_schema_lists_dimensions_then_labels():
    assert schema_of(_da()) == {"trial": "Int64", "neuron": "Int64", "time": "Float64", "opto": "Boolean"}


def _doc():
    g = Graph().add("a", "test.array").add("m", "test.array_mean").connect("a", "m", "array")
    return g.to_dict()


def test_run_graph_keeps_arrays_and_array_view_reslices_without_running():
    r = handle({"id": 1, "method": "run_graph", "params": {"graph": _doc()}})["result"]
    assert r["a"]["type"] == "array" and r["m"]["dimensions"] == ["trial", "neuron"]
    v = handle({"id": 2, "method": "array_view",
                "params": {"node_id": "a", "rows": "neuron", "columns": "time", "index": {"trial": 2}}})["result"]
    assert v["view"]["at"] == {"trial": "2"}
    assert v["columns"] == ["neuron", "0.0", "0.033", "0.066", "0.1"] and v["rows"][0] == [0, 16.0, 17.0, 18.0, 19.0]


def test_array_view_before_a_run_says_so_and_preview_keeps_one():
    err = handle({"id": 1, "method": "array_view", "params": {"node_id": "a"}})
    assert "run the graph first" in err["error"]["message"]
    handle({"id": 2, "method": "preview", "params": {"graph": _doc(), "node_id": "a"}})
    assert handle({"id": 3, "method": "array_view", "params": {"node_id": "a"}})["result"]["type"] == "array"


def test_columns_of_a_node_wired_to_an_array_are_its_dimensions_and_labels():
    r = handle({"id": 1, "method": "input_schema", "params": {"graph": _doc(), "node_id": "m"}})["result"]
    assert list(r["array"]) == ["trial", "neuron", "time", "opto"]


def test_cli_summary_line():
    assert _summary("a", "test.array", array_view(_da())) == "a  test.array  → array trial 3 × neuron 2 × time 4"
