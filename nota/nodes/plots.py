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
from typing import NewType

import polars as pl

from nota.core.registry import node

Figure = NewType("Figure", object)

_bv = None


def _load_viz():
    global _bv
    if _bv is None:
        import behaviz as bv

        bv.set_renderer("bokeh")
        _bv = bv


_ROWCAP = 10_000


def _collect(frame: pl.LazyFrame) -> pl.DataFrame:
    if isinstance(frame, pl.LazyFrame):
        return frame.head(_ROWCAP).collect()
    if isinstance(frame, pl.DataFrame):
        return frame.head(_ROWCAP)
    return frame


def _col_or_num(text: str) -> float | str | None:
    """"" -> unset, "0.5" -> number, anything else -> column name."""
    if not text:
        return None
    try:
        return float(text)
    except ValueError:
        return text


def _nums(text: str) -> float | list[float]:
    """"5" -> one number, "0, 2, 4" -> a list."""
    values = [float(part) for part in str(text).split(",")]
    return values[0] if len(values) == 1 else values


def _grouped(frame: pl.LazyFrame, value: str, by: str) -> pl.DataFrame:
    """Long table -> one row per group, holding that group's values as a list."""
    return _collect(frame).group_by(by, maintain_order=True).agg(pl.col(value).drop_nulls())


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
    plot_name: str, frame: pl.LazyFrame, overrides: dict, figure: object = None, *, preset: str = "", **channels
) -> tuple:
    """Run a behaviz plot fn, return (fig, ax) for downstream overlay."""
    _load_viz()
    fn = getattr(_bv, plot_name)
    spec = _preset_spec(plot_name, preset)
    ax = figure[1] if isinstance(figure, tuple) and len(figure) == 2 else None
    kwargs = {k: v for k, v in channels.items() if v is not None}
    kwargs.update(overrides or {})  # overrides win over the node's own settings
    return fn(data=_collect(frame), ax=ax, spec=spec, **kwargs)


@node("sink.plot.line", "Plot")
def plot_line(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    x: str,
    y: str,
    preset: str = "",
) -> Figure:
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
) -> Figure:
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
) -> Figure:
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
) -> Figure:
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
) -> Figure:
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
) -> Figure:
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
) -> Figure:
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
        _grouped(frame, value, by),
        overrides,
        figure,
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
) -> Figure:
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
