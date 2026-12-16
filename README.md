![nota-logo](/frontend/Assets/logo.ico)

# nota

**Node-based data analysis you can read, check and re-run.**
Load a table, build the analysis as a graph of steps, and see the result of *every* step as you go. Save the graph as a small `.nota` file and run it again on next month's data. Everything runs on your machine; your data never leaves it.

<!-- screenshot: hero.png — canvas with source → profile → clean → summarize → plot, output table open -->

nota is built on:
- [polars](https://pola.rs) for handling data,
- [pingouin](https://pingouin-stats.org) for statistics,
- [bokeh](https://bokeh.org/) (through [behaviz](https://behaviz.readthedocs.io/en/latest/)) for plotting,
- COMING SOON! [xarray](https://docs.xarray.dev/en/stable/index.html) for handling multi-dimensional data

> **Status: in development (0.3).** The app works but still in development phase. Expect rough edges and please report them.

---

## Why nota

The name nota comes from the combination of *node* and *data*. **Nota** also means a musical note in Turkish, so you can think of it as composing data analysis pipelines. 

The idea behind nota is to have a visual tool to create data analysis pipelines that vare reproducible and easy to follow through.

- **Every step is visible.** Click any node and see its table. No more asking "what did that script do to my data?".
- **The analysis is a file.** A `.nota` file is the pipeline. Open it, change the input file and run.
- **Local.** No account, no upload, no network access.
- **Scales.** Millions of rows are fine (lazy polars execution)(for now previews show the first 50 rows)
- **Simple first, powerful when needed.** The *Basics* nodes (filter, sort, add column, summarize, join, …) are one self-contained step each: text boxes and dropdowns, no wiring of expressions. Behind them sit ~680 polars operations, SQL and Python nodes for when you need more.
- **Extensible.** You can turn a plain Python function into a node. You can also create multi-node-into-single nodes by selection of nodes and reuse them.

## Install

### Installer

You can find the latest zipped version in the [Releases](https://github.com/kaancet/nota/releases)

### From source code

You need:

- Python 3.10+ and [uv](https://docs.astral.sh/uv/) (or pip)
- the [.NET 9 SDK](https://dotnet.microsoft.com/download) (for the Avalonia desktop app)

```bash
git clone <repo-url> nota && cd nota
uv sync --extra viz --extra io      # backend: polars, pingouin, behaviz (+ Excel reading, plot helpers)
cd frontend && dotnet run -c Release
```

On macOS, `scripts/make_app.sh` builds a `Nota.app` launcher you can double-click (it still runs from this checkout).

The app starts the Python backend from `.venv` automatically. If it cannot find it, set `NOTA_REPO` (the checkout) and/or `NOTA_PYTHON` (the interpreter) before launching.

## 60-second tour

1. **File ▸ Open Data File…** (⌘⇧O / Ctrl+Shift+O) or drag a file onto the canvas. Supported: CSV, TSV, Parquet, JSON-lines, Arrow/Feather, Excel (first sheet; set `sheet_name` for another, see [tutorial 5](docs/tutorials/05-excel-workflow.md)).
   > when directly opening a data file nota automatically adds the reader for that format (*Read CSV*, *Read Excel*, …) and a *Profile Data* node and runs them: you see every column's type, missing values and range straight away.
2. Add steps from the **palette** on the left: double-click a card, drag it onto the canvas, or press **Shift+A** to search.
3. **Wire** them: drag from a node's output dot (right) to the next node's input dot (left). When a node is highlighted with green it means the data types match, if it's red, it means a type mismatch.
4. Fill in the node's boxes. Column names autocomplete from the table wired into the node.
5. **▶ Run** (⌘R). Click any node to see its output in the bottom panel; click a node and press ⌘⇧R to run only up to it.
6. **File ▸ Save…** (⌘S) writes a `.nota` file.

New to it? Follow the tutorials; each takes 10–15 minutes and uses a small dataset that ships in this repo.

## Tutorials

| | | |
|---|---|---|
| [1. A first look at your data](docs/tutorials/01-first-look.md) | Open a file, profile it, clean it, summarize by group, plot | Open Data File, Profile, Remove duplicates, Drop missing, Summarize, Bar plot |
| [2. Compare two groups](docs/tutorials/02-compare-groups.md) | Check assumptions and run a t-test | Normality, Homoscedasticity, Pairwise tests |
| [3. Re-run on new data](docs/tutorials/03-rerun-on-new-data.md) | Save the analysis, swap the file, run it from the terminal | Save/Load, Summarize with conditions, `nota run` |
| [4. Build your own blocks](docs/tutorials/04-your-own-blocks.md) | SQL and Python nodes, group nodes into a reusable one, import a function or a plot | SQL query, Python, Group into Node |
| [5. An Excel workflow](docs/tutorials/05-excel-workflow.md) | Multi-sheet workbook → lookup → pivot table → back to Excel | Excel reading, Add column, Join tables, Long → wide |

The finished graph of each tutorial is in [`examples/tutorial/`](examples/tutorial) (File ▸ Load Example…).

## Command line

The same engine runs without the app, for scripts, cron and CI:

```bash
nota run analysis.nota               # one summary line per node; exit code 1 if any node failed
nota run analysis.nota --node n5     # only this node and what it depends on
nota run analysis.nota --json        # full results as JSON
```

(`uv run nota …`, or `.venv/bin/python -m nota …`, if `nota` is not on your PATH.)

The installed app has the same command built in, so re-running needs no source checkout. Call its backend with `run`:

```bash
/Applications/Nota.app/Contents/Resources/backend/nota-server run analysis.nota --input new_data.csv   # macOS
Nota/backend/nota-server.exe run analysis.nota                                                        # Windows
Nota/backend/nota-server run analysis.nota                                                            # Linux
```

## Node families

| Family | What it is for |
|---|---|
| **Basics** | Filter, sort, drop/fill missing, remove duplicates, add / keep / remove / rename columns, change type, summarize (with conditions and percentiles), wide↔long, join, stack, date parts and time since, cut into ranges, rank, running / rolling statistics, random sample, pivot table with totals. Start here. |
| **Source / Sink** | Read files, or a whole folder of CSVs at once (drop the folder on the canvas); preview a table; plots (line, scatter, bar, histogram, …); write files. |
| **Stats** | ~35 pingouin tests: t-test, ANOVA, correlations, regression, normality, effect sizes, … Each outputs a table. |
| **Transform** | SQL query and Python nodes: the escape hatch. |
| **Expression, Logic, String, Date, …** | The advanced tier: polars expressions as wires. *Edit ▸ Nodes ▸ Show All Nodes* reveals all ~680 operations. |

## Your own nodes

- **Group into Node** (⌘G): select a few nodes, name the result, choose which parameters to expose. It appears in the palette under *User generated* and is saved to `~/.nota/nodes/`.
- **Import Python Function as Node…** (Edit menu): pick a `.py` file with one function; its signature becomes ports and parameters.
- Built-in nodes are also plain functions: see [docs/adding-nodes.md](docs/adding-nodes.md).

## Keyboard & mouse

| | |
|---|---|
| Shift+A | search and add a node at the cursor |
| ⌘K | find a node already on the canvas |
| ⌘R / ⌘⇧R | run all / run up to the selected node |
| ⌘N / ⌘S / ⌘O / ⌘⇧O | new / save / load / open data file |
| ⌘Z / ⌘⇧Z, ⌘C / ⌘V | undo / redo, copy / paste nodes |
| ⌘G | group selected nodes into one new node |
| ⌘0 | zoom to fit |
| Delete | delete selected nodes, wires, notes |
| scroll | zoom at the cursor |
| middle-drag or ⌘-drag | pan |
| drag on empty canvas | box-select |
| right-drag on empty canvas | draw a labelled group region or text note |

(⌘ is Ctrl on Windows and Linux.)



## Files and folders

| | |
|---|---|
| `*.nota` | a saved analysis (JSON: nodes, wires, parameters, notes) |
| `~/.nota/nodes/` | your grouped nodes |
| `~/.nota/logs/` | one backend log per session; look here first if something misbehaves (**Help ▸ Reveal Logs**). For a bug report, **Help ▸ Copy Diagnostics** |

## For developers

- `nota/` Python backend (`nodes/` builtins, `core/` engine, `server.py` JSON-lines protocol over stdio)
- `frontend/` Avalonia (.NET 9) desktop app
- Tests: `uv sync --extra dev && .venv/bin/pytest` (see [tests/README.md](tests/README.md))

## License

GPL-3.0, see [LICENSE](LICENSE).
