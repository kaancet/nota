"""pingouin stats as nodes, applied to polars LazyFrames.

pingouin works on pandas DataFrames / arrays. Each node here bridges at the boundary:
LazyFrame -> collect().to_pandas() -> pingouin -> a polars frame back. Two families,
reflected from the installed pingouin (no annotations there, so a custom spec, not build_spec):

  data-style  (fn has a `data=` param): the frame is the data; the rest reflect as params.
              invoke -> fn(data=pdf, **params).
  array-style (fn takes x/y arrays): a translation layer -> the frame is the data + one
              column-name param per array arg; invoke -> fn(pdf[xcol], pdf[ycol], **params).

Both normalize the result to a polars frame, so a pingouin node acts like any other node.
"""

from __future__ import annotations

import inspect
import logging
import warnings
from dataclasses import dataclass, field
from typing import Any, Callable  # noqa: UP035

import polars as pl

from nota.core.registry import REGISTRY, ParamSpec, PortSpec, _parse_numpydoc
from nota.nodes.apa import apa_lines

loggr = logging.getLogger(__name__)

# array-style functions worth exposing -> the positional args that are arrays (fed as columns).
# (array-style funcs need a manual column mapping; data-style funcs are all reflected.)
ARRAY_ARGS: dict[str, list[str]] = {
    "ttest": ["x", "y"],
    "mwu": ["x", "y"],
    "wilcoxon": ["x", "y"],
    "corr": ["x", "y"],
    "tost": ["x", "y"],
    "compute_effsize": ["x", "y"],
    "anderson": ["x"],
    "linear_regression": ["X", "y"],
    "logistic_regression": ["X", "y"],
    "multivariate_ttest": ["X", "Y"],  # both take several columns: "a, b"
}

# nicer dropdowns for the string options pingouin doesn't annotate
CHOICES: dict[str, list[str]] = {
    "alternative": ["two-sided", "greater", "less"],
    "padjust": ["none", "bonf", "sidak", "holm", "fdr_bh", "fdr_by"],
    "eftype": ["cohen", "hedges", "r", "pointbiserialr", "eta-square", "odds-ratio", "AUC", "CLES"],
    "effsize": ["none", "hedges", "cohen", "r", "eta-square", "odds-ratio", "AUC", "CLES"],
}


# params that take one column name or a list of them (two-way ANOVA etc.) -> "a, b" is split
LIST_ARGS = {"between", "within", "covar", "dvs"}

CHI2_TABLES = ["stats", "observed", "expected"]

# nan_policy dropdowns; the allowed values differ per function
NAN_POLICY = {
    "pairwise_tests": ["listwise", "pairwise"],
    "pairwise_corr": ["pairwise", "listwise"],
    "cronbach_alpha": ["pairwise", "listwise"],
    "intraclass_corr": ["raise", "omit"],
    "homoscedasticity": ["propagate", "omit", "raise"],
    "wilcoxon": ["propagate", "omit", "raise"],
    "mwu": ["propagate", "omit", "raise"],
}
# the ones taking it through **kwargs, which reflection can't see -> (our default, blurb)
NAN_KWARG = {
    "homoscedasticity": ("omit", "'omit' leaves missing values out, 'propagate' gives an empty result, 'raise' errors."),
    "wilcoxon": ("propagate", ""),
    "mwu": ("propagate", ""),
}

# rows with a missing value in these params' columns are dropped first: pingouin errors or answers wrongly
DROP_NULLS = {"anderson": ("x",), "box_m": ("dvs",), "chi2_independence": ("x", "y"), "chi2_mcnemar": ("x", "y")}
# params naming measured values: a true/false column with nulls reaches pandas as objects -> send numbers
VALUE_ARGS = ("x", "y", "X", "Y", "m", "dv", "dvs", "covar", "scores", "ratings")


def _split_names(name: str, value: Any, columns: Any, list_args: set[str] = LIST_ARGS) -> Any:
    if name in list_args and isinstance(value, str) and "," in value and value not in columns:
        return [part.strip() for part in value.split(",") if part.strip()]
    return value


