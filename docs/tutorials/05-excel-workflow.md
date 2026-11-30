# Tutorial 5: An Excel workflow

**Time:** 20 minutes. **You will:** load a workbook with several sheets, clean it, look things up across sheets, build a pivot table, and get the result back into Excel.
**Finished graph:** [`examples/tutorial/05_excel.nota`](../../examples/tutorial/05_excel.nota)
**Data:** [`examples/tutorial/shop.xlsx`](../../examples/tutorial/shop.xlsx), three sheets:

| sheet | content |
|---|---|
| `Orders` | 61 order lines: `order_id`, `date`, `customer_id`, `product`, `qty`, `unit_price` |
| `Customers` | 8 customers: `customer_id`, `name`, `region` |
| `Notes` | a text note (we will ignore it) |

**The job:** revenue per region per month, as a table you can paste into a report. The workbook has the usual problems: two orders with no quantity, and one order from a customer who is not on the customer sheet.

Prerequisite: [Tutorial 1](01-first-look.md) (opening files, wiring, running).

## What you already know, in nota's words

| in Excel | in nota |
|---|---|
| a sheet | a table; one **Read** node per sheet |
| `=B2*C2` filled down | **Add column** |
| filter dropdown | **Filter rows** |
| blank cells | **Drop missing rows** / **Fill missing** |
| `VLOOKUP` / `XLOOKUP` | **Join tables** |
| pivot table | **Summarize by group**, then **Long → wide** |
| the edit you can't remember making | none: every step is a node you can click |

## 1. Open the workbook

**File ▸ Open Data File…** (⌘⇧O) and pick `shop.xlsx`.

nota reads the **first sheet** (`Orders`) and profiles it:

| column | dtype | rows | nulls | unique | min | max |
|---|---|---|---|---|---|---|
| order_id | Int64 | 61 | 0 | 61 | 1001 | 1999 |
| date | **Date** | 61 | 0 | 48 | 2025-01-01 | 2025-03-31 |
| customer_id | String | 61 | 0 | **9** | C01 | C99 |
| product | String | 61 | 0 | 3 | Doohickey | Widget |
| qty | Int64 | 61 | **2** | 18 | 1 | 19 |
| unit_price | Float64 | 61 | 0 | 3 | 4.5 | 12.0 |

Three things to notice before touching anything:

- `date` arrived as a real **Date**, because the cells are date-formatted in Excel. (If a date column shows `String`, the cells are text; use **Change type** → `date`, with a format such as `%d/%m/%Y`, to convert.)
- `qty` has 2 empty cells.
- `customer_id` has 9 distinct values, but the `Customers` sheet will have only 8 customers. Somebody is missing; you will see who in step 5.

> **Row counts:** node headers show `? rows` for tables of more than 50 rows (the preview only fetches 50). Use *Profile Data*, or a *Summarize* with `n()`, when you need an exact count.

## 2. Read the second sheet

Opening a file picks the first sheet only. For any other sheet, press **Shift+A**, type `excel` and add the **excel** node (category *Source*; it lives in the advanced tier, which is why it is not in the palette by default; search finds it anyway. A second result, *read excel*, is the raw polars version; use the simpler one).

- `path`: the same `shop.xlsx` (copy it from the *Read File* node)
- `sheet_name`: `Customers`

Run; click it: **8 rows × 3 cols** (`customer_id`, `name`, `region`). A wrong sheet name gives `no matching sheet found when sheet_name is '…'`. Leave `sheet_name` empty for the first sheet.

Every sheet you need is its own node reading the same file. The `Notes` sheet is simply never loaded.

## 3. Clean the orders

Wire *Read File* ▸ **Drop missing rows**, with `columns` = `qty`. Two rows go, 59 are left (wire a *Profile Data* to it to see the count).

> Why not just fill the gaps with 0? An unknown quantity is not a quantity of zero. Whether to drop or fill is your decision, and now it is visible in the graph.

## 4. Add calculated columns

Add two **Add column** nodes in a row after *Drop missing rows*:

| `name` | `expression` |
|---|---|
| `revenue` | `qty * unit_price` |
| `month` | `strftime(date, '%Y-%m')` |

Click the second one: every order now has `revenue` and a `month` such as `2025-02`.

Expressions are written **SQL-style, not Excel-style**: no `=`, no cell references, just column names.

| Excel | here |
|---|---|
| `=B2*C2` | `qty * unit_price` |
| `=IF(E2>10,"big","small")` | `CASE WHEN qty > 10 THEN 'big' ELSE 'small' END` |
| `=TEXT(B2,"yyyy-mm")` | `strftime(date, '%Y-%m')` |
| `AND`, `OR` | `AND`, `OR` |

Text goes in **single** quotes. Column names with spaces go in double quotes: `"unit price" * qty`.

## 5. Look up the customer (VLOOKUP)

Add **Join tables**. Wire the cleaned orders (the `month` node) into `left` and the `excel` node (Customers) into `right`.

- `on`: `customer_id`
- `how`: `left`

`left` means: *keep every order, add customer details where there is a match*. Run and look at the result: `name` and `region` are now columns of the order table.

