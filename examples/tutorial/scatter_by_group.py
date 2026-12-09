from typing import NewType

import behaviz as bv
import polars as pl

Figure = NewType("Figure", object)  # the name "Figure" makes nota give the node a figure port
Column = NewType("Column", object)  # the name "Column" makes nota show a column picker


def scatter_by_group(
    frame: pl.LazyFrame,
    overrides: object = None,
    figure: Figure = None,
    *,
    x: Column,
    y: Column,
    hue: Column = "",
    preset: str = "default",
) -> Figure:
    """Draw one dot per row, colored by group.

    Parameters
    ----------
    frame : table
        The data to plot. Only the first 10,000 rows are used.
    overrides : dict, optional
        Extra styling, for example alpha. Build it with a Dict node.
    figure : figure, optional
        Connect another plot here to draw on top of it.
    x : column
        Column for the horizontal axis.
    y : column
        Column for the vertical axis.
    hue : column, optional
        Column naming the group of each row; each group gets its own color. Empty draws one color.
    preset : str, optional
        Overall style: a built-in preset (default, dark, paper, poster, presentation, print)
        or the path to a preset .json file.
    """
    bv.set_renderer("bokeh")  # nota shows and exports bokeh figures
    ax = figure[1] if isinstance(figure, tuple) else None  # draw on the wired-in plot's axes
    kw = {"hue": hue} if hue else {}
    fig, ax2 = bv.plot_scatter(
        x, y, data=frame.head(10_000).collect(), ax=ax, spec=bv.load_preset(preset), **kw, **(overrides or {})
    )[:2]
    return (figure[0], ax2) if ax is not None else (fig, ax2)
