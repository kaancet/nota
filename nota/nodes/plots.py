"""Plot nodes — each takes a frame + channels and returns a (fig, ax) figure tuple.

Wire the optional ``figure`` input to overlay multiple plots on the same axes.
``preview()`` converts the tuple to standalone HTML when the frontend requests it.

Node docstrings are shown in the app's info panel, so they are written for app users.
"""

from __future__ import annotations

import copy
import importlib
import json
import os
import threading
from pathlib import Path
from typing import Literal, NewType, TypedDict

import polars as pl

from nota.core.registry import node
from nota.core.settings import setting_int

Figure = NewType("Figure", object)


class PlotOut(TypedDict):
    """Every plot node's outputs: the figure (primary, for overlays) and the table it was drawn from."""

    figure: Figure
    data: pl.LazyFrame  # lazy like every frame port: downstream nodes call .collect() (in memory, so cheap)

_bv = None


def _load_viz():
    global _bv
    if _bv is None:
        import behaviz as bv

        bv.set_renderer("bokeh")
        _bv = bv


def row_limit() -> int:
    """Rows a plot draws at most (Settings > Plotting); the rest is left out. Bokeh HTML gets heavy past ~1M."""
    return setting_int("plot_row_limit", 10_000, 1_000, 1_000_000)


def _collect(frame: pl.LazyFrame) -> pl.DataFrame:
    if isinstance(frame, pl.LazyFrame):
        return frame.head(row_limit()).collect()
    if isinstance(frame, pl.DataFrame):
        return frame.head(row_limit())
    return frame


def _col_or_num(text: str) -> float | str | None:
    if not text:
        return None
    try:
        return float(text)
    except ValueError:
        return text


def _nums(text: str) -> float | list[float]:
    values = [float(part) for part in str(text).split(",")]
    return values[0] if len(values) == 1 else values


def _table(frame: pl.LazyFrame, names) -> pl.DataFrame:
    """The table a plot draws and returns as `data`: only the columns it names (channel or override values that
    are column names, in order), row limit applied. Selecting first lets parquet skip the other columns. No
    column named -> every column. A misspelled name is not a column, so behaviz reports it as before."""
    if not isinstance(frame, (pl.LazyFrame, pl.DataFrame)):
        return frame
    schema = frame.collect_schema()
    cols = list(dict.fromkeys(v for v in names if isinstance(v, str) and v in schema))
    return _collect(frame.select(cols) if cols else frame)


def _grouped(table: pl.DataFrame, value: str, by: str) -> pl.DataFrame:
    """Long table -> one row per group, holding that group's values as a list."""
    return table.group_by(by, maintain_order=True).agg(pl.col(value).drop_nulls())


# Figure presets: one editable JSON per plot type in ~/.nota/figure_presets, used when a node's `preset` is empty.
# plot fn -> (file name, behaviz module, attr of that plot's built-in default spec)
_CORE, _FACTORY = "behaviz.core.core", "behaviz.core.core_factory"
_PRESET_FILES = {
    "plot_line": ("line", _FACTORY, "DEFAULT_SPEC"),
    "plot_scatter": ("scatter", _FACTORY, "DEFAULT_SPEC"),
    "plot_step": ("step", _FACTORY, "DEFAULT_SPEC"),
    "plot_bar": ("bar", _CORE, "DEFAULT_SPEC"),
    "plot_hbar": ("hbar", _CORE, "DEFAULT_SPEC"),
    "plot_errorbar": ("errorbar", _CORE, "DEFAULT_SPEC"),
    "plot_hist1d": ("hist1D", "behaviz.composite_plots.hist1dplot", "HIST1D_SPEC"),
    "plot_boxplot": ("box", "behaviz.composite_plots.boxplot", "BOXPLOT_SPEC"),
    "plot_regression": ("regression", "behaviz.composite_plots.regressionplot", "REGRESSION_SPEC"),
    "plot_qq": ("qq", "behaviz.composite_plots.qqplot", "QQ_SPEC"),
    "plot_contour": ("contour", _CORE, "DEFAULT_SPEC"),
    "plot_hist2d": ("hist2D", "behaviz.composite_plots.hist2dplot", "HIST2D_SPEC"),
    "plot_joint": ("joint", "behaviz.composite_plots.jointplot", "JOINT_SPEC"),
}
_FIG_INCHES = 500 / 96  # bokeh draws 96 px per inch -> a 500 x 500 px figure
_seed_lock = threading.Lock()