def _with_apa(name: str, res: Any, n: int | None = None) -> pl.LazyFrame:
    """The result as a polars frame, with an `apa` column last when the test has an APA line."""
    frame = _to_frame(res)
    try:
        lines = apa_lines(name, res, n)
        if lines is None:
            return frame
        return frame.collect().with_columns(pl.Series("apa", lines, dtype=pl.String)).lazy()
    except Exception as e:  # noqa: BLE001 -- never lose a test result over its summary line
        warnings.warn(f"no APA line: {type(e).__name__}: {e}", stacklevel=2)
        return frame


def _to_frame(res: Any) -> pl.LazyFrame:
    """Normalize any pingouin return (DataFrame / Series / array / tuple / scalar) to a polars frame."""
    import numpy as np
    import pandas as pd

    if isinstance(res, pl.LazyFrame):
        return res
    if isinstance(res, pl.DataFrame):
        return res.lazy()
    if isinstance(res, (pd.DataFrame, pd.Series)):
        return pl.from_pandas(res.reset_index()).lazy()  # keep the index (row labels carry meaning)
    if isinstance(res, np.ndarray):
        col = res.tolist() if res.ndim == 1 else [list(r) for r in res]
        return pl.DataFrame({"value": col}).lazy()
    if isinstance(res, tuple):
        return pl.DataFrame({"stat": [str(x) for x in res]}).lazy()
    return pl.DataFrame({"value": [res]}).lazy()  # a plain scalar


def _pspec(p: inspect.Parameter) -> ParamSpec:
    d = None if p.default is inspect._empty else p.default
    if isinstance(d, bool):
        t = "bool"
    elif isinstance(d, int):
        t = "int"
    elif isinstance(d, float):
        t = "float"
    else:
        t = "str"
    choices = CHOICES.get(p.name)
    return ParamSpec(p.name, "str" if choices else t, d, p.default is inspect._empty, choices=choices)


@dataclass
class PingouinSpec:
    kind: str
    fn: Callable
    data_style: bool
    array_args: list[str]  # array-style: column-name params passed positionally
    params: list[ParamSpec]
    inputs: list[PortSpec] = field(default_factory=lambda: [PortSpec("data", "frame")])
    outputs: list[PortSpec] = field(default_factory=lambda: [PortSpec("out", "frame")])
    category: str = "Stats"
    is_method: bool = False
    doc: str = ""
    examples: str = ""  # docstring Examples section, verbatim
    doc_url: str | None = None  # pingouin API page

    def invoke(self, inbound: dict[str, list], params: dict) -> Any:
        def use(name: str) -> bool:  # skip blank/None params -> pingouin uses its own default
            v = params.get(name)
            return v is not None and v != ""

        name = self.kind.split(".", 1)[1]
        df = inbound["data"][0].collect()
        list_args = LIST_ARGS | {"X", "Y"} if name == "multivariate_ttest" else LIST_ARGS

        def value(arg: str) -> Any:
            return _split_names(arg, params[arg], df.columns, list_args)

        def named(args: tuple[str, ...]) -> list[str]:  # the frame columns those params point at
            values = [value(a) for a in args if use(a)]
            return [c for v in values for c in (v if isinstance(v, list) else [v]) if c in df.columns]

        if drop := named(DROP_NULLS.get(name, ())):
            df = df.fill_nan(None).drop_nulls(drop)
        flags = {c for c in named(VALUE_ARGS) if df[c].dtype == pl.Boolean and df[c].null_count()}
        pdf = df.with_columns(pl.col(list(flags)).cast(pl.Float64)).to_pandas()

        if name == "chi2_independence":
            return self._chi2(pdf, {p.name: params[p.name] for p in self.params if use(p.name)})
        if self.data_style:
            kw = {p.name: value(p.name) for p in self.params if use(p.name)}
            if name == "homoscedasticity":
                kw.setdefault("nan_policy", NAN_KWARG[name][0])  # also for graphs saved without it
            res = self.fn(data=pdf, **kw)
        else:
            arrs = [pdf[value(a)] for a in self.array_args if use(a)]
            kw = {p.name: params[p.name] for p in self.params if p.name not in self.array_args and use(p.name)}
            res = self.fn(*arrs, **kw)
        return _with_apa(name, res)

    def _chi2(self, pdf: Any, kw: dict) -> pl.LazyFrame:
        """chi2_independence returns three tables; the `table` param picks one."""
        import pandas as pd

        table = kw.pop("table", "stats")
        if table not in CHI2_TABLES:
            raise ValueError(f"table must be one of {CHI2_TABLES}")
        expected, _, stats = self.fn(data=pdf, **kw)
        x, y = kw["x"], kw["y"]
        if table == "stats":
            return _with_apa("chi2_independence", stats, n=len(pdf[[x, y]].dropna()))
        # raw counts: pingouin's own "observed" table is Yates-adjusted for 2x2
        res = pd.crosstab(pdf[x], pdf[y]) if table == "observed" else expected
        res.columns = res.columns.astype(str)
        return _to_frame(res)

    def public(self) -> dict:
        return {
            "kind": self.kind,
            "category": self.category,
            "label": self.kind.split(".")[-1].replace("_", " "),
            "tier": "common",
            "doc": self.doc,
            "examples": self.examples,
            "doc_url": self.doc_url,
            "inputs": [vars(p) for p in self.inputs],
            "params": [{k: v for k, v in vars(p).items() if not (k == "choices" and v is None)} for p in self.params],
            "outputs": [vars(p) for p in self.outputs],
        }


