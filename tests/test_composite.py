"""Groups (composite nodes, protocol 2.0): a sub-graph with Group Input / Group Output registered as one node."""

import json

import pytest

import helpers  # noqa: F401  -- test.source
import nota.nodes  # noqa: F401  -- source.sample / sink.preview / LazyFrame.head
from nota.core import LIBRARY, REGISTRY, Graph, group_info, load_user_nodes, manifest, register_groups, run
from nota.server import handle


def _defn(kind="composite.top", **over):
    """df -> head(k) -> `top`; df -> drop_missing -> `clean` (.nota form: nodes + edges)."""
    d = {
        "name": "Top", "kind": kind, "doc": "first rows",
        "interface": {"inputs": [{"name": "df"}, {"name": "k", "default": 3, "doc": "rows"}],
                      "outputs": [{"name": "top"}, {"name": "clean"}]},
        "nodes": [
            {"id": "gi", "kind": "io.group_input", "params": {}},
            {"id": "h", "kind": "LazyFrame.head", "params": {"n": 5}},
            {"id": "dm", "kind": "simple.drop_missing", "params": {}},
            {"id": "go", "kind": "io.group_output", "params": {}},
        ],
        "edges": [
            {"sourceId": "gi", "sourceOut": "df", "targetId": "h", "targetIn": "self"},
            {"sourceId": "gi", "sourceOut": "k", "targetId": "h", "targetIn": "n"},
            {"sourceId": "gi", "sourceOut": "df", "targetId": "dm", "targetIn": "frame"},
            {"sourceId": "h", "sourceOut": "out", "targetId": "go", "targetIn": "top"},
            {"sourceId": "dm", "sourceOut": "out", "targetId": "go", "targetIn": "clean"},
        ],
    }
    return {**d, **over}


def _outer(kind="composite.top", params=None, out="top"):
    g = Graph().add("src", "source.sample").add("c", kind, params or {}).add("pv", "sink.preview")
    return g.connect("src", "c", "df").connect("c", "pv", "frame", out=out)


@pytest.fixture(autouse=True)
def _drop_groups():
    yield
    for k in [k for k in REGISTRY if k.startswith("composite.")]:
        del REGISTRY[k]
    LIBRARY.clear()


def test_instance_schema():
    e = group_info(_defn())
    assert e["kind"] == "composite.top" and e["category"] == "User generated" and e["label"] == "Top"
    assert [(p["name"], p["type"]) for p in e["inputs"]] == [("df", "frame")]          # frame port -> port
    (k,) = e["params"]                                                                 # param target -> param
    assert (k["name"], k["type"], k["default"], k["doc"]) == ("k", "int", 3, "rows")
    assert [(p["name"], p["type"]) for p in e["outputs"]] == [("top", "frame"), ("clean", "frame")]
    assert {m["kind"]: m for m in manifest("common")}["composite.top"]["category"] == "User generated"


def test_two_outputs_and_param_default_or_override():
    group_info(_defn())
    assert run(_outer())["pv"]["shape"][0] == 3                       # interface default
    assert run(_outer(params={"k": 2}))["pv"]["shape"][0] == 2        # instance param
    assert run(_outer(out="clean"))["pv"]["shape"][0] == 5            # second output (sample: 5 rows)


def test_param_input_takes_a_wire():
    group_info(_defn())
    g = _outer().add("k", "value.int", {"value": 1}).connect("k", "c", "k")
    assert run(g)["pv"]["shape"][0] == 1


def test_param_input_copies_the_inner_param_spec():
    # R5: an input wired to a dropdown param shows that dropdown on the instance; default = inner node's value
    d = _defn()
    d["interface"]["inputs"].append({"name": "op"})
    d["nodes"].append({"id": "f", "kind": "simple.filter", "params": {"column": "x", "operator": ">=", "value": "0"}})
    d["edges"] += [{"sourceId": "gi", "sourceOut": "op", "targetId": "f", "targetIn": "operator"},
                   {"sourceId": "gi", "sourceOut": "df", "targetId": "f", "targetIn": "frame"}]
    e = group_info(d)
    assert [p["name"] for p in e["inputs"]] == ["df"]          # frame stays a port though simple.* list it as a param
    op = next(p for p in e["params"] if p["name"] == "op")
    assert op["choices"] == REGISTRY["simple.filter"].params[2].choices and op["default"] == ">="


def test_single_output_returns_bare_value():
    d = _defn()
    d["interface"]["outputs"] = [{"name": "top"}]
    d["edges"] = d["edges"][:-1]
    group_info(d)
    assert run(_outer())["pv"]["shape"][0] == 3


def test_unwired_output_is_none_with_warning():
    d = _defn()
    d["edges"] = d["edges"][:-1]   # `clean` declared but not wired
    group_info(d)
    with pytest.warns(UserWarning, match="'clean' is not wired"):
        assert run(_outer())["c"]["clean"] is None


def test_inner_error_names_the_inner_node():
    d = _defn()
    d["edges"][1]["sourceOut"] = "df"   # a frame into head's `n` param: fails inside the group
    d["interface"]["inputs"] = d["interface"]["inputs"][:1]
    group_info(d)
    res = handle({"id": 1, "method": "run_graph", "params": {"graph": _outer().to_dict()}})["result"]
    assert res["c"]["error"].startswith("RuntimeError: inner node 'h' (LazyFrame.head) failed: ValueError: param 'n'")
    assert "upstream" in res["pv"]["error"]


