using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Nota;

public partial class MainWindow
{
    // an array payload (1.10): Rows / Columns dimension pickers and one position selector per other dimension
    // above the grid. A change asks the backend for another view of the array it kept from the last run
    // (array_view: never a run) and stores it as this node's result, so the view survives clicking away and back.
    // ponytail: every change rebuilds the panel, so typing a multi-digit position loses focus after each digit;
    // rebuild only the grid if that gets annoying.
    private Control BuildArrayOutput(JsonElement p, string id, string? port)
    {
        var dims = p.GetProperty("dimensions").EnumerateArray().Select(d => d.GetString()!).ToList();
        var shape = p.GetProperty("shape").EnumerateArray().Select(s => s.GetInt32()).ToList();
        JsonElement view = p.GetProperty("view");
        string rows = view.GetProperty("rows").GetString()!;
        string? cols = view.GetProperty("columns").ValueKind == JsonValueKind.String ? view.GetProperty("columns").GetString() : null;
        var index = view.GetProperty("index").EnumerateObject().ToDictionary(o => o.Name, o => o.Value.GetInt32());

        void Show(string r, string? c, Dictionary<string, int> idx)
        {
            JsonElement? res = BackendRequest("array_view", new { node_id = ScopePrefix + id, @out = port, rows = r, columns = c, index = idx });
            if (res is null) return;   // busy or no backend: BackendRequest already said so
            if (!res.Value.TryGetProperty("result", out JsonElement v))
            {
                string msg = res.Value.TryGetProperty("error", out JsonElement e) && e.TryGetProperty("message", out JsonElement m)
                    ? m.GetString() ?? "" : "";
                SetStatus($"array view: {msg}", StatusKind.Warning);
                return;
            }
            StoreView(id, port, v);
            RefreshOutput();
        }

        Control Labeled(string text, Control c) => new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Margin = new Thickness(0, 0, 14, 4),
            Children = { new TextBlock { Text = text, Foreground = ThemeSubtext, FontSize = 11, VerticalAlignment = VerticalAlignment.Center }, c },
        };
        ComboBox DimBox(string current, System.Action<string> picked)
        {
            var box = new ComboBox { ItemsSource = dims, SelectedItem = current, FontSize = 11, MinWidth = 90 };
            box.SelectionChanged += (_, _) => { if (box.SelectedItem is string d && d != current) picked(d); };
            return box;
        }

        var bar = new WrapPanel();
        // picking the dimension the other dropdown holds swaps the two
        bar.Children.Add(Labeled("Rows", DimBox(rows, d => Show(d, d == cols ? rows : cols, index))));
        if (cols is not null)
            bar.Children.Add(Labeled("Columns", DimBox(cols, d => Show(d == rows ? cols : rows, d, index))));
        JsonElement at = view.GetProperty("at");
        foreach (string d in dims.Where(d => d != rows && d != cols))
        {
            var num = new NumericUpDown
            {
                Minimum = 0, Maximum = shape[dims.IndexOf(d)] - 1, Value = index.GetValueOrDefault(d),
                Increment = 1, FormatString = "0", FontSize = 11, MinWidth = 100,
            };
            num.ValueChanged += (_, e) => { if (e.NewValue is decimal v) Show(rows, cols, new Dictionary<string, int>(index) { [d] = (int)v }); };
            string value = at.TryGetProperty(d, out JsonElement a) ? a.GetString() ?? "" : "";
            var eq = new TextBlock { Text = $"= {value}", Foreground = ThemeSubtext, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            bar.Children.Add(Labeled(d, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { num, eq } }));
        }
        DockPanel.SetDock(bar, Dock.Top);
        return new DockPanel { Children = { bar, BuildTable(p) } };
    }

    // put an array_view result where the shown payload was; the node's ms/log and its other ports stay
    private void StoreView(string id, string? port, JsonElement view)
    {
        if (!_results.TryGetValue(id, out JsonElement old)) return;
        JsonObject node = JsonNode.Parse(old.GetRawText())!.AsObject();
        bool primary = true;
        if (node["outputs"] is JsonObject outs && outs.Count > 0)
        {
            string first = outs.First().Key, key = port ?? first;
            if (outs.ContainsKey(key)) outs[key] = JsonNode.Parse(view.GetRawText());
            primary = key == first;   // the top level mirrors the primary port (1.8)
        }
        if (primary)
            foreach (JsonProperty f in view.EnumerateObject()) node[f.Name] = JsonNode.Parse(f.Value.GetRawText());
        using JsonDocument doc = JsonDocument.Parse(node.ToJsonString());
        _results[id] = doc.RootElement.Clone();
    }
}
