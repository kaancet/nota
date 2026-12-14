"""Source nodes -- get data in. All lazy (scan_*), so the pipeline stays a plan
until a sink collects. Existence is checked up front for an immediate error instead
of a confusing failure deep inside a later collect.

File readers go through `_cached`: with Settings > General > Data cache on (the default), a file is read
whole once per version and later runs, column lists and eager nodes use the table kept in memory.
"""

import json
import os
import re
import sys
from collections import OrderedDict
from pathlib import Path
from typing import Callable, Literal

import polars as pl

from nota.core.registry import node
from nota.core.settings import setting_bool, setting_int


def _require(path: str) -> str:
    if "*" not in path and not Path(path).exists():  # "*" -> a glob, let polars resolve it
        raise FileNotFoundError(f"no such file: {path}")
    return path


def _values(text: str) -> list[str]:
    return [v.strip() for v in (text or "").split(",") if v.strip()]


# Source data cache (_misc/DATA-CACHE-PLAN.md, step A). Key = reader + resolved path + params + mtime + size, so an
# edited file is read again. ponytail: whole tables in one process-wide LRU (no column pruning at read time);
# Stop restarts the backend, which empties it.
_CACHE: OrderedDict = OrderedDict()   # key -> (table, bytes)
_TOO_BIG: dict = {}                   # key -> bytes, for file versions over the budget: they keep the lazy scan
ENABLED = True                        # cli.py sets False: `nota run` reads each file once per run anyway
PEEK = False                          # server.py sets True for column lists: use a kept table, never read one whole


def _ram_bytes() -> int | None:
    """Installed RAM; None if unknown."""
    try:
        if sys.platform == "win32":  # no stdlib call on Windows
            import ctypes

            class MemoryStatusEx(ctypes.Structure):
                _fields_ = [("dwLength", ctypes.c_ulong), ("dwMemoryLoad", ctypes.c_ulong)] + [
                    (f, ctypes.c_ulonglong) for f in ("total", "avail", "page", "avail_page", "virt", "avail_virt", "ext")]

            m = MemoryStatusEx(dwLength=ctypes.sizeof(MemoryStatusEx))
            return m.total if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(m)) else None
        return os.sysconf("SC_PAGE_SIZE") * os.sysconf("SC_PHYS_PAGES")
    except (AttributeError, OSError, ValueError):
        return None


