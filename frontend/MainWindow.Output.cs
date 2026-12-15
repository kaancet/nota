using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Stream = System.IO.Stream;             // avoid System.IO.Path clashing with the Avalonia Path shape
using StreamReader = System.IO.StreamReader;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;   // Popup
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;    // FuncDataTemplate
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;   // Bitmap (node icons)
using Avalonia.Platform;        // AssetLoader
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Nota;

public partial class MainWindow : Window
{
    // --- output panel rendering ---

    private void RefreshOutput()
    {
        string? id = SoleNode()?.Id;
        JsonElement payload = default;
        bool ran = id is not null && _results.TryGetValue(id, out payload);
        JsonElement shown = ran ? OutputOf(payload, _outPort.GetValueOrDefault(id!)) : default;
        ExportBar.IsVisible = ran && shown.TryGetProperty("type", out JsonElement type) && type.GetString() == "frame";
        Control content = ran
            ? BuildOutput(shown, payload, (id!, _outPort.GetValueOrDefault(id!)))
            : new TextBlock { Text = "(Run the graph, then click a node)", Foreground = ThemeSubtext };
        if (ran && PortToggle(payload, id!) is Control toggle)
        {
            DockPanel.SetDock(toggle, Dock.Top);
            content = new DockPanel { Children = { toggle, content } };
        }
        bool profile = ran && !payload.TryGetProperty("error", out _) && SoleNode()?.Type.Kind == "stats.profile";
        OutputArea.Content = profile && _templates.Count > 0 ? WithQuestions(content) : content;
    }

    // a multi-output node's payload for one port (1.8: primary at top level + `outputs`); no such port -> the primary
    private static JsonElement OutputOf(JsonElement p, string? port) =>
        port is not null && p.TryGetProperty("outputs", out JsonElement outs) && outs.TryGetProperty(port, out JsonElement one)
            ? one : p;

    // Figure | Data above the output of a multi-output node; the choice is kept per node across runs
    private Control? PortToggle(JsonElement p, string id)
    {
        if (!p.TryGetProperty("outputs", out JsonElement outs) || outs.ValueKind != JsonValueKind.Object) return null;
        var ports = outs.EnumerateObject().Select(o => o.Name).ToList();
        string current = _outPort.TryGetValue(id, out string? c) && ports.Contains(c) ? c : ports[0];
        Control toggle = Segmented(ports.Select(n => (char.ToUpper(n[0]) + n[1..], n)).ToArray(), current,
            v => { _outPort[id] = v; RefreshOutput(); });
        toggle.HorizontalAlignment = HorizontalAlignment.Left;
        toggle.Margin = new Thickness(0, 0, 0, 6);
        return toggle;
    }

    // `p`: what to show; `node`: the node's whole payload, which carries its timing and log (1.6);
    // `at`: the node id + port shown, for an array's view controls (1.10)
    private Control BuildOutput(JsonElement p, JsonElement? node = null, (string Id, string? Port)? at = null)
    {
        JsonElement meta = node ?? p;
        Control body;
        if (p.TryGetProperty("error", out JsonElement err))
            body = Scroll(new TextBlock { Text = err.GetString(), Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap });
        else
            body = p.GetProperty("type").GetString() switch
            {
                "frame" => BuildTable(p),   // a DataGrid -> brings its own virtualized scrolling
                "array" => at is { } a ? BuildArrayOutput(p, a.Id, a.Port) : BuildTable(p),
                "expr" => Scroll(new TextBlock { Text = p.GetProperty("repr").GetString(), Foreground = ThemeText, TextWrapping = TextWrapping.Wrap }),
                "html" => Scroll(BuildPlotOutput(p)),
                _ => Scroll(new TextBlock { Text = CellText(p.GetProperty("value")), Foreground = ThemeText, TextWrapping = TextWrapping.Wrap }),
            };

        // wrap body with a header line (shape/ms) on top and the node's captured log on the bottom (1.6)
        var dock = new DockPanel { LastChildFill = true };
        Control? header = BuildHeader(p, meta);
        if (header is not null) { DockPanel.SetDock(header, Dock.Top); dock.Children.Add(header); }
        if (BuildApaLines(p) is Control apa) { DockPanel.SetDock(apa, Dock.Top); dock.Children.Add(apa); }
        if (meta.TryGetProperty("log", out JsonElement logEl) && logEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(logEl.GetString()))
        {
            Control log = BuildLog(logEl.GetString()!);
            DockPanel.SetDock(log, Dock.Bottom);
            dock.Children.Add(log);
        }
        dock.Children.Add(body);
        return dock;
    }

