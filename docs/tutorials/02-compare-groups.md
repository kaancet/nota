# Tutorial 2: Compare two groups

**Time:** 15 minutes. **You will:** check that a t-test is appropriate, run it, and read the result.
**Prerequisite:** [Tutorial 1](01-first-look.md) (or load [`examples/tutorial/02_compare_groups.nota`](../../examples/tutorial/02_compare_groups.nota) and skip to step 2).

**The question:** do participants in the *treatment* group score differently from *control*?

The means from Tutorial 1 (57.4 vs 68.5) suggest yes. A statistical test tells you how surprising that gap would be if the groups did not really differ.

## 1. Start from the clean table

Open your Tutorial 1 graph (**File ▸ Load…**, ⌘O). You will build on the node *Drop missing rows* (37 rows: duplicates and missing scores already gone). If you only want the statistics, you can delete *Summarize* and *Bar plot*.

All statistics nodes take one table in their `data` input. Wire *Drop missing rows* into each of the three nodes below. An output can feed any number of nodes.

## 2. Are the scores roughly normal in each group?

A classic t-test assumes this. Add **normality** (palette category *Stats*, or Shift+A and type `normality`).

- `dv` (the measured value): `score`
- `group`: `group`

Run, click the node:

| group | W | pval | normal |
|---|---|---|---|
| control | 0.929 | 0.168 | True |
| treatment | 0.930 | 0.191 | True |

Shapiro–Wilk test per group. A p-value below 0.05 would be evidence against normality (`normal` = False). Both groups pass.

## 3. Is the spread similar in the two groups?

Add **homoscedasticity**: `dv` = `score`, `group` = `group`.

| index | W | pval | equal_var |
|---|---|---|---|
| levene | 0.800 | 0.377 | True |

Levene's test: no evidence that the variances differ.

## 4. Compare the groups

Add **pairwise tests**:

- `dv`: `score`
- `between`: `group`
- leave `parametric` ticked (a t-test)

Run and click it. The output is one row:

| A | B | Parametric | T | dof | alternative | p_unc | BF10 | hedges |
|---|---|---|---|---|---|---|---|---|
| control | treatment | True | −3.97 | 32.7 | two-sided | 0.00037 | 76.5 | −1.29 |

(The table has a few more columns; widen the Output panel or scroll right.)

### Reading it

- **T, dof, p_unc**: the t statistic, its degrees of freedom and the uncorrected p-value. `dof` is 32.7, not a whole number: pingouin applied Welch's correction because the group sizes differ (19 vs 18). *Report: t(32.7) = −3.97, p < .001.*
- **hedges**: the effect size (Hedges' g). The sign comes from the order `A` − `B`: control is lower than treatment. |g| ≈ 1.3 is a large effect.
- **BF10**: Bayes factor in favour of a difference; 76 is strong evidence.
- **Parametric = True**: a t-test. Untick `parametric` in the node and the same node runs a **Mann–Whitney U** test instead (U = 68, p = 0.0018 on this data). Use it when the normality check fails.

> nota shows the *raw table* from pingouin; there is no ready-made sentence for your paper yet. Check each column against the [pingouin documentation](https://pingouin-stats.org) for what to cite.

## 5. Make the check part of the analysis

The three nodes now document, in the graph itself, *why* you chose a t-test. Right-drag around them to draw a region named "Assumptions + test", or add a text note: *"Normality OK (both p > .15), equal variances OK (Levene p = .38) → Welch t-test."* A reader of the `.nota` file sees the reasoning next to the evidence.

Save (⌘S), e.g. as `compare-groups.nota`.

## Things to try

- Other tests for other designs (same pattern: wire the table, name the columns): **anova** (3+ groups), **corr** (two numeric columns), **linear regression**, **chi2 independence**, **rm anova** / **mixed anova** (repeated measures).
- **Two measurements per person** (before/after, in two columns)? Use **ttest** with `x` and `y` set to the two columns and `paired` ticked. For data in *long* format (one row per measurement), first use **Long → wide** to put the two measurements side by side.
- Filter first: add **Filter rows** with `age` `>=` `30` before the tests. Does the result hold in the older half?

## Stuck?

| symptom | cause |
|---|---|
| error is just the name, e.g. `failed: 'Score'` | no such column: names are case-sensitive; pick from the dropdown instead of typing |
| the numbers differ from this tutorial | check the row counts of *Remove duplicates* (40) and *Drop missing rows* (37) |

Good to know: the pingouin tests leave out rows with missing values by themselves, so the result above would be identical without *Drop missing rows*. Keeping the cleaning step in the graph makes the row count visible, which is the point of nota.

**Next:** [Tutorial 3: Re-run on new data](03-rerun-on-new-data.md)
