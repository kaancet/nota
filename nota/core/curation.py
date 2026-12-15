"""Curation layer: turn the ~979 raw registry kinds into a human palette.

Pure data + functions over the public() dicts. Affects only the *manifest* (what the
palette shows) -- every kind stays in REGISTRY and remains executable. Reflection gives
coverage; this gives usability.

Three jobs:
  hidden()   -- drop noise from the palette (eager families, converters, internals)
  COMMON     -- promote ~a few dozen everyday nodes with nice category + label
  decorate() -- stamp tier/category/label onto a manifest entry
"""

from __future__ import annotations

# substrings that mark a method as not-graph-useful (converters, escape hatches, internals)
_HIDE_SUBSTR = (
    "to_pandas",
    "to_numpy",
    "to_arrow",
    "to_torch",
    "to_jax",
    "to_dict",
    "to_init_repr",
    "map_elements",
    "map_batches",
    "map_groups",
    "serialize",
    "deserialize",
    "show_graph",
    "LazyFrame.profile",
    "sink_",
    "write_",  # write_* covered by sink.* nodes
    "io.group_",  # Group Input/Output: one each inside a group, drawn by the group editor
)


def hidden(kind: str) -> bool:
    """True if this kind should be omitted from the palette (still runnable)."""
    # promoted nodes beat the substring rules ("write_", "sink_")
    if kind in COMMON:
        return False
    # this is a lazy-graph tool: hide the eager families, keep LazyFrame + Expr + the one groupby op
    if kind.startswith(("DataFrame.", "Series.", "GroupBy.")):
        return True
    if kind.startswith("LazyGroupBy.") and kind != "LazyGroupBy.agg":
        return True
    return any(s in kind for s in _HIDE_SUBSTR)


