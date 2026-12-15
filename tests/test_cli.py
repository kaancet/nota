"""CLI runner: .nota (frontend format) -> convert -> run -> per-node summary + exit code."""

import json

import pytest

from nota.cli import main, nota_to_graph_doc


def _write(path, nodes, edges):
    path.write_text(json.dumps({"version": 1, "nodes": nodes, "edges": edges}), encoding="utf-8")


def test_nota_to_graph_doc_builds_inputs():
    doc = {"nodes": [{"id": "a", "kind": "k"}, {"id": "b", "kind": "j"}],
           "edges": [{"sourceId": "a", "sourceOut": "out", "targetId": "b", "targetIn": "frame"}]}
    g = nota_to_graph_doc(doc)
    assert g["nodes"][1]["inputs"] == {"frame": [["a", "out"]]}


def test_nota_to_graph_doc_passthrough():
    doc = {"nodes": [{"id": "a", "kind": "k", "inputs": {}}]}   # already a graph doc
    assert nota_to_graph_doc(doc) is doc


def test_cli_run_json(tmp_path, capsys):
    p = tmp_path / "g.nota"
    _write(p, [{"id": "src", "kind": "source.sample", "params": {}},
               {"id": "pv", "kind": "sink.preview", "params": {}}],
           [{"sourceId": "src", "sourceOut": "out", "targetId": "pv", "targetIn": "frame"}])
    rc = main(["run", str(p), "--json"])
    out = json.loads(capsys.readouterr().out)
    assert out["pv"]["rows"] and rc == 0


def test_cli_run_bad_source_exits_1(tmp_path, capsys):
    p = tmp_path / "bad.nota"
    _write(p, [{"id": "src", "kind": "source.csv", "params": {"path": "/nonexistent_cli.csv"}},
               {"id": "pv", "kind": "sink.preview", "params": {}}],
           [{"sourceId": "src", "sourceOut": "out", "targetId": "pv", "targetIn": "frame"}])
    assert main(["run", str(p)]) == 1


# --- re-run on new data: --set / --input / batch ---

def _pipeline(tmp_path, source_kind="source.auto", out=True):
    """source (app-style id) -> filter x > 1 -> optional Write CSV; returns the .nota path."""
    (tmp_path / "jan.csv").write_text("x\n1\n2\n", encoding="utf-8")
    (tmp_path / "feb.csv").write_text("x\n3\n4\n5\n", encoding="utf-8")
    nodes = [{"id": "n1•", "kind": source_kind, "params": {"path": str(tmp_path / "jan.csv")}},
             {"id": "n2", "kind": "simple.filter_expression", "params": {"condition": "x > 1"}}]
    edges = [{"sourceId": "n1•", "targetId": "n2", "targetIn": "frame"}]
    if out:
        nodes.append({"id": "n3", "kind": "sink.write_csv", "params": {"path": str(tmp_path / "out.csv")}})
        edges.append({"sourceId": "n2", "targetId": "n3", "targetIn": "frame"})
    p = tmp_path / "g.nota"
    _write(p, nodes, edges)
    return p


def _rows(path):
    return path.read_text(encoding="utf-8").split()[1:]


def test_set_overrides_params_without_editing_the_file(tmp_path):
    p = _pipeline(tmp_path)
    before = p.read_text(encoding="utf-8")
    assert main(["run", str(p), "--set", "n2.condition=x > 0", "--set", f"n1.path={tmp_path / 'feb.csv'}"]) == 0
    assert _rows(tmp_path / "out.csv") == ["3", "4", "5"] and p.read_text(encoding="utf-8") == before


def test_input_replaces_the_only_source(tmp_path):
    p = _pipeline(tmp_path)
    assert main(["run", str(p), "--input", str(tmp_path / "feb.csv")]) == 0
    assert _rows(tmp_path / "out.csv") == ["3", "4", "5"]   # one file: output name unchanged