def figure_presets_dir() -> Path:
    return Path(os.environ.get("NOTA_FIGURE_PRESETS") or Path.home() / ".nota" / "figure_presets")


def seed_figure_presets() -> None:
    """Write the missing default preset files (behaviz's own default per plot, no title, 500 px). Never overwrites."""
    from behaviz.presets import PRESET_VERSION
    from behaviz.spec.serialization import spec_to_dict

    with _seed_lock:
        folder = figure_presets_dir()
        folder.mkdir(parents=True, exist_ok=True)
        for name, module, attr in _PRESET_FILES.values():
            path = folder / f"{name}.json"
            if path.exists():
                continue
            spec = copy.deepcopy(getattr(importlib.import_module(module), attr))
            spec.title = ""
            spec.figure.figsize = (_FIG_INCHES, _FIG_INCHES)
            tmp = path.with_suffix(".tmp")
            tmp.write_text(json.dumps({"behaviz_preset_version": PRESET_VERSION, **spec_to_dict(spec)}, indent=2))
            os.replace(tmp, path)  # whole file or nothing, in case an editor reads it meanwhile


def _preset_spec(plot_name: str, preset: str):
    """Empty -> this plot's file in the presets folder. Else a .json path, a file name there, or a behaviz preset."""
    folder = figure_presets_dir()
    if not preset:
        try:
            seed_figure_presets()
        except OSError:
            return None  # read-only home: fall back to behaviz's built-in default
        preset = str(folder / f"{_PRESET_FILES[plot_name][0]}.json")
    elif not preset.endswith(".json") and (folder / f"{preset}.json").is_file():
        preset = str(folder / f"{preset}.json")
    try:
        return _bv.load_preset(preset)
    except ValueError as e:  # bad JSON in a hand-edited file
        raise ValueError(f"figure preset {preset}: {e}") from e


def _render(
    plot_name: str, frame: pl.LazyFrame, overrides: dict, figure: object = None, *, preset: str = "", draw=None,
    **channels,
) -> PlotOut:
    """Run a behaviz plot fn on the plotted columns. Returns the (fig, ax) for downstream overlays and that table.
    `draw(table)` gives what behaviz takes as `data` when it differs from the table (box: lists per group)."""
    _load_viz()
    fn = getattr(_bv, plot_name)
    spec = _preset_spec(plot_name, preset)
    ax = figure[1] if isinstance(figure, tuple) and len(figure) == 2 else None
    kwargs = {k: v for k, v in channels.items() if v is not None}
    kwargs.update(overrides or {})  # overrides win over the node's own settings
    table = _table(frame, kwargs.values())
    out = fn(data=draw(table) if draw else table, ax=ax, spec=spec, hover_annotate=True, **kwargs)
    # drawn on top of another plot: keep that plot's figure (a joint plot's figure is its whole grid)
    return {"figure": (figure[0], out[1]) if ax is not None else out[:2], "data": table.lazy()}


@node("sink.plot.line", "Plot")
def plot_line(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    x: str,
    y: str,
    preset: str = "",
) -> PlotOut:
    """Draw a line through your data points.

    Parameters
    ----------
    frame : table
        The data to plot. Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra styling, for example color or linewidth. Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    x : str
        Column for the horizontal axis.
    y : str
        Column for the vertical axis.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/line.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    return _render("plot_line", frame, overrides, figure, x=x, y=y, preset=preset)


@node("sink.plot.scatter", "Plot")
def plot_scatter(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    x: str,
    y: str,
    preset: str = "",
) -> PlotOut:
    """Draw one dot for each row.

    Parameters
    ----------
    frame : table
        The data to plot. Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra styling, for example color or alpha. Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    x : str
        Column for the horizontal axis.
    y : str
        Column for the vertical axis.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/scatter.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    return _render("plot_scatter", frame, overrides, figure, x=x, y=y, preset=preset)