def max_cache_mb() -> int:
    """Highest memory limit: 80% of installed RAM in 256 MB steps (8 GB if unknown). Same rule as the Settings
    slider (MainWindow.Settings.cs, MaxCacheMb)."""
    ram = _ram_bytes()
    return max(512, int(ram * 0.8) // 2**20 // 256 * 256) if ram else 8192


def _budget() -> int:
    hi = max_cache_mb()
    return setting_int("data_cache_mb", min(6144, hi), 512, hi) * 2**20


def _parquet_size(path: str) -> int | None:
    """In-memory size from the file's metadata (uncompressed bytes x 1.15), known before reading. estimated_size()
    overcounts list columns read in chunks (16.4 GB for a 4.3 GB table); this gave 4.4 GB."""
    try:
        import pyarrow.parquet as pq

        md = pq.ParquetFile(path).metadata
        rg = [md.row_group(i) for i in range(md.num_row_groups)]
        return int(sum(g.column(j).total_uncompressed_size for g in rg for j in range(g.num_columns)) * 1.15)
    except Exception:  # noqa: BLE001 -- unreadable metadata: measure the table after reading instead
        return None


def _cached(kind: str, path: str, params: dict, scan: Callable[[], pl.LazyFrame],
            size: Callable[[], int | None] | None = None) -> pl.LazyFrame:
    """`scan()` once per file version, then serve the table from memory. Plain `scan()` when the cache is off,
    for globs, folders and tables over the budget."""
    if not ENABLED or not setting_bool("data_cache", True):
        _CACHE.clear()  # switched off: free the memory at the next read
        _TOO_BIG.clear()
        return scan()
    if "*" in path or not Path(_require(path)).is_file():
        return scan()
    st = Path(path).stat()
    key = (kind, str(Path(path).resolve()), repr(params), st.st_mtime_ns, st.st_size)
    budget = _budget()
    if key in _CACHE:
        _CACHE.move_to_end(key)
        df = _CACHE[key][0]
    else:
        if PEEK or _TOO_BIG.get(key, 0) > budget:
            return scan()
        nbytes = size() if size else None
        if nbytes is not None and nbytes > budget:
            _TOO_BIG[key] = nbytes
            return scan()
        df = scan().collect()
        nbytes = nbytes if nbytes is not None else df.estimated_size()
        if nbytes > budget:
            _TOO_BIG[key] = nbytes
            return df.lazy()  # read already: use it this once, don't keep it
        for old in [k for k in _CACHE if k[:3] == key[:3]]:  # older versions of this file
            del _CACHE[old]
        _CACHE[key] = (df, nbytes)
    while sum(n for _, n in _CACHE.values()) > budget:  # LRU; also applies a lowered limit
        _CACHE.popitem(last=False)
    return df.lazy()


@node("source.sample", "Source")
def sample() -> pl.LazyFrame:
    """A small built-in sample table (no file needed) -- handy for demos and testing."""
    return pl.LazyFrame(
        {
            "id": [1, 2, 3, 4, 5],
            "name": ["ana", "bob", "cy", "dan", "eve"],
            "score": [8.5, 6.0, 9.1, 7.2, 5.4],
        }
    )


@node("source.csv", "Source")
def read_csv(
    path: str,
    *,
    separator: str = "",
    has_header: bool = True,
    skip_rows: int = 0,
    null_values: str = "",
    decimal_comma: bool = False,
    encoding: Literal["utf8", "utf8-lossy", "cp1252", "latin-1", "utf-16"] = "utf8",
    try_parse_dates: bool = False,
    type_rows: int = 100,
) -> pl.LazyFrame:
    """Scan a CSV/TSV file lazily.

    Parameters
    ----------
    separator
        Column separator. Blank: tab for .tsv files, comma otherwise.
    skip_rows
        Lines to ignore above the header (instrument or software preamble).
    null_values
        Comma-separated values that mean "missing", e.g. NA, -, -999. Applies to every column.
    decimal_comma
        Read 3,14 as a number. Such files usually need separator ";".
    encoding
        Change it if the file fails with "invalid utf-8". Other than utf8 / utf8-lossy, the whole file is
        loaded into memory.
    try_parse_dates
        Turn date-like text into real dates.
    type_rows
        Rows used to guess each column's type. 0: all rows (slower on big files).
    """
    separator = separator or ("\t" if path.lower().endswith(".tsv") else ",")
    kw = {
        "separator": "\t" if separator == "\\t" else separator,  # a typed \t
        "has_header": has_header,
        "skip_rows": skip_rows or 0,  # a cleared number field arrives as None
        "null_values": _values(null_values) or None,
        "decimal_comma": decimal_comma,
        "try_parse_dates": try_parse_dates,
        "infer_schema_length": type_rows or None,  # None = all rows (polars' own 0 = everything is text)
        "glob": "*" in path,  # else a file named run[1].csv is taken for a pattern
    }

    def scan() -> pl.LazyFrame:
        if encoding.startswith("utf8"):
            return pl.scan_csv(_require(path), encoding=encoding, **kw)
        return pl.read_csv(_require(path), encoding=encoding, **kw).lazy()  # scan_csv only knows utf8

    return _cached("source.csv", path, {**kw, "encoding": encoding}, scan)


@node("source.parquet", "Source")
def read_parquet(path: str) -> pl.LazyFrame:
    """Scan a Parquet file lazily."""
    return _cached("source.parquet", path, {}, lambda: pl.scan_parquet(_require(path)), lambda: _parquet_size(path))


@node("source.ndjson", "Source")
def read_ndjson(path: str) -> pl.LazyFrame:
    """Scan a newline-delimited JSON file lazily. A file holding one JSON array of records works too."""

    def scan() -> pl.LazyFrame:
        # types come from all rows: guessing from the first 100 silently cut a later 1.5 down to 1
        if "*" not in path:
            with open(_require(path), "rb") as f:
                head = f.read(4096).removeprefix(b"\xef\xbb\xbf").lstrip()
            if head.startswith(b"["):  # scan_ndjson panics on an array
                return pl.read_json(path, infer_schema_length=None).lazy()
        return pl.scan_ndjson(path, infer_schema_length=None)

    return _cached("source.ndjson", path, {}, scan)


@node("source.ipc", "Source")
def read_ipc(path: str) -> pl.LazyFrame:
    """Scan an Arrow IPC / Feather file lazily."""
    return _cached("source.ipc", path, {}, lambda: pl.scan_ipc(_require(path)))


@node("source.excel", "Source")
def read_excel(path: str, *, sheet_name: str = "", skip_rows: int = 0, null_values: str = "") -> pl.LazyFrame:
    """Read an Excel sheet (eager -> .lazy()). Needs the 'fastexcel' extra.

    Parameters
    ----------
    sheet_name
        Sheet to read. Blank: the first one.
    skip_rows
        Rows above the header row (title or notes block).
    null_values
        Comma-separated values that mean "missing", e.g. -, -999. Applies to every column.
    """

    def scan() -> pl.LazyFrame:
        df = pl.read_excel(
            _require(path),
            sheet_name=sheet_name or None,
            read_options={"header_row": skip_rows} if skip_rows else None,
            infer_schema_length=None,  # all rows: a late "<0.1" in a number column was silently emptied
        )
        return _drop_values(df, _values(null_values)).lazy()

    params = {"sheet_name": sheet_name, "skip_rows": skip_rows, "null_values": null_values}
    return _cached("source.excel", path, params, scan)


def _drop_values(df: pl.DataFrame, values: list[str]) -> pl.DataFrame:
    """read_excel has no null_values -> blank them afterwards, in text and number columns."""
    if not values:
        return df
    numbers = []
    for v in values:
        try:
            numbers.append(float(v))
        except ValueError:
            pass
    out = []
    for s in df.iter_columns():
        if s.dtype == pl.String and s.is_in(values).any():
            s = s.set(s.is_in(values), None)
            for dtype in (pl.Int64, pl.Float64):  # the marker was what made this column text
                try:
                    s = s.cast(dtype)
                    break
                except pl.exceptions.InvalidOperationError:
                    pass
        elif s.dtype.is_numeric() and numbers:
            s = s.set(s.cast(pl.Float64).is_in(numbers), None)
        out.append(s)
    return pl.DataFrame(out)


@node("source.json", "Source")
def read_json(path: str) -> object:
    """Read a JSON file into a Python value (dict, list, etc.). Wire into any dict/kwargs port."""
    return json.loads(Path(_require(path)).read_text())


def _natural(name: str) -> list:
    return [int(t) if t.isdigit() else t.lower() for t in re.split(r"(\d+)", name)]  # run2 before run10


@node("source.folder", "Source")
def read_folder(
    folder: str,
    *,
    pattern: str = "*.csv",
    file_column: str = "file",
    columns_differ: Literal["error", "fill with missing"] = "error",
    separator: str = "",
    skip_rows: int = 0,
    null_values: str = "",
    decimal_comma: bool = False,
    encoding: Literal["utf8", "utf8-lossy", "cp1252", "latin-1", "utf-16"] = "utf8",
) -> pl.LazyFrame:
    """Stack every CSV / text file in a folder into one table (loaded into memory).

    Parameters
    ----------
    folder
        The folder holding the files.
    pattern
        Which files, e.g. *.csv, *.txt or run_*.csv. **/*.csv includes subfolders.
    file_column
        Name of an added column saying which file each row came from. Blank: no such column.
    columns_differ
        What to do when the files do not all have the same columns.
    separator
        Column separator. Blank: tab for .tsv files, comma otherwise.
    skip_rows
        Lines to ignore above the header, in every file.
    null_values
        Comma-separated values that mean "missing", e.g. NA, -, -999.
    decimal_comma
        Read 3,14 as a number. Such files usually need separator ";".
    encoding
        Change it if a file fails with "invalid utf-8".
    """
    root = Path(folder)
    if not root.is_dir():
        raise FileNotFoundError(f"no such folder: {folder}")
    files = sorted(
        (f for f in root.glob(pattern or "*.csv") if f.is_file() and not f.name.startswith(".")),
        key=lambda f: _natural(f.relative_to(root).as_posix()),
    )
    if not files:
        raise FileNotFoundError(f"Read folder: no files matching {pattern!r} in {folder}")
    tables, first = [], None
    for f in files:
        name = f.relative_to(root).as_posix()
        try:  # one file at a time, so an error can name the file
            df = read_csv(
                str(f), separator=separator, skip_rows=skip_rows, null_values=null_values,
                decimal_comma=decimal_comma, encoding=encoding, type_rows=0,
            ).collect()
        except Exception as e:  # noqa: BLE001
            raise ValueError(f"Read folder: {name}: {str(e).splitlines()[0]}") from None
        columns = set(df.columns)
        first = first or (name, columns)
        if columns != first[1] and columns_differ == "error":
            raise ValueError(
                f"Read folder: {name} has different columns than {first[0]} (extra: {sorted(columns - first[1])}, "
                f"missing: {sorted(first[1] - columns)}). Set columns_differ to 'fill with missing' to stack anyway."
            )
        # a column that is empty in this file must not turn the other files' numbers into text
        df = df.with_columns(pl.col(c).cast(pl.Null) for c in df.columns if df[c].null_count() == df.height)
        if file_column:
            if file_column in columns:
                raise ValueError(f"Read folder: {name} already has a column {file_column!r}; choose another file_column")
            df = df.select(pl.lit(name).alias(file_column), pl.all())
        tables.append(df)
    return pl.concat(tables, how="diagonal_relaxed").lazy()


_BY_EXT = {
    ".csv": read_csv,
    ".tsv": read_csv,
    ".parquet": read_parquet,
    ".pq": read_parquet,
    ".json": read_ndjson,
    ".ndjson": read_ndjson,
    ".arrow": read_ipc,
    ".ipc": read_ipc,
    ".feather": read_ipc,
    ".xlsx": read_excel,
    ".xls": read_excel,
    ".ods": read_excel,
}


@node("source.auto", "Source")
def read_auto(path: str) -> pl.LazyFrame:
    """Pick the reader by file extension."""
    ext = Path(path).suffix.lower()
    reader = _BY_EXT.get(ext)
    if reader is None:
        raise ValueError(f"unknown extension {ext!r}; known: {sorted(_BY_EXT)}")
    return reader(path)
