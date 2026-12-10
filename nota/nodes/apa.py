"""APA-style result lines for pingouin result tables (plain text, so no italics).

apa_lines(name, res) -> one entry per result row (None for rows that report nothing, e.g. residuals),
or None when the test has no APA format here.

Decimals come from the app's Settings > Statistics (`~/.nota/settings.json`, `NOTA_SETTINGS` overrides):
`apa_decimals` (statistics, df, effect sizes; default 2) and `apa_p_decimals` (p values; default 3).
"""

from __future__ import annotations

import math
import re
from typing import Any

from nota.core.settings import setting_int

# effect-size column -> (symbol, bounded by 1: APA drops the leading zero)
_EFFECTS = {
    "np2": ("ηp²", True),
    "ng2": ("ηG²", True),
    "n2": ("η²", True),
    "cohen": ("d", False),
    "hedges": ("g", False),
    "r": ("r", True),
    "eta-square": ("η²", True),
    "CLES": ("CLES", True),
    "AUC": ("AUC", True),
    "odds-ratio": ("OR", False),
}
_ANOVAS = {"anova", "welch_anova", "rm_anova", "mixed_anova"}


def _ok(v: Any) -> bool:
    return v is not None and not (isinstance(v, float) and math.isnan(v))


def _num(v: float, bounded: bool = False, digits: int = 2) -> str:
    s = f"{v:.{digits}f}"
    if float(s) == 0:
        s = s.lstrip("-")
    return re.sub(r"^(-?)0\.", r"\1.", s) if bounded else s


def _int_or_num(v: float, d: int) -> str:
    return str(int(v)) if float(v).is_integer() else _num(v, digits=d)


def _p(v: float, k: int, label: str = "p") -> str:
    lo = 10.0 ** -k  # k = 3: p < .001 / p > .999
    if v < lo:
        return f"{label} < {_num(lo, True, k)}"
    if v > 1 - lo:
        return f"{label} > {_num(1 - lo, True, k)}"
    return f"{label} = {_num(v, True, k)}"


def _ci(row: dict, d: int, bounded: bool = False) -> str:
    col = next((c for c in row if c.startswith("CI")), None)  # CI95, CI90, ... follows `confidence`
    if col is None:
        return ""
    lo, hi = row[col]
    d = min(d, 2)  # pingouin rounds CI bounds to 2: more digits would be fake precision
    return f", {col[2:]}% CI [{_num(lo, bounded, d)}, {_num(hi, bounded, d)}]"


def _effect(row: dict, d: int) -> str:
    for col, (symbol, bounded) in _EFFECTS.items():
        if col in row and _ok(row[col]):
            digits = min(d + 1, 5) if symbol.startswith("η") else d  # eta squared is often tiny
            return f", {symbol} = {_num(row[col], bounded, digits)}"
    return ""


def _ttest(row: dict, index: str, d: int, k: int) -> str:
    es = f", d = {_num(row['cohen_d'], digits=d)}" if _ok(row.get("cohen_d")) else ""
    return f"t({_int_or_num(row['dof'], d)}) = {_num(row['T'], digits=d)}, {_p(row['p_val'], k)}{es}{_ci(row, d)}"


def _corr(row: dict, index: str, d: int, k: int) -> str:
    symbol = {"spearman": "rs", "kendall": "τ"}.get(index, "r")
    df = "" if index == "kendall" else f"({int(row['n']) - 2})"
    return f"{symbol}{df} = {_num(row['r'], True, d)}, {_p(row['p_val'], k)}{_ci(row, d, True)}"


def _rank_test(row: dict, index: str, d: int, k: int) -> str:  # mwu, wilcoxon
    stat = "U" if "U_val" in row else "W"
    return (f"{stat} = {_int_or_num(row[stat + '_val'], d)}, {_p(row['p_val'], k)}, "
            f"RBC = {_num(row['RBC'], True, d)}")


def _kruskal(row: dict, index: str, d: int, k: int) -> str:
    return f"H({_int_or_num(row['ddof1'], d)}) = {_num(row['H'], digits=d)}, {_p(row['p_unc'], k)}"


