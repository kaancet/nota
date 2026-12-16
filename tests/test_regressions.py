"""Regression tests -- each encodes a real bug already hit, so it can't return."""

import datetime
import json

import numpy as np
import pingouin as pg
import polars as pl
import pytest
from helpers import preview_of
from polars.testing import assert_frame_equal

from nota import server
from nota.core import Graph
from nota.core.registry import REGISTRY
from nota.nodes.stats import profile


def test_keyword_only_param_passed_as_kwarg(tmp_path):
    # bug: invoke passed all params positionally -> keyword-only `path` crashed write_csv
    path = str(tmp_path / "o.csv")
    g = Graph().add("src", "test.source").add("wr", "sink.write_csv", {"path": path})
    g.connect("src", "wr", "frame")
    assert preview_of(g, "wr") == path


def test_preview_shape_exact_when_untruncated():
    # bug: lazy preview always reported shape rows = None even when the head fit
    from nota.core.preview import preview

    assert preview(pl.LazyFrame({"v": [1, 2, 3]}), n=50)["shape"] == [3, 1]


def test_type_mismatch_caught_at_connect():
    # bug: expr wired into a frame port failed cryptically at run; now blocked at connect
    g = Graph().add("cv", "pl.col", {"name": "v"}).add("flt", "LazyFrame.filter")
    with pytest.raises(ValueError, match="type mismatch"):
        g.connect("cv", "flt", "self")  # expr -> frame port


def test_and_predicates_via_variadic():
    # bug: understanding filter's variadic predicates as AND
    g = Graph().add("src", "test.source")
    g.add("c1", "pl.col", {"name": "v"}).add("gt", "Expr.gt", {"other": 1})
    g.add("c2", "pl.col", {"name": "v"}).add("lt", "Expr.lt", {"other": 3})
    g.add("flt", "LazyFrame.filter").add("pv", "sink.preview")
    g.connect("c1", "gt", "self")
    g.connect("c2", "lt", "self")
    g.connect("gt", "flt", "predicates")
    g.connect("lt", "flt", "predicates")  # both -> AND -> v==2
    g.connect("src", "flt", "self")
    g.connect("flt", "pv")
    assert preview_of(g)["rows"] == [["b", 2]]  # 1 < v < 3 -> v==2 (row g="b")


def test_preview_non_finite_floats_are_valid_json():
    # bug: NaN/inf cells were emitted as bare NaN/Infinity, which the C# JSON parser rejects
    from nota.core.preview import preview

    rows = preview(pl.LazyFrame({"v": [float("nan"), float("inf"), 1.5]}))["rows"]
    json.dumps(rows, allow_nan=False)
    assert rows == [["nan"], ["inf"], [1.5]]


def _pg(name, df, **params):
    return REGISTRY[f"pg.{name}"].invoke({"data": [df.lazy()]}, params).collect()


def _stats_frame():
    rng = np.random.default_rng(0)
    df = pl.DataFrame(
        {
            "a": rng.normal(size=40),
            "b": rng.normal(size=40),
            "c": rng.normal(size=40),
            "d": rng.normal(size=40),
            "flag": rng.integers(0, 2, 40).astype(bool),
            "flag2": rng.integers(0, 2, 40).astype(bool),
            "g": ["x", "y"] * 20,
        }
    )
    i = pl.int_range(pl.len())
    return df.with_columns(
        a=pl.when(i.is_in([1, 6])).then(None).otherwise("a"), flag=pl.when(i.is_in([3, 9])).then(None).otherwise("flag")
    )


def test_profile_all_null_column():
    # bug: "`min` operation not supported for dtype `null`" on an all-null column
    row = profile(pl.LazyFrame({"v": [None, None]})).collect().row(0, named=True)
    assert (row["nulls"], row["unique"], row["min"], row["max"]) == (2, 0, None, None)


def test_nan_policy_dropdowns():
    # bug: nan_policy was free text, and absent where pingouin takes it through **kwargs
    found = {
        k[3:]: (p.default, p.choices)
        for k, s in REGISTRY.items()
        if k.startswith("pg.")
        for p in s.params
        if p.name == "nan_policy"
    }
    three = ["propagate", "omit", "raise"]
    assert found == {
        "pairwise_tests": ("listwise", ["listwise", "pairwise"]),
        "pairwise_corr": ("pairwise", ["pairwise", "listwise"]),
        "cronbach_alpha": ("pairwise", ["pairwise", "listwise"]),
        "intraclass_corr": ("raise", ["raise", "omit"]),
        "homoscedasticity": ("omit", three),
        "wilcoxon": ("propagate", three),
        "mwu": ("propagate", three),
    }
    for name in ("wilcoxon", "mwu"):  # the passed-through value is accepted
        _pg(name, _stats_frame(), x="a", y="b", nan_policy="omit")