def _document(spec: PingouinSpec, name: str) -> PingouinSpec:
    """Per-param docs, Examples and docs link from pingouin's numpydoc docstring (same parser polars nodes use)."""
    pdocs, spec.examples = _parse_numpydoc(inspect.getdoc(spec.fn) or "")
    lead = "Column names, comma-separated." if name == "multivariate_ttest" else "Column name."
    for p in spec.params:
        blurb = pdocs.get(p.name, "")
        p.doc = f"{lead} {blurb}".strip() if p.name in spec.array_args else blurb
    if name in NAN_KWARG:
        default, blurb = NAN_KWARG[name]
        spec.params.append(ParamSpec("nan_policy", "str", default, False))
        spec.params[-1].doc = blurb
    for p in spec.params:
        if p.name == "nan_policy":
            p.choices = NAN_POLICY.get(name)  # one pingouin adds later stays free text
    spec.inputs[0].doc = pdocs.get("data", "")
    spec.doc_url = f"https://pingouin-stats.org/generated/pingouin.{name}.html"
    return spec


def _build(fn: Callable, name: str) -> PingouinSpec | None:
    try:
        sig = inspect.signature(fn)
    except (ValueError, TypeError):
        return None
    ps = [p for p in sig.parameters.values() if p.kind not in (p.VAR_POSITIONAL, p.VAR_KEYWORD)]
    doc = (inspect.getdoc(fn) or "").split("\n\n")[0]

    if "data" in sig.parameters:  # data-style: data -> frame port
        params = [_pspec(p) for p in ps if p.name != "data"]
        spec = _document(PingouinSpec(f"pg.{name}", fn, True, [], params, doc=doc), name)
        if name == "chi2_independence":
            spec.params.append(ParamSpec("table", "str", "stats", False, choices=CHI2_TABLES))
            spec.params[-1].doc = "Which result to output: test statistics, observed counts or expected counts."
        return spec

    if name in ARRAY_ARGS:  # array-style: arrays -> column-name params
        array_args = ARRAY_ARGS[name]
        # `Y` (multivariate_ttest only) is optional: blank = one-sample test
        params = [ParamSpec(a, "str", "", a != "Y") if a in array_args else _pspec(p) for a, p in [(p.name, p) for p in ps]]
        return _document(PingouinSpec(f"pg.{name}", fn, False, array_args, params, doc=doc), name)

    return None  # array-style without a translation -> skip


def reflect_pingouin() -> list[str]:
    """Register pingouin functions as Stats nodes. Returns the registered kinds (empty if pingouin absent)."""
    try:
        import pingouin as pg
    except ImportError:  # optional dependency
        loggr.info("pingouin not installed; skipping stats nodes")
        return []

    registered = []
    for name, fn in inspect.getmembers(pg, inspect.isfunction):
        if name.startswith(("_", "plot_")) or name in _SKIP:
            continue
        spec = _build(fn, name)
        if spec is not None:
            REGISTRY[spec.kind] = spec
            registered.append(spec.kind)
    return registered


# data-style helpers/plots/utilities that aren't useful graph nodes
_SKIP = {
    "read_dataset",
    "list_dataset",
    "print_table",
    "set_default_options",
    "remove_na",
    "multicomp",
    "convert_angles",
    "convert_effsize",
    "dichotomous_crosstab",
}
