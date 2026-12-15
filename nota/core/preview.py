"""Turn any node output into a JSON-safe preview payload for the frontend grid.

This is the contract the table view consumes. The server calls preview(value) on any
cached node output -- click a node, see its data. Also the body of the sink.preview node.

Never runs a full query: LazyFrames use collect_schema() (schema without execution) and
head(n+1).collect() (fetch just enough to fill the grid + detect truncation).
"""

from __future__ import annotations

import math
from typing import Any

import numpy as np
import polars as pl

from .settings import setting_int


def preview_rows() -> int:
    """Rows the output panel shows for tables and arrays: Settings > General > Preview rows."""
    return setting_int("preview_rows", 50, 10, 1000)


def _cell(v: Any) -> Any:
    """Coerce one cell to something json.dumps can handle."""
    if isinstance(v, float) and not math.isfinite(v):
        return str(v)  # bare NaN/Infinity is not valid JSON -> the frontend cannot parse it
    if isinstance(v, (str, int, float, bool)) or v is None:
        return v
    if isinstance(v, (list, tuple)):
        return [_cell(x) for x in v]
    return str(v)  # datetime, Decimal, struct, nested, ...


def schema_of(value: Any) -> dict[str, str]:
    """Column -> dtype string, cheaply (no query execution). {} if not tabular.
    An array: its dimensions (in order), then its labels, as polars dtypes (so chips colour them like columns)."""
    if is_array(value):
        names = list(value.dims) + [k for k, c in value.coords.items() if k not in value.dims and c.dims]
        return {str(k): str(pl.Series(np.asarray(_coord(value, k)).ravel()[:1]).dtype) for k in names}
    if isinstance(value, pl.LazyFrame):
        s = value.collect_schema()
    elif isinstance(value, pl.DataFrame):
        s = value.schema
    elif isinstance(value, pl.Series):
        s = {value.name: value.dtype}
    else:
        return {}
    return {k: str(v) for k, v in s.items()}


def preview(value: Any, n: int = 50) -> dict:
    """JSON-safe snapshot of a node output. Shapes:
      frame  -> {type, columns, schema, rows, shape:[nrows|None, ncols], truncated}
      expr   -> {type, repr}
      scalar -> {type, value, dtype}
      array  -> see array_view
    """
    if isinstance(value, dict) and value.get("type") in {"frame", "expr", "scalar", "html", "array"}:
        return value  # already a payload (e.g. sink.preview output) -> pass through
    if is_array(value):
        return array_view(value, n=n)
    if isinstance(value, tuple) and len(value) == 2 and _is_bokeh_figure(value[0]):
        return _figure_to_html(value)
    if isinstance(value, pl.Expr):
        return {"type": "expr", "repr": str(value)}
    if isinstance(value, pl.Series):
        value = value.to_frame()

    if isinstance(value, pl.LazyFrame):
        schema = value.collect_schema()
        head = value.head(n + 1).collect()          # n+1 -> detect "more rows exist"
        return frame_payload(head, n, dict(schema), nrows=None)
    if isinstance(value, pl.DataFrame):
        return frame_payload(value.head(n + 1), n, dict(value.schema), nrows=value.height)

    return {"type": "scalar", "value": _cell(value), "dtype": type(value).__name__}


_MAX_COLS = 100   # cap columns in the payload -> a wide frame can't blow up the wire or the grid


def frame_payload(head_df: pl.DataFrame, n: int, schema: dict, nrows: int | None) -> dict:
    truncated = head_df.height > n
    body = head_df.head(n)
    cols = list(schema.keys())
    shown = cols[:_MAX_COLS]                         # extra columns hidden; shape[1] keeps the true count
    if nrows is None and not truncated:
        nrows = body.height   # lazy but head fit entirely -> the count is exact, for free
    return {
        "type": "frame",
        "columns": shown,
        "schema": {k: str(v) for k, v in schema.items() if k in set(shown)},
        "rows": [[_cell(c) for c in row[:_MAX_COLS]] for row in body.rows()],
        "shape": [nrows, len(cols)],   # full [nrows|None, ncols]; ncols > len(columns) means columns were capped
        "truncated": truncated,
    }


_MAX_ARRAY_COLS = 500   # arrays: a whole time axis fits (tables keep 100)