def test_homoscedasticity_omits_nulls_by_default():
    # bug: one null gave W=null and equal_var=False
    df = _stats_frame()
    got = _pg("homoscedasticity", df, dv="a", group="g")
    assert got["pval"][0] is not None
    assert_frame_equal(got, _pg("homoscedasticity", df.drop_nulls("a"), dv="a", group="g"))


@pytest.mark.parametrize(
    "name, params",
    [
        ("anderson", {"x": "a"}),  # bug: silently "not normal"
        ("chi2_independence", {"x": "flag", "y": "g"}),  # bug: Cramer's V counted the null rows
        ("chi2_mcnemar", {"x": "flag", "y": "flag2"}),  # bug: "Null values are not allowed."
    ],
)
def test_null_rows_dropped_before_test(name, params):
    df = _stats_frame()
    assert_frame_equal(_pg(name, df, **params), _pg(name, df.drop_nulls(list(params.values())), **params))


@pytest.mark.parametrize(
    "name, params",
    [
        ("ttest", {"x": "flag", "y": "b"}),  # bug: "ufunc 'isnan' not supported"
        ("anova", {"dv": "flag", "between": "g"}),  # bug: "DV must be numeric."
        ("ancova", {"dv": "b", "between": "g", "covar": "flag, c"}),
    ],
)
def test_true_false_column_with_nulls(name, params):
    df = _stats_frame()
    assert_frame_equal(_pg(name, df, **params), _pg(name, df.with_columns(pl.col("flag").cast(pl.Float64)), **params))


def test_box_m_takes_several_columns_and_drops_nulls():
    # bug: "a, b" was not split, so box_m could not run from the app
    df = _stats_frame()
    got = _pg("box_m", df, dvs="a, b", group="g")
    assert_frame_equal(got, _pg("box_m", df.drop_nulls("a"), dvs="a, b", group="g"))


@pytest.mark.parametrize("y, paired", [("", False), ("c, d", False), ("c, d", True)])
def test_multivariate_ttest_takes_several_columns(y, paired):
    # bug: X took one column and Y was passed as text, so the node could never run
    df = _stats_frame()
    got = _pg("multivariate_ttest", df, X="a, b", Y=y, paired=paired)
    arrays = [df.select("a", "b").to_numpy()] + ([df.select("c", "d").to_numpy()] if y else [])
    assert got["pval"][0] == pytest.approx(pg.multivariate_ttest(*arrays, paired=paired)["pval"].iloc[0])


@pytest.mark.parametrize("text", ['[{"v":1},{"v":1.5}]', '[\n  {"v": 1},\n  {"v": 1.5}\n]\n'])
def test_json_array_file_reads_instead_of_killing_the_backend(tmp_path, text):
    # bug: a one-line array made polars panic, which ended the server process
    f = tmp_path / "a.json"
    f.write_text(text)
    g = Graph().add("src", "source.auto", {"path": str(f)}).add("pv", "sink.preview")
    g.connect("src", "pv", "frame")
    assert preview_of(g)["rows"] == [[1.0], [1.5]]


def test_polars_panic_becomes_an_error_response(monkeypatch):
    def boom(params):
        raise pl.exceptions.PanicException("boom")

    monkeypatch.setitem(server.HANDLERS, "server_info", boom)
    assert "boom" in server.handle({"id": 1, "method": "server_info"})["error"]["message"]


def test_ndjson_late_float_is_not_truncated(tmp_path):
    # bug: types guessed from the first 100 rows, a later 1.5 was read as 1
    f = tmp_path / "a.ndjson"
    f.write_text('{"v":1}\n' * 200 + '{"v":1.5}\n')
    assert REGISTRY["source.ndjson"].invoke({}, {"path": str(f)}).collect()["v"][-1] == 1.5


def test_excel_late_text_is_not_emptied(tmp_path):
    # bug: types sampled from the first 1000 rows, a later "<0.1" became null
    xlsxwriter = pytest.importorskip("xlsxwriter")
    f = tmp_path / "a.xlsx"
    with xlsxwriter.Workbook(f) as wb:
        ws = wb.add_worksheet()
        for i, v in enumerate(["v"] + [1] * 1200 + ["<0.1"]):
            ws.write(i, 0, v)
    assert REGISTRY["source.excel"].invoke({}, {"path": str(f)}).collect()["v"][-1] == "<0.1"


