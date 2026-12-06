"""Plot sinks: a frame -> a self-contained interactive HTML payload (bokeh via behaviz)."""

from helpers import covers

from nota.core import Graph, manifest, run
from nota.core.preview import preview


def _plot(kind: str, params: dict | None = None) -> dict:
    """Run test.source -> a plot node and return its HTML payload via preview."""
    g = Graph().add("src", "test.source").add("pl", kind, params or {"x": "v", "y": "v"})
    g.connect("src", "pl", "frame")
    return preview(run(g)["pl"])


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

PLOT_KINDS = ["line", "scatter", "step", "bar", "hbar", "hist1D", "box", "errorbar"]


def _size(fig):
    return fig.width, fig.height


def _scatter_fig(preset: str = ""):
    from nota.nodes.plots import plot_scatter
    import polars as pl

    return plot_scatter(pl.DataFrame({"x": [1, 2, 3], "y": [1, 4, 9]}), x="x", y="y", preset=preset)[0]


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
