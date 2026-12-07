"""Behavioral tests for the source.* builtin nodes."""

import json

import polars as pl
import pytest
from helpers import covers, preview_of

from nota.core import Graph, run

DF = pl.DataFrame({"g": ["a", "b"], "v": [1, 2]})
ROWS = [["a", 1], ["b", 2]]


def _scan(kind: str, path: str, **params) -> list:
    g = Graph().add("src", kind, {"path": path, **params}).add("pv", "sink.preview")
    g.connect("src", "pv", "frame")
    return preview_of(g)["rows"]


@covers("source.csv")
def test_csv(tmp_path):
    f = tmp_path / "x.csv"
    DF.write_csv(f)
    assert _scan("source.csv", str(f)) == ROWS


@covers("source.parquet")
def test_parquet(tmp_path):
    f = tmp_path / "x.parquet"
    DF.write_parquet(f)
    assert _scan("source.parquet", str(f)) == ROWS


@covers("source.ndjson")
def test_ndjson(tmp_path):
    f = tmp_path / "x.ndjson"
    DF.write_ndjson(f)
    assert _scan("source.ndjson", str(f)) == ROWS


@covers("source.ipc")
def test_ipc(tmp_path):
    f = tmp_path / "x.arrow"
    DF.write_ipc(f)
    assert _scan("source.ipc", str(f)) == ROWS


@covers("source.auto")
def test_auto_dispatch(tmp_path):
    f = tmp_path / "x.parquet"
    DF.write_parquet(f)
    assert _scan("source.auto", str(f)) == ROWS
    t = tmp_path / "x.tsv"
    DF.write_csv(t, separator="\t")
    assert _scan("source.auto", str(t)) == ROWS  # tsv -> tab separator


@covers("source.excel")
def test_excel(tmp_path):
    pytest.importorskip("fastexcel")
    pytest.importorskip("xlsxwriter")
    f = tmp_path / "x.xlsx"
    DF.write_excel(f)
    assert _scan("source.excel", str(f)) == ROWS


@covers("source.sample")
def test_sample():
    g = Graph().add("src", "source.sample").add("pv", "sink.preview")
    g.connect("src", "pv", "frame")
    out = preview_of(g)
    assert out["columns"] == ["id", "name", "score"]
    assert out["shape"][0] == 5


@covers("source.json")
def test_json(tmp_path):
    f = tmp_path / "x.json"
    f.write_text(json.dumps({"a": 1, "b": [2, 3]}))
    g = Graph().add("src", "source.json", {"path": str(f)})
    assert run(g)["src"] == {"a": 1, "b": [2, 3]}
    # top-level array comes back as a list, unchanged
    f2 = tmp_path / "arr.json"
    f2.write_text(json.dumps([1, 2, 3]))
    g2 = Graph().add("src", "source.json", {"path": str(f2)})
    assert run(g2)["src"] == [1, 2, 3]


def test_missing_file_raises_early(tmp_path):
    with pytest.raises(FileNotFoundError):
        _scan("source.csv", str(tmp_path / "nope.csv"))


def _csv(tmp_path, text: str, name: str = "m.csv", encoding: str = "utf-8", **params) -> list:
    f = tmp_path / name
    f.write_text(text, encoding=encoding)
    return _scan("source.csv", str(f), **params)


@covers("source.csv")
@pytest.mark.parametrize("text, params, rows", [
    ("Device: X\n\ng,v\na,1\n", {"skip_rows": 2}, [["a", 1]]),
    ("g,v\na,NA\nb,-999\n", {"null_values": "NA, -999"}, [["a", None], ["b", None]]),
    ("g;v\na;1,5\n", {"separator": ";", "decimal_comma": True}, [["a", 1.5]]),
    ("g\tv\na\t1\n", {"separator": "\\t"}, [["a", 1]]),
    ("v\n" + "1\n" * 101 + "x\n", {"type_rows": 0}, None),
    ("g,v\na,1\n", {"skip_rows": None, "type_rows": None}, [["a", 1]]),  # cleared number fields
])
def test_csv_messy(tmp_path, text, params, rows):
    got = _csv(tmp_path, text, **params)
    assert got == rows if rows is not None else got[0] == ["1"]