@node("sink.plot.bar", "Plot")
def plot_bar(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    x: str,
    y: str,
    width: str = "",
    bottom: str = "",
    preset: str = "",
) -> PlotOut:
    """Draw vertical bars.

    Parameters
    ----------
    frame : table
        The data to plot, one row per bar. Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra styling, for example color or edgecolor. Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    x : str
        Column with the bar positions or names.
    y : str
        Column with the bar heights.
    width : str, optional
        Bar width: a number, or a column with one width per bar. Empty uses 0.2.
    bottom : str, optional
        Where each bar starts: a number or a column. Use it to stack bars. Empty starts at 0.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/bar.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    return _render(
        "plot_bar",
        frame,
        overrides,
        figure,
        x=x,
        y=y,
        width=_col_or_num(width),
        bottom=_col_or_num(bottom),
        preset=preset,
    )


@node("sink.plot.step", "Plot")
def plot_step(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    x: str,
    y: str,
    preset: str = "",
) -> PlotOut:
    """Draw a staircase line that stays flat between data points.

    Parameters
    ----------
    frame : table
        The data to plot. Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra styling, for example color or linewidth. Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    x : str
        Column for the horizontal axis.
    y : str
        Column for the vertical axis.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/step.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    return _render("plot_step", frame, overrides, figure, x=x, y=y, preset=preset)


@node("sink.plot.hbar", "Plot")
def plot_hbar(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    y: str,
    x: str,
    height: str = "",
    left: str = "",
    preset: str = "",
) -> PlotOut:
    """Draw horizontal bars.

    Parameters
    ----------
    frame : table
        The data to plot, one row per bar. Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra styling, for example color or edgecolor. Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    y : str
        Column with the bar positions or names.
    x : str
        Column with the bar lengths.
    height : str, optional
        Bar thickness: a number, or a column with one value per bar. Empty uses 0.2.
    left : str, optional
        Where each bar starts: a number or a column. Use it to stack bars. Empty starts at 0.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/hbar.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    return _render(
        "plot_hbar",
        frame,
        overrides,
        figure,
        y=y,
        x=x,
        height=_col_or_num(height),
        left=_col_or_num(left),
        preset=preset,
    )


@node("sink.plot.hist1D", "Plot")
def plot_hist1D(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    values: str,
    bins: str,
    pdf: bool = False,
    cdf: bool = False,
    preset: str = "",
) -> PlotOut:
    """Show how the values of one numeric column are spread out.

    Parameters
    ----------
    frame : table
        The data to plot. Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra styling. Start a name with hist_, pdf_ or cdf_ to style only that part,
        for example hist_color. Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    values : str
        Numeric column to count. It must not have missing values.
    bins : str
        One number sets the width of every bin, for example 0.5.
        A comma list sets the bin edges, for example 0, 2, 4, 8.
    pdf : bool, optional
        Add a smooth curve of the probability density.
    cdf : bool, optional
        Add a smooth curve of the cumulative probability.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/hist1D.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    return _render(
        "plot_hist1d", frame, overrides, figure, values=values, bins=_nums(bins), pdf=pdf, cdf=cdf, preset=preset
    )


@node("sink.plot.box", "Plot")
def plot_box(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    value: str,
    by: str,
    with_data: bool = False,
    showmeans: bool = False,
    preset: str = "",
) -> PlotOut:
    """Compare groups with one box-and-whisker per group.

    Parameters
    ----------
    frame : table
        The data to plot, one row per measurement. Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra settings, for example whis, width or box_color. Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    value : str
        Numeric column with the measurements.
    by : str
        Column naming the group of each row. Boxes follow the order groups first appear.
    with_data : bool, optional
        Also draw every data point.
    showmeans : bool, optional
        Also mark the mean of each group.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/box.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    return _render(
        "plot_boxplot",
        frame,
        overrides,
        figure,
        draw=lambda t: _grouped(t, value, by),
        x=by,
        ys=value,
        with_data=with_data,
        showmeans=showmeans,
        preset=preset,
    )


@node("sink.plot.errorbar", "Plot")
def plot_errorbar(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    x: str,
    y: str,
    yerr: str = "",
    xerr: str = "",
    preset: str = "",
) -> PlotOut:
    """Draw points with error bars.

    Parameters
    ----------
    frame : table
        The data to plot, one row per point (for example a summary table of means).
        Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra styling, for example color or capsize. Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    x : str
        Column for the horizontal axis.
    y : str
        Column for the vertical axis.
    yerr : str, optional
        Column with the vertical error of each point, for example a standard error.
    xerr : str, optional
        Column with the horizontal error of each point.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/errorbar.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    return _render(
        "plot_errorbar", frame, overrides, figure, x=x, y=y, yerr=yerr or None, xerr=xerr or None, preset=preset
    )


