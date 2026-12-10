"""APA lines (formatting) and the pingouin bridge options around them (chi-square table, name lists)."""

import warnings

import numpy as np
import pandas as pd
import polars as pl
import pytest

from nota.core import REGISTRY
from nota.nodes.apa import apa_lines

pytest.importorskip("pingouin")


def one(name, index="x", **row):
    return apa_lines(name, pd.DataFrame([row], index=[index]))[0]


def test_single_row_formats():
    assert one("ttest", T=-2.394, dof=25.443, p_val=0.02434, CI95=np.array([-1.42, -0.11]), cohen_d=0.819) == \
        "t(25.44) = -2.39, p = .024, d = 0.82, 95% CI [-1.42, -0.11]"
    assert one("corr", "pearson", n=15, r=0.1989, p_val=0.4773, CI95=np.array([-0.35, 0.65])) == \
        "r(13) = .20, p = .477, 95% CI [-.35, .65]"
    assert one("mwu", U_val=58.0, p_val=0.00917, RBC=-0.545) == "U = 58, p = .009, RBC = -.55"
    assert one("wilcoxon", W_val=22.0, p_val=0.0000301, RBC=-0.633) == "W = 22, p < .001, RBC = -.63"
    assert one("kruskal", ddof1=1, H=0.5888, p_unc=0.4429) == "H(1) = 0.59, p = .443"
    assert one("friedman", W=0.07, ddof1=2, Q=1.4, p_unc=0.4966) == "χ²(2) = 1.40, p = .497, W = .07"


def test_anova_takes_error_df_from_the_residual_row_and_names_multiple_effects():
    nan = float("nan")
    one_way = pd.DataFrame({"Source": ["g", "Within"], "DF": [1, 28], "F": [0.2003, nan],
                            "p_unc": [0.6579, nan], "np2": [0.0071, nan]})
    assert apa_lines("anova", one_way) == ["F(1, 28) = 0.20, p = .658, ηp² = .007", None]
    two_way = pd.DataFrame({"Source": ["a", "b", "Residual"], "DF": [1, 1, 44], "F": [2.06, 1.19, nan],
                            "p_unc": [0.158, 0.281, nan], "np2": [0.045, 0.026, nan]})
    assert apa_lines("anova", two_way)[1] == "b: F(1, 44) = 1.19, p = .281, ηp² = .026"


def test_rm_anova_keeps_uncorrected_df_and_adds_gg_p():
    res = pd.DataFrame([{"Source": "w", "ddof1": 2, "ddof2": 18, "F": 1.265, "p_unc": 0.3062,
                         "p_GG_corr": 0.3041, "ng2": 0.0949}])
    assert apa_lines("rm_anova", res) == ["F(2, 18) = 1.26, p = .306, p_GG = .304, ηG² = .095"]


def test_pairwise_prefers_corrected_p_and_names_the_interaction_level():
    res = pd.DataFrame({"Contrast": ["g", "w * g"], "w": ["-", "a"], "A": ["u", "u"], "B": ["v", "v"],
                        "T": [-0.4475, 1.4065], "dof": [28.0, 10.0], "p_unc": [0.6579, 0.1899],
                        "p_corr": [float("nan"), 0.3798], "hedges": [-0.159, 0.85]})
    assert apa_lines("pairwise_tests", res) == [
        "u vs v: t(28) = -0.45, p = .658, g = -0.16",
        "w = a, u vs v: t(10) = 1.41, p_corr = .380, g = 0.85",
    ]


