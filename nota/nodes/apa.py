"""APA-style result lines for pingouin result tables (plain text, so no italics).

apa_lines(name, res) -> one entry per result row (None for rows that report nothing, e.g. residuals),
or None when the test has no APA format here.
"""

from __future__ import annotations

import math
import re
from typing import Any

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


def _int_or_num(v: float) -> str:
    return str(int(v)) if float(v).is_integer() else _num(v)


def _p(v: float, label: str = "p") -> str:
    if v < 0.001:
        return f"{label} < .001"
    if v > 0.999:
        return f"{label} > .999"
    return f"{label} = {f'{v:.3f}'.lstrip('0')}"


def _ci(row: dict, bounded: bool = False) -> str:
    col = next((c for c in row if c.startswith("CI")), None)  # CI95, CI90, ... follows `confidence`
    if col is None:
        return ""
    lo, hi = row[col]
    return f", {col[2:]}% CI [{_num(lo, bounded)}, {_num(hi, bounded)}]"


def _effect(row: dict) -> str:
    for col, (symbol, bounded) in _EFFECTS.items():
        if col in row and _ok(row[col]):
            digits = 3 if symbol.startswith("η") else 2  # eta squared is often tiny
            return f", {symbol} = {_num(row[col], bounded, digits)}"
    return ""


def _ttest(row: dict, index: str) -> str:
    d = f", d = {_num(row['cohen_d'])}" if _ok(row.get("cohen_d")) else ""
    return f"t({_int_or_num(row['dof'])}) = {_num(row['T'])}, {_p(row['p_val'])}{d}{_ci(row)}"


def _corr(row: dict, index: str) -> str:
    symbol = {"spearman": "rs", "kendall": "τ"}.get(index, "r")
    df = "" if index == "kendall" else f"({int(row['n']) - 2})"
    return f"{symbol}{df} = {_num(row['r'], True)}, {_p(row['p_val'])}{_ci(row, True)}"


def _rank_test(row: dict, index: str) -> str:  # mwu, wilcoxon
    stat = "U" if "U_val" in row else "W"
    return f"{stat} = {_int_or_num(row[stat + '_val'])}, {_p(row['p_val'])}, RBC = {_num(row['RBC'], True)}"


def _kruskal(row: dict, index: str) -> str:
    return f"H({_int_or_num(row['ddof1'])}) = {_num(row['H'])}, {_p(row['p_unc'])}"


def _friedman(row: dict, index: str) -> str:
    if "Q" in row:
        stat = f"χ²({_int_or_num(row['ddof1'])}) = {_num(row['Q'])}"
    else:  # method="f"
        stat = f"F({_int_or_num(row['ddof1'])}, {_int_or_num(row['ddof2'])}) = {_num(row['F'])}"
    return f"{stat}, {_p(row['p_unc'])}, W = {_num(row['W'], True)}"


_SINGLE = {"ttest": _ttest, "corr": _corr, "mwu": _rank_test, "wilcoxon": _rank_test,
           "kruskal": _kruskal, "friedman": _friedman}


def _anova(rows: list[dict]) -> list[str | None]:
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
        line = f"F({_int_or_num(df1)}, {_int_or_num(df2)}) = {_num(r['F'])}, {_p(r['p_unc'])}"
        if _ok(r.get("p_GG_corr")):  # uncorrected F and df; the Greenhouse-Geisser p is added
            line += f", {_p(r['p_GG_corr'], 'p_GG')}"
        line += _effect(r)
        out.append(f"{r['Source']}: {line}" if len(effects) > 1 else line)
    return out


def _pairwise(row: dict) -> str:
    if "T" in row and _ok(row["T"]):
        stat = f"t({_int_or_num(row['dof'])}) = {_num(row['T'])}"
    else:
        key = "U" if _ok(row.get("U_val")) else "W"
        stat = f"{key} = {_int_or_num(row[key + '_val'])}"
    p = _p(row["p_corr"], "p_corr") if _ok(row.get("p_corr")) else _p(row["p_unc"])
    # interaction rows carry the level of the other factor in a column between Contrast and A
    cols = list(row)
    levels = [f"{c} = {row[c]}, " for c in cols[cols.index("Contrast") + 1 : cols.index("A")] if str(row[c]) != "-"]
    return f"{''.join(levels)}{row['A']} vs {row['B']}: {stat}, {p}{_effect(row)}"


def apa_lines(name: str, res: Any, n: int | None = None) -> list[str | None] | None:
    """`name` = pingouin function, `res` = its pandas result, `n` = sample size (chi-square only)."""
    if name not in _SINGLE and name not in _ANOVAS and name not in ("pairwise_tests", "chi2_independence"):
        return None
    rows = res.to_dict("records")
    if name in _SINGLE:
        return [_SINGLE[name](r, str(i)) for i, r in zip(res.index, rows)]
    if name in _ANOVAS:
        return _anova(rows)
    if name == "pairwise_tests":
        return [_pairwise(r) for r in rows]
    return [  # chi-square: only the Pearson row; the other lambdas are different statistics
        f"χ²({_int_or_num(r['dof'])}, N = {n}) = {_num(r['chi2'])}, {_p(r['pval'])}, V = {_num(r['cramer'], True)}"
        if r["test"] == "pearson" and _ok(r["cramer"]) else None
        for r in rows
    ]
