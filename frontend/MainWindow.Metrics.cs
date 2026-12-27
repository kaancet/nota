using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Nota;

public partial class MainWindow : Window
{
    // --- metric rows: params with widget "metrics" (Summarize) / "metrics_where" (Summarize with conditions) ---
    // One row per statistic: [function] [column] ✕ / output name / (only where ...). The param stays the
    // backend's text form -- "n(), mean(score), p90(score) as top" (comma-separated) or one metric per
    // line with an optional "where <condition>" -- so saved graphs and the backend are unchanged.
    // Text that the rows cannot express opens in text mode instead of being rewritten.

    private static readonly string[] MetricFns =
        { "n", "mean", "median", "sum", "min", "max", "sd", "var", "sem", "count", "n_unique", "missing", "first", "last", "list", "percentile" };
    private static readonly HashSet<string> NumericMetricFns = new() { "mean", "median", "sum", "sd", "var", "sem", "percentile" };

    private static readonly Regex MetricItem =
        new(@"^(\w+)\s*\(\s*(.*?)\s*\)\s*(?:where\s+(.+?))?\s*(?:\bas\s+(.+?))?$", RegexOptions.IgnoreCase);
    private static readonly Regex PercentileFn = new(@"^p(\d+(?:\.\d+)?)$", RegexOptions.IgnoreCase);

    private sealed class MetricRow
    {
        public string Fn = "mean", Col = "", Pct = "90", Where = "", Alias = "";
    }

    private static string FnLabel(string fn) => fn == "n" ? "n (rows)" : fn;
    private static string FnFromLabel(string label) => label == "n (rows)" ? "n" : label;

    private static bool PctValid(string s, out double v) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v > 0 && v < 100;

    // the column name the backend gives this metric when no "as name" is set
    private static string DefaultMetricName(MetricRow r) =>
        r.Fn == "n" ? "n" : $"{r.Col}_{(r.Fn == "percentile" ? "p" + r.Pct : r.Fn)}";

    // text -> rows; null when some item is outside what the rows can express
    private static List<MetricRow>? ParseMetrics(string? text, bool withWhere)
    {
        var rows = new List<MetricRow>();
        string[] items = withWhere ? Regex.Split(text ?? "", @"[\n;]+") : (text ?? "").Split(',');
        foreach (string raw in items)
        {
            string item = raw.Trim();
            if (item.Length == 0) continue;
            Match m = MetricItem.Match(item);
            if (!m.Success) return null;
            string fn = m.Groups[1].Value.ToLowerInvariant();
            var row = new MetricRow
            {
                Col = m.Groups[2].Value.Trim('"', '\'', ' '),
                Where = m.Groups[3].Success ? m.Groups[3].Value.Trim() : "",
                Alias = m.Groups[4].Success ? m.Groups[4].Value.Trim() : "",
            };
            if (row.Where.Length > 0 && !withWhere) return null;
            Match pm = PercentileFn.Match(fn);
            if (pm.Success) { row.Fn = "percentile"; row.Pct = pm.Groups[1].Value; }
            else if (fn != "percentile" && MetricFns.Contains(fn)) row.Fn = fn;
            else return null;
            rows.Add(row);
        }
        return rows;
    }

    // rows -> text; incomplete rows (no column, bad percentile) are left out until finished
    private static string FormatMetrics(List<MetricRow> rows, bool withWhere)
    {
        var items = new List<string>();
        foreach (MetricRow r in rows)
        {
            string col = r.Col.Trim(), call;
            if (r.Fn == "n") call = "n()";
            else if (col.Length == 0) continue;
            else if (r.Fn == "percentile")
            {
                if (!PctValid(r.Pct.Trim(), out _)) continue;
                call = $"p{r.Pct.Trim()}({col})";
            }
            else call = $"{r.Fn}({col})";
            if (withWhere && r.Where.Trim().Length > 0) call += " where " + r.Where.Trim();
            if (r.Alias.Trim().Length > 0) call += " as " + r.Alias.Trim();
            items.Add(call);
        }
        return string.Join(withWhere ? "\n" : ", ", items);
    }