def _data() -> pl.LazyFrame:
    rng = np.random.default_rng(1)
    n = 12
    return pl.LazyFrame({
        "s": np.repeat(range(n), 2), "w": ["p", "q"] * n, "g": ["u"] * n + ["v"] * n,
        "h": ["i", "i", "j", "j"] * (n // 2), "x": rng.normal(0, 1, 2 * n), "y": rng.normal(1, 1, 2 * n),
    })


def _run(kind, params):
    with warnings.catch_warnings():
        warnings.simplefilter("ignore")
        return REGISTRY[kind].invoke({"data": [_data()]}, params).collect()


# guards against pingouin renaming result columns: every supported node must still produce a line
@pytest.mark.parametrize("kind, params", [
    ("pg.ttest", {"x": "x", "y": "y"}),
    ("pg.corr", {"x": "x", "y": "y", "method": "spearman"}),
    ("pg.mwu", {"x": "x", "y": "y"}),
    ("pg.wilcoxon", {"x": "x", "y": "y"}),
    ("pg.anova", {"dv": "x", "between": "g"}),
    ("pg.anova", {"dv": "x", "between": "g", "detailed": True}),
    ("pg.welch_anova", {"dv": "x", "between": "g"}),
    ("pg.rm_anova", {"dv": "x", "within": "w", "subject": "s"}),
    ("pg.mixed_anova", {"dv": "x", "within": "w", "subject": "s", "between": "g"}),
    ("pg.kruskal", {"dv": "x", "between": "g"}),
    ("pg.friedman", {"dv": "x", "within": "w", "subject": "s"}),
    ("pg.pairwise_tests", {"dv": "x", "between": "g"}),
    ("pg.pairwise_tests", {"dv": "x", "between": "g", "parametric": False}),
    ("pg.chi2_independence", {"x": "g", "y": "h"}),
])
def test_every_supported_node_has_an_apa_column(kind, params):
    out = _run(kind, params)
    assert out.columns[-1] == "apa" and out["apa"][0]


def test_comma_separated_names_run_a_two_way_anova():
    out = _run("pg.anova", {"dv": "x", "between": "g, h"})
    assert out["Source"].to_list() == ["g", "h", "g * h", "Residual"]
    assert out["apa"][2].startswith("g * h: F(1, 20) = ")


def test_chi2_table_dropdown():
    assert REGISTRY["pg.chi2_independence"].public()["params"][-1]["choices"] == ["stats", "observed", "expected"]
    assert "chi2" in _run("pg.chi2_independence", {"x": "g", "y": "h"}).columns
    observed = _run("pg.chi2_independence", {"x": "g", "y": "h", "table": "observed"})
    assert observed.columns == ["g", "i", "j"] and observed.select("i", "j").sum_horizontal().to_list() == [12, 12]
    assert _run("pg.chi2_independence", {"x": "g", "y": "h", "table": "expected"})["i"].to_list() == [6.0, 6.0]


def test_decimals_setting_changes_statistics_p_and_eta():
    row = pd.DataFrame([dict(T=-2.39417, dof=25.4432, p_val=0.024345, CI95=np.array([-1.42, -0.11]), cohen_d=0.81912)],
                       index=["x"])
    assert apa_lines("ttest", row, digits=(3, 4))[0] == "t(25.443) = -2.394, p = .0243, d = 0.819, 95% CI [-1.42, -0.11]"
    anova = pd.DataFrame({"Source": ["g", "Within"], "DF": [1, 28], "F": [0.20034, float("nan")],
                          "p_unc": [0.65791, float("nan")], "np2": [0.00712, float("nan")]})
    assert apa_lines("anova", anova, digits=(1, 2))[0] == "F(1, 28) = 0.2, p = .66, ηp² = .01"


def test_p_limits_follow_p_decimals():
    row = lambda p: pd.DataFrame([dict(ddof1=1, H=1.0, p_unc=p)], index=["x"])
    assert apa_lines("kruskal", row(0.0005), digits=(2, 4))[0] == "H(1) = 1.00, p = .0005"
    assert apa_lines("kruskal", row(0.00005), digits=(2, 4))[0] == "H(1) = 1.00, p < .0001"
    assert apa_lines("kruskal", row(0.99995), digits=(2, 4))[0] == "H(1) = 1.00, p > .9999"
    assert apa_lines("kruskal", row(0.995), digits=(2, 2))[0] == "H(1) = 1.00, p > .99"


def test_decimals_read_from_settings_file(tmp_path, monkeypatch):
    from nota.nodes.apa import decimals
    f = tmp_path / "settings.json"
    monkeypatch.setenv("NOTA_SETTINGS", str(f))
    assert decimals() == (2, 3)                                   # no file
    f.write_text('{"theme": "dark", "apa_decimals": 4, "apa_p_decimals": 9}')
    assert decimals() == (4, 5)                                   # clamped to 5
    f.write_text('{"apa_decimals": "x", "apa_p_decimals": true}')
    assert decimals() == (2, 3)                                   # wrong types -> defaults
    f.write_text("{not json")
    assert decimals() == (2, 3)
