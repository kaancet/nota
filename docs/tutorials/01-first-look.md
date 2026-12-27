# Tutorial 1: A first look at your data

**Time:** 15 minutes. **You will:** open a file, see what is in it, clean it, summarize it by group, and plot the result.
**Finished graph:** [`examples/tutorial/01_first_analysis.nota`](../../examples/tutorial/01_first_analysis.nota)

## The data

[`examples/tutorial/study_jan.csv`](../../examples/tutorial/study_jan.csv): a made-up study with 40 participants, half *control*, half *treatment*.

| column | meaning |
|---|---|
| `subject` | participant ID |
| `group` | `control` or `treatment` |
| `age` | years |
| `score` | test score (higher is better) |
| `rt_ms` | reaction time in milliseconds |

Like most real exports, it is a bit dirty: some scores are missing and one row appears twice. You will find both problems with nota, not by scrolling through the file.

## 1. Open the file

Start nota. The canvas is empty. Choose **File ▸ Open Data File…** (⌘⇧O; Ctrl+Shift+O on Windows/Linux) and pick `study_jan.csv`. You can also drag the file onto the canvas.

Two nodes appear, already connected and already run:

```
[Read CSV] ──▶ [Profile Data]
```

<!-- screenshot: 01-open.png — the two nodes and the profile table in the Output panel -->

The **Output** panel at the bottom shows the profile: one row per column of your file.

| column | dtype | rows | nulls | null_pct | unique | min | max |
|---|---|---|---|---|---|---|---|
| subject | String | 41 | 0 | 0.0 | 40 | S001 | S040 |
| group | String | 41 | 0 | 0.0 | 2 | control | treatment |
| age | Int64 | 41 | 0 | 0.0 | 24 | 19 | 45 |
| score | Float64 | 41 | **3** | **7.3** | 36 | 40.8 | 86.5 |
| rt_ms | Int64 | 41 | 1 | 2.4 | 33 | 358 | 552 |

Read it:

- 41 rows, but only **40 unique `subject`s**: one participant is in there twice.
- `score` has **3 missing** values (7.3 %). `rt_ms` has 1.
- `dtype` shows that `score` was read as a number and `group` as text. If a number column shows `String`, the file has stray text in it.

Click the **Read CSV** node. The Output panel now shows the raw table (first 50 rows). *Click a node, see its table*: this is how you check every step in nota.

## 2. Remove the duplicate row

Press **Shift+A** with the mouse over the canvas. A search box opens. Type `duplicates` and press Enter on **Remove duplicates**. The node lands where your cursor is.

Wire it: drag from the **output dot** on the right edge of *Read CSV* to the **input dot** (`frame`) on the left edge of *Remove duplicates*. While you drag, the target dot turns green if the connection is allowed and red if not.

> *Read CSV* now feeds two nodes. An output can have as many wires as you like.

Leave `columns` empty (empty means "the whole row must match"), keep `keep = first`, and press **▶ Run** (⌘R). Click the *Remove duplicates* node:

> **40 rows × 5 cols** (was 41)

## 3. Drop rows with a missing score

Add **Drop missing rows** (Shift+A, type `missing`) and wire *Remove duplicates* ▸ *Drop missing rows*.

Click the `columns` field (it says *+ add column*). A list opens with the column names of the table wired into the node; pick `score` and it becomes a chip. (A name that is not in the list can be typed and added with Enter.)

Why only `score`? The analysis is about scores. A missing reaction time should not cost you a participant here. (Leave `columns` empty and nota would drop a row if *any* column is missing.)

Run. **37 rows.**

> Always look at how many rows a cleaning step removed. Here, 1 duplicate and 3 missing scores: exactly what the profile predicted.

## 4. Summarize by group

Add **Summarize by group** and wire *Drop missing rows* into it.

- `by`: add the chip `group`
- `metrics`: one row per statistic. Click **+ metric** and set the rows to `n (rows)`, `mean` of `score`, `sd` of `score`, `sem` of `score`.

Run and click the node:

| group | n | score_mean | score_sd | score_sem |
|---|---|---|---|---|
| control | 19 | 57.45 | 7.47 | 1.71 |
| treatment | 18 | 68.46 | 9.25 | 2.18 |

Behind the rows, the parameter is plain text: `n(), mean(score), sd(score), sem(score)`. Statistics available: `n`, `mean`, `median`, `sum`, `min`, `max`, `sd`, `var`, `sem`, `count` (non-missing), `n_unique`, `missing`, `first`, `last`, `list` (every value of the group as one list), and percentiles (`p90`). Results are named `column_function`; type a name in a row's output field to choose your own.

The treatment group scores about 11 points higher. Is that more than chance? [Tutorial 2](02-compare-groups.md) answers that. First, a picture.

## 5. Plot it

Add **Bar plot** (Shift+A, `bar`). Wire *Summarize by group* into its `frame` input. Set `x` to `group` and `y` to `score_mean`. Run.

Plot nodes show an **Open plot ↗** button. Click it: the interactive figure opens in your browser (hover for values, zoom, save as PNG with the toolbar).

<!-- screenshot: 01-plot.png -->

The two other inputs on the plot node, `overrides` and `figure`, are optional. `figure` takes another plot's output to **overlay** the two in one chart.

## 6. Tidy up and save

- Right-drag on an empty part of the canvas to draw a **region**; release and choose *Group Region* (a labelled coloured box) or *Text Note*. Use them to label the stages: *Load · Inspect · Clean · Summarize*.
- Move nodes around by dragging their title bar. ⌘0 zooms to fit.
- **File ▸ Save…** (⌘S). Name it `first-analysis.nota`.

Your graph should look like this:

```
Read CSV ───┬──▶ Profile Data
            └──▶ Remove duplicates ──▶ Drop missing rows ──▶ Summarize by group ──▶ Bar plot
```

## Things to try

- Add **Sort rows** after *Summarize* with `by` = `score_mean desc`.
- Add **Filter rows** before *Summarize*: column `age`, operator `>=`, value `30`. How do the means change?
- Replace `n()` with `n() as participants`.
- Hover over a parameter name or a port dot: a tooltip explains it. Click a node and read the **Node info** panel on the right.

## Stuck?

| symptom | cause |
|---|---|
| A node has a red border | that node failed: hover it, or click it, to read the error |
| A node has an orange border | an upstream node failed; fix the red one first |
| `no column named 'Score'. Columns: …` | column names are case-sensitive; the message lists the real ones |
| Output panel says *(Run the graph, then click a node)* | press ⌘R first |
| Nothing happens on Run | look at the status line (top left) and `~/.nota/logs/` |

**Next:** [Tutorial 2: Compare two groups](02-compare-groups.md)
