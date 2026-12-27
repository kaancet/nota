"""Simple nodes -- one self-contained step each: text / dropdown / checkbox params, no expression wiring.

Every node is a few polars calls. Column lists are comma-separated text ("a, b"); blank means
"all" or "any" where the docstring says so. The reflected LazyFrame / Expr nodes stay available
as the advanced tier.

No `from __future__ import annotations` here: the registry reads `Literal[...]` annotations to
build dropdowns, and string annotations would not resolve against this module's names.
"""

import datetime as dt
import re
import warnings
from operator import eq, ge, gt, le, lt, ne
from typing import Literal

import polars as pl

from nota.core.registry import node

# ---- helpers ---------------------------------------------------------------


def _names(frame: pl.LazyFrame, text: str, what: str, *, blank_ok: bool = False) -> list[str]:
    """Split "a, b" into column names and check each exists (a typo gets the column list)."""
    names = [c.strip() for c in (text or "").split(",") if c.strip()]
    if not names and not blank_ok:
        raise ValueError(f"{what}: name at least one column")
    have = frame.collect_schema().names()
    bad = [n for n in names if n not in have]
    if bad:
        raise ValueError(f"{what}: no column named {', '.join(map(repr, bad))}. Columns: {', '.join(have)}")
    return names


_TRUE, _FALSE = {"true", "t", "yes", "y", "1"}, {"false", "f", "no", "n", "0"}


def _typed(value: str, dtype: pl.DataType, column: str, what: str):
    """Convert user text to a Python value of the column's dtype, or raise a plain-language error."""
    try:
        if dtype == pl.Boolean:
            v = value.strip().lower()
            if v in _TRUE | _FALSE:
                return v in _TRUE
            raise ValueError(v)
        return pl.Series([value]).cast(dtype).item()
    except Exception:  # noqa: BLE001 -- polars raises several types; all mean "doesn't fit"
        raise ValueError(f"{what}: {value!r} is not a valid {dtype} for column {column!r}") from None


def _sql(text: str, what: str, example: str) -> pl.Expr:
    if not (text or "").strip():
        raise ValueError(f"{what}: write something here, e.g. {example}")
    try:
        return pl.sql_expr(text)
    except Exception as e:  # noqa: BLE001
        raise ValueError(f"{what}: could not read {text!r} ({str(e).splitlines()[0]})") from None


# ---- Rows (filter / sort / clean) ------------------------------------------------------------------

_CMP = {"==": eq, "!=": ne, ">": gt, ">=": ge, "<": lt, "<=": le}


@node("simple.filter", "Basics")
def filter_rows(
    frame: pl.LazyFrame,
    *,
    column: str = "",
    operator: Literal["==", "!=", ">", ">=", "<", "<=", "contains", "is in", "is missing", "is not missing"] = "==",
    value: str = "",
    keep_missing: bool = False,
) -> pl.LazyFrame:
    """Keep rows where a column meets a condition. Chain two for AND; use Filter (expression) for OR.

    Parameters
    ----------
    column
        Column to test.
    operator
        How to compare. `is in` takes a comma-separated list in value.
    value
        What to compare with; converted to the column's type (numbers, dates, true/false).
    keep_missing
        Comparisons drop rows where the column is missing. Tick to keep those rows as well.
    """
    what = "Filter rows"
    (col,) = _names(frame, column, what)
    c = pl.col(col)
    if operator == "is missing":
        return frame.filter(c.is_null())
    if operator == "is not missing":
        return frame.filter(c.is_not_null())
    if operator == "contains":
        cond = c.cast(pl.Utf8).str.contains(value, literal=True)
    else:
        dtype = frame.collect_schema()[col]
        if operator == "is in":
            items = [_typed(v.strip(), dtype, col, what) for v in value.split(",")]
            cond = c.is_in(pl.Series(items, dtype=dtype).implode())
        else:
            cond = _CMP[operator](c, pl.lit(_typed(value, dtype, col, what), dtype=dtype))
    return frame.filter(cond | c.is_null() if keep_missing else cond)