# promoted everyday nodes -> (category, label). Listing a kind that isn't registered is
# harmless (it just never matches), so this can be generous.
COMMON: dict[str, tuple[str, str]] = {
    # Source / Column / Literal
    "source.sample": ("Source", "Sample data"),
    "source.csv": ("Source", "Read CSV"),
    "source.parquet": ("Source", "Read Parquet"),
    "source.numpy": ("Source", "Read NumPy file"),
    "source.netcdf": ("Source", "Read NetCDF"),
    "source.excel": ("Source", "Read Excel"),
    "source.ndjson": ("Source", "Read JSON Lines"),
    "source.ipc": ("Source", "Read Arrow"),
    "source.auto": ("Source", "Read File"),
    "source.folder": ("Source", "Read folder"),
    "stats.profile": ("Statistics", "Profile Data"),
    "expr.column": ("Column", "Column"),
    "expr.columns": ("Column", "Columns"),
    "expr.col_regex": ("Column", "Columns by regex"),
    "expr.col_dtype": ("Column", "Columns by type"),
    "expr.lit": ("Literal", "Constant"),
    "expr.const_int": ("Literal", "Integer"),
    "expr.const_float": ("Literal", "Float"),
    "expr.const_str": ("Literal", "String"),
    # Transform (LazyFrame): only the already-simple one stays common; the expr-wiring ops
    # (filter/select/with_columns/...) are advanced and replaced by the simple.* nodes below
    "LazyFrame.head": ("Transform", "Head"),
    # Basics: simple.* nodes, one self-contained step each (text/dropdown params, no expression wiring)
    "value.float": ("Basics", "Number"),
    "value.int": ("Basics", "Integer"),
    "value.text": ("Basics", "Text"),
    "value.bool": ("Basics", "True/False"),
    "simple.filter": ("Basics", "Filter rows"),
    "simple.filter_expression": ("Basics", "Filter (expression)"),
    "simple.sort": ("Basics", "Sort rows"),
    "simple.drop_missing": ("Basics", "Drop missing rows"),
    "simple.fill_missing": ("Basics", "Fill missing"),
    "simple.remove_duplicates": ("Basics", "Remove duplicates"),
    "simple.add_column": ("Basics", "Add column"),
    "simple.keep_columns": ("Basics", "Keep columns"),
    "simple.drop_columns": ("Basics", "Remove columns"),
    "simple.rename_columns": ("Basics", "Rename columns"),
    "simple.change_type": ("Basics", "Change type"),
    "simple.summarize": ("Basics", "Summarize by group"),
    "simple.summarize_where": ("Basics", "Summarize with conditions"),
    "simple.wide_to_long": ("Basics", "Wide → long"),
    "simple.long_to_wide": ("Basics", "Long → wide"),
    "simple.join": ("Basics", "Join tables"),
    "simple.append_rows": ("Basics", "Stack tables"),
    "simple.date_part": ("Basics", "Date part"),
    "simple.time_since": ("Basics", "Time since"),
    "simple.bin": ("Basics", "Cut into ranges"),
    "simple.rank": ("Basics", "Rank"),
    "simple.running": ("Basics", "Running / rolling"),
    "simple.sample_rows": ("Basics", "Sample rows"),
    "simple.pivot_table": ("Basics", "Pivot table"),
    # Aggregate
    "Expr.sum": ("Aggregate", "Sum"),
    "Expr.mean": ("Aggregate", "Mean"),
    "Expr.min": ("Aggregate", "Min"),
    "Expr.max": ("Aggregate", "Max"),
    "Expr.count": ("Aggregate", "Count"),
    "Expr.n_unique": ("Aggregate", "N unique"),
    "Expr.median": ("Aggregate", "Median"),
    "Expr.std": ("Aggregate", "Std"),
    "Expr.first": ("Aggregate", "First"),
    "Expr.last": ("Aggregate", "Last"),
    # Expression
    "Expr.alias": ("Expression", "Alias"),
    "Expr.cast": ("Expression", "Cast"),
    "Expr.round": ("Expression", "Round"),
    "Expr.abs": ("Expression", "Abs"),
    "Expr.fill_null": ("Expression", "Fill null"),
    "Expr.is_null": ("Expression", "Is null"),
    "Expr.over": ("Expression", "Over (window)"),
    # Compare / Logic
    "Expr.gt": ("Compare", ">"),
    "Expr.lt": ("Compare", "<"),
    "Expr.ge": ("Compare", ">="),
    "Expr.le": ("Compare", "<="),
    "Expr.eq": ("Compare", "=="),
    "Expr.ne": ("Compare", "!="),
    "Expr.and_": ("Logic", "AND"),
    "Expr.or_": ("Logic", "OR"),
    "Expr.not_": ("Logic", "NOT"),
    "Expr.is_in": ("Logic", "Is in"),
    "Expr.is_between": ("Logic", "Is between"),
    # String / Date / List
    "Expr.str.contains": ("String", "Contains"),
    "Expr.str.split": ("String", "Split"),
    "Expr.str.replace": ("String", "Replace"),
    "Expr.str.to_uppercase": ("String", "Uppercase"),
    "Expr.str.to_lowercase": ("String", "Lowercase"),
    "Expr.str.len_chars": ("String", "Length"),
    "Expr.str.strip_chars": ("String", "Strip"),
    "Expr.dt.year": ("Date", "Year"),
    "Expr.dt.month": ("Date", "Month"),
    "Expr.dt.day": ("Date", "Day"),
    "Expr.dt.weekday": ("Date", "Weekday"),
    "Expr.list.len": ("List", "List length"),
    "Expr.list.sum": ("List", "List sum"),
    "Expr.list.get": ("List", "List get"),
    # Sink
    "sink.preview": ("Sink", "Preview"),
    "sink.write_csv": ("Sink", "Write CSV"),
    "sink.write_parquet": ("Sink", "Write Parquet"),
    "sink.write_numpy": ("Sink", "Write NumPy file"),
    "sink.write_netcdf": ("Sink", "Write NetCDF"),
    # Array: labelled n-D arrays (protocol 1.10)
    "array.from_frame": ("Array", "Frame → array"),
    "array.from_list_column": ("Array", "List column → array"),
    "array.to_frame": ("Array", "Array → frame"),
    "array.select": ("Array", "Select (array)"),
    "array.filter": ("Array", "Filter (array)"),
    "array.summarize": ("Array", "Summarize (array)"),
    "sink.write_excel": ("Sink", "Write Excel"),
    "sink.write_ods": ("Sink", "Write ODS"),
    "sink.write_ndjson": ("Sink", "Write NDJSON"),
    # Plot (interactive bokeh via behaviz)
    "sink.plot.line": ("Plot", "Line plot"),
    "sink.plot.scatter": ("Plot", "Scatter plot"),
    "sink.plot.bar": ("Plot", "Bar plot"),
    "sink.plot.step": ("Plot", "Step plot"),
    "sink.plot.hist1D": ("Plot", "Histogram"),
    "sink.plot.hbar": ("Plot", "Horizontal bar"),
    "sink.plot.box": ("Plot", "Box plot"),
    "sink.plot.errorbar": ("Plot", "Error bar"),
    "sink.plot.regression": ("Plot", "Regression plot"),
    "sink.plot.qq": ("Plot", "Q-Q plot"),
    "sink.plot.contour": ("Plot", "Contour plot"),
    "sink.plot.hist2D": ("Plot", "2-D histogram"),
    "sink.plot.joint": ("Plot", "Joint plot"),
    # Code (write the expression instead of wiring it)
    "expr.sql": ("Expression", "SQL expression"),
    "transform.sql": ("Transform", "SQL query"),
    "transform.python": ("Transform", "Python"),
    # Dict
    "dict.build": ("Dict", "Dict builder"),
}