Now find the person who was missing: wire a **Profile Data** node to the join (or scroll the table) and look at `region`: **1 missing**, for order 1999 from customer `C99`, who is not on the `Customers` sheet.

How you join decides what happens to that order:

| `how` | order 1999 |
|---|---|
| `left` | kept, with an empty `region` |
| `inner` | **silently dropped**; your totals are now lower than the orders sheet |
| `anti` | the *only* rows you get: a ready-made list of orders with no matching customer |

Excel would show `#N/A` and you would notice. Here, check the row count and the profile. Keep `left`, then add **Fill missing** with `columns` = `region`, `how` = `value`, `value` = `Unknown`. The order stays in the report, labelled.

## 6. Build the pivot table

**Step A: the totals.** **Summarize by group**:

- `by`: `region`, `month`
- `metrics`: **sum** of `revenue`, output name `revenue`

→ 10 rows, one per region and month (the `Unknown` region has just one month).

**Step B: sort.** **Sort rows** with `by` = `region, month`. (Pivoting spreads values in the order they first appear, so unsorted input gives unsorted month columns.)

**Step C: spread the months into columns.** **Long → wide**:

- `index`: `region`
- `names_from`: `month`
- `values_from`: `revenue`
- `aggregate`: `sum`

Add a **Preview** node at the end if you want a clear end point. The result:

| region | 2025-01 | 2025-02 | 2025-03 |
|---|---|---|---|
| North | 541.5 | 426.5 | 561.25 |
| South | 728.0 | 319.5 | 602.75 |
| Unknown | 0.0 | 13.5 | 0.0 |
| West | 767.5 | 448.5 | 664.0 |

That is your pivot table: rows = region, columns = month, values = sum of revenue. Change the question without rebuilding: use `product` instead of `region` in the `by` and `index` boxes for revenue by product; leave `by` empty in *Summarize* for one grand total; replace `sum` with `mean` or `n` for average order value or order counts.

For a chart of the same numbers, wire the output of step A into a **Bar plot** (`x` = `month`, `y` = `revenue`), as in Tutorial 1.

## 7. Get it back into Excel

Add **Write Excel** (palette category *Sink*, or Shift+A and type `write`) and wire *Long → wide* into it:

- `path`: where the workbook goes, e.g. `/Users/you/Documents/revenue_by_region.xlsx`. Use an absolute path.
- `sheet_name`: `Revenue` (default `Sheet1`)

Run, and the workbook appears with one sheet holding the pivot table.

Things to know:

- Writing is part of running: **every run overwrites the file**, including while you are still editing the graph. On Windows, Excel will refuse to let nota write while the file is open in Excel, so close it first.
- One node writes one sheet of one file. Two Write Excel nodes with the same `path` do not add up to a two-sheet workbook; the second replaces the first.
- The whole table is collected in memory, and a sheet holds at most 1,048,576 rows.
- Only values are written: no number formats, column widths or colours.

Check it the way a reader would: read the file back with an **excel** node (`sheet_name` = `Revenue`).

Other formats from the same *Sink* category: **Write CSV** (Excel opens `.csv` directly; set `separator` to `;` for locales that expect it), **Write ODS** (LibreOffice / OpenOffice spreadsheet, same two boxes as Write Excel), **Write NDJSON** and **Write Parquet**.

## 8. Next quarter

Save the graph (⌘S). Next quarter's export arrives with the same sheet names and columns: click *Read File*, change its `path` (and the path of the `excel` node), press ⌘R. *Write Excel* runs again and replaces the report file. You can also use `nota run` from the terminal, as in [Tutorial 3](03-rerun-on-new-data.md). The sheet names must match exactly, since the `Customers` node asks for that name.

## What nota reads and writes in a workbook, and what it does not

| | |
|---|---|
| ✔ | cell **values**, including the last calculated result of formulas |
| ✔ | dates, numbers, text, booleans, with types per column |
| ✔ | any sheet by name (`excel` node), first sheet by default (Open Data File, Read File) |
| ✔ | OpenDocument spreadsheets (`.ods`) the same way as `.xlsx`: Open Data File, Read File and the `excel` node all read them |
| ✔ | writing `.xlsx` (Write Excel) and `.ods` (Write ODS): values only, one sheet per node |
| ✘ | formulas themselves, formatting, colours, charts, merged-cell layout, in either direction |
| ✘ | **title rows above the header.** Row 1 of the sheet is taken as the header, so a report with a title in A1 and headings in row 3 loads with columns named `Quarterly report 2025` and `__UNNAMED__1`. Delete the rows above the header in Excel first |
| ✘ | Word-processor files (`.odt`, `.docx`): nota works on tables only |

## Stuck?

| symptom | cause |
|---|---|
| `no such file: …` | wrong path; copy it from the *Read File* node |
| columns called `__UNNAMED__1` | there are title rows above the header (see above) |
| a number column reads as `String` | some cells hold text such as `"12 units"` or `"n/a"`; use **Change type** → `decimal` with `invalid` = `make missing`, then look at what became missing |
| the pivot columns are in a strange order | sort before **Long → wide** (step 6B) |
| `no such column`-style errors in Join | `on` must exist, spelled identically, in both tables; rename first with **Rename columns** |