@node("simple.filter_expression", "Basics")
def filter_expression(frame: pl.LazyFrame, *, condition: str = "") -> pl.LazyFrame:
    """Keep rows where a written condition is true. Handles OR and several columns at once.

    Parameters
    ----------
    condition
        SQL-style condition, e.g. ``score > 7 AND (group = 'A' OR group = 'B')``.
        Text in single quotes; column names with spaces in double quotes: ``"my col" > 3``.
    """
    return frame.filter(_sql(condition, "Filter (expression)", "score > 7 AND group = 'A'"))


@node("simple.sort", "Basics")
def sort_rows(frame: pl.LazyFrame, *, by: str = "") -> pl.LazyFrame:
    """Sort rows by one or more columns. Missing values go last.

    Parameters
    ----------
    by
        Columns in order, each optionally followed by ``desc`` (or ``asc``): ``score desc, age``.
    """
    names, desc = [], []
    for item in (by or "").split(","):
        parts = item.strip().rsplit(None, 1)
        if not parts:
            continue
        if len(parts) == 2 and parts[1].lower() in ("asc", "desc"):
            names.append(parts[0])
            desc.append(parts[1].lower() == "desc")
        else:
            names.append(item.strip())
            desc.append(False)
    _names(frame, ",".join(names), "Sort rows")
    return frame.sort(names, descending=desc, nulls_last=True, maintain_order=True)


@node("simple.drop_missing", "Basics")
def drop_missing(frame: pl.LazyFrame, *, columns: str = "") -> pl.LazyFrame:
    """Remove rows that have a missing value (empty cell or NaN).

    Parameters
    ----------
    columns
        Only look at these columns (comma-separated). Blank = a missing value in any column.
    """
    names = _names(frame, columns, "Remove missing", blank_ok=True)
    schema = frame.collect_schema()
    ok = []
    for n in names or schema.names():
        e = pl.col(n).is_not_null()
        ok.append(e & pl.col(n).is_not_nan() if schema[n].is_float() else e)
    return frame.filter(pl.all_horizontal(ok))


@node("simple.fill_missing", "Basics")
def fill_missing(
    frame: pl.LazyFrame,
    *,
    columns: str = "",
    how: Literal["value", "mean", "median", "min", "max", "zero", "forward", "backward"] = "value",
    value: str = "",
) -> pl.LazyFrame:
    """Replace missing values with a constant, a column statistic, or the neighbouring value.

    Parameters
    ----------
    columns
        Columns to fill (comma-separated). Blank = every column (numeric ones for mean / median / zero).
    how
        `value` uses the text in value; `forward` / `backward` copy the previous / next value.
    value
        The constant, converted to each column's type. Only used when how = value.
    """
    what = "Fill missing"
    names = _names(frame, columns, what, blank_ok=True)
    schema = frame.collect_schema()
    if not names:
        numeric_only = how in ("mean", "median", "zero")
        names = [n for n, d in schema.items() if d.is_numeric() or not numeric_only]
    exprs = []
    for n in names:
        c = pl.col(n)
        if how == "value":
            exprs.append(c.fill_null(pl.lit(_typed(value, schema[n], n, what), dtype=schema[n])))
        elif how in ("forward", "backward", "zero"):
            exprs.append(c.fill_null(strategy=how))
        else:
            exprs.append(c.fill_null(getattr(c, how)()))
    return frame.with_columns(exprs)


@node("simple.remove_duplicates", "Basics")
def remove_duplicates(
    frame: pl.LazyFrame, *, columns: str = "", keep: Literal["first", "last", "any", "none"] = "first"
) -> pl.LazyFrame:
    """Remove duplicate rows.

    Parameters
    ----------
    columns
        Rows count as duplicates when these columns match (comma-separated). Blank = the whole row.
    keep
        Which of a duplicate group to keep; `none` drops every row that has a duplicate.
    """
    names = _names(frame, columns, "Remove duplicates", blank_ok=True)
    return frame.unique(subset=names or None, keep=keep, maintain_order=True)


# ---- Columns ---------------------------------------------------------------


@node("simple.add_column", "Basics")
def add_column(frame: pl.LazyFrame, *, name: str = "", expression: str = "") -> pl.LazyFrame:
    """Add a column computed from others (or replace one with the same name).

    Parameters
    ----------
    name
        Name of the new column. An existing name is replaced.
    expression
        SQL-style expression, e.g. ``weight / (height * height)`` or
        ``CASE WHEN score > 7 THEN 'high' ELSE 'low' END``.
    """
    if not (name or "").strip():
        raise ValueError("Add column: give the new column a name")
    return frame.with_columns(_sql(expression, "Add column", "weight / (height * height)").alias(name.strip()))