# widget hints: params whose value is edited by a special frontend widget rather than a
# plain textbox. Injected onto the manifest entry; the frontend renders accordingly.
WIDGETS: dict[str, dict[str, str]] = {
    "dict.build": {"entries": "kvlist"},  # a dynamic key/value row editor
    "transform.sql": {"query": "code"},  # multiline code editor
    "transform.python": {"code": "code"},
    "expr.sql": {"expression": "code"},
    # simple.*: "column" / "columns" / "sort" = chips picked from the connected table; "code" =
    # multiline editor for long text; "text" = plain box (no column autocomplete).
    "simple.filter": {"column": "column", "value": "text"},
    "simple.filter_expression": {"condition": "code"},
    "simple.sort": {"by": "sort"},
    "simple.drop_missing": {"columns": "columns"},
    "simple.fill_missing": {"columns": "columns", "value": "text"},
    "simple.remove_duplicates": {"columns": "columns"},
    "simple.add_column": {"expression": "code"},
    "simple.keep_columns": {"columns": "columns"},
    "simple.drop_columns": {"columns": "columns"},
    "simple.rename_columns": {"mapping": "text"},
    "simple.change_type": {"columns": "columns", "format": "text"},
    "simple.summarize": {"by": "columns", "metrics": "metrics"},
    "simple.summarize_where": {"by": "columns", "metrics": "metrics_where"},
    "simple.wide_to_long": {
        "id_columns": "columns",
        "value_columns": "columns",
        "variable_name": "text",
        "value_name": "text",
    },
    "simple.long_to_wide": {"index": "columns", "names_from": "column", "values_from": "column"},
    "simple.join": {"on": "columns"},
    "simple.date_part": {"column": "column"},
    "simple.time_since": {"column": "column", "since": "text", "by": "columns"},
    "simple.bin": {"column": "column", "edges": "text", "labels": "text"},
    "simple.rank": {"column": "column", "by": "columns"},
    "simple.running": {"column": "column", "by": "columns", "order_by": "column"},
    "simple.sample_rows": {"by": "columns"},
    "simple.pivot_table": {"rows": "columns", "columns": "column", "values": "column"},
    "source.folder": {"pattern": "text", "file_column": "text", "separator": "text", "null_values": "text"},
    "expr.column": {"name": "column"},
    "expr.columns": {"names": "columns"},
    "sink.plot.hist1D": {"bins": "text"},  # numbers, so no column autocomplete
    "source.numpy": {"dimensions": "text", "key": "text"},
    "source.netcdf": {"variable": "text"},
    "array.from_frame": {"dimensions": "columns", "value": "column", "labels": "columns"},
    "array.from_list_column": {"column": "column", "row_values": "column", "labels": "columns",
                               "row_dimension": "text", "sample_dimension": "text"},
    "array.to_frame": {"value_name": "text"},
    "array.select": {"dimension": "column", "start": "text", "end": "text"},
    "array.filter": {"label": "column", "value": "text"},
    "array.summarize": {"dimensions": "columns", "by": "column"},
}