@pytest.mark.parametrize("encoding", ["cp1252", "latin-1", "utf-16"])
def test_csv_encoding(tmp_path, encoding):
    f = tmp_path / "e.csv"
    f.write_text("g,v\nJos\u00e9,1\n", encoding=encoding)
    assert _scan("source.csv", str(f), encoding=encoding) == [["Jos\u00e9", 1]]


def test_csv_dates_and_blank_separator_on_tsv(tmp_path):
    f = tmp_path / "d.tsv"
    f.write_text("d\tv\n2026-01-31\t1\n")
    g = Graph().add("src", "source.csv", {"path": str(f), "try_parse_dates": True})
    assert run(g)["src"].collect_schema().dtypes() == [pl.Date, pl.Int64]


def _xlsx(tmp_path, rows: list) -> str:
    xlsxwriter = pytest.importorskip("xlsxwriter")
    pytest.importorskip("fastexcel")
    f = tmp_path / "m.xlsx"
    with xlsxwriter.Workbook(f) as wb:
        ws = wb.add_worksheet()
        for i, row in enumerate(rows):
            ws.write_row(i, 0, row)
    return str(f)


@covers("source.excel")
def test_excel_messy(tmp_path):
    path = _xlsx(tmp_path, [["Lab export"], [], ["g", "v", "w"], ["a", 1, 5], ["b", "-", -999], ["c", None, None]])
    got = _scan("source.excel", path, skip_rows=2, null_values="-, -999")  # empty cells stay empty
    assert got == [["a", 1, 5], ["b", None, None], ["c", None, None]]


def _folder(tmp_path, **files) -> str:
    for name, text in files.items():
        (tmp_path / f"{name}.csv").write_text(text)
    return str(tmp_path)


def _read_folder(folder: str, **params) -> dict:
    g = Graph().add("src", "source.folder", {"folder": folder, **params}).add("pv", "sink.preview")
    g.connect("src", "pv", "frame")
    return preview_of(g)


@covers("source.folder")
def test_folder_stacks_files_in_natural_order(tmp_path):
    out = _read_folder(_folder(tmp_path, run10="v\n3\n", run2="v\n1.5\n", run1="v\n1\n"))
    assert out["columns"] == ["file", "v"]
    assert out["rows"] == [["run1.csv", 1.0], ["run2.csv", 1.5], ["run10.csv", 3.0]]


def test_folder_differing_columns(tmp_path):
    folder = _folder(tmp_path, a="x,y\n1,2\n", b="x,z\n3,4\n")
    with pytest.raises(ValueError, match="b.csv has different columns"):
        _read_folder(folder)
    out = _read_folder(folder, columns_differ="fill with missing", file_column="")
    assert out["columns"] == ["x", "y", "z"] and out["rows"] == [[1, 2, None], [3, None, 4]]


def test_folder_column_empty_in_one_file_stays_numeric(tmp_path):
    out = _read_folder(_folder(tmp_path, a="x,y\n1,\n", b="x,y\n2,5\n"), file_column="")
    assert out["rows"] == [[1, None], [2, 5]]


def test_folder_options_pattern_and_errors(tmp_path):
    (tmp_path / "sub").mkdir()
    (tmp_path / "sub" / "run[1].txt").write_text("junk\nv;w\n1,5;NA\n")  # brackets are not a pattern
    params = {"pattern": "**/*.txt", "separator": ";", "skip_rows": 1, "decimal_comma": True, "null_values": "NA"}
    assert _read_folder(str(tmp_path), **params)["rows"] == [["sub/run[1].txt", 1.5, None]]
    with pytest.raises(FileNotFoundError, match="no files matching"):
        _read_folder(str(tmp_path))
    (tmp_path / "bad.csv").write_text("")
    with pytest.raises(ValueError, match="bad.csv"):
        _read_folder(str(tmp_path))