def test_batch_names_outputs_per_input_and_continues_after_a_failure(tmp_path, capsys):
    p = _pipeline(tmp_path)
    (tmp_path / "bad.csv").write_text("y\n1\n", encoding="utf-8")   # no column x
    files = [str(tmp_path / n) for n in ("bad.csv", "jan.csv", "feb.csv")]
    assert main(["run", str(p), "--input", *files]) == 1
    assert _rows(tmp_path / "out_jan.csv") == ["2"] and _rows(tmp_path / "out_feb.csv") == ["3", "4", "5"]
    assert not (tmp_path / "out.csv").exists()
    assert "2 of 3 files ran without errors" in capsys.readouterr().out


def test_batch_expands_globs_and_keys_json_by_file(tmp_path, capsys):
    p = _pipeline(tmp_path, out=False)
    assert main(["run", str(p), "--json", "--input", str(tmp_path / "*.csv")]) == 0
    assert list(json.loads(capsys.readouterr().out)) == [str(tmp_path / "feb.csv"), str(tmp_path / "jan.csv")]


@pytest.mark.parametrize("extra, message", [
    (["--set", "n9.path=a.csv"], "no node 'n9'"),
    (["--set", "n2.conditon=x > 0"], "no parameter 'conditon'"),
    (["--set", "n2=1"], "node.param=value"),
    (["--set", "n1.path=a.csv", "--input", "{feb}"], "both change"),
    (["--input", "{pdf}"], "can't read"),
    (["--input", "{feb}", "{other_feb}"], "different file names"),
    (["--input", "{out}"], "overwrite the input"),
    (["--input", "{tmp}/nothing*.csv"], "no files match"),
])
def test_bad_overrides_stop_before_anything_runs(tmp_path, capsys, extra, message):
    p = _pipeline(tmp_path)
    names = {"feb": tmp_path / "feb.csv", "other_feb": tmp_path / "sub" / "feb.csv", "pdf": tmp_path / "a.pdf",
             "out": tmp_path / "out.csv", "tmp": tmp_path}
    with pytest.raises(SystemExit) as e:
        main(["run", str(p), *[a.format(**names) for a in extra]])
    assert e.value.code == 2 and message in capsys.readouterr().err
    assert not (tmp_path / "out.csv").exists()


def test_input_needs_exactly_one_source(tmp_path, capsys):
    p = tmp_path / "two.nota"
    _write(p, [{"id": i, "kind": "source.csv", "params": {"path": "a.csv"}} for i in ("n1", "n2")], [])
    with pytest.raises(SystemExit):
        main(["run", str(p), "--input", "b.csv"])
    assert "found 2" in capsys.readouterr().err


def test_set_converts_to_the_param_type(tmp_path):
    from nota.cli import _apply_set
    from nota.core import REGISTRY
    doc = {"nodes": [{"id": "n1", "kind": "source.csv", "params": {}}]}
    _apply_set(doc, "n1.has_header=False", REGISTRY)
    assert doc["nodes"][0]["params"]["has_header"] is False
    with pytest.raises(ValueError, match="needs a bool"):
        _apply_set(doc, "n1.has_header=nope", REGISTRY)


def test_cli_runs_a_file_with_embedded_groups(capsys, monkeypatch, tmp_path):
    # M7: a .nota carries its groups, so it runs with an empty library (conftest: NOTA_USER_NODES is a temp dir)
    from pathlib import Path

    from nota.core import REGISTRY

    REGISTRY.pop("composite.clean_top", None)
    monkeypatch.setenv("NOTA_USER_NODES", str(tmp_path))
    monkeypatch.chdir(Path(__file__).parents[1])   # the example's data path is relative to the repo root
    rc = main(["run", "examples/advanced/group_clean_top.nota", "--set", "grp.k=2", "--json"])
    out = json.loads(capsys.readouterr().out)
    assert rc == 0 and len(out["pv_top"]["rows"]) == 2 and len(out["pv_clean"]["rows"]) > 2
    REGISTRY.pop("composite.clean_top", None)
