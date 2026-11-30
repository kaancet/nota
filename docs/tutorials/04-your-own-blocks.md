# Tutorial 4: Build your own blocks

**Time:** 15 minutes. **You will:** use SQL and Python inside a graph, turn your cleaning steps into one reusable node, and import a Python function as a node.
**Prerequisite:** [Tutorial 1](01-first-look.md). Start from that graph, or open `study_jan.csv` and build *Read File ▶ Remove duplicates ▶ Drop missing rows (score)*.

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

Run to check you get the same 37 rows. Next month, drag *Read File ▶ Clean study data ▶ …* instead of rebuilding three nodes.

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

Rules: exactly one top-level function per file; annotate the arguments (`pl.LazyFrame` for tables, `str`, `int`, `float`, `bool` for settings). The file is re-imported every time nota starts (the path is remembered in `~/.nota/nodes/imports.json`), so keep it where it is. Importing runs the file, so only import code you trust.

More about the mechanism, and how built-in nodes are written the same way: [Adding nodes](../adding-nodes.md).

## Which to use?

| need | use |
|---|---|
| a common table operation | a *Basics* node |
| one-off calculation, you know SQL | **SQL query** |
| one-off calculation, you know Python / polars | **Python** |
| the same steps again and again | **Group into Node** |
| your own function, with its own boxes in the UI | **Import Python Function** |

## Stuck?

| symptom | cause |
|---|---|
| SQL: `unable to find column "Group"; valid columns: […]` | column names are case-sensitive; the message lists the real ones |
| Python node: the result is unchanged | the code must leave the new table in `df` |
| `group: more than one output leaves the selection` (status line) | select a chain that ends in a single result, or group in two steps |
| import says `expected exactly one top-level function` | keep helper functions inside the function, or prefix them with `_` |
