# Tutorial 4: Build your own blocks

**Time:** 20 minutes. **You will:** use SQL and Python inside a graph, turn your cleaning steps into one reusable node, and import a Python function, and a plot, as a node.
**Prerequisite:** [Tutorial 1](01-first-look.md). Start from that graph, or open `study_jan.csv` and build *Read CSV ▶ Remove duplicates ▶ Drop missing rows (score)*.

The *Basics* nodes cover most of everyday work. When they do not, there are three escape hatches, from least to most code.

## 1. SQL query

Add **SQL query** (palette category *Transform*), wire *Drop missing rows* into it. The input table is called `self`. Set `query`:

```sql
SELECT "group", COUNT(*) AS n, AVG(score) AS mean_score
FROM self
GROUP BY "group"
```

Run:

| group | n | mean_score |
|---|---|---|
| treatment | 19 | 68.95 |
| control | 19 | 57.45 |

(Row order is not guaranteed in SQL; add `ORDER BY` if it matters.) Column names with spaces or odd characters need double quotes (`"reaction time"`); quoting `"group"` is always safe. Text values use single quotes: `WHERE "group" = 'control'`.

More recipes (also in the node's Info panel):

```sql
-- 90th percentile per group
SELECT "group", QUANTILE_CONT(score, 0.9) AS p90 FROM self GROUP BY "group"

-- a statistic over only some rows
SELECT "group", AVG(CASE WHEN age > 30 THEN score END) AS mean_over_30 FROM self GROUP BY "group"
```

The SQL dialect is polars' built-in one: most of `SELECT / WHERE / GROUP BY / ORDER BY / JOIN` and the common functions work; it is not a full database.

## 2. Python

Add **Python** (also *Transform*), wire *Drop missing rows* into it. Two names are available: `df`, the input table (a polars `LazyFrame`), and `pl`, polars. Leave the result in `df`:

```python
df = df.filter(pl.col("age") >= 30).sort("score", descending=True).head(3)
```

Run: the three highest scorers aged 30 or over (S014, S016, S006).

The code runs on your machine with your permissions, exactly like a script you wrote yourself. Only run `.nota` files from people you trust, as you would with any script. Use [polars' documentation](https://docs.pola.rs/api/python/stable/reference/lazyframe/index.html) for what you can do with `df`.

## 3. Group nodes into a reusable node

You will clean the same way every month. Make that one node.

1. Select *Remove duplicates* and *Drop missing rows* (click one, Shift-click the other, or drag a box around both on empty canvas).
2. **Edit ▸ Group into Node…** (⌘G).
3. In the dialog:
   - **Name:** `Clean study data`; add a description (it shows in the Info panel).
   - **Inputs:** one input is detected (the table coming in). You can rename it and add a description.
   - **Params:** tick the settings you want to be adjustable from outside. Tick `columns` of *Drop missing rows*. Unticked settings are baked in at their current values.
   - **Output:** the single result leaving the selection.
4. Confirm. Your selection is replaced by one node. A new palette category, **User generated**, now holds *Clean study data*.

Run to check you get the same 37 rows. Next month, drag *Read CSV ▶ Clean study data ▶ …* instead of rebuilding three nodes.

Rules for grouping: the selection needs exactly **one output**, and parameter values are fixed as they were at the time of grouping, except the ones you ticked.

Where it lives: grouped nodes are saved in `~/.nota/nodes/` (one `composite.<name>.json` per node) and loaded at startup. **A `.nota` file that uses one does not carry the definition with it.** If you send such a graph to a colleague, send that JSON file too (it goes into their `~/.nota/nodes/`).

## 4. Import a Python function as a node

If you have a function of your own, for example a calculation from your field, you can turn it into a node without touching nota's code.

The file [`examples/tutorial/zscore.py`](../../examples/tutorial/zscore.py) holds exactly one function:

```python
import polars as pl

def add_zscore(frame: pl.LazyFrame, *, column: str, name: str = "z") -> pl.LazyFrame:
    """Add a column with the z-score of `column` (distance from the mean, in standard deviations)."""
    c = pl.col(column)
    return frame.with_columns(((c - c.mean()) / c.std()).alias(name))
```

1. **Edit ▸ Import Python Function as Node…** and pick the file.
2. A node **add zscore** appears in a new palette category, **Imported**. Its parts come from the function's signature:
   - the `pl.LazyFrame` argument → an input port named `frame`
   - `column: str`, `name: str = "z"` → two text boxes (`name` pre-filled with its default)
   - the return annotation → the output port
   - the docstring → the Info panel text
3. Wire *Drop missing rows* into it, set `column` to `score`. Run. A new column `z` appears; the first participant (score 46.9) gets `-1.61`.

Rules: exactly one top-level function per file; annotate the arguments (`pl.LazyFrame` for tables, `str`, `int`, `float`, `bool` for settings, `Literal["a", "b"]` for a dropdown). For a column name, define `Column = NewType("Column", object)` in the file and annotate `x: Column` (a one-column picker, filled from the wired table) or `by: list[Column]` (pick several; the function gets a list of names). The file is re-imported every time nota starts (the path is remembered in `~/.nota/nodes/imports.json`), so keep it where it is. Importing runs the file, so only import code you trust.

More about the mechanism, and how built-in nodes are written the same way: [Adding nodes](../adding-nodes.md).

## 5. Import a plot as a node

A plot node is imported the same way. The only difference is what the function returns: a figure instead of a table. The file [`examples/tutorial/scatter_by_group.py`](../../examples/tutorial/scatter_by_group.py) draws a scatter plot with one color per group, using [behaviz](https://pypi.org/project/behaviz/), the plotting library behind nota's own *Plot* nodes.

### Import it and draw

1. **Edit ▸ Import Python Function as Node…** and pick `examples/tutorial/scatter_by_group.py`.
2. A node **scatter by group** appears in the **Imported** category. It has three inputs:
   - `frame`: the table to plot
   - `overrides` (optional): extra styling (more on this below)
   - `figure` (optional): another plot to draw on top of
   It also has four boxes: `x`, `y`, `hue` and `preset` (pre-filled with `default`).
3. Wire *Drop missing rows* into `frame`. Set `x` to `age`, `y` to `score`, `hue` to `group`.
4. Run, then click the node. The plot window opens with one dot per participant: control in one color, treatment in another. **Save…** in that window exports PNG, SVG or PDF, as for the built-in plots.

### Draw on top of another plot

5. Add **Regression plot** (palette category *Plot*). Wire *Drop missing rows* into it and set `x` to `age`, `y` to `score`.
6. Wire the `figure` output of *Regression plot* into the `figure` input of *scatter by group*. (Built-in plots have a second output, `data`: the table they drew.)
7. Run and click *scatter by group*. Its colored dots are now drawn over the regression line and its confidence band, in one figure.

### Change the style

- **`preset`** sets the overall look and the figure size. It can be a built-in name (`default`, `dark`, `paper`, `poster`, `presentation`, `print`) or the full path to a preset `.json` file, for example one from `~/.nota/figure_presets/` (the presets the built-in *Plot* nodes use).
- **`overrides`** changes single settings. Add a **Dict builder** node, add the key `alpha` with the value `0.5`, and wire it into `overrides`. The dots become half transparent. Settings in `overrides` win over everything else.

### Writing your own plot node

Open the file next to this tutorial. The parts that matter:

```python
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
    bv.set_renderer("bokeh")  # nota shows and exports bokeh figures
    ax = figure[1] if isinstance(figure, tuple) else None  # draw on the wired-in plot's axes
    kw = {"hue": hue} if hue else {}
    fig, ax2 = bv.plot_scatter(
        x, y, data=frame.head(10_000).collect(), ax=ax, spec=bv.load_preset(preset), **kw, **(overrides or {})
    )[:2]
    return (figure[0], ax2) if ax is not None else (fig, ax2)
```

To make another plot, copy the file and change four things: the function name, the boxes after `*` (one per setting), the behaviz call (`bv.plot_line`, `bv.plot_bar`, `bv.plot_hist1d`, …), and the docstring. Keep the rest as it is:

| part | why |
|---|---|
| `figure: Figure = None` | makes `figure` an input port. Without the `Figure` annotation it becomes a text box and nothing can be wired into it. |
| `-> Figure` | marks the output as a figure (its port color and the Info panel say so). |
| `x: Column` | a column picker filled from the wired table, instead of a text box. Optional: `str` works too. |
| `bv.set_renderer("bokeh")` | the plot window shows bokeh figures; **Save…** relies on it for PNG/SVG/PDF. |
| return `(figure, axes)` | nota recognizes a plot by this pair. When something was wired into `figure`, return *its* figure, so both plots end up in one picture. |
| `.head(10_000).collect()` | behaviz needs real data, not a lazy table; the cap keeps big tables from freezing the plot. |

The rules of section 4 still apply: one public function per file (name helpers with a leading `_`), keep the file where it is, and only import code you trust. The function can use any package installed in nota's Python environment; behaviz and polars always are.

## Which to use?

| need | use |
|---|---|
| a common table operation | a *Basics* node |
| one-off calculation, you know SQL | **SQL query** |
| one-off calculation, you know Python / polars | **Python** |
| the same steps again and again | **Group into Node** |
| your own function, with its own boxes in the UI | **Import Python Function** |
| a plot type the *Plot* category does not have | **Import Python Function**, returning a figure |

## Stuck?

| symptom | cause |
|---|---|
| SQL: `unable to find column "Group"; valid columns: […]` | column names are case-sensitive; the message lists the real ones |
| Python node: the result is unchanged | the code must leave the new table in `df` |
| `group: more than one output leaves the selection` (status line) | select a chain that ends in a single result, or group in two steps |
| import says `expected exactly one top-level function` | keep helper functions inside the function, or prefix them with `_` |
| imported plot node: clicking it shows a value, not a plot | the function must return the `(figure, axes)` pair from behaviz, with `bv.set_renderer("bokeh")` called first |
| imported plot node: `figure` is a text box, not an input | annotate the parameter: `figure: Figure = None` |