@node("simple.keep_columns", "Basics")
def keep_columns(frame: pl.LazyFrame, *, columns: str = "") -> pl.LazyFrame:
    """Keep only these columns, in this order.

    Parameters
    ----------
    columns
        Comma-separated column names.
    """
    return frame.select(_names(frame, columns, "Keep columns"))


@node("simple.drop_columns", "Basics")
def drop_columns(frame: pl.LazyFrame, *, columns: str = "") -> pl.LazyFrame:
    """Remove these columns.

    Parameters
    ----------
    columns
        Comma-separated column names.
    """
    return frame.drop(_names(frame, columns, "Remove columns"))


@node("simple.rename_columns", "Basics")
def rename_columns(frame: pl.LazyFrame, *, mapping: str = "") -> pl.LazyFrame:
    """Rename columns.

    Parameters
    ----------
    mapping
        ``old = new`` pairs, comma-separated: ``subj = subject, rt_ms = reaction_time``.
    """
    pairs = {}
    for item in (mapping or "").split(","):
        if not item.strip():
            continue
        old, eq_, new = item.partition("=")
        if not eq_ or not old.strip() or not new.strip():
            raise ValueError(f"Rename columns: expected 'old = new', got {item.strip()!r}")
        pairs[old.strip()] = new.strip()
    if not pairs:
        raise ValueError("Rename columns: write at least one 'old = new' pair")
    _names(frame, ",".join(pairs), "Rename columns")
    return frame.rename(pairs)


_TYPES = {
    "integer": pl.Int64, "decimal": pl.Float64, "text": pl.Utf8, "boolean": pl.Boolean,
    "date": pl.Date, "datetime": pl.Datetime,
}


@node("simple.change_type", "Basics")
def change_type(
    frame: pl.LazyFrame,
    *,
    columns: str = "",
    to: Literal["integer", "decimal", "text", "boolean", "date", "datetime"] = "text",
    format: str = "",
    invalid: Literal["error", "make missing"] = "error",
) -> pl.LazyFrame:
    """Convert columns to another type.

    Parameters
    ----------
    columns
        Comma-separated column names.
    to
        Target type. Text to boolean reads true/false/yes/no/1/0; anything else becomes missing.
    format
        For text to date/datetime: a strptime pattern such as ``%d/%m/%Y``. Blank = detect.
    invalid
        What to do with values that cannot be converted: stop with an error, or make them missing.
    """
    names = _names(frame, columns, "Change type")
    schema = frame.collect_schema()
    strict = invalid == "error"
    exprs = []
    for n in names:
        c, is_text = pl.col(n), schema[n] == pl.Utf8
        if to == "boolean" and is_text:
            s = c.str.strip_chars().str.to_lowercase()
            e = pl.when(s.is_in(list(_TRUE))).then(True).when(s.is_in(list(_FALSE))).then(False).otherwise(None)
        elif to == "date" and is_text:
            e = c.str.to_date(format or None, strict=strict)
        elif to == "datetime" and is_text:
            e = c.str.to_datetime(format or None, strict=strict)
        else:
            e = c.cast(_TYPES[to], strict=strict)
        exprs.append(e.alias(n))
    return frame.with_columns(exprs)


# ---- Summarize -------------------------------------------------------------

_AGG = {
    "mean": lambda c: c.mean(),
    "median": lambda c: c.median(),
    "sum": lambda c: c.sum(),
    "min": lambda c: c.min(),
    "max": lambda c: c.max(),
    "first": lambda c: c.first(),
    "last": lambda c: c.last(),
    "sd": lambda c: c.std(),
    "var": lambda c: c.var(),
    "sem": lambda c: c.std() / c.count().sqrt(),
    "n_unique": lambda c: c.n_unique(),
    "missing": lambda c: c.null_count(),
    "count": lambda c: c.count(),
    "list": lambda c: c.implode(),   # every value of the group, in row order, as one list cell
}
_PCT = re.compile(r"^p(\d+(?:\.\d+)?)$")   # p90 -> 90th percentile
# fn(col) [where <SQL condition>] [as name]
_METRIC = re.compile(r"^(\w+)\s*\(\s*(.*?)\s*\)\s*(?:where\s+(.+?))?\s*(?:\bas\s+(.+?))?$", re.IGNORECASE)


