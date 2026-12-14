"""Source data cache (nota/nodes/sources.py `_cached`, _misc/DATA-CACHE-PLAN.md step A)."""

import json

import polars as pl
import pytest
from polars.testing import assert_frame_equal

from nota.nodes import sources

DF = pl.DataFrame({"g": ["a", "b", "c"], "v": [1, 2, 3]})


@pytest.fixture(autouse=True)
def fresh_cache(tmp_path, monkeypatch):
    monkeypatch.setenv("NOTA_SETTINGS", str(tmp_path / "settings.json"))  # no file: cache on, 6 GB
    monkeypatch.setattr(sources, "ENABLED", True)  # a test of `nota run` elsewhere switches it off
    sources._CACHE.clear()
    sources._TOO_BIG.clear()
    yield
    sources._CACHE.clear()
    sources._TOO_BIG.clear()


def count_calls(monkeypatch, name: str) -> list:
    calls, real = [], getattr(pl, name)
    monkeypatch.setattr(pl, name, lambda *a, **k: calls.append(a[0]) or real(*a, **k))
    return calls


def csv(tmp_path, name="x.csv", df=DF):
    f = tmp_path / name
    df.write_csv(f)
    return str(f)


def test_second_read_comes_from_memory(tmp_path, monkeypatch):
    calls = count_calls(monkeypatch, "scan_csv")
    f = csv(tmp_path)
    first = sources.read_csv(f).collect()
    second = sources.read_csv(f).collect()
    assert len(calls) == 1
    assert_frame_equal(first, second)


def test_other_params_are_another_entry(tmp_path, monkeypatch):
    calls = count_calls(monkeypatch, "scan_csv")
    f = csv(tmp_path)
    sources.read_csv(f)
    sources.read_csv(f, type_rows=0)
    assert len(calls) == 2 and len(sources._CACHE) == 2


def test_changed_file_is_read_again_and_old_version_dropped(tmp_path, monkeypatch):
    calls = count_calls(monkeypatch, "scan_csv")
    f = csv(tmp_path)
    sources.read_csv(f)
    csv(tmp_path, df=pl.DataFrame({"g": ["z"], "v": [9]}))  # other size, so other key whatever the mtime clock
    assert sources.read_csv(f).collect().rows() == [("z", 9)]
    assert len(calls) == 2 and len(sources._CACHE) == 1


def test_switched_off_reads_disk_and_frees_memory(tmp_path, monkeypatch):
    calls = count_calls(monkeypatch, "scan_csv")
    f = csv(tmp_path)
    sources.read_csv(f)
    assert len(sources._CACHE) == 1
    (tmp_path / "settings.json").write_text(json.dumps({"data_cache": False}))
    sources.read_csv(f)
    sources.read_csv(f)
    assert len(calls) == 3 and not sources._CACHE


def test_over_budget_not_kept_until_the_limit_is_raised(tmp_path, monkeypatch):
    calls = count_calls(monkeypatch, "scan_csv")
    f = csv(tmp_path)
    monkeypatch.setattr(sources, "_budget", lambda: 1)
    assert sources.read_csv(f).collect().rows() == DF.rows()
    assert sources.read_csv(f).collect().rows() == DF.rows()  # remembered as too big: plain scan, no full read
    assert not sources._CACHE and len(sources._TOO_BIG) == 1 and len(calls) == 2
    monkeypatch.setattr(sources, "_budget", lambda: 2**30)
    sources.read_csv(f)
    assert len(sources._CACHE) == 1


def test_least_recently_used_goes_first(tmp_path, monkeypatch):
    monkeypatch.setattr(sources, "_budget", lambda: int(DF.estimated_size() * 1.5))  # room for one table
    a, b = csv(tmp_path, "a.csv"), csv(tmp_path, "b.csv")
    sources.read_csv(a)
    sources.read_csv(b)
    assert [k[1].endswith("b.csv") for k in sources._CACHE] == [True]


def test_lowered_limit_applies_at_next_read(tmp_path, monkeypatch):
    a, b = csv(tmp_path, "a.csv"), csv(tmp_path, "b.csv")
    sources.read_csv(a)
    sources.read_csv(b)
    monkeypatch.setattr(sources, "_budget", lambda: 0)
    sources.read_csv(b)
    assert not sources._CACHE


def test_folder_rereads_only_changed_and_new_files(tmp_path, monkeypatch):
    calls = count_calls(monkeypatch, "scan_csv")
    d = tmp_path / "runs"
    d.mkdir()
    csv(d, "r1.csv")
    csv(d, "r2.csv")
    assert sources.read_folder(str(d)).collect().height == 6
    csv(d, "r2.csv", df=pl.DataFrame({"g": ["z"], "v": [9]}))
    csv(d, "r3.csv")
    assert sources.read_folder(str(d)).collect().height == 7
    assert len(calls) == 4  # r1, r2 first; then only the new r2 and r3


def test_parquet_size_comes_from_metadata(tmp_path):
    pq = pytest.importorskip("pyarrow.parquet")
    f = tmp_path / "x.parquet"
    DF.write_parquet(f)
    md = pq.ParquetFile(f).metadata
    raw = sum(md.row_group(i).column(j).total_uncompressed_size
              for i in range(md.num_row_groups) for j in range(md.num_columns))
    assert sources._parquet_size(str(f)) == int(raw * 1.15)
    sources.read_parquet(str(f))
    assert next(iter(sources._CACHE.values()))[1] == int(raw * 1.15)