# search synonyms: what a user types vs. the polars name. Injected as `aliases` onto the
# manifest entry; the palette search matches these too. Listing an unregistered kind is harmless.
ALIASES: dict[str, list[str]] = {
    "LazyFrame.unique": ["distinct", "dedupe", "remove duplicates", "drop duplicates"],
    "LazyFrame.filter": ["where", "rows", "subset"],
    "LazyFrame.with_columns": ["add column", "mutate", "derive", "assign"],
    "LazyFrame.select": ["columns", "project", "keep"],
    "LazyFrame.drop": ["remove column", "delete column"],
    "LazyFrame.group_by": ["groupby", "aggregate by", "split"],
    "LazyGroupBy.agg": ["aggregate", "summarise", "summarize"],
    "LazyFrame.sort": ["order by", "arrange"],
    "LazyFrame.join": ["merge", "lookup", "vlookup"],
    "LazyFrame.head": ["top", "limit", "first rows"],
    "LazyFrame.drop_nulls": ["dropna", "remove missing"],
    "LazyFrame.fill_null": ["fillna", "replace missing", "impute"],
    "Expr.cast": ["convert type", "as type", "astype"],
    "Expr.alias": ["rename", "as"],
    "Expr.is_in": ["one of", "in list"],
    "expr.column": ["col", "field"],
    "stats.profile": ["summary", "overview", "missing values", "data quality", "dtypes", "info"],
    "sink.preview": ["show", "table", "view"],
    "sink.write_csv": ["export", "save csv"],
    "sink.write_parquet": ["export", "save parquet"],
    "source.numpy": ["npy", "npz", "numpy", "matrix", "suite2p"],
    "source.netcdf": ["nc", "netcdf", "xarray", "hdf5"],
    "array.from_frame": ["to xarray", "matrix", "tensor", "pivot to array"],
    "array.from_list_column": ["traces", "stack lists", "trial by time"],
    "array.to_frame": ["to dataframe", "to polars", "flatten", "long"],
    "array.select": ["isel", "sel", "slice", "index", "window", "crop", "time window"],
    "array.filter": ["where", "keep trials", "subset", "condition"],
    "array.summarize": ["mean trace", "average", "reduce", "aggregate", "collapse", "median", "sem"],
    "sink.write_excel": ["export", "save excel"],
    "sink.write_ods": ["export", "save ods"],
    "sink.write_ndjson": ["export", "save ndjson"],
    "source.csv": ["load", "open", "import csv"],
    "source.excel": ["load", "open", "xlsx", "spreadsheet", "sheet"],
    "simple.filter": ["where", "subset", "select rows", "keep rows", "condition"],
    "simple.filter_expression": ["where", "or", "and", "condition", "sql"],
    "simple.sort": ["order by", "arrange", "rank"],
    "simple.drop_missing": ["dropna", "remove missing", "remove empty", "complete cases", "nan", "null"],
    "simple.fill_missing": ["fillna", "impute", "replace missing", "interpolate", "nan", "null"],
    "simple.remove_duplicates": ["distinct", "dedupe", "unique", "drop duplicates"],
    "simple.add_column": ["mutate", "compute", "calculate", "formula", "derive", "new column", "with columns"],
    "simple.keep_columns": ["select", "choose columns", "subset columns", "project"],
    "simple.drop_columns": ["delete column", "remove column", "drop"],
    "simple.rename_columns": ["relabel", "column name"],
    "simple.change_type": ["cast", "convert", "parse date", "as number", "astype", "dtype"],
    "simple.summarize": [
        "group by",
        "groupby",
        "aggregate",
        "average",
        "mean",
        "count",
        "pivot table",
        "descriptives",
        "summarise",
        "statistics",
        "sd",
        "sem",
        "percentile",
        "quantile",
    ],
    "simple.summarize_where": [
        "conditional",
        "where",
        "only where",
        "subset",
        "if",
        "group by with condition",
        "conditional mean",
        "conditional count",
        "percentile",
        "quantile",
    ],
    "transform.sql": ["query", "sql", "conditional", "case when", "where", "quantile", "percentile", "group by"],
    "simple.wide_to_long": ["melt", "unpivot", "stack", "tidy", "gather"],
    "simple.long_to_wide": ["pivot", "spread", "unstack", "cross tab"],
    "simple.join": ["merge", "lookup", "vlookup", "combine", "match"],
    "source.folder": ["load folder", "directory", "many files", "batch", "combine files", "stack files"],
    "simple.date_part": ["extract month", "year", "week", "weekday", "datetime"],
    "simple.time_since": ["elapsed", "duration", "age", "days between", "date difference"],
    "simple.bin": ["bin", "cut", "bucket", "categorize", "age groups", "quartiles"],
    "simple.rank": ["order", "position", "percentile rank"],
    "simple.running": ["rolling mean", "moving average", "cumulative sum", "running total", "smooth"],
    "simple.sample_rows": ["random", "subsample", "shuffle", "draw"],
    "simple.pivot_table": ["cross tab", "crosstab", "totals", "contingency", "excel pivot"],
    "sink.plot.regression": ["regplot", "lmplot", "fit line", "trend line", "linear fit"],
    "sink.plot.qq": ["qqplot", "quantile", "normality", "probability plot"],
    "sink.plot.contour": ["isoline", "level lines", "topographic", "grid"],
    "sink.plot.hist2D": ["heatmap", "density", "hexbin", "kde", "2d histogram"],
    "sink.plot.joint": ["jointplot", "marginal", "scatter with histograms", "kde"],
    "simple.append_rows": ["concat", "union", "append", "bind rows", "combine files", "merge files"],
}


