"""Array nodes -- labelled n-D arrays (xarray.DataArray, protocol 1.10): read/write .npy/.npz/netCDF and convert
to and from tables. A dimension without coordinate values counts as positions 0, 1, 2, ...

No `from __future__ import annotations` here: the registry reads `Literal[...]` annotations to build dropdowns,
and the `xr.DataArray` annotations to make array ports.
"""

from pathlib import Path
from typing import Literal

import numpy as np
import polars as pl
import xarray as xr

from nota.core.registry import node
from nota.nodes.sources import _require


def _names(text: str) -> list[str]:
    return [c.strip() for c in (text or "").split(",") if c.strip()]


def _table(frame: pl.LazyFrame, what: str, names: list[str]) -> pl.DataFrame:
    """The named columns, read once; a missing name gets the column list."""
    have = frame.collect_schema().names() if isinstance(frame, pl.LazyFrame) else frame.columns
    if bad := [n for n in names if n not in have]:
        raise ValueError(f"{what}: no column named {', '.join(map(repr, bad))}. Columns: {', '.join(have)}")
    return (frame.lazy() if isinstance(frame, pl.DataFrame) else frame).select(names).collect()


def long_to_grid(df: pl.DataFrame, dims: list[str], value: str, check=None) -> tuple:
    """Long table (one row per combination of the `dims` columns) -> (n-D array of `value`, sorted values along
    each dimension). Combinations that never appear are missing (NaN, so whole numbers become decimals).
    `check(axes)` runs before the array is made (the contour plot refuses scattered rows there)."""
    df = df.drop_nulls(dims)
    if df.select(dims).is_duplicated().any():
        what = "pair" if len(dims) == 2 else "combination"
        raise ValueError(f"each {', '.join(dims)} {what} must appear once: summarize the table first")
    axes, idx = zip(*(np.unique(df[d].to_numpy(), return_inverse=True) for d in dims))
    if check:
        check(axes)
    shape = tuple(len(a) for a in axes)
    if len(df) == int(np.prod(shape)):  # complete: keep the value type
        grid = np.empty(shape, dtype=df[value].to_numpy().dtype)
        grid[idx] = df[value].to_numpy()
    else:
        grid = np.full(shape, np.nan)
        grid[idx] = df[value].cast(pl.Float64).to_numpy()
    return grid, list(axes)


# ---- reading ---------------------------------------------------------------------------------


@node("source.numpy", "Source")
def read_numpy(path: str, *, dimensions: str = "", key: str = "") -> xr.DataArray:
    """Read a NumPy file (.npy, or one array of an .npz) as an array.

    dimensions: one name per axis, e.g. "neuron, time". Blank: dim_0, dim_1, ...
    key: which array of an .npz file. Blank: the only one.
    The file holds no axis values, so each dimension counts as positions 0, 1, 2, ...
    Files holding Python objects are refused (loading them could run code from the file).
    """
    _require(path)
    ext = Path(path).suffix.lower()
    if ext not in (".npy", ".npz"):
        raise ValueError(f"Read NumPy file reads .npy and .npz files, not {ext or 'a file without extension'}")
    try:
        if ext == ".npz":
            with np.load(path, allow_pickle=False) as z:
                keys = list(z.files)
                if not key and len(keys) != 1:
                    raise ValueError(f"this file holds {len(keys)} arrays: name one in key ({', '.join(keys)})")
                if key and key not in keys:
                    raise ValueError(f"no array {key!r} in this file. Arrays: {', '.join(keys)}")
                name = key or keys[0]
                values = z[name]
        else:
            values, name = np.load(path, allow_pickle=False), Path(path).stem
    except ValueError as e:
        if "allow_pickle" in str(e):
            raise ValueError("this file holds Python objects, which nota does not load") from None
        raise
    names = _names(dimensions)
    if names and len(names) != values.ndim:
        raise ValueError(f"this file has {values.ndim} axes ({' × '.join(map(str, values.shape))}) "
                         f"but {len(names)} names were given")
    return xr.DataArray(values, dims=names or [f"dim_{i}" for i in range(values.ndim)], name=name)


@node("source.netcdf", "Source")
def read_netcdf(path: str, *, variable: str = "") -> xr.DataArray:
    """Read one variable of a NetCDF file (.nc) as an array, with its dimension names, axis values and labels.

    variable: which variable. Blank: the only one.
    """
    _require(path)
    with xr.open_dataset(path) as ds:  # read fully inside `with`: an open file stays locked on Windows
        names = [str(v) for v in ds.data_vars]
        if not variable and len(names) != 1:
            raise ValueError(f"this file holds {len(names)} variables: name one in variable ({', '.join(names)})")
        if variable and variable not in names:
            raise ValueError(f"no variable {variable!r} in this file. Variables: {', '.join(names)}")
        return ds[variable or names[0]].load()


# ---- writing ---------------------------------------------------------------------------------


