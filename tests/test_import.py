"""import_function: register a user .py function as an 'Imported' node."""

import nota.nodes  # noqa: F401  (source.sample / sink.preview)
import pytest

from nota.core import Graph, import_function, run

_FN = """import polars as pl

def scale_score(frame: pl.LazyFrame, *, factor: float = 2.0) -> pl.LazyFrame:
    "Multiply the score column by a factor."
    return frame.with_columns((pl.col("score") * factor).alias("score"))
"""


def test_import_reflects_and_runs(tmp_path):
    f = tmp_path / "my_scale.py"
    f.write_text(_FN)
    e = import_function(str(f))
    assert e["kind"] == "imported.scale_score"
    assert e["category"] == "Imported" and e["tier"] == "common"
    assert e["inputs"][0]["type"] == "frame"                 # frame -> input port
    assert any(p["name"] == "factor" and p["type"] == "float" for p in e["params"])
    assert e["outputs"][0]["type"] == "frame"

    g = (Graph().add("src", "source.sample").add("sc", "imported.scale_score", {"factor": 10.0})
         .add("pv", "sink.preview"))
    g.connect("src", "sc", "frame")
    g.connect("sc", "pv", "frame")
    assert run(g)["pv"]["rows"][0][2] == 85.0                # score 8.5 * 10


def test_import_persists_and_reloads(tmp_path):
    import json

    from nota.core import load_user_imports
    from nota.core.registry import REGISTRY, _imports_file

    f = tmp_path / "persist_me.py"
    f.write_text(_FN)
    import_function(str(f))
    kind = "imported.scale_score"
    assert str(f.resolve()) in json.loads(_imports_file().read_text(encoding="utf-8"))

    del REGISTRY[kind]                        # simulate a fresh session
    loaded = load_user_imports()
    assert kind in REGISTRY and str(f.resolve()) in loaded


def test_load_user_imports_skips_missing(tmp_path):
    import json

    from nota.core import load_user_imports
    from nota.core.registry import _imports_file

    _imports_file().parent.mkdir(parents=True, exist_ok=True)
    _imports_file().write_text(json.dumps(["/nonexistent_import_xyz.py"]), encoding="utf-8")
    load_user_imports()                       # a moved/deleted path must not raise


def test_import_rejects_not_exactly_one_function(tmp_path):
    f = tmp_path / "two.py"
    f.write_text("def a():\n    pass\n\ndef b():\n    pass\n")
    with pytest.raises(ValueError):
        import_function(str(f))
    missing = tmp_path / "nope.py"
    with pytest.raises(FileNotFoundError):
        import_function(str(missing))


def test_tutorial_plot_example_imports_and_overlays():
    """examples/tutorial/scatter_by_group.py (tutorial 4) -> figure node; draws alone and on top of a builtin plot."""
    from pathlib import Path

    from nota.core.preview import preview

    root = Path(__file__).resolve().parents[1] / "examples" / "tutorial"
    e = import_function(str(root / "scatter_by_group.py"))
    assert e["outputs"][0]["type"] == "figure"
    assert any(p["name"] == "figure" and p["type"] == "figure" for p in e["inputs"])

    g = (Graph().add("src", "source.csv", {"path": str(root / "study_jan.csv")})
         .add("ln", "sink.plot.line", {"x": "age", "y": "score"})
         .add("sc", "imported.scatter_by_group", {"x": "age", "y": "score", "hue": "group"}))
    g.connect("src", "ln", "frame")
    g.connect("src", "sc", "frame")
    g.connect("ln", "sc", "figure", out="figure")
    out = run(g)
    assert out["sc"][0] is out["ln"]["figure"][0]                       # drawn on the line plot's figure
    assert preview(out["sc"])["type"] == "html"


_COLS = """from __future__ import annotations
from typing import NewType
import polars as pl

Column = NewType("Column", object)
MyColumnThing = NewType("MyColumnThing", object)


def pick(frame: pl.LazyFrame, by: list[Column], x: Column = "a", hue: Column | None = None,
         other: MyColumnThing = "", labels: list[str] = None) -> pl.LazyFrame:
    return frame.select(*by)
"""


def test_import_column_params_get_pickers_and_lists(tmp_path):
    """Column -> one-column picker, list[Column] -> chips whose "a, b" text reaches fn as a list; whole-word match only."""
    f = tmp_path / "pick.py"
    f.write_text(_COLS)
    w = {p["name"]: p.get("widget") for p in import_function(str(f))["params"]}
    assert w["by"] == "columns" and w["x"] == "column" and w["hue"] == "column"
    assert w["other"] is None and w["labels"] is None

    g = (Graph().add("src", "source.sample").add("pk", "imported.pick", {"by": "name, score"}).add("pv", "sink.preview"))
    g.connect("src", "pk", "frame")
    g.connect("pk", "pv", "frame")
    assert run(g)["pv"]["columns"] == ["name", "score"]


def test_figure_port_is_whole_word():
    from nota.core.registry import _classify

    assert _classify("Figure") == _classify("mod.Figure") == "figure"
    assert _classify("FigureSpec") == "scalar"