@node("sink.plot.regression", "Plot")
def plot_regression(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    x: str,
    y: str,
    order: int = 1,
    ci: float = 95,
    preset: str = "",
) -> PlotOut:
    """Draw the data points with a fitted line and its confidence band.

    Parameters
    ----------
    frame : table
        The data to plot. Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra styling. Start a name with scatter_, line_ or band_ to style only that part,
        for example line_color. Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    x : str
        Numeric column for the horizontal axis. It must not have missing values.
    y : str
        Numeric column for the vertical axis. It must not have missing values.
    order : int, optional
        1 fits a straight line, 2 a parabola, and so on.
    ci : float, optional
        Confidence level of the band around the line, in percent. 0 draws no band.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/regression.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    if not ci:  # None means no band; _render drops None settings, so send it as an override
        overrides = {"ci": None, **(overrides or {})}
    return _render("plot_regression", frame, overrides, figure, x=x, y=y, order=order, ci=ci or None, preset=preset)


@node("sink.plot.qq", "Plot")
def plot_qq(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    values: str,
    dist: Literal["norm", "expon", "uniform", "logistic", "laplace"] = "norm",
    line: Literal["fit", "identity", "none"] = "fit",
    preset: str = "",
) -> PlotOut:
    """Check whether one numeric column follows a distribution: the points lie on a line if it does.

    Parameters
    ----------
    frame : table
        The data to plot. Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra styling. Start a name with scatter_ or line_ to style only that part,
        for example line_color. Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    values : str
        Numeric column to check. It must not have missing values.
    dist : str, optional
        The distribution to compare with: norm (normal), expon (exponential), uniform, logistic or laplace.
    line : str, optional
        Reference line: fit (straight line through the points), identity (y = x) or none.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/qq.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    if line == "none":  # None means no line; _render drops None settings, so send it as an override
        overrides = {"line": None, **(overrides or {})}
    return _render(
        "plot_qq",
        frame,
        overrides,
        figure,
        values=values,
        dist=dist,
        line=None if line == "none" else line,
        preset=preset,
    )


def _grid(frame: pl.LazyFrame, x: str, y: str, z: str) -> tuple:
    """Long table (one row per grid point) -> (z grid with rows along y, sorted x values, sorted y values)."""
    import numpy as np

    df = (frame.collect() if isinstance(frame, pl.LazyFrame) else frame).select(x, y, z).drop_nulls([x, y])
    if df.select(x, y).is_duplicated().any():
        raise ValueError(f"each {x}, {y} pair must appear once: summarize the table first")
    xs, xi = np.unique(df[x].to_numpy(), return_inverse=True)
    ys, yi = np.unique(df[y].to_numpy(), return_inverse=True)
    # ponytail: a grid = rows for at least a quarter of the x × y points. Scattered rows (every x and y new) leave
    # nothing to contour, and their n × n grid can be too big to allocate.
    if len(xs) * len(ys) > 4 * len(df):
        raise ValueError(
            f"{x} and {y} don't form a grid: {len(df)} rows for {len(xs)} × {len(ys)} grid points. A contour plot "
            f"needs one row per grid point, for example the mean {z} per rounded {x} and {y}. "
            "For scattered points use a 2-D histogram (kind kde)."
        )
    grid = np.full((len(ys), len(xs)), np.nan)  # missing grid points stay empty
    grid[yi, xi] = df[z].cast(pl.Float64).to_numpy()
    return grid, xs, ys