def _summarize(frame: pl.LazyFrame, by: str, items: list[str], what: str, *, allow_where: bool) -> pl.LazyFrame:
    group = _names(frame, by, what, blank_ok=True)
    have = frame.collect_schema().names()
    exprs, seen = [], set()
    for item in (i.strip() for i in items):
        if not item:
            continue
        m = _METRIC.match(item)
        if not m:
            raise ValueError(f"{what}: expected function(column), got {item!r}")
        fn, col, cond, alias = m.group(1).lower(), m.group(2).strip("\"' "), m.group(3), m.group(4)
        if cond and not allow_where:
            raise ValueError(f"{what}: 'where' needs the 'Summarize with conditions' node ({item!r})")
        where = _sql(cond, what, "age > 30").fill_null(False) if cond else None
        if fn == "n":
            e, default = (where.sum() if where is not None else pl.len()), "n"
        else:
            pm = _PCT.match(fn)
            if fn not in _AGG and not pm:
                raise ValueError(f"{what}: unknown function {fn!r}. Use: n, {', '.join(_AGG)}, pNN (e.g. p90)")
            if col not in have:
                raise ValueError(f"{what}: no column named {col!r}. Columns: {', '.join(have)}")
            c = pl.col(col)
            if where is not None:
                c = c.filter(where)
            if pm:
                pct = float(pm.group(1))
                if not 0 < pct < 100:
                    raise ValueError(f"{what}: percentile must be between 0 and 100, got {fn!r}")
                e = c.quantile(pct / 100, interpolation="linear")   # like numpy / SQL QUANTILE_CONT
            else:
                e = _AGG[fn](c)
            default = f"{col}_{fn}"
        name = alias.strip() if alias else default
        if name in seen:
            raise ValueError(f"{what}: two metrics are both named {name!r}; add 'as other_name' to one")
        seen.add(name)
        exprs.append(e.alias(name))
    if not exprs:
        raise ValueError(f"{what}: list at least one metric, e.g. n(), mean(score)")
    return frame.group_by(group, maintain_order=True).agg(exprs) if group else frame.select(exprs)


@node("simple.summarize", "Basics")
def summarize(frame: pl.LazyFrame, *, by: str = "", metrics: str = "n()") -> pl.LazyFrame:
    """One row per group with the statistics you list.

    Parameters
    ----------
    by
        Grouping columns (comma-separated). Blank = summarize the whole table into one row.
    metrics
        Comma-separated ``function(column)``, e.g. ``n(), mean(score), sd(score), p90(score)``.
        Output columns are named ``score_mean``; add ``as name`` to choose. Functions: n (rows),
        mean, median, sum, min, max, sd, var, sem, count (non-missing), n_unique, missing, first, last,
        list (every value of the group as one list), and pNN for a percentile (p90 = 90th).
        For conditions use Summarize with conditions.
    """
    return _summarize(frame, by, (metrics or "").split(","), "Summarize", allow_where=False)


@node("simple.summarize_where", "Basics")
def summarize_where(frame: pl.LazyFrame, *, by: str = "", metrics: str = "n()") -> pl.LazyFrame:
    """Like Summarize, but each statistic can look at only the rows that meet a condition.

    Parameters
    ----------
    by
        Grouping columns (comma-separated). Blank = summarize the whole table into one row.
    metrics
        One metric per line: ``function(column) where condition as name``. Both ``where`` and
        ``as`` are optional. e.g. ``mean(score) where age > 30 as mean_over_30``. The condition is
        SQL-style, may use commas, and only affects that metric. ``n() where ...`` counts matching rows.
        Functions are the same as Summarize.
    """
    return _summarize(frame, by, re.split(r"[\n;]+", metrics or ""), "Summarize with conditions", allow_where=True)


# ---- Reshape ---------------------------------------------------------------