    // pg.* results carry an `apa` column -> show its lines as selectable text, ready to paste into a paper
    private static Control? BuildApaLines(JsonElement p)
    {
        if (!p.TryGetProperty("columns", out JsonElement cols)) return null;
        int i = cols.EnumerateArray().Select(c => c.GetString()).ToList().IndexOf("apa");
        if (i < 0) return null;
        var lines = p.GetProperty("rows").EnumerateArray()
            .Select(row => row[i]).Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()).ToList();
        return lines.Count == 0 ? null : new ScrollViewer
        {
            MaxHeight = 72,   // many pairwise lines scroll instead of squeezing the table out
            Margin = new Thickness(2, 0, 0, 4),
            Content = new SelectableTextBlock { Text = string.Join('\n', lines), Foreground = ThemeText, FontSize = 12, TextWrapping = TextWrapping.Wrap },
        };
    }

    // one grey line: "N rows × M cols · first 50 shown · +K more columns hidden · 1.6 ms"
    private static Control? BuildHeader(JsonElement p, JsonElement meta)
    {
        var parts = new List<string>();
        if (p.TryGetProperty("type", out JsonElement t) && t.GetString() == "frame" && p.TryGetProperty("shape", out JsonElement shp))
        {
            JsonElement[] dims = shp.EnumerateArray().ToArray();
            string rows = dims[0].ValueKind == JsonValueKind.Null ? "?" : dims[0].GetInt32().ToString();
            int cols = dims[1].GetInt32();
            parts.Add($"{rows} rows × {cols} cols");
            if (p.TryGetProperty("truncated", out JsonElement tr) && tr.ValueKind == JsonValueKind.True)
                parts.Add($"first {p.GetProperty("rows").GetArrayLength()} shown");
            int shown = p.GetProperty("columns").GetArrayLength();
            if (cols - shown > 0) parts.Add($"+{cols - shown} more columns hidden");
        }
        else if (t.ValueKind == JsonValueKind.String && t.GetString() == "array")
        {
            // Array · float64 · trial 120 × neuron 64 × time 300 · first 50 rows shown · +100 columns hidden
            var dims = p.GetProperty("dimensions").EnumerateArray().Select(d => d.GetString())
                .Zip(p.GetProperty("shape").EnumerateArray().Select(s => s.GetInt32()), (d, s) => $"{d} {s}");
            parts.Add($"Array · {p.GetProperty("dtype").GetString()} · {string.Join(" × ", dims)}");
            if (p.TryGetProperty("truncated", out JsonElement tr) && tr.ValueKind == JsonValueKind.True)
                parts.Add($"first {p.GetProperty("rows").GetArrayLength()} rows shown");
            if (p.TryGetProperty("columns_hidden", out JsonElement ch) && ch.GetInt32() > 0) parts.Add($"+{ch.GetInt32()} columns hidden");
        }
        if (meta.TryGetProperty("ms", out JsonElement ms) && ms.ValueKind == JsonValueKind.Number) parts.Add($"{ms.GetDouble()} ms");
        return parts.Count == 0 ? null
            : new TextBlock { Text = string.Join(" · ", parts), Foreground = ThemeSubtext, FontSize = 11, Margin = new Thickness(2, 0, 0, 4) };
    }

    // the node's captured stdout + warnings, monospace, in a short scroller docked below the output
    private static Control BuildLog(string text) => new ScrollViewer
    {
        MaxHeight = 90,
        Margin = new Thickness(0, 4, 0, 0),
        Content = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "log", Foreground = ThemeSubtext, FontSize = 10, Margin = new Thickness(2, 0, 0, 1) },
                new TextBlock { Text = text, FontFamily = new FontFamily("Consolas, Menlo, monospace"),
                    FontSize = 11, Foreground = ThemeText, TextWrapping = TextWrapping.Wrap },
            },
        },
    };

    // wrap non-table output so long content scrolls (OutputArea is a bare ContentControl now)
    private static Control Scroll(Control c) => new ScrollViewer
    {
        Content = c,
        Padding = new Thickness(2),
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
    };

    // a plot payload: the plot opens from the "Open plot ↗" button on the node itself
    private static Control BuildPlotOutput(JsonElement p) => new TextBlock
    {
        Text = "Interactive plot ready — use “Open plot ↗” on the node.",
        Foreground = ThemeText,
        TextWrapping = TextWrapping.Wrap,
    };

    // open a plot node's last-run figure in its own window (or nudge the user to run first)
    private void OpenPlotFor(NodeInstance node)
    {
        if (_results.TryGetValue(node.Id, out JsonElement p)
            && p.ValueKind == JsonValueKind.Object
            && p.TryGetProperty("html", out JsonElement h) && h.ValueKind == JsonValueKind.String)
            ShowPlot(node.Id, node.Type.Kind, h.GetString()!);
        else
            SetStatus("run the graph first", StatusKind.Warning);
    }

    // fallback when the web view is unavailable: write the standalone HTML to a temp file, open it in the browser
    private static void OpenHtml(string html)
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nota_plot_{System.Guid.NewGuid():N}.html");
        System.IO.File.WriteAllText(path, html);
        OpenUrl(path);
    }

    // a virtualized DataGrid (rows recycled) instead of a hand-built Grid -> wide/tall frames stay fast.
    // Rows are string[] (cell display text); each column binds to its index.
    private static Control BuildTable(JsonElement p)
    {
        var cols = p.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!).ToList();
        var rows = new List<string[]>();
        foreach (JsonElement r in p.GetProperty("rows").EnumerateArray())
            rows.Add(r.EnumerateArray().Select(CellText).ToArray());

        var dg = new DataGrid
        {
            ItemsSource = rows,
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserSortColumns = false,
            CanUserResizeColumns = true,
            GridLinesVisibility = DataGridGridLinesVisibility.All,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            MaxColumnWidth = 320,
            FontSize = 12,
        };
        // column header = "name  dtype" (dtype from the payload schema); falls back to the bare name.
        bool hasSchema = p.TryGetProperty("schema", out JsonElement schema);
        for (int i = 0; i < cols.Count; i++)
        {
            string head = cols[i];
            if (hasSchema && schema.TryGetProperty(cols[i], out JsonElement dt) && dt.ValueKind == JsonValueKind.String)
                head = $"{cols[i]}  {dt.GetString()}";
            object header = head;
            // an array's column-dimension labels (1.10) -> the header's tooltip, e.g. "phase: pre"
            if (p.TryGetProperty("column_labels", out JsonElement cl) && cl.TryGetProperty(cols[i], out JsonElement labs))
            {
                var tb = new TextBlock { Text = head };
                ToolTip.SetTip(tb, string.Join("\n", labs.EnumerateObject().Select(l => $"{l.Name}: {CellText(l.Value)}")));
                header = tb;
            }
            dg.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding($"[{i}]") });
        }
        return dg;   // row/col counts + "N hidden" now live in the output header (BuildHeader)
    }

}
