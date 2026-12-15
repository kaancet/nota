"""Plot sinks: a frame -> a self-contained interactive HTML payload (bokeh via behaviz)."""

import polars as pl
from helpers import covers

from nota.core import Graph, manifest, run
from nota.core.preview import preview


def _plot(kind: str, params: dict | None = None) -> dict:
    """Run test.source -> a plot node and return its HTML payload via preview."""
    g = Graph().add("src", "test.source").add("pl", kind, params or {"x": "v", "y": "v"})
    g.connect("src", "pl", "frame")
    return preview(run(g)["pl"]["figure"])


def _assert_inline_html(out: dict) -> None:
    assert out["type"] == "html"
    assert out["html"].lstrip().startswith("<!DOCTYPE")  # standalone document
    assert "Bokeh" in out["html"]  # BokehJS inlined -> works offline


@covers("sink.plot.line")
def test_plot_line():
    _assert_inline_html(_plot("sink.plot.line"))


@covers("sink.plot.scatter")
def test_plot_scatter():
    _assert_inline_html(_plot("sink.plot.scatter"))


@covers("sink.plot.bar")
def test_plot_bar():
    _assert_inline_html(_plot("sink.plot.bar"))


@covers("sink.plot.step")
def test_plot_step():
    _assert_inline_html(_plot("sink.plot.step"))


@covers("sink.plot.hbar")
def test_plot_hbar():
    _assert_inline_html(_plot("sink.plot.hbar"))


@covers("sink.plot.hist1D")
def test_plot_hist():
    _assert_inline_html(_plot("sink.plot.hist1D", {"values": "v", "bins": "1"}))
    _assert_inline_html(_plot("sink.plot.hist1D", {"values": "v", "bins": "0, 2, 4", "pdf": True}))


@covers("sink.plot.box")
def test_plot_box():
    _assert_inline_html(_plot("sink.plot.box", {"value": "v", "by": "g", "with_data": True}))


@covers("sink.plot.errorbar")
def test_plot_errorbar():
    _assert_inline_html(_plot("sink.plot.errorbar", {"x": "v", "y": "v", "yerr": "v"}))