@node("simple.wide_to_long", "Basics")
def wide_to_long(
    frame: pl.LazyFrame,
    *,
    id_columns: str = "",
    value_columns: str = "",
    variable_name: str = "variable",
    value_name: str = "value",
) -> pl.LazyFrame:
    """Stack several columns into two: which column it came from, and its value (wide -> long).

    Parameters
    ----------
    id_columns
        Columns that identify a row and stay as they are (comma-separated).
    value_columns
        Columns to stack. Blank = every column that is not an id column.
    variable_name
        Name of the new column holding the old column names.
    value_name
        Name of the new column holding the values.
    """
    ids = _names(frame, id_columns, "Wide to long", blank_ok=True)
    vals = _names(frame, value_columns, "Wide to long", blank_ok=True)
    return frame.unpivot(
        on=vals or None,
        index=ids or None,
        variable_name=variable_name.strip() or "variable",
        value_name=value_name.strip() or "value",
    )


@node("simple.long_to_wide", "Basics")
def long_to_wide(
    frame: pl.LazyFrame,
    *,
    index: str = "",
    names_from: str = "",
    values_from: str = "",
    aggregate: Literal["first", "sum", "mean", "median", "min", "max", "count"] = "first",
) -> pl.LazyFrame:
    """Spread one column's values into new columns (long -> wide).

    Parameters
    ----------
    index
        Columns that identify a row of the result (comma-separated). Blank = every column except
        names_from and values_from; if there are none, the result is one row.
    names_from
        Column whose values become the new column names.
    values_from
        Column whose values fill the new columns.
    aggregate
        What to do when several rows land in the same cell. `first` keeps one value and warns
        about the dropped ones.
    """
    what = "Long to wide"
    idx = _names(frame, index, what, blank_ok=True)
    (on,) = _names(frame, names_from, what)
    (vals,) = _names(frame, values_from, what)
    fn = "len" if aggregate == "count" else aggregate
    # pivot needs the data in memory (the output columns depend on the values)
    df = frame.collect()
    idx = idx or [c for c in df.columns if c not in (on, vals)]
    dropped = df.height - df.select(*{*idx, on}).n_unique()  # set: `on` may also be listed in index
    if aggregate == "first" and dropped:
        warnings.warn(
            f"{what}: dropped {dropped} of {df.height} values (several rows per cell). "
            "Add a column to index or pick another aggregate."
        )
    if not idx:  # polars needs an index column: a constant one, dropped after
        df, idx = df.with_columns(__row=pl.lit(0)), ["__row"]
    return df.pivot(on=on, index=idx, values=vals, aggregate_function=fn).drop("__row", strict=False).lazy()


# ---- Combine ---------------------------------------------------------------


@node("simple.join", "Basics")
def join_tables(
    left: pl.LazyFrame,
    right: pl.LazyFrame,
    *,
    on: str = "",
    how: Literal["inner", "left", "full", "semi", "anti"] = "inner",
) -> pl.LazyFrame:
    """Combine two tables by matching key columns (same names in both).

    Parameters
    ----------
    on
        Key column(s) present in both tables (comma-separated). Rename first if the names differ.
    how
        `inner` keeps matches only; `left` keeps every left row; `full` keeps all rows of both;
        `semi` / `anti` keep left rows that do / do not have a match.
    """
    keys = _names(left, on, "Join")
    _names(right, on, "Join (right table)")
    return left.join(right, on=keys, how=how, coalesce=True)


@node("simple.append_rows", "Basics")
def append_rows(
    top: pl.LazyFrame, bottom: pl.LazyFrame, *, how: Literal["same columns", "any columns"] = "same columns"
) -> pl.LazyFrame:
    """Stack one table under another, e.g. sessions exported as separate files.

    Parameters
    ----------
    how
        `same columns` requires matching column names; `any columns` fills gaps with missing.
    """
    a, b = top.collect_schema().names(), bottom.collect_schema().names()
    if how == "same columns" and set(a) != set(b):
        raise ValueError(
            f"Stack tables: columns differ (only in top: {sorted(set(a) - set(b))}, "
            f"only in bottom: {sorted(set(b) - set(a))}). Choose 'any columns' to fill gaps with missing."
        )
    return pl.concat([top, bottom], how="vertical_relaxed" if how == "same columns" else "diagonal_relaxed")


# ---- Dates -----------------------------------------------------------------