@node("sink.write_numpy", "Sink")
def write_numpy(array: xr.DataArray, *, path: str, key: str = "values") -> str:
    """Write the array's values to a NumPy file: .npy, or .npz (compressed, the values under `key`).
    Dimension names, axis values and labels are not kept: use Write NetCDF to keep them. Returns the path."""
    ext = Path(path).suffix.lower()
    if ext == ".npy":
        np.save(path, array.values, allow_pickle=False)
    elif ext == ".npz":
        np.savez_compressed(path, **{key or "values": array.values})
    else:
        raise ValueError(f"Write NumPy file writes .npy or .npz, not {ext or 'a path without extension'}")
    return path


@node("sink.write_netcdf", "Sink")
def write_netcdf(array: xr.DataArray, *, path: str) -> str:
    """Write the array to a NetCDF file (.nc), keeping dimension names, axis values, labels and units.
    Returns the path."""
    array.to_netcdf(path, engine="h5netcdf")
    return path


# ---- conversions -----------------------------------------------------------------------------


@node("array.from_table", "Array")
def from_table(frame: pl.LazyFrame, *, dimensions: str, value: str, labels: str = "") -> xr.DataArray:
    """Long table -> array: one dimension per column in `dimensions` (in order), values from `value`.

    labels: extra columns attached as labels, each on the first dimension it is constant within
    (e.g. opto per trial). Each combination of dimension values must appear once; combinations that
    never appear become missing values (whole numbers then become decimals).
    """
    dims, labs = _names(dimensions), _names(labels)
    if not dims:
        raise ValueError("Table → array: name at least one dimension column")
    df = _table(frame, "Table → array", list(dict.fromkeys([*dims, value, *labs])))
    grid, axes = long_to_grid(df, dims, value)
    da = xr.DataArray(grid, dims=dims, coords=dict(zip(dims, axes)), name=value)
    for lab in labs:
        d = next((d for d in dims if df.group_by(d).agg(pl.col(lab).n_unique())[lab].max() <= 1), None)
        if d is None:
            raise ValueError(f"label column {lab!r} changes within every {' and every '.join(dims)}, "
                             "so it does not describe one dimension")
        per = df.drop_nulls(d).group_by(d).agg(pl.col(lab).first()).sort(d)  # sorted like np.unique's axis
        da = da.assign_coords({lab: (d, per[lab].to_numpy())})
    return da


@node("array.from_list_column", "Array")
def from_list_column(
    frame: pl.LazyFrame,
    *,
    column: str,
    row_dimension: str = "trial",
    row_values: str = "",
    sample_dimension: str = "time",
    labels: str = "",
    uneven: Literal["pad with missing values", "cut to the shortest", "stop with an error"] = "pad with missing values",
) -> xr.DataArray:
    """A list column (one list per row, e.g. a trace per trial) -> array of row × sample.

    row_values: a column giving each row's value along row_dimension (e.g. the trial number). Blank: positions.
    labels: columns attached as labels on row_dimension (e.g. opto).
    uneven: lists of different lengths are padded with missing values, cut to the shortest, or refused.
    A missing list becomes a row of missing values. Values become decimals.
    """
    labs = _names(labels)
    df = _table(frame, "List column → array", list(dict.fromkeys([column, *([row_values] if row_values else []), *labs])))
    lists = df[column]
    if not isinstance(lists.dtype, pl.List):
        raise ValueError(f"List column → array: {column!r} is {lists.dtype}, not a list column")
    lens = lists.list.len().fill_null(0).to_numpy().astype(np.int64)  # uint + int would give float indices
    real = lens[lists.is_not_null().to_numpy()]
    if uneven == "stop with an error" and len(set(real.tolist())) > 1:
        raise ValueError(f"lists in {column!r} have different lengths ({real.min()} to {real.max()}): "
                         "pad them or cut them to the shortest")
    width = int(real.min() if uneven == "cut to the shortest" and len(real) else (lens.max() if len(lens) else 0))
    # no Python loop: explode the non-empty lists into one flat array, then one indexed assignment
    nz = lens > 0
    flat = lists.filter(pl.Series(nz)).explode().cast(pl.Float64).to_numpy()
    row = np.repeat(np.arange(len(lens))[nz], lens[nz])
    sample = np.arange(len(flat)) - np.repeat(np.cumsum(lens[nz]) - lens[nz], lens[nz])
    keep = sample < width
    grid = np.full((len(lens), width), np.nan)
    grid[row[keep], sample[keep]] = flat[keep]
    coords: dict = {}
    if row_values:
        if df[row_values].null_count():
            raise ValueError(f"List column → array: row_values column {row_values!r} has missing values")
        coords[row_dimension] = df[row_values].to_numpy()
    coords.update({lab: (row_dimension, df[lab].to_numpy()) for lab in labs})
    return xr.DataArray(grid, dims=(row_dimension, sample_dimension), coords=coords, name=column)


@node("array.to_table", "Array")
def to_table(array: xr.DataArray, *, value_name: str = "") -> pl.LazyFrame:
    """Array -> long table: one column per dimension, one per label, and one value column
    (value_name, else the array's name, else "value"). Every value becomes one row."""
    if not array.dims:
        return pl.LazyFrame({value_name or str(array.name or "value"): [array.item()]})
    name = value_name or (str(array.name) if array.name is not None else "value")
    return pl.from_pandas(array.to_dataframe(name=name).reset_index()).lazy()