    private Control MetricsWidget(NodeInstance node, ParamSpec p, Action? refreshLayout)
    {
        bool withWhere = p.Widget == "metrics_where";
        List<MetricRow>? parsed = ParseMetrics(node.Params[p.Name]?.ToString(), withWhere);
        List<MetricRow> rows = parsed ?? new List<MetricRow>();
        bool textMode = parsed is null;   // text the rows can't express: keep it as text

        var label = new TextBlock { Text = p.Name, FontSize = 11, Foreground = ThemeSubtext, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(label, DocTip(p.Doc, p.Name));
        var toggle = new TextBlock
        {
            FontSize = 10, Foreground = ThemeSubtext, TextDecorations = TextDecorations.Underline,
            Cursor = new Cursor(StandardCursorType.Hand), HorizontalAlignment = HorizontalAlignment.Right,
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(label, 0);
        Grid.SetColumn(toggle, 1);
        header.Children.Add(label);
        header.Children.Add(toggle);

        var rowsPanel = new StackPanel { Spacing = 4 };
        var addBtn = new TextBlock
        {
            Text = "+ metric", FontSize = 11, Foreground = ThemeSubtext, Margin = new Thickness(0, 2, 0, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        TextBox raw = CompactBox(node.Params[p.Name]?.ToString() ?? "");
        raw.AcceptsReturn = true;
        raw.TextWrapping = TextWrapping.Wrap;
        raw.MinHeight = 60;
        raw.Height = double.NaN;
        raw.MinWidth = 220;
        raw.FontFamily = new FontFamily("Consolas, Menlo, monospace");
        raw.TextChanged += (_, _) => node.Params[p.Name] = raw.Text ?? "";
        AddEditHistory(raw);

        void Commit() => node.Params[p.Name] = FormatMetrics(rows, withWhere);

        void ApplyMode()
        {
            rowsPanel.IsVisible = addBtn.IsVisible = !textMode;
            raw.IsVisible = textMode;
            toggle.Text = textMode ? "edit as rows" : "edit as text";
        }

        void RenderRows()
        {
            rowsPanel.Children.Clear();
            foreach (MetricRow r in rows.ToList()) rowsPanel.Children.Add(RowView(r));
        }

        Control RowView(MetricRow r)
        {
            var fn = new ComboBox
            {
                ItemsSource = MetricFns.Select(FnLabel).ToList(),
                SelectedItem = FnLabel(r.Fn),   // set before the handler -> no spurious snapshot
                FontSize = 11, MinHeight = 0, Height = 24, MinWidth = 92, Padding = new Thickness(6, 1),
            };
            TextBox pct = CompactBox(r.Pct);
            pct.Width = 40;
            pct.Margin = new Thickness(3, 0, 0, 0);
            ToolTip.SetTip(pct, "percentile, between 0 and 100 (90 = 90th percentile)");
            var col = new AutoCompleteBox
            {
                Text = r.Col, FontSize = 11, MinWidth = 90, MinHeight = 24,
                Background = ThemeField, Foreground = ThemeText,
                BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(3),
                FilterMode = AutoCompleteFilterMode.Contains, MinimumPrefixLength = 0,
                IsTextCompletionEnabled = false, PlaceholderText = "column",
                Margin = new Thickness(3, 0, 3, 0),
            };
            col.Styles.Add(new Style(s => s.OfType<AutoCompleteBox>().Template().OfType<TextBox>())
            {
                Setters =
                {
                    new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Center),
                    new Setter(TextBox.PaddingProperty, new Thickness(6, 1)),
                },
            });
            var remove = new TextBlock
            {
                Text = "✕", FontSize = 11, Foreground = ThemeSubtext, VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            ToolTip.SetTip(remove, "remove this metric");
            TextBox alias = CompactBox(r.Alias);
            TextBox where = CompactBox(r.Where);
            where.PlaceholderText = "only where…  e.g. age > 30";

            void Sync()   // what the row shows depends on its function
            {
                col.IsVisible = r.Fn != "n";
                pct.IsVisible = r.Fn == "percentile";
                pct.Foreground = PctValid(r.Pct.Trim(), out _) ? ThemeText : Brushes.IndianRed;
                alias.PlaceholderText = "→ " + (r.Fn != "n" && r.Col.Trim().Length == 0 ? "output name" : DefaultMetricName(r));
            }

            fn.SelectionChanged += (_, _) =>
            {
                Snapshot();
                r.Fn = FnFromLabel(fn.SelectedItem as string ?? "mean");
                Commit(); Sync(); refreshLayout?.Invoke();
            };
            pct.TextChanged += (_, _) => { r.Pct = pct.Text ?? ""; Commit(); Sync(); };
            col.TextChanged += (_, _) => { r.Col = col.Text ?? ""; Commit(); Sync(); };
            alias.TextChanged += (_, _) => { r.Alias = alias.Text ?? ""; Commit(); };
            where.TextChanged += (_, _) => { r.Where = where.Text ?? ""; Commit(); };
            AddEditHistory(pct);
            AddEditHistory(col, () => col.Text ?? "");
            AddEditHistory(alias);
            AddEditHistory(where);

            col.GotFocus += (_, _) =>   // suggestions: the connected table's columns, numeric ones only for numeric functions
            {
                List<KeyValuePair<string, string>> cols = FetchInputSchema(node);
                bool numericOnly = NumericMetricFns.Contains(r.Fn);
                List<string> names = cols.Where(c => !numericOnly || DtypeFamily(c.Value) is 0 or 1).Select(c => c.Key).ToList();
                col.ItemsSource = names;
                col.PlaceholderText = cols.Count > 0 ? "column"
                    : "connect a table to see its columns";
                if (names.Count > 0)
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => col.IsDropDownOpen = true);
            };
            remove.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                Snapshot();
                rows.Remove(r);
                Commit(); RenderRows(); refreshLayout?.Invoke();
            };

            var fnCell = new StackPanel { Orientation = Orientation.Horizontal, Children = { fn, pct } };
            var line1 = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            Grid.SetColumn(fnCell, 0);
            Grid.SetColumn(col, 1);
            Grid.SetColumn(remove, 2);
            line1.Children.Add(fnCell);
            line1.Children.Add(col);
            line1.Children.Add(remove);

            var view = new StackPanel { Spacing = 2, Children = { line1, alias } };
            if (withWhere) view.Children.Add(where);
            view.Children.Add(new Border { Height = 1, Background = Brush("#22808080"), Margin = new Thickness(0, 3, 0, 0) });
            Sync();
            return view;
        }

        addBtn.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            Snapshot();
            rows.Add(new MetricRow());
            Commit(); RenderRows(); refreshLayout?.Invoke();
        };
        toggle.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (!textMode)
            {
                Commit();
                raw.Text = node.Params[p.Name]?.ToString() ?? "";
                textMode = true;
            }
            else
            {
                List<MetricRow>? back = ParseMetrics(raw.Text, withWhere);
                if (back is null)
                {
                    SetStatus("metrics: can't show this text as rows (expected function(column) [where …] [as name])", StatusKind.Warning);
                    return;
                }
                rows.Clear();
                rows.AddRange(back);
                RenderRows();
                textMode = false;
            }
            ApplyMode();
            refreshLayout?.Invoke();
        };

        RenderRows();
        ApplyMode();
        return new StackPanel { Spacing = 3, Margin = new Thickness(0, 2, 0, 2), Children = { header, rowsPanel, addBtn, raw } };
    }
}