def _date_column(frame: pl.LazyFrame, column: str, what: str, kinds=(pl.Date, pl.Datetime)) -> str:
    (col,) = _names(frame, column, what)
    dtype = frame.collect_schema()[col]
    if dtype.base_type() not in kinds:
        wanted = " or ".join(k.__name__.lower() for k in kinds)
        raise ValueError(f"{what}: column {col!r} is {dtype}, needs a {wanted}. Use Change type first.")
    return col


_PARTS = {
    "year": lambda c: c.dt.year(),
    "quarter": lambda c: c.dt.quarter(),
    "month": lambda c: c.dt.month(),
    "month name": lambda c: c.dt.strftime("%B"),
    "week": lambda c: c.dt.week(),
    "day": lambda c: c.dt.day(),
    "weekday": lambda c: c.dt.weekday(),
    "weekday name": lambda c: c.dt.strftime("%A"),
    "hour": lambda c: c.dt.hour(),
    "minute": lambda c: c.dt.minute(),
}


@node("simple.date_part", "Basics")
def date_part(
    frame: pl.LazyFrame,
    *,
    column: str = "",
    part: Literal["year", "quarter", "month", "month name", "week", "day", "weekday", "weekday name", "hour",
                  "minute"] = "month",
) -> pl.LazyFrame:
    """Take one part of a date into a new column, e.g. to group by month.

    Parameters
    ----------
    column
        A date or datetime column.
    part
        week is the ISO week (1 January can fall in week 53); weekday counts 1 = Monday.
    """
    kinds = (pl.Datetime, pl.Time) if part in ("hour", "minute") else (pl.Date, pl.Datetime)
    col = _date_column(frame, column, "Date part", kinds)
    return frame.with_columns(_PARTS[part](pl.col(col)).alias(f"{col}_{part.replace(' ', '_')}"))


_SECONDS = {"seconds": 1, "minutes": 60, "hours": 3600, "days": 86400, "weeks": 604800, "years": 86400 * 365.25}


@node("simple.time_since", "Basics")
def time_since(
    frame: pl.LazyFrame,
    *,
    column: str = "",
    since: str = "",
    by: str = "",
    unit: Literal["days", "weeks", "years", "hours", "minutes", "seconds"] = "days",
) -> pl.LazyFrame:
    """Time elapsed up to each row's date, e.g. days since each subject's first session.

    Parameters
    ----------
    column
        A date or datetime column.
    since
        Blank: the earliest date (per group, if `by` is set). Or another date column, or a date such as 2026-01-31.
    by
        Only used when `since` is blank: measure from the earliest date within each group.
    unit
        Unit of the result. A year is 365.25 days.
    """
    what = "Time since"
    col = _date_column(frame, column, what)
    since, groups = (since or "").strip(), _names(frame, by, what, blank_ok=True)
    when = pl.col(col).cast(pl.Datetime("us"))
    if not since:
        start = when.min().over(groups) if groups else when.min()
    elif since in frame.collect_schema().names():
        start = pl.col(_date_column(frame, since, what)).cast(pl.Datetime("us"))
    else:
        try:
            start = pl.lit(dt.datetime.fromisoformat(since), dtype=pl.Datetime("us"))
        except ValueError:
            raise ValueError(f"{what}: {since!r} is neither a column nor a date like 2026-01-31") from None
    elapsed = (when - start).dt.total_microseconds() / (_SECONDS[unit] * 1_000_000)
    return frame.with_columns(elapsed.alias(f"{col}_{unit}_since"))


# ---- Derived columns ---------------------------------------------------------


