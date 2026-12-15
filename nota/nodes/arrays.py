"""Array nodes -- labelled n-D arrays (xarray.DataArray, protocol 1.10): read/write .npy/.npz/netCDF and convert
to and from frames. A dimension without coordinate values counts as positions 0, 1, 2, ...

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


def _columns(frame: pl.LazyFrame, what: str, names: list[str]) -> pl.DataFrame:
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
    """Read a NumPy file as an array: a .npy file, or one array stored in an .npz file. NumPy files hold only
    the values, so you name the dimensions here; each dimension counts positions 0, 1, 2, ... (no axis values,
    no labels: add those with a NetCDF file or by building the array from a frame). The array's name is the
    file name (.npy) or its key (.npz). Files holding Python objects (pickles) are refused, because loading
    one can run code hidden in the file; save plain numbers or text instead (`np.save(path, values)`).

    Parameters
    ----------
    path
        The .npy or .npz file. A relative path starts from the folder nota runs in. Any other extension is
        refused ("Read NumPy file reads .npy and .npz files, not .csv").
    dimensions
        One name per axis of the file, comma-separated and in the file's axis order, e.g. `neuron, time` for a
        20 × 300 file. Blank: `dim_0, dim_1, ...`. The count must match the file: a 3-axis file with two names
        stops with "this file has 3 axes (40 × 20 × 300) but 2 names were given".
    key
        Which array of an .npz file (an .npz can hold several, each under a key). Blank: the only one; an .npz
        with several stops and lists the keys. Ignored for .npy.

    Examples
    --------
    - `traces.npy` with shape 20 × 300, dimensions `neuron, time` -> array neuron 20 × time 300.
    - `session.npz` holding `dff` and `spikes`, key `dff` -> the `dff` array only.
    - Saved in Python with `np.savez("session.npz", dff=dff, spikes=spikes)`.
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
    """Read one variable of a NetCDF file (.nc) as an array, with everything the file keeps: dimension names,
    axis values (e.g. time in seconds), labels (e.g. opto per trial, true/false and text included) and
    attributes. Write NetCDF makes such files; so does xarray in Python (`da.to_netcdf("x.nc")`).

    Parameters
    ----------
    path
        The .nc file. A relative path starts from the folder nota runs in.
    variable
        Which variable of the file (a NetCDF file can hold several arrays). Blank: the only one; a file with
        several stops and lists their names.

    Examples
    --------
    - `dff.nc` written by Write NetCDF -> the same array back: trial × time, `opto` label on trial.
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
    """Write the array's values to a NumPy file. Only the numbers are kept: dimension names, axis values and
    labels are lost (use Write NetCDF to keep them). Returns the path written. Overwrites an existing file.

    Parameters
    ----------
    array
        The array to write.
    path
        The file to write: `.npy` (one array, uncompressed) or `.npz` (compressed, the values under `key`).
        Any other extension is refused.
    key
        The name the values get inside an .npz file (default `values`); Read NumPy file finds them by it.
        Ignored for .npy.

    Examples
    --------
    - path `dff.npz`, key `dff` -> read back in Python with `np.load("dff.npz")["dff"]`.
    """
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
    """Write the array to a NetCDF file (.nc), keeping dimension names, axis values, labels and attributes,
    so Read NetCDF (or xarray in Python) gets the same array back. Returns the path written. Overwrites an
    existing file.

    Parameters
    ----------
    array
        The array to write.
    path
        The .nc file to write.

    Examples
    --------
    - List column → array, then Write NetCDF `traces.nc` -> one file with trial × time and the opto label.
    """
    array.to_netcdf(path, engine="h5netcdf")
    return path


# ---- conversions -----------------------------------------------------------------------------


@node("array.from_frame", "Array")
def from_frame(frame: pl.LazyFrame, *, dimensions: str, value: str, labels: str = "") -> xr.DataArray:
    """Build an array from a long frame: one row per combination of dimension values, e.g. columns trial,
    neuron, time and dff -> array trial × neuron × time of dff. Each dimension's axis values are its column's
    distinct values, sorted. A combination that never appears becomes a missing value (then whole numbers turn
    into decimals). Each combination may appear only once: a frame with repeats stops with "each trial, time
    pair must appear once: summarize the table first" (average the repeats with Summarize, then convert).

    Parameters
    ----------
    frame
        The long frame to convert.
    dimensions
        The columns that become dimensions, in order (the first is the array's rows in the output panel).
        At least one.
    value
        The column whose values fill the array; also the array's name.
    labels
        Optional columns that describe one dimension, e.g. `opto` (the same within each trial) becomes a label
        on trial. Each goes on the first dimension it is constant within; a column that changes within every
        dimension stops with "label column 'x' changes within every trial and every time, so it does not
        describe one dimension".

    Examples
    --------
    - Columns trial, time, dff, opto; dimensions `trial, time`, value `dff`, labels `opto`
      -> array trial × time of dff, with an opto label per trial.
    """
    dims, labs = _names(dimensions), _names(labels)
    if not dims:
        raise ValueError("Frame → array: name at least one dimension column")
    df = _columns(frame, "Frame → array", list(dict.fromkeys([*dims, value, *labs])))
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
    """Turn a list column (one list per row, e.g. a wheel or lick trace per trial) into a 2-D array: one row
    per frame row, one column per list position (row_dimension × sample_dimension). Values become decimals. A
    missing or empty list becomes a row of missing values. The array is named after the column.

    Parameters
    ----------
    frame
        The frame holding the list column.
    column
        The list column. Any other column type stops with "'x' is Int64, not a list column".
    row_dimension
        Name of the dimension along the rows (default `trial`).
    row_values
        Optional column giving each row's value along row_dimension, e.g. the trial number; it may not have
        missing values. Blank: positions 0, 1, 2, ...
    sample_dimension
        Name of the dimension along each list (default `time`). It counts positions 0, 1, 2, ...
    labels
        Optional columns attached as labels on row_dimension, e.g. `opto` or `outcome`.
    uneven
        What to do when lists have different lengths. `pad with missing values` (default): every row gets the
        longest length, shorter ones end in missing values. `cut to the shortest`: keep only the positions every
        list has. `stop with an error`: refuse, naming the shortest and longest length.

    Examples
    --------
    - 40 trials, `trace` lists of 150 to 180 samples, row_values `trial`, labels `opto`
      -> array trial 40 × time 180, the shorter traces padded, opto per trial.
    """
    labs = _names(labels)
    df = _columns(frame, "List column → array", list(dict.fromkeys([column, *([row_values] if row_values else []), *labs])))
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


@node("array.to_frame", "Array")
def to_frame(array: xr.DataArray, *, value_name: str = "") -> pl.LazyFrame:
    """Turn an array into a long frame: one row per value, one column per dimension (its axis values), one per
    label, and one value column. The opposite of Frame → array, e.g. trial × time of dff -> columns trial,
    time, dff (plus opto). An array of 40 × 180 gives 7,200 rows. A 0-D array gives one row.

    Parameters
    ----------
    array
        The array to convert.
    value_name
        Name of the value column. Blank: the array's name, else `value`.

    Examples
    --------
    - Read NumPy file (neuron × time), value_name `dff` -> columns neuron, time, dff: ready for Summarize or a plot.
    """
    if not array.dims:
        return pl.LazyFrame({value_name or str(array.name or "value"): [array.item()]})
    name = value_name or (str(array.name) if array.name is not None else "value")
    return pl.from_pandas(array.to_dataframe(name=name).reset_index()).lazy()