def _plot_csv(tmp_path, kind: str, params: dict) -> dict:
    """Like _plot, from 40 scattered points (x, y) on a 5 x 8 grid (gx, gy, z): enough spread for kde and fits."""
    import math

    import polars as pl

    rows = [(i % 5, i // 5) for i in range(40)]
    pl.DataFrame({
        "x": [math.sin(i) * 3 + i / 10 for i in range(40)], "y": [math.cos(i * 1.7) + i / 20 for i in range(40)],
        "gx": [a for a, _ in rows], "gy": [b for _, b in rows], "z": [a * a + b for a, b in rows],
    }).write_csv(tmp_path / "d.csv")
    g = Graph().add("src", "source.csv", {"path": str(tmp_path / "d.csv")}).add("pl", kind, params)
    g.connect("src", "pl", "frame")
    return preview(run(g)["pl"]["figure"])


@covers("sink.plot.regression")
def test_plot_regression(tmp_path):
    _assert_inline_html(_plot_csv(tmp_path, "sink.plot.regression", {"x": "x", "y": "y"}))
    _assert_inline_html(_plot_csv(tmp_path, "sink.plot.regression", {"x": "x", "y": "y", "order": 2, "ci": 0}))


@covers("sink.plot.qq")
def test_plot_qq(tmp_path):
    _assert_inline_html(_plot_csv(tmp_path, "sink.plot.qq", {"values": "x"}))
    _assert_inline_html(_plot_csv(tmp_path, "sink.plot.qq", {"values": "x", "dist": "uniform", "line": "none"}))


@covers("sink.plot.contour")
def test_plot_contour(tmp_path):
    _assert_inline_html(_plot_csv(tmp_path, "sink.plot.contour", {"x": "gx", "y": "gy", "z": "z", "colorbar": True}))
    _assert_inline_html(_plot_csv(tmp_path, "sink.plot.contour", {"x": "gx", "y": "gy", "z": "z", "filled": False}))


@covers("sink.plot.hist2D")
def test_plot_hist2d(tmp_path):
    for kind in ("hist", "hex", "kde"):
        _assert_inline_html(_plot_csv(tmp_path, "sink.plot.hist2D", {"x": "x", "y": "y", "kind": kind}))


@covers("sink.plot.joint")
def test_plot_joint(tmp_path):
    for kind in ("kde", "hist", "hex", "reg"):
        for with_data in (False, True):
            params = {"x": "x", "y": "y", "kind": kind, "with_data": with_data}
            _assert_inline_html(_plot_csv(tmp_path, "sink.plot.joint", params))


def test_off_settings_are_not_lost_to_defaults():
    """ci=0 / line=none mean None, which _render would otherwise drop in favour of behaviz's default."""
    import polars as pl

    from nota.nodes.plots import plot_qq, plot_regression

    df = pl.DataFrame({"a": [1.0, 2, 3, 4], "b": [2.0, 1, 4, 3]})
    glyphs = lambda out: [type(r.glyph).__name__ for r in out["figure"][1].renderers]  # noqa: E731
    assert "VArea" not in glyphs(plot_regression(df, x="a", y="b", ci=0))
    assert glyphs(plot_qq(df, values="a", line="none")) == ["Scatter"]


def test_contour_grid_and_repeated_points():
    import polars as pl
    import pytest

    from nota.nodes.plots import _grid

    grid, xs, ys = _grid(pl.LazyFrame({"x": [2, 1, 1], "y": [0, 0, 5], "z": [3.0, 1.0, 2.0]}), "x", "y", "z")
    assert xs.tolist() == [1, 2] and ys.tolist() == [0, 5]
    assert grid[0].tolist() == [1.0, 3.0] and grid[1][0] == 2.0 and grid[1][1] != grid[1][1]  # missing point -> NaN
    with pytest.raises(ValueError, match="appear once"):
        _grid(pl.LazyFrame({"x": [1, 1], "y": [0, 0], "z": [1, 2]}), "x", "y", "z")


def test_joint_plot_by_group_and_with_a_titled_preset(tmp_path, monkeypatch):
    import json

    import polars as pl

    from nota.core.preview import preview
    from nota.nodes.plots import figure_presets_dir, plot_joint, seed_figure_presets

    df = pl.DataFrame({"a": [1.0, 2, 3, 4, 2, 3, 4, 6], "b": [2.0, 1, 4, 3, 5, 3, 6, 4], "g": ["p"] * 4 + ["q"] * 4})
    grouped = plot_joint(df, x="a", y="b", hue="g", with_data=True)
    assert [i.label.value for i in grouped["figure"][1].legend[0].items] == ["p", "q"]  # dots reuse the groups' legend entries
    monkeypatch.setenv("NOTA_FIGURE_PRESETS", str(tmp_path))
    seed_figure_presets()
    f = figure_presets_dir() / "joint.json"
    f.write_text(json.dumps({**json.loads(f.read_text()), "title": "Mine"}))
    assert preview(plot_joint(df, x="a", y="b")["figure"])["type"] == "html"  # a titled joint plot is a bokeh Column


def test_drawing_on_a_joint_plot_keeps_its_edge_panels():
    import polars as pl

    from nota.nodes.plots import plot_joint, plot_scatter

    df = pl.DataFrame({"a": [1.0, 2, 3, 4, 5], "b": [2.0, 1, 4, 3, 5]})
    joint = plot_joint(df, x="a", y="b", kind="hist")
    assert plot_scatter(df, x="a", y="b", figure=joint["figure"])["figure"][0] is joint["figure"][0]


def test_bar_width_takes_number_or_column():
    _assert_inline_html(_plot("sink.plot.bar", {"x": "v", "y": "v", "width": "0.5", "bottom": "v"}))


def test_every_plot_input_has_help_text():
    for entry in manifest("common"):
        if entry["kind"].startswith("sink.plot."):
            missing = [p["name"] for p in entry["inputs"] + entry["params"] if not p["doc"]]
            assert not missing, (entry["kind"], missing)


def test_plot_nodes_are_common_and_shaped():
    common = {e["kind"]: e for e in manifest("common")}
    line = common["sink.plot.line"]
    assert line["category"] == "Plot"
    # x/y/preset are param widgets; frame + overrides (the un-hidden kwargs dict) are input ports
    assert {"x", "y", "preset"} <= {p["name"] for p in line["params"]}
    assert {"frame", "overrides"} <= {p["name"] for p in line["inputs"]}
    assert next(p for p in line["params"] if p["name"] == "x")["required"] is True


# --- figure presets (~/.nota/figure_presets) ---

PLOT_KINDS = [
    "line", "scatter", "step", "bar", "hbar", "hist1D", "box", "errorbar", "regression", "qq", "contour", "hist2D", "joint",
]


def _size(fig):
    return fig.width, fig.height


def _scatter_fig(preset: str = ""):
    from nota.nodes.plots import plot_scatter
    import polars as pl

    return plot_scatter(pl.DataFrame({"x": [1, 2, 3], "y": [1, 4, 9]}), x="x", y="y", preset=preset)["figure"][0]


def test_seed_writes_every_plot_preset_and_never_overwrites(tmp_path, monkeypatch):
    import json

    from nota.nodes.plots import seed_figure_presets

    monkeypatch.setenv("NOTA_FIGURE_PRESETS", str(tmp_path))
    seed_figure_presets()
    assert sorted(f.stem for f in tmp_path.glob("*.json")) == sorted(PLOT_KINDS)
    for f in tmp_path.glob("*.json"):
        spec = json.loads(f.read_text())
        assert spec["title"] == ""
        assert [round(v * 96) for v in spec["figure"]["figsize"]] == [500, 500]
    (tmp_path / "scatter.json").write_text("mine")
    seed_figure_presets()
    assert (tmp_path / "scatter.json").read_text() == "mine"


def test_empty_preset_uses_the_plot_file_and_is_500px(tmp_path, monkeypatch):
    monkeypatch.setenv("NOTA_FIGURE_PRESETS", str(tmp_path))
    assert _size(_scatter_fig()) == (500, 500)


def test_edited_plot_file_changes_the_figure(tmp_path, monkeypatch):
    import json

    from nota.nodes.plots import seed_figure_presets

    monkeypatch.setenv("NOTA_FIGURE_PRESETS", str(tmp_path))
    seed_figure_presets()
    f = tmp_path / "scatter.json"
    spec = json.loads(f.read_text())
    spec["figure"]["figsize"] = [4, 3]
    f.write_text(json.dumps(spec))
    assert _size(_scatter_fig()) == (384, 288)


def test_preset_name_path_and_builtin(tmp_path, monkeypatch):
    import json

    from nota.nodes.plots import seed_figure_presets

    monkeypatch.setenv("NOTA_FIGURE_PRESETS", str(tmp_path))
    seed_figure_presets()
    spec = json.loads((tmp_path / "scatter.json").read_text())
    spec["figure"]["figsize"] = [2, 2]
    (tmp_path / "tiny.json").write_text(json.dumps(spec))
    assert _size(_scatter_fig("tiny")) == (192, 192)  # bare name -> file in the folder
    elsewhere = tmp_path.parent / "elsewhere.json"
    elsewhere.write_text(json.dumps(spec))
    assert _size(_scatter_fig(str(elsewhere))) == (192, 192)  # path
    assert _size(_scatter_fig("presentation")) == (1152, 1152)  # behaviz built-in


def test_broken_preset_file_names_the_file(tmp_path, monkeypatch):
    import pytest

    monkeypatch.setenv("NOTA_FIGURE_PRESETS", str(tmp_path))
    bad = tmp_path / "bad.json"
    bad.write_text("{not json")
    with pytest.raises(ValueError, match="bad.json"):
        _scatter_fig("bad")


def test_plot_row_limit_from_settings(tmp_path, monkeypatch):
    from nota.nodes.plots import _collect, row_limit
    f = tmp_path / "settings.json"
    monkeypatch.setenv("NOTA_SETTINGS", str(f))
    frame = pl.LazyFrame({"x": range(3000)})
    assert row_limit() == 10_000 and _collect(frame).height == 3000   # no file -> default
    f.write_text('{"plot_row_limit": 1500}')
    assert _collect(frame).height == 1500
    f.write_text('{"plot_row_limit": 5}')
    assert row_limit() == 1000                                        # clamped


# --- the `data` output: the table the plot was drawn from (MULTI-OUTPUT step 6) ---

DF = pl.DataFrame({"a": [1.0, 2, 3, 4], "b": [2.0, 1, 4, 3], "c": [0.5, 0.5, 1, 1], "g": ["p", "p", "q", "q"]})


def test_every_plot_has_figure_and_data_outputs():
    for e in manifest("all"):
        if e["kind"].startswith("sink.plot."):
            assert [(p["name"], p["type"]) for p in e["outputs"]] == [("figure", "figure"), ("data", "frame")], e["kind"]


def test_data_holds_only_the_plotted_columns():
    from nota.nodes.plots import plot_bar, plot_box, plot_contour, plot_joint, plot_scatter

    assert plot_scatter(DF.lazy(), x="a", y="b")["data"].collect().columns == ["a", "b"]
    assert plot_bar(DF, x="g", y="b", width="0.5")["data"].collect().columns == ["g", "b"]          # a number is no column
    assert plot_bar(DF, x="g", y="b", width="c")["data"].collect().columns == ["g", "b", "c"]
    box = plot_box(DF, value="b", by="g")["data"].collect()
    assert box.columns == ["g", "b"] and box.height == 4                                  # raw rows, not per group
    assert plot_joint(DF, x="a", y="b", hue="g", with_data=True)["data"].collect().columns == ["a", "b", "g"]
    grid = pl.DataFrame({"x": [0, 1, 0, 1], "y": [0, 0, 1, 1], "z": [1.0, 2, 3, 4], "other": [0] * 4})
    assert plot_contour(grid, x="x", y="y", z="z")["data"].collect().columns == ["x", "y", "z"]


def test_data_has_the_row_limit_and_no_named_column_keeps_all(tmp_path, monkeypatch):
    from nota.nodes.plots import _table, plot_scatter

    monkeypatch.setenv("NOTA_SETTINGS", str(tmp_path / "settings.json"))
    (tmp_path / "settings.json").write_text('{"plot_row_limit": 1000}')
    big = pl.LazyFrame({"x": range(3000), "y": range(3000), "z": range(3000)})
    assert plot_scatter(big, x="x", y="y")["data"].collect().shape == (1000, 2)
    assert _table(big, ["nope", 1.5, None]).columns == ["x", "y", "z"]


def test_run_graph_shows_figure_and_data():
    from nota.server import handle

    g = Graph().add("src", "test.source").add("pl", "sink.plot.scatter", {"x": "v", "y": "v"}).add("pv", "sink.preview")
    g.connect("src", "pl", "frame")
    g.connect("pl", "pv", "frame", out="data")
    res = handle({"id": 1, "method": "run_graph", "params": {"graph": g.to_dict()}})["result"]
    assert res["pl"]["type"] == "html" and res["pl"]["outputs"]["data"]["columns"] == ["v"]
    assert res["pv"]["columns"] == ["v"]