@node("simple.bin", "Basics")
def cut_ranges(
    frame: pl.LazyFrame,
    *,
    column: str = "",
    method: Literal["my edges", "equal width", "equal count"] = "my edges",
    edges: str = "",
    bins: int = 4,
    labels: str = "",
) -> pl.LazyFrame:
    """Sort numbers into ranges, e.g. age bands. A value on an edge goes into the upper range.

    Parameters
    ----------
    column
        A numeric column.
    method
        `my edges` uses the numbers in edges; the others make `bins` ranges of equal width, or holding
        about equally many rows.
    edges
        Rising numbers between ranges, e.g. 30, 50 gives under 30, 30 to under 50, 50 and over.
    bins
        Number of ranges for the equal methods.
    labels
        Optional names for the ranges, lowest first, e.g. young, middle, old.
    """
    what = "Cut into ranges"
    (col,) = _names(frame, column, what)
    if not frame.collect_schema()[col].is_numeric():
        raise ValueError(f"{what}: column {col!r} is not numeric")
    c = pl.col(col).fill_nan(None)
    if method == "my edges":
        try:
            breaks = [float(v) for v in (edges or "").split(",") if v.strip()]
        except ValueError:
            raise ValueError(f"{what}: edges must be numbers, got {edges!r}") from None
        if not breaks or breaks != sorted(set(breaks)):
            raise ValueError(f"{what}: give rising edges, e.g. 30, 50")
    else:
        if not bins or bins < 2:
            raise ValueError(f"{what}: bins must be 2 or more")
        if method == "equal width":
            lo, hi = frame.select(lo=c.min(), hi=c.max()).collect().row(0)
            found = [] if lo is None else [lo + i * (hi - lo) / bins for i in range(1, bins)]
        else:
            found = frame.select(c.quantile(i / bins, "linear").alias(str(i)) for i in range(1, bins)).collect().row(0)
        breaks = sorted({v for v in found if v is not None})
        if not breaks:
            raise ValueError(f"{what}: column {col!r} has no values to split")
    names = [v.strip() for v in (labels or "").split(",") if v.strip()]
    if not names:
        ends = ["-inf", *(f"{b:g}" for b in breaks), "inf"]
        names = [f"[{a}, {b})" for a, b in zip(ends, ends[1:])]
    if len(names) != len(breaks) + 1 or len(set(names)) != len(names):
        raise ValueError(f"{what}: need {len(breaks) + 1} different labels, one per range, got {names}")
    cut = c.cut(breaks, labels=names, left_closed=True).cast(pl.Enum(names))  # Enum: sorts low to high
    return frame.with_columns(cut.alias(f"{col}_range"))


@node("simple.rank", "Basics")
def rank_rows(
    frame: pl.LazyFrame,
    *,
    column: str = "",
    by: str = "",
    descending: bool = False,
    ties: Literal["average", "min", "dense", "ordinal"] = "average",
) -> pl.LazyFrame:
    """Add each row's rank (1 = smallest). Missing values stay missing.

    Parameters
    ----------
    column
        Column to rank.
    by
        Rank within each of these groups (comma-separated). Blank = the whole table.
    descending
        1 = largest.
    ties
        Equal values: share the average rank, all take the lowest (min / dense leaves no gaps), or
        number them in row order (ordinal).
    """
    (col,) = _names(frame, column, "Rank")
    groups = _names(frame, by, "Rank", blank_ok=True)
    c = pl.col(col).fill_nan(None) if frame.collect_schema()[col].is_float() else pl.col(col)
    rank = c.rank(ties, descending=descending)
    return frame.with_columns((rank.over(groups) if groups else rank).alias(f"{col}_rank"))


_FROM_START = 2**31 - 1  # a window longer than any table = cumulative


@node("simple.running", "Basics")
def running(
    frame: pl.LazyFrame,
    *,
    column: str = "",
    function: Literal["mean", "sum", "min", "max", "median", "sd", "count"] = "mean",
    window: int = 0,
    min_values: int = 1,
    by: str = "",
    order_by: str = "",
) -> pl.LazyFrame:
    """Cumulative or rolling statistic, e.g. a running total or a 5-trial moving average.

    Parameters
    ----------
    column
        A numeric column.
    function
        Statistic of the values in the window.
    window
        Number of rows, ending at the current one. 0 = everything from the start (cumulative).
    min_values
        Leave the result missing until the window holds this many values.
    by
        Restart within each of these groups (comma-separated).
    order_by
        Column giving the order, e.g. trial or date. Blank = the order of the rows.
    """
    what = "Running / rolling"
    (col,) = _names(frame, column, what)
    groups = _names(frame, by, what, blank_ok=True)
    order = _names(frame, order_by, what, blank_ok=True)
    dtype = frame.collect_schema()[col]
    if function != "count" and not (dtype.is_numeric() or dtype == pl.Boolean):
        raise ValueError(f"{what}: column {col!r} is {dtype}, not numeric")
    window, need = window or 0, min_values or 1
    if window < 0 or need < 1 or (window and need > window):
        raise ValueError(f"{what}: window must be 0 or more, min_values between 1 and the window")
    size = window or _FROM_START
    c = pl.col(col)
    if function == "count":
        e = c.is_not_null().cast(pl.Int64).rolling_sum(size, min_samples=need)
    else:
        c = c.cast(pl.Float64).fill_nan(None)
        e = getattr(c, "rolling_" + {"sd": "std"}.get(function, function))(size, min_samples=need)
    if groups and order:
        e = e.over(groups, order_by=order)
    elif groups or order:
        e = e.over(groups) if groups else e.over(order_by=order)
    name = f"{col}_rolling_{function}_{window}" if window else f"{col}_cumulative_{function}"
    return frame.with_columns(e.alias(name))


