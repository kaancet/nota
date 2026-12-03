# Tutorial 3: Re-run on new data

**Time:** 10 minutes. **You will:** turn the analysis into a file, run it on next month's data in the app, then run it from the terminal.
**Finished graph:** [`examples/tutorial/03_rerun.nota`](../../examples/tutorial/03_rerun.nota)
**Data:** [`study_jan.csv`](../../examples/tutorial/study_jan.csv) and a second export, [`study_feb.csv`](../../examples/tutorial/study_feb.csv), same columns, new participants.

This is what makes a `.nota` file different from a sequence of clicks in a spreadsheet: it is the *method*, separate from the *data*.

## 1. Build the monthly report

Start a new canvas (or load `examples/tutorial/03_rerun.nota` and skip to step 2). Open `study_jan.csv` with **File ▸ Open Data File…**, then build:

```
Read File ▶ Remove duplicates ▶ Drop missing rows (score) ▶ Summarize with conditions ▶ Preview
```

*Summarize with conditions* works like *Summarize by group* from Tutorial 1, but every metric can look at only some rows. Set `by` to `group` and add four metrics:

| function | column | output name | only where |
|---|---|---|---|
| n (rows) | | `n` | |
| mean | `score` | `mean_score` | |
| mean | `score` | `mean_score_over_30` | `age > 30` |
| percentile 90 | `rt_ms` | `rt_p90` | |

The condition is written like SQL: `age > 30`, `group = 'control' AND age < 40`, `score IS NOT NULL`. It only affects the metric in that row.

Add a **Preview** node at the end (it just shows its input; wire the summary into it). Run. January:

| group | n | mean_score | mean_score_over_30 | rt_p90 |
|---|---|---|---|---|
| control | 19 | 57.45 | 59.08 | 532.6 |
| treatment | 18 | 68.46 | 68.37 | 505.6 |

## 2. Save it

**File ▸ Save…** (⌘S) → `monthly.nota`.

Open it in a text editor if you are curious. It is plain JSON: the nodes, their parameters, the wires and your notes. It does **not** contain your data, only the *path* to the data file. That is why you can send the file to a colleague, or put it under version control, next to the code or paper that uses it.

## 3. Re-run on February's file

1. Drag `study_feb.csv` from Finder/Explorer **onto the Read File node**. Only its `path` changes. (Or use **File ▸ Replace Data File…**, or type the path into the node.)
2. **▶ Run** (⌘R). Replacing the file does not run by itself, so Write nodes don't overwrite last month's output before you are ready.

Dropping a file on empty canvas still creates new nodes. A node that reads one format (*Read CSV*, *Read Excel*, …) refuses other file types; *Read File* takes any supported one.

| group | n | mean_score | mean_score_over_30 | rt_p90 |
|---|---|---|---|---|
| control | 19 | 56.24 | 53.38 | 526.0 |
| treatment | 18 | 70.54 | 69.53 | 519.4 |

Same pipeline, new numbers, no rebuilding. Notice the row counts of *Remove duplicates* and *Drop missing rows* too: if February had unexpectedly many missing scores, you would see it there.

> **If a column was renamed in the new export**, the node that uses it turns red with a message naming the column and listing the real ones. Fix that one node's chips; everything downstream already works.

## 4. Run it without the app

The same engine is a command-line program. From the folder where you have nota installed (`uv run nota …`, or `.venv/bin/nota …` if `nota` is not on your PATH):

```bash
nota run monthly.nota
```

```
n1  source.auto  → frame 41×5  (2.8 ms)
n2  simple.remove_duplicates  → frame 40×5  (9.6 ms)
n3  simple.drop_missing  → frame 37×5  (1.1 ms)
n4  simple.summarize_where  → frame 2×5  (6.3 ms)
n5  sink.preview  → frame 2×5  (41.5 ms)
```

One line per node: shape and time. The exit code is `0` if everything ran, `1` if any node failed, so it works in scripts, cron jobs and CI. On a bad path, for example:

```
node n1 (source.auto) failed: no such file: examples/tutorial/study_mar.csv
n1  source.auto  → ERROR: FileNotFoundError: no such file: …
n2  simple.remove_duplicates  → ERROR: upstream node 'n1' failed
…
```

Useful options:

```bash
nota run monthly.nota --node n4          # only n4 and what it depends on
nota run monthly.nota --json             # the full results (all columns, first 50 rows per table) as JSON
nota run monthly.nota --n 1000           # preview up to 1000 rows per table in --json
```

### Getting results out as files

The CLI prints summaries, not tables. To write a table to disk, end the graph with a **Write CSV** node (palette category *Sink*, or Shift+A and type `write`) and give it a `path`, e.g. `summary_feb.csv`. It writes the *full* table (not just the first 50 rows) whenever the graph runs, in the app or from the terminal, and overwrites the file each time.

Its `separator` defaults to `,`; set it to `;` if your spreadsheet program expects semicolons (common in locales that write decimals with a comma). The same *Sink* category holds **Write Parquet**, **Write Excel**, **Write ODS** and **Write NDJSON** (one JSON object per line); [Tutorial 5](05-excel-workflow.md) uses Write Excel.

### Running it on new files

Give the file on the command line; the `.nota` stays as it is:

```bash
nota run monthly.nota --input study_feb.csv
```

Several files run one after the other (a *batch*):

```bash
nota run monthly.nota --input data/*.csv
```

In a batch, each *Write* node's file gets the input's name appended (`summary.csv` becomes `summary_study_feb.csv`), so runs don't overwrite each other. A file that fails doesn't stop the rest; the exit code is `1` if any failed. Files written by Python nodes are not renamed.

`--input` needs the pipeline to have exactly one file source. To change any parameter, or one of several sources, use `--set node.param=value` (repeatable). The node ids are the first column of the run output; a trailing `•` can be left out:

```bash
nota run monthly.nota --set n1.path=study_feb.csv --set n4.by=group
```

A misspelled node or parameter stops the command (exit code `2`) before anything runs.

## What you learned

- The `.nota` file is the analysis; the data file is an input you swap.
- A node's table is always one click away, so a surprising number is easy to trace upstream.
- The same graph runs in the app and from a terminal.

**Next:** [Tutorial 4: Build your own blocks](04-your-own-blocks.md)