def _default_category(kind: str) -> str:
    if kind.count(".") >= 2 and kind.startswith("Expr."):
        return "Expr." + kind.split(".")[1]  # namespace: Expr.str, Expr.dt, ...
    return kind.split(".")[0]  # Expr, LazyFrame, pl, source, sink, ...


def decorate(entry: dict) -> dict | None:
    """Stamp tier/category/label onto a manifest entry; None if it should be hidden."""
    kind = entry["kind"]
    if hidden(kind):
        return None
    if kind.startswith("composite."):  # user-generated macro node: keep public()'s label/category
        entry.setdefault("category", "User generated")
        entry.setdefault("label", kind.split(".")[-1].replace("_", " "))
        entry["tier"] = "common"
        return entry
    if kind.startswith("pg."):  # reflected pingouin stats node
        entry["category"] = "Stats"
        entry["label"] = kind.split(".")[-1].replace("_", " ")
        entry["tier"] = "common"
        return entry
    if kind in COMMON:
        entry["category"], entry["label"] = COMMON[kind]
        entry["tier"] = "common"
    else:
        entry["category"] = _default_category(kind)
        entry["label"] = kind.split(".")[-1].replace("_", " ")
        entry["tier"] = "advanced"
    widgets = WIDGETS.get(kind, {})
    for p in entry["params"]:
        if p["name"] in widgets:
            p["widget"] = widgets[p["name"]]
    if kind in ALIASES:
        entry["aliases"] = ALIASES[kind]
    return entry  # enum `choices` now come from Literal reflection in registry.build_spec
