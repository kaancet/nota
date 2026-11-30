# Examples

Open any of these with **File ▸ Load Example…** (it starts in this folder), or run one headless from the repo root:

```bash
nota run examples/tutorial/01_first_analysis.nota
```

| folder | what | start with |
|---|---|---|
| [`tutorial/`](tutorial) | the finished graph of each [tutorial](../docs/tutorials), plus their data (`study_*.csv`, `shop.xlsx`) and `zscore.py` | the numbered `.nota` files |
| [`advanced/`](advanced) | the same kinds of task built the hard way, by wiring polars expressions: `filterColumn` (Filter with an expression), `groupBy` (group, aggregate, sort), `plotting` (overlay a line on a scatter via the `figure` port), `statistics` (t-test, correlation, Wilcoxon on two columns), plus their data, the tiny `example.csv` (`id, value`) | after you are comfortable with the *Basics* nodes |

## Adding an example

- Author it in the app (**File ▸ Save…**) and put the `.nota` here.
- **Use paths relative to the repo root** (`examples/advanced/example.csv`), never absolute ones: the app and `nota run` both resolve them from the repo root, and an absolute path only works on your machine.
- `tests/test_examples.py` runs every `*.nota` under this folder, subfolders included, and fails on any node error. Update the examples when a node's parameters change.
