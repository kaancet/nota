"""Sink nodes -- the terminals where a lazy pipeline finally runs.

preview is the most-used node in the tool: it materializes just enough to fill the
frontend grid. write_* stream to disk without a full in-memory collect.
"""

import polars as pl

from nota.core.preview import preview as _preview, preview_rows
from nota.core.registry import node


@node("sink.preview", "Sink")
def preview_sink(frame: object, *, n: int = 0) -> dict:
    """Preview any value in the output panel: a table for a frame/series, or the value/expr otherwise.

    n: rows to show; 0 = Settings > General > Preview rows.
    """
    if type(frame).__name__ == "DataArray":
        return frame  # an array passes through: the server previews it and keeps it for re-slicing the view
    return _preview(frame, n or preview_rows())


@node("sink.write_csv", "Sink")
def write_csv(frame: pl.LazyFrame, *, path: str, separator: str = ",", decimal_comma: bool = False) -> str:
    """Stream a frame to a CSV file. Returns the written path.

    decimal_comma: write 1,5 instead of 1.5 (e.g. for a German/French Excel); a "," separator then becomes ";".
    """
    if decimal_comma and separator == ",":
        separator = ";"
    frame.sink_csv(path, separator=separator, decimal_comma=decimal_comma)
    return path


@node("sink.write_parquet", "Sink")
def write_parquet(frame: pl.LazyFrame, *, path: str) -> str:
    """Stream a frame to a Parquet file. Returns the written path."""
    frame.sink_parquet(path)
    return path


@node("sink.write_excel", "Sink")
def write_excel(frame: pl.LazyFrame, *, path: str, sheet_name: str = "Sheet1", plain_numbers: bool = False) -> str:
    """Write the table to an .xlsx file (one sheet). Collects the table in memory.

    plain_numbers: Excel's General format instead of polars' styling (red negatives, 3 decimals,
    thousands separators). Display only either way: cells keep their full values.
    """
    numeric = (pl.Float32, pl.Float64, pl.Int8, pl.Int16, pl.Int32, pl.Int64,
               pl.UInt8, pl.UInt16, pl.UInt32, pl.UInt64)
    plain = {numeric: "General"} if plain_numbers else None
    frame.collect().write_excel(path, worksheet=sheet_name, dtype_formats=plain)
    return path


@node("sink.write_ods", "Sink")
def write_ods(frame: pl.LazyFrame, *, path: str, sheet_name: str = "Sheet1") -> str:
    """Write the table to an OpenDocument spreadsheet (.ods). Collects the table in memory."""
    frame.collect().to_pandas().to_excel(path, engine="odf", sheet_name=sheet_name, index=False)
    return path


@node("sink.write_ndjson", "Sink")
def write_ndjson(frame: pl.LazyFrame, *, path: str) -> str:
    """Stream a frame to a newline-delimited JSON file (one object per row)."""
    frame.sink_ndjson(path)
    return path