@pytest.mark.parametrize("change, msg", [
    (lambda d: d.pop("interface"), "v1 composites"),
    (lambda d: d.update(kind="simple.sort"), "must start with 'composite.'"),
    (lambda d: d["nodes"].append({"id": "x", "kind": "composite.other", "params": {}}), "groups inside groups"),
    (lambda d: d["nodes"].append({"id": "x", "kind": "no.such", "params": {}}), "unknown kind"),
    (lambda d: d["nodes"].append({"id": "go2", "kind": "io.group_output", "params": {}}), "one is allowed"),
    (lambda d: d["interface"].update(outputs=[]), "has no output"),
    (lambda d: d["interface"]["inputs"].append({"name": "df"}), "duplicate"),
    (lambda d: d["interface"].update(inputs=[{"name": "df"}]), "undeclared input 'k'"),
    (lambda d: d["interface"].update(outputs=[{"name": "top"}]), "undeclared outputs"),
    (lambda d: d["edges"].append({"sourceId": "go", "sourceOut": "out", "targetId": "gi", "targetIn": "x"}), "cycle"),
])
def test_invalid_definitions_rejected(change, msg):
    d = _defn()
    change(d)
    with pytest.raises(ValueError, match=msg):
        group_info(d)


def test_graph_doc_carries_groups():
    doc = _outer().to_dict()
    doc["groups"] = {"composite.top": _defn()}
    res = handle({"id": 1, "method": "run_graph", "params": {"graph": doc}})["result"]
    assert res["pv"]["shape"][0] == 3 and list(res["c"]["outputs"]) == ["top", "clean"]
    bad = {**doc, "groups": {"composite.top": _defn(interface={"inputs": [], "outputs": []})}}
    assert "has no output" in handle({"id": 2, "method": "run_graph", "params": {"graph": bad}})["error"]["message"]


def test_group_info_rpc():
    r = handle({"id": 1, "method": "group_info", "params": {"definition": _defn()}})
    assert r["result"]["kind"] == "composite.top"


def test_library_loads_v2_and_skips_v1(tmp_path, caplog):
    (tmp_path / "composite.top.json").write_text(json.dumps(_defn()), encoding="utf-8")
    (tmp_path / "composite.old.json").write_text(json.dumps({"name": "Old", "output_node": "o",
                                                             "subgraph": {"nodes": []}}), encoding="utf-8")
    (tmp_path / "imports.json").write_text("[]", encoding="utf-8")
    assert load_user_nodes(tmp_path) == ["composite.top"]
    assert "v1 composites" in caplog.text and "imports.json" not in caplog.text


def test_file_definition_shadows_library(tmp_path):
    (tmp_path / "composite.top.json").write_text(json.dumps(_defn()), encoding="utf-8")
    load_user_nodes(tmp_path)
    file_def = _defn()
    file_def["interface"]["inputs"][1]["default"] = 1
    register_groups({"composite.top": file_def})
    assert run(_outer())["pv"]["shape"][0] == 1


def test_run_does_not_mutate_definition():
    group_info(_defn())
    spec = REGISTRY["composite.top"]
    before = json.dumps(spec.definition, sort_keys=True)
    run(_outer(params={"k": 2}))
    assert json.dumps(spec.definition, sort_keys=True) == before


# --- library (M8a, protocol 2.1) ---

def _save(defn, **over):
    return handle({"id": 1, "method": "save_group", "params": {"definition": defn, **over}})


def test_save_group_writes_library_file(tmp_path, monkeypatch):
    monkeypatch.setenv("NOTA_USER_NODES", str(tmp_path / "lib"))
    r = _save(_defn())["result"]
    saved = json.loads((tmp_path / "lib" / "composite.top.json").read_text(encoding="utf-8"))
    assert saved == r["library"] and saved["kind"] == "composite.top" and r["label"] == "Top"
    entry = next(e for e in handle({"id": 2, "method": "get_manifest", "params": {"tier": "all"}})["result"]
                 if e["kind"] == "composite.top")
    assert entry["library"] == saved


def test_save_group_refuses_a_different_copy_unless_overwrite(tmp_path, monkeypatch):
    monkeypatch.setenv("NOTA_USER_NODES", str(tmp_path))
    _save(_defn())
    assert "result" in _save(_defn())   # the same definition again: fine
    changed = _defn()
    changed["doc"] = "something else"
    assert "already has a different" in _save(changed)["error"]["message"]
    assert json.loads((tmp_path / "composite.top.json").read_text(encoding="utf-8"))["doc"] == "first rows"
    assert "result" in _save(changed, overwrite=True)
    assert json.loads((tmp_path / "composite.top.json").read_text(encoding="utf-8"))["doc"] == "something else"


@pytest.mark.parametrize("kind", ["composite.../../x", "composite.Top", "composite.a b"])
def test_save_group_rejects_unsafe_kind(tmp_path, monkeypatch, kind):
    monkeypatch.setenv("NOTA_USER_NODES", str(tmp_path))
    assert "must be 'composite.'" in _save(_defn(kind=kind))["error"]["message"]
    assert not list(tmp_path.iterdir())


def test_save_group_rejects_invalid_definition(tmp_path, monkeypatch):
    monkeypatch.setenv("NOTA_USER_NODES", str(tmp_path))
    bad = _defn()
    bad["interface"]["outputs"] = []
    assert "has no output" in _save(bad)["error"]["message"]
    assert not list(tmp_path.iterdir())


def test_manifest_keeps_library_copy_when_a_file_shadows_it(tmp_path):
    (tmp_path / "composite.top.json").write_text(json.dumps(_defn()), encoding="utf-8")
    load_user_nodes(tmp_path)
    file_def = _defn()
    file_def["doc"] = "file version"
    register_groups({"composite.top": file_def})
    entry = next(e for e in handle({"id": 1, "method": "get_manifest", "params": {"tier": "all"}})["result"]
                 if e["kind"] == "composite.top")
    assert entry["doc"] == "file version" and entry["library"]["doc"] == "first rows"