def is_array(value: Any) -> bool:
    """An xarray.DataArray, without importing xarray here."""
    return type(value).__name__ == "DataArray" and type(value).__module__.startswith("xarray")


def _coord(da: Any, name: Any) -> Any:
    """Values along a dimension (its coordinate, else positions 0, 1, 2, ...) or of a label."""
    return da.coords[name].values if name in da.coords else np.arange(da.sizes[name])


def _py(values: Any) -> list:
    """numpy values -> Python values (dates stay dates; numpy ints become ints)."""
    return pl.Series(np.asarray(values).ravel()).to_list()


def array_view(da: Any, rows: str | None = None, columns: str | None = None,
               index: dict | None = None, n: int = 50) -> dict:
    """A 2-D grid of a labelled array: `rows` x `columns` (default the first two dimensions), every other
    dimension fixed at index[dim] (default 0, clamped). First n rows, first 500 columns. Columns of the grid:
    the row dimension's values, its labels (e.g. opto per trial), then one per column-dimension value.
    A 1-D array: one value column. A 0-D array: a scalar payload."""
    dims = list(da.dims)
    if not dims:
        return {"type": "scalar", "value": _cell(da.item()), "dtype": str(da.dtype)}
    for d in (rows, columns):
        if d and d not in dims:
            raise ValueError(f"no dimension named {d!r}. Dimensions: {', '.join(map(str, dims))}")
    rows = rows or dims[0]
    if len(dims) == 1:
        columns = None
    elif not columns or columns == rows:
        columns = next(d for d in dims if d != rows)
    index = index or {}
    fixed = {d: min(max(int(index.get(d, 0)), 0), da.sizes[d] - 1) for d in dims if d not in (rows, columns)}
    grid = da.isel(fixed)
    grid = grid.transpose(rows, columns) if columns else grid
    grid = grid.isel({rows: slice(0, n), **({columns: slice(0, _MAX_ARRAY_COLS)} if columns else {})})
    labels = {str(k): [str(d) for d in c.dims] for k, c in da.coords.items() if k not in da.dims and c.dims}
    row_labels = [k for k, c in da.coords.items() if k not in da.dims and c.dims == (rows,)]
    name = str(da.name) if da.name is not None else "value"
    if columns:
        heads = [str(_cell(v)) for v in _py(_coord(da, columns)[:_MAX_ARRAY_COLS])]
        col_labels = [k for k, c in da.coords.items() if k not in da.dims and c.dims == (columns,)]
    else:
        heads, col_labels = [name], []
    body = np.asarray(grid.values).reshape(grid.sizes[rows], -1).tolist()
    left = [_py(_coord(da, rows)[:n])] + [_py(da.coords[k].values[:n]) for k in row_labels]
    payload = {
        "type": "array",
        "name": name,
        "dtype": str(da.dtype),
        "dimensions": [str(d) for d in dims],
        "shape": list(da.shape),
        "view": {"rows": str(rows), "columns": str(columns) if columns else None,
                 "index": {str(d): i for d, i in fixed.items()},
                 "at": {str(d): str(_cell(_py(_coord(da, d)[i:i + 1])[0])) for d, i in fixed.items()}},
        "labels": labels,
        "columns": [str(rows)] + [str(k) for k in row_labels] + heads,
        "rows": [[_cell(col[i]) for col in left] + [_cell(x) for x in r] for i, r in enumerate(body)],
        "truncated": da.sizes[rows] > n,
        "columns_hidden": max(0, da.sizes[columns] - _MAX_ARRAY_COLS) if columns else 0,
        "schema": schema_of(da),
    }
    if col_labels:
        vals = {k: _py(da.coords[k].values[:_MAX_ARRAY_COLS]) for k in col_labels}
        payload["column_labels"] = {h: {str(k): _cell(v[j]) for k, v in vals.items()} for j, h in enumerate(heads)}
    return payload


def _is_bokeh_figure(obj: Any) -> bool:
    if not type(obj).__module__.startswith("bokeh"):
        return False
    from bokeh.models import LayoutDOM

    return isinstance(obj, LayoutDOM)  # a figure, or a joint plot's GridPlot (a Column when its preset has a title)


def _figure_to_html(fig_ax: tuple) -> dict:
    from bokeh.embed import file_html
    from bokeh.resources import INLINE
    return {"type": "html", "html": file_html(fig_ax[0], INLINE, "plot")}