@node("sink.plot.contour", "Plot")
def plot_contour(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    x: str,
    y: str,
    z: str,
    levels: int = 10,
    filled: bool = True,
    colorbar: bool = False,
    preset: str = "",
) -> PlotOut:
    """Draw contour lines of a value measured on a grid, like height lines on a map.

    Parameters
    ----------
    frame : table
        One row per grid point: its x, its y and the value there. Every row is used.
    overrides : dict, optional
        Extra styling, for example cmap (a colormap name) or color (one color for every line).
        Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    x : str
        Numeric column with the horizontal position of each grid point.
    y : str
        Numeric column with the vertical position of each grid point.
    z : str
        Numeric column with the value at each grid point. Missing points leave a gap.
    levels : int, optional
        How many contour levels to draw.
    filled : bool, optional
        Fill the bands between levels with color instead of drawing lines.
    colorbar : bool, optional
        Add a color scale next to the plot.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/contour.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    table = frame.select(x, y, z)
    table = table.collect() if isinstance(table, pl.LazyFrame) else table  # every row: the grid needs them all
    grid, xs, ys = _grid(table, x, y, z)
    return _render(
        "plot_contour",
        table,
        overrides,
        figure,
        draw=lambda t: None,  # behaviz draws the grid arrays; `data` is the raw x, y, z rows
        z=grid,
        x=xs,
        y=ys,
        levels=levels,
        filled=filled,
        colorbar=colorbar,
        preset=preset,
    )


@node("sink.plot.hist2D", "Plot")
def plot_hist2D(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    x: str,
    y: str,
    kind: Literal["hist", "hex", "kde"] = "hist",
    bins: int = 20,
    colorbar: bool = False,
    preset: str = "",
) -> PlotOut:
    """Show where two numeric columns are dense together, as a 2-D histogram or density.

    Parameters
    ----------
    frame : table
        The data to plot. Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra styling, for example cmap (a colormap name) or, for kde, levels. Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    x : str
        Numeric column for the horizontal axis. It must not have missing values.
    y : str
        Numeric column for the vertical axis. It must not have missing values.
    kind : str, optional
        hist counts points in rectangles, hex counts them in hexagons, kde draws a smooth density.
    bins : int, optional
        hist: rectangles along each axis. hex: hexagons across. Not used by kde.
    colorbar : bool, optional
        Add a color scale next to the plot.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/hist2D.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    return _render(
        "plot_hist2d", frame, overrides, figure, x=x, y=y, kind=kind, bins=bins, colorbar=colorbar, preset=preset
    )


@node("sink.plot.joint", "Plot")
def plot_joint(
    frame: pl.LazyFrame,
    overrides: object = None,
    *,
    x: str,
    y: str,
    kind: Literal["kde", "hist", "hex", "reg"] = "kde",
    with_data: bool = False,
    bins: int = 20,
    hue: str = "",
    preset: str = "",
) -> PlotOut:
    """Show two numeric columns together in the middle, and each one's spread along the edges.

    Parameters
    ----------
    frame : table
        The data to plot. Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra styling. Start a name with joint_ (middle panel) or marginal_ (edge panels)
        to style only that part, for example marginal_color. Build it with a Dict node.
    x : str
        Numeric column for the horizontal axis. It must not have missing values.
    y : str
        Numeric column for the vertical axis. It must not have missing values.
    kind : str, optional
        Middle panel: kde (smooth density), hist (counts in rectangles), hex (counts in hexagons)
        or reg (fitted line with its confidence band).
    with_data : bool, optional
        Also draw every data point in the middle panel.
    bins : int, optional
        Bars of the edge histograms, and the rectangles or hexagons of hist and hex.
    hue : str, optional
        Column naming the group of each row (kde only). Each group gets its own color, contour lines
        and edge curves. Each group's density is its own, so heights don't compare across groups.
        Rows with a missing group form their own "None" group. Set hue_order or palette with overrides.
    preset : str, optional
        Overall style, including figure size. Empty uses ~/.nota/figure_presets/joint.json, which you can edit.
        Or give a file name from that folder (without .json), the path to a preset .json file,
        or a built-in preset (default, dark, paper, poster, presentation, print).
    """
    overrides = dict(overrides or {})
    if kind == "reg" and not with_data:
        overrides.setdefault("joint_scatter_alpha", 0)  # ponytail: reg always draws its points; hide them
    out = _render("plot_joint", frame, overrides, x=x, y=y, kind=kind, bins=bins, hue=hue or None, preset=preset)
    fig, main = out["figure"]
    if with_data and kind != "reg":
        dots = (
            {"hue": hue, "hue_order": overrides.get("hue_order"), "palette": overrides.get("palette")}
            if hue
            else {"color": "#011630"}
        )  # grouped dots take their group's color
        _bv.plot_scatter(
            x, y, data=out["data"].collect(), ax=main, alpha=0.5, hover_annotate=True,
            **{k: v for k, v in dots.items() if v is not None},
        )
    return out
