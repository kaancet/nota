"""Regression tests -- each encodes a real bug already hit, so it can't return."""

import json

import numpy as np
import pingouin as pg
import polars as pl
import pytest
from helpers import preview_of
from polars.testing import assert_frame_equal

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
        g.connect("cv", "flt", "self")           # expr -> frame port


def test_and_predicates_via_variadic():
    # bug: understanding filter's variadic predicates as AND
    g = Graph().add("src", "test.source")
    g.add("c1", "pl.col", {"name": "v"}).add("gt", "Expr.gt", {"other": 1})
    g.add("c2", "pl.col", {"name": "v"}).add("lt", "Expr.lt", {"other": 3})
    g.add("flt", "LazyFrame.filter").add("pv", "sink.preview")
    g.connect("c1", "gt", "self")
    g.connect("c2", "lt", "self")
    g.connect("gt", "flt", "predicates")
    g.connect("lt", "flt", "predicates")         # both -> AND -> v==2
    g.connect("src", "flt", "self")
    g.connect("flt", "pv")
    assert preview_of(g)["rows"] == [["b", 2]]   # 1 < v < 3 -> v==2 (row g="b")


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
    df = pl.DataFrame({"a": rng.normal(size=40), "b": rng.normal(size=40), "c": rng.normal(size=40),
                       "d": rng.normal(size=40), "flag": rng.integers(0, 2, 40).astype(bool),
                       "flag2": rng.integers(0, 2, 40).astype(bool), "g": ["x", "y"] * 20})
    i = pl.int_range(pl.len())
    return df.with_columns(a=pl.when(i.is_in([1, 6])).then(None).otherwise("a"),
                           flag=pl.when(i.is_in([3, 9])).then(None).otherwise("flag"))


def test_profile_all_null_column():
    # bug: "`min` operation not supported for dtype `null`" on an all-null column
    row = profile(pl.LazyFrame({"v": [None, None]})).collect().row(0, named=True)
    assert (row["nulls"], row["unique"], row["min"], row["max"]) == (2, 0, None, None)


def test_nan_policy_dropdowns():
    # bug: nan_policy was free text, and absent where pingouin takes it through **kwargs
    found = {k[3:]: (p.default, p.choices) for k, s in REGISTRY.items() if k.startswith("pg.")
             for p in s.params if p.name == "nan_policy"}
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


@pytest.mark.parametrize("name, params", [
    ("anderson", {"x": "a"}),                           # bug: silently "not normal"
    ("chi2_independence", {"x": "flag", "y": "g"}),     # bug: Cramer's V counted the null rows
    ("chi2_mcnemar", {"x": "flag", "y": "flag2"}),      # bug: "Null values are not allowed."
])
def test_null_rows_dropped_before_test(name, params):
    df = _stats_frame()
    assert_frame_equal(_pg(name, df, **params), _pg(name, df.drop_nulls(list(params.values())), **params))


@pytest.mark.parametrize("name, params", [
    ("ttest", {"x": "flag", "y": "b"}),                 # bug: "ufunc 'isnan' not supported"
    ("anova", {"dv": "flag", "between": "g"}),          # bug: "DV must be numeric."
    ("ancova", {"dv": "b", "between": "g", "covar": "flag, c"}),
])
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