def test_null_values_from_csv_reach_a_test(tmp_path):
    f = tmp_path / "a.csv"
    f.write_text("a,b\n1,2\nNA,3\n3,5\n4,4\n")
    g = (
        Graph()
        .add("src", "source.csv", {"path": str(f), "null_values": "NA"})
        .add("t", "pg.ttest", {"x": "a", "y": "b"})
    )
    g.connect("src", "t", "data")
    assert preview_of(g, "t").collect().height == 1


def test_long_to_wide_reports_dropped_values_and_handles_two_columns(tmp_path):
    # bug: `first` discarded rows silently; blank index with no other column raised ComputeError
    f = tmp_path / "a.csv"
    f.write_text("group,score,sex\n" + "".join(f"{'ab'[i // 4]},{i + 1},{'fm'[i % 2]}\n" for i in range(8)))
    params = {"names_from": "group", "values_from": "score"}
    g = Graph().add("src", "source.csv", {"path": str(f)}).add("w", "simple.long_to_wide", params)
    g.connect("src", "w", "frame")
    out = server.handle({"id": 1, "method": "run_graph", "params": {"graph": g.to_dict()}})["result"]["w"]
    assert "dropped 4 of 8 values" in out["log"]
    g.nodes["w"].params["aggregate"] = "sum"
    assert "log" not in server.handle({"id": 2, "method": "run_graph", "params": {"graph": g.to_dict()}})["result"]["w"]
    two = pl.LazyFrame({"group": ["a", "b"], "score": [1, 2]})
    wide = REGISTRY["simple.long_to_wide"].invoke({"frame": [two]}, params).collect()
    assert wide.to_dicts() == [{"a": 1, "b": 2}]
    assert REGISTRY["simple.long_to_wide"].invoke({"frame": [two]}, {**params, "index": "group"}).collect().height == 2


def test_self_return_is_receiver_type():
    # polars annotates some methods `-> Self`; they showed a scalar output port (_misc/BUG-self-return-type.md)
    from nota.core.registry import REGISTRY
    assert REGISTRY["Series.sort"].outputs[0].type == "series"
    assert REGISTRY["Series.rolling_mean_by"].outputs[0].type == "series"


def test_plot_data_feeds_a_stats_node():
    # a plot's `data` output was an eager DataFrame; pg.pairwise_tukey called .collect() on it and failed
    import helpers  # noqa: F401  -- test.source
    from nota.core import Graph, run

    g = Graph().add("src", "test.source").add("box", "sink.plot.box", {"value": "v", "by": "g"})
    g.add("tk", "pg.pairwise_tukey", {"dv": "v", "between": "g"})
    g.connect("src", "box", "frame")
    g.connect("box", "tk", "data", out="data")
    assert run(g)["tk"].collect().height == 1   # one pair: a vs b


def test_contour_on_scattered_rows_says_it_needs_a_grid():
    # trials.csv-like rows (every x, y new) made an empty figure: "y: min has to be bigger than max" in the plot window
    from nota.nodes.plots import plot_contour

    df = pl.DataFrame({"a": [0.1, 0.5, 0.9, 0.3, 0.7], "b": [470.0, 457, 526, 609, 498], "c": [3.1, 3.3, 3.2, 2.9, 3.4]})
    with pytest.raises(ValueError, match="don't form a grid: 5 rows for 5 × 5 grid points"):
        plot_contour(df, x="a", y="b", z="c")


def test_joint_with_data_dots_have_hover():
    # the dots joint draws for with_data had no hover tooltips
    from bokeh.models import HoverTool

    from nota.nodes.plots import plot_joint

    df = pl.DataFrame({"a": [1.0, 2, 3, 4, 2, 3, 4, 6], "b": [2.0, 1, 4, 3, 5, 3, 6, 4]})
    fig = plot_joint(df, x="a", y="b", kind="kde", with_data=True)["figure"][0]
    hovered = {type(r.glyph).__name__ for h in fig.select({"type": HoverTool}) for r in h.renderers}
    assert "Scatter" in hovered


def test_cli_run_prints_utf8_when_piped_like_windows(tmp_path):
    # Windows pipes default to cp1252, which can't print the → × • `nota run` writes: crashed `nota-server run` on Windows
    import os
    import subprocess
    import sys
    from pathlib import Path

    env = {**os.environ, "PYTHONIOENCODING": "cp1252", "NOTA_USER_NODES": str(tmp_path)}
    r = subprocess.run([sys.executable, "-m", "nota", "run", "examples/tutorial/01_first_analysis.nota"],
                       cwd=Path(__file__).parent.parent, env=env, capture_output=True)
    assert r.returncode == 0, r.stderr.decode()
    assert "→" in r.stdout.decode("utf-8")