def write_each(tmp_path):
    files = {"csv": csv(tmp_path)}
    DF.write_parquet(tmp_path / "x.parquet")
    DF.write_ipc(tmp_path / "x.arrow")
    DF.write_ndjson(tmp_path / "x.ndjson")
    (tmp_path / "x.json").write_text(json.dumps(DF.to_dicts()))  # a JSON array goes through read_json
    (tmp_path / "x_cp.csv").write_bytes("g,v\né,1\n".encode("cp1252"))
    return [
        (sources.read_csv, files["csv"], {}),
        (sources.read_csv, str(tmp_path / "x_cp.csv"), {"encoding": "cp1252"}),
        (sources.read_parquet, str(tmp_path / "x.parquet"), {}),
        (sources.read_ipc, str(tmp_path / "x.arrow"), {}),
        (sources.read_ndjson, str(tmp_path / "x.ndjson"), {}),
        (sources.read_ndjson, str(tmp_path / "x.json"), {}),
        (sources.read_auto, files["csv"], {}),
    ]


def test_same_results_with_and_without_cache(tmp_path, monkeypatch):
    cases = write_each(tmp_path)
    monkeypatch.setattr(sources, "ENABLED", False)
    plains = [reader(path, **kw).collect() for reader, path, kw in cases]
    monkeypatch.setattr(sources, "ENABLED", True)
    for (reader, path, kw), plain in zip(cases, plains):
        assert_frame_equal(reader(path, **kw).collect(), plain)  # miss: read whole
        assert_frame_equal(reader(path, **kw).collect(), plain)  # hit: from memory
    assert len(sources._CACHE) == 6  # read_auto shares read_csv's entry


def test_excel_same_results(tmp_path, monkeypatch):
    pytest.importorskip("fastexcel")
    f = tmp_path / "x.xlsx"
    pl.DataFrame({"g": ["a", "-"], "v": [1, -999]}).write_excel(f)
    monkeypatch.setattr(sources, "ENABLED", False)
    plain = sources.read_excel(str(f), null_values="-,-999").collect()
    monkeypatch.setattr(sources, "ENABLED", True)
    for _ in range(2):
        assert_frame_equal(sources.read_excel(str(f), null_values="-,-999").collect(), plain)
    assert len(sources._CACHE) == 1


def test_missing_file_error_unchanged(tmp_path):
    with pytest.raises(FileNotFoundError, match="no such file"):
        sources.read_csv(str(tmp_path / "nope.csv"))


def test_globs_and_folders_are_not_cached(tmp_path):
    csv(tmp_path, "a.csv")
    csv(tmp_path, "b.csv")
    assert sources.read_csv(str(tmp_path / "*.csv")).collect().height == 6
    assert not sources._CACHE


def test_nota_run_never_caches(tmp_path):
    from nota.cli import main

    f = csv(tmp_path)
    doc = {"nodes": [{"id": "n1", "kind": "source.csv", "params": {"path": f}},
                     {"id": "n2", "kind": "sink.preview", "params": {}}],
           "edges": [{"sourceId": "n1", "sourceOut": "out", "targetId": "n2", "targetIn": "frame"}]}
    p = tmp_path / "g.nota"
    p.write_text(json.dumps(doc))
    assert main(["run", str(p)]) == 0
    assert not sources._CACHE and sources.ENABLED is False


def test_column_lists_use_but_never_fill_the_cache(tmp_path, monkeypatch):
    from nota.server import handle

    calls = count_calls(monkeypatch, "scan_csv")
    f = csv(tmp_path)
    g = {"nodes": [{"id": "s", "kind": "source.csv", "params": {"path": f}, "inputs": {}},
                   {"id": "k", "kind": "simple.keep_columns", "params": {}, "inputs": {"frame": [["s", "out"]]}}]}
    ask = lambda method: handle({"id": 1, "method": method, "params": {"graph": g, "node_id": "k"}})["result"]
    assert ask("columns") == ["g", "v"] and ask("schema") and not sources._CACHE   # miss: header only
    handle({"id": 1, "method": "run_graph", "params": {"graph": g}})
    n = len(calls)
    assert ask("columns") == ["g", "v"] and len(calls) == n and sources.PEEK is False  # hit: from memory


@pytest.mark.parametrize("ram_gb, hi, default", [(16, 13056, 6144), (4, 3072, 3072), (None, 8192, 6144)])
def test_limit_capped_at_80_percent_of_ram(tmp_path, monkeypatch, ram_gb, hi, default):
    monkeypatch.setattr(sources, "_ram_bytes", lambda: ram_gb and ram_gb * 2**30)
    assert sources.max_cache_mb() == hi
    assert sources._budget() == default * 2**20                       # no settings file
    (tmp_path / "settings.json").write_text(json.dumps({"data_cache_mb": 99_999}))
    assert sources._budget() == hi * 2**20                            # saved over the cap -> the cap


def test_ram_is_known_here():
    assert sources._ram_bytes() > 2**30
