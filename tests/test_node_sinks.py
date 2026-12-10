"""Behavioral tests for the sink.* builtin nodes."""

import polars as pl
from helpers import covers, preview_of

from nota.core import Graph


@covers("sink.preview")
def test_preview():
    g = Graph().add("src", "test.source").add("pv", "sink.preview")
    g.connect("src", "pv", "frame")
    out = preview_of(g)
    assert out["type"] == "frame"
    assert out["columns"] == ["g", "v"]
    assert out["rows"] == [["a", 1], ["b", 2], ["a", 3]]


@covers("sink.write_csv")
def test_write_csv(tmp_path):
    path = str(tmp_path / "out.csv")
    g = Graph().add("src", "test.source").add("wr", "sink.write_csv", {"path": path})
    g.connect("src", "wr", "frame")
    assert preview_of(g, "wr") == path
    assert pl.read_csv(path).rows() == [("a", 1), ("b", 2), ("a", 3)]


def test_write_csv_decimal_comma_switches_separator(tmp_path):
    from nota.nodes.sinks import write_csv
    path = str(tmp_path / "out.csv")
    write_csv(pl.LazyFrame({"k": ["a"], "v": [1.5]}), path=path, decimal_comma=True)
    assert open(path).read().splitlines() == ["k;v", "a;1,5"]


@covers("sink.write_parquet")
def test_write_parquet(tmp_path):
    path = str(tmp_path / "out.parquet")
    g = Graph().add("src", "test.source").add("wr", "sink.write_parquet", {"path": path})
    g.connect("src", "wr", "frame")
    assert preview_of(g, "wr") == path
    assert pl.read_parquet(path).rows() == [("a", 1), ("b", 2), ("a", 3)]


@covers("sink.write_excel")
def test_write_excel(tmp_path):
    path = str(tmp_path / "out.xlsx")
    g = Graph().add("src", "test.source").add("wr", "sink.write_excel", {"path": path, "sheet_name": "T"})
    g.connect("src", "wr", "frame")
    assert preview_of(g, "wr") == path
    assert pl.read_excel(path, sheet_name="T").rows() == [("a", 1), ("b", 2), ("a", 3)]


def test_write_excel_plain_numbers_drops_polars_styling(tmp_path):
    import zipfile
    from nota.nodes.sinks import write_excel

    def styles(plain):
        path = tmp_path / f"{plain}.xlsx"
        write_excel(pl.LazyFrame({"v": [-1.5, 2.25]}), path=str(path), plain_numbers=plain)
        assert pl.read_excel(path)["v"].to_list() == [-1.5, 2.25]   # values unchanged either way
        return zipfile.ZipFile(path).read("xl/styles.xml").decode()

    assert "[Red]" in styles(False) and "[Red]" not in styles(True)


@covers("sink.write_ndjson")
def test_write_ndjson(tmp_path):
    path = str(tmp_path / "out.ndjson")
    g = Graph().add("src", "test.source").add("wr", "sink.write_ndjson", {"path": path})
    g.connect("src", "wr", "frame")
    assert preview_of(g, "wr") == path
    assert pl.read_ndjson(path).rows() == [("a", 1), ("b", 2), ("a", 3)]


@covers("sink.write_ods")
def test_write_ods(tmp_path):
    path = str(tmp_path / "out.ods")
    g = Graph().add("src", "test.source").add("wr", "sink.write_ods", {"path": path, "sheet_name": "T"})
    g.connect("src", "wr", "frame")
    assert preview_of(g, "wr") == path
    assert pl.read_ods(path, sheet_name="T").rows() == [("a", 1), ("b", 2), ("a", 3)]