@node("simple.sample_rows", "Basics")
def sample_rows(
    frame: pl.LazyFrame, *, count: int = 10, fraction: float = 0.0, by: str = "", seed: int = 0
) -> pl.LazyFrame:
    """Pick rows at random. The same seed picks the same rows again; row order is kept.

    Parameters
    ----------
    count
        How many rows (per group). Ignored when fraction is set.
    fraction
        Share of rows instead, between 0 and 1 (per group).
    by
        Sample within each of these groups (comma-separated).
    seed
        Change it to draw a different sample.
    """
    groups = _names(frame, by, "Sample rows", blank_ok=True)
    fraction, count = fraction or 0.0, count or 0
    if not 0 <= fraction <= 1 or (not fraction and count < 1):
        raise ValueError("Sample rows: give a count of 1 or more, or a fraction between 0 and 1")
    key = "__sample_key"
    place = pl.col(key).rank("ordinal")
    wanted = (pl.len() * fraction).round() if fraction else pl.lit(count)
    keep = place <= wanted
    return (
        frame.with_columns(pl.int_range(pl.len()).shuffle(seed=seed or 0).alias(key))  # one draw over the table
        .filter(keep.over(groups) if groups else keep)
        .drop(key)
    )


@node("simple.pivot_table", "Basics")
def pivot_table(
    frame: pl.LazyFrame,
    *,
    rows: str = "",
    columns: str = "",
    values: str = "",
    aggregate: Literal["mean", "sum", "count", "median", "min", "max", "sd"] = "mean",
    totals: bool = True,
) -> pl.LazyFrame:
    """Spreadsheet-style summary: one row per group, one column per category, optional totals.
    A table for reading; run statistics on the data before it.

    Parameters
    ----------
    rows
        Column(s) that make the rows (comma-separated).
    columns
        Column whose values become the columns.
    values
        Column to summarize.
    aggregate
        Statistic in each cell.
    totals
        Add a Total row and column, computed from the underlying rows (not from the cells).
    """
    what = "Pivot table"
    index = _names(frame, rows, what)
    (on,) = _names(frame, columns, what)
    (val,) = _names(frame, values, what)
    if on in index:
        raise ValueError(f"{what}: {on!r} cannot be both rows and columns")
    df = frame.collect().sort([*index, on], nulls_last=True)
    order = df[on].unique(maintain_order=True).sort(nulls_last=True).cast(pl.String).fill_null("null").to_list()
    df = df.with_columns(pl.col(on).cast(pl.String).fill_null("null"))
    cell, stat = "__cell", _AGG[aggregate](pl.col(val))

    def summary(keys: list[str]) -> pl.DataFrame:
        if not keys:
            return df.select(stat.alias(cell))
        return df.group_by(keys, maintain_order=True).agg(stat.alias(cell))

    parts = [summary([*index, on])]
    if totals:
        if "Total" in order or "Total" in index:
            raise ValueError(f"{what}: the data already uses the name 'Total'; rename it or untick totals")
        label = [pl.lit("Total" if i == 0 else "").alias(c) for i, c in enumerate(index)]
        text = [pl.col(c).cast(pl.String) for c in index]
        parts = [
            parts[0].with_columns(text),
            summary(index).with_columns(*text, pl.lit("Total").alias(on)),
            summary([on]).with_columns(label),
            summary([]).with_columns(*label, pl.lit("Total").alias(on)),
        ]
        order = [*order, "Total"]
    long = pl.concat(parts, how="diagonal_relaxed")
    wide = long.pivot(on=on, index=index, values=cell, aggregate_function="first")
    return wide.select(*index, *order).lazy()