def _friedman(row: dict, index: str, d: int, k: int) -> str:
    if "Q" in row:
        stat = f"χ²({_int_or_num(row['ddof1'], d)}) = {_num(row['Q'], digits=d)}"
    else:  # method="f"
        stat = f"F({_int_or_num(row['ddof1'], d)}, {_int_or_num(row['ddof2'], d)}) = {_num(row['F'], digits=d)}"
    return f"{stat}, {_p(row['p_unc'], k)}, W = {_num(row['W'], True, d)}"


_SINGLE = {"ttest": _ttest, "corr": _corr, "mwu": _rank_test, "wilcoxon": _rank_test,
           "kruskal": _kruskal, "friedman": _friedman}


def _anova(rows: list[dict], d: int, k: int) -> list[str | None]:
    # one-way/N-way tables carry one DF column and the error df on their own row
    error_df = next((r["DF"] for r in rows if r.get("Source") in ("Within", "Residual", "Error") and "DF" in r), None)
    effects = [r for r in rows if _ok(r.get("p_unc"))]
    out: list[str | None] = []
    for r in rows:
        if not _ok(r.get("p_unc")):
            out.append(None)
            continue
        if "ddof1" in r:
            df1, df2 = r["ddof1"], r["ddof2"]
        elif "DF1" in r:
            df1, df2 = r["DF1"], r["DF2"]
        else:
            df1, df2 = r["DF"], error_df
        line = f"F({_int_or_num(df1, d)}, {_int_or_num(df2, d)}) = {_num(r['F'], digits=d)}, {_p(r['p_unc'], k)}"
        if _ok(r.get("p_GG_corr")):  # uncorrected F and df; the Greenhouse-Geisser p is added
            line += f", {_p(r['p_GG_corr'], k, 'p_GG')}"
        line += _effect(r, d)
        out.append(f"{r['Source']}: {line}" if len(effects) > 1 else line)
    return out


def _pairwise(row: dict, d: int, k: int) -> str:
    if "T" in row and _ok(row["T"]):
        stat = f"t({_int_or_num(row['dof'], d)}) = {_num(row['T'], digits=d)}"
    else:
        key = "U" if _ok(row.get("U_val")) else "W"
        stat = f"{key} = {_int_or_num(row[key + '_val'], d)}"
    p = _p(row["p_corr"], k, "p_corr") if _ok(row.get("p_corr")) else _p(row["p_unc"], k)
    # interaction rows carry the level of the other factor in a column between Contrast and A
    cols = list(row)
    levels = [f"{c} = {row[c]}, " for c in cols[cols.index("Contrast") + 1 : cols.index("A")] if str(row[c]) != "-"]
    return f"{''.join(levels)}{row['A']} vs {row['B']}: {stat}, {p}{_effect(row, d)}"


def decimals() -> tuple[int, int]:
    """(statistics, p) decimals from the settings file; missing/bad values -> (2, 3). Clamped to 1..5 / 2..5."""
    return setting_int("apa_decimals", 2, 1, 5), setting_int("apa_p_decimals", 3, 2, 5)


def apa_lines(name: str, res: Any, n: int | None = None,
              digits: tuple[int, int] | None = None) -> list[str | None] | None:
    """`name` = pingouin function, `res` = its pandas result, `n` = sample size (chi-square only),
    `digits` = (statistics, p) decimals; None reads them from the settings file."""
    if name not in _SINGLE and name not in _ANOVAS and name not in ("pairwise_tests", "chi2_independence"):
        return None
    d, k = digits or decimals()
    rows = res.to_dict("records")
    if name in _SINGLE:
        return [_SINGLE[name](r, str(i), d, k) for i, r in zip(res.index, rows)]
    if name in _ANOVAS:
        return _anova(rows, d, k)
    if name == "pairwise_tests":
        return [_pairwise(r, d, k) for r in rows]
    return [  # chi-square: only the Pearson row; the other lambdas are different statistics
        f"χ²({_int_or_num(r['dof'], d)}, N = {n}) = {_num(r['chi2'], digits=d)}, {_p(r['pval'], k)}, "
        f"V = {_num(r['cramer'], True, d)}"
        if r["test"] == "pearson" and _ok(r["cramer"]) else None
        for r in rows
    ]
