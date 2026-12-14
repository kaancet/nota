using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Directory = System.IO.Directory;
using File = System.IO.File;
using IOPath = System.IO.Path;   // Path is also an Avalonia shape

namespace Nota;

public partial class MainWindow : Window
{
    // --- question templates (docs/TEMPLATES.md): examples/templates/*.json are graphs with {slot} blanks.
    // Filling them in copies ordinary nodes onto the canvas, wired to the user's table. ---

    // pick: "number" = a numeric column, "order" = a numeric or date column, "groups" = a column with min..max
    // distinct values, "subject" = the id column of a repeated-measures design, "columns" = one or more columns.
    // A slot not every variant has is optional. order = the button's place in the row.
    private sealed record TemplateSlot(string name, string label, string pick, int min = 0, int max = 0);
    private sealed record QuestionTemplate(string button, List<TemplateSlot> slots, string result,
                                   List<SavedNode> nodes, List<SavedEdge> edges, List<SavedBox>? boxes = null,
                                   int order = 100);
    private sealed record Filled(QuestionTemplate Template, Dictionary<string, string> Columns, string? Warning);

    private readonly List<QuestionTemplate> _templates = new();
    private bool _asking;   // the native menu stays clickable behind the dialog

    private void InitTemplates()
    {
        string dir = IOPath.Combine(_backend!.RepoDir, "examples", "templates");
        foreach (string file in Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").Order().ToArray() : Array.Empty<string>())
        {
            try
            {
                QuestionTemplate t = JsonSerializer.Deserialize<QuestionTemplate>(File.ReadAllText(file))!;
                var ids = t.nodes.Select(n => n.id).ToHashSet();
                if (t.button is null || t.slots is null || !ids.Contains("src") || !ids.Contains(t.result)
                    || t.edges.Any(e => !ids.Contains(e.sourceId) || !ids.Contains(e.targetId)))
                    throw new FormatException("needs button, slots, a 'src' node, and edges/result that name its nodes");
                _templates.Add(t);
            }
            catch (Exception ex) { SetStatus($"bad template {IOPath.GetFileName(file)}: {ex.Message}", StatusKind.Warning); }
        }
        var ordered = _templates.OrderBy(t => t.order).ToList();
        _templates.Clear();
        _templates.AddRange(ordered);

        NativeMenu? menu = AllMenuItems(NativeMenu.GetMenu(this)).FirstOrDefault(i => i.Header == "Add Analysis")?.Menu;
        foreach (string button in _templates.Select(t => t.button).Distinct())
        {
            var item = new NativeMenuItem($"{button}…");
            item.Click += (_, _) => AddAnalysis(button);
            menu?.Items.Add(item);
        }
    }

    // "What do you want to know?" above a Profile result
    private Control WithQuestions(Control output)
    {
        var row = new WrapPanel
        {
            Children =
            {
                new TextBlock { Text = "What do you want to know?", FontSize = 12, Foreground = ThemeText,
                                Margin = new Thickness(0, 0, 8, 4), VerticalAlignment = VerticalAlignment.Center },
            },
        };
        foreach (string button in _templates.Select(t => t.button).Distinct())
        {
            var b = new Button { Content = button, FontSize = 11, CornerRadius = new CornerRadius(11),
                                 Padding = new Thickness(10, 2), Margin = new Thickness(0, 0, 6, 4) };
            b.Click += (_, _) => AddAnalysis(button);
            row.Children.Add(b);
        }
        DockPanel.SetDock(row, Dock.Top);
        return new DockPanel { Children = { row, output } };
    }

    private async void AddAnalysis(string button)
    {
        if (_asking) return;
        _asking = true;
        try
        {
            if (_nodes.Count == 0) await PickDataFile();
            if (_nodes.Count == 0) return;
            if (AnalysisTable() is not { } table)
            {
                SetStatus("select the node whose table you want to analyse", StatusKind.Warning);
                return;
            }
            NodeInstance? profile = SoleNode() is { Type.Kind: "stats.profile" } p ? p : null;
            JsonElement schema = Query(table).GetProperty("schema");
            if (await AskTemplate(button, table, schema) is not { } filled) return;
            InsertTemplate(filled.Template, table, filled.Columns, profile);
            if (filled.Warning is not null) SetStatus(filled.Warning, StatusKind.Warning);
        }
        catch (Exception ex) { SetStatus($"{button}: {ex.Message}", StatusKind.Error); }
        finally { _asking = false; }
    }

    // what to analyse: the table feeding the selected Profile, else the selected node's table, else the only source
    private (NodeInstance Node, string Output)? AnalysisTable()
    {
        NodeInstance? sel = SoleNode();
        if (sel?.Type.Kind == "stats.profile")
            return _edges.FirstOrDefault(e => e.TargetId == sel.Id) is { } edge
                ? (_nodes.First(n => n.Id == edge.SourceId), edge.SourceOut) : null;
        if (sel is not null)
            return sel.Type.Outputs.FirstOrDefault(o => o.Type == "frame") is { } port ? (sel, port.Name) : null;
        var sources = _nodes.Where(n => n.Type.Kind.StartsWith("source.", StringComparison.Ordinal)).ToList();
        return sources.Count == 1 ? (sources[0], sources[0].Type.Outputs[0].Name) : null;
    }

    // preview a throwaway chain of Basics nodes hung on the table; nothing is added to the canvas
    private JsonElement Query((NodeInstance Node, string Output) table, params (string Kind, object Params)[] steps)
    {
        var nodes = new List<object>(GraphNodes(_nodes));
        (string id, string output) = (table.Node.Id, table.Output);
        for (int i = 0; i < steps.Length; i++)
        {
            var inputs = new { frame = new[] { new[] { id, output } } };
            (id, output) = ($"__q{i}", "out");
            nodes.Add(new { id, kind = steps[i].Kind, @params = steps[i].Params, inputs });
        }
        JsonElement response = BackendRequest("preview", new { graph = new { nodes }, node_id = id })
            ?? throw new InvalidOperationException("backend not connected");
        if (response.TryGetProperty("error", out JsonElement top))
            throw new InvalidOperationException(top.GetProperty("message").GetString());
        JsonElement result = response.GetProperty("result");
        if (result.TryGetProperty("error", out JsonElement error))
            throw new InvalidOperationException(error.GetString());
        return result;
    }

    private static (string, object) DropMissing(IEnumerable<string> columns) =>
        ("simple.drop_missing", new { columns = string.Join(", ", columns) });

    // the groups the analysis will really see (rows with a blank removed), with their sizes
    private List<(string Name, long N)> Groups((NodeInstance, string) table, string group, IEnumerable<string> used) =>
        Query(table, DropMissing(used), ("simple.summarize", new { by = group, metrics = "n()" }))
            .GetProperty("rows").EnumerateArray().Select(r => (CellText(r[0]), r[1].GetInt64())).ToList();

    private long Rows((NodeInstance, string) table, params (string Kind, object Params)[] steps) =>
        Query(table, steps.Append(("simple.summarize", new { by = "", metrics = "n()" })).ToArray())
            .GetProperty("rows")[0][0].GetInt64();

    // repeated measures: how many subjects appear in every group, out of how many
    private (long Complete, long Total) Subjects((NodeInstance, string) table, string subject, string group,
                                                 IEnumerable<string> used, int groups)
    {
        long complete = Rows(table, DropMissing(used),
            ("simple.summarize", new { by = subject, metrics = $"n_unique({group}) as __levels" }),
            ("simple.filter", new { column = "__levels", @operator = "==", value = groups.ToString() }));
        long total = Query(table, DropMissing(used),
            ("simple.summarize", new { by = "", metrics = $"n_unique({subject})" })).GetProperty("rows")[0][0].GetInt64();
        return (complete, total);
    }

    // the form: one picker per slot, nothing pre-selected
    private async Task<Filled?> AskTemplate(string button, (NodeInstance, string) table, JsonElement schema)
    {
        var variants = _templates.Where(t => t.button == button).ToList();
        var slots = variants.SelectMany(t => t.slots).DistinctBy(s => s.name).ToList();
        // column-list params are split on commas and trimmed, so such names can't be passed through
        var all = schema.EnumerateObject().Select(c => (c.Name, Type: c.Value.GetString()!)).ToList();
        var nameable = all.Where(c => !c.Name.Contains(',') && c.Name == c.Name.Trim()).ToList();
        var usable = nameable.Where(c => !Regex.IsMatch(c.Type, "^(List|Array|Struct|Object)")).ToList();

        var body = new StackPanel { Margin = new Thickness(16), Spacing = 8, Width = 380 };
        var pickers = new Dictionary<string, SelectingItemsControl>();
        TextBlock Note(string text = "") => new() { Text = text, FontSize = 11, Foreground = ThemeSubtext, TextWrapping = TextWrapping.Wrap };
        var info = Note();   // what the choice means for the rows
        var message = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap };
        // several columns are passed on as "a, b", in table order
        string? Chosen(string slot) => pickers[slot] is not ListBox list ? pickers[slot].SelectedItem as string
            : list.SelectedItems is { Count: > 0 } picked ? string.Join(", ", list.Items.OfType<string>().Where(picked.Contains)) : null;

        void ShowInfo()
        {
            message.Text = "";
            info.Text = "";
            try
            {
                if (slots.FirstOrDefault(s => s.pick == "groups") is { } grouping && Chosen(grouping.name) is { } column)
                {
                    var found = Groups(table, column, pickers.Keys.Select(Chosen).OfType<string>().Distinct());
                    info.Text = $"{found.Count}{(found.Count >= 50 ? "+" : "")} group(s): "
                        + string.Join(" · ", found.Take(8).Select(g => $"{g.Name} ({g.N})")) + (found.Count > 8 ? " · …" : "");
                }
                if (slots.FirstOrDefault(s => s.pick == "columns") is { } must && Chosen(must.name) is { } needed)
                    info.Text = $"{Rows(table, DropMissing(new[] { needed }))} of {Rows(table)} rows have a value in all of these.";
            }
            catch (Exception ex) { message.Text = ex.Message; }
        }

        foreach (TemplateSlot slot in slots)
        {
            string types = slot.pick switch
            {
                "number" => "^(Int|UInt|Float|Decimal)",
                "order" => "^(Int|UInt|Float|Decimal|Date)",   // plots cannot draw Time
                _ => "",
            };
            var names = (slot.pick == "columns" ? nameable : usable)
                .Where(c => Regex.IsMatch(c.Type, types)).Select(c => c.Name).ToList();
            SelectingItemsControl picker = slot.pick == "columns"
                ? new ListBox { ItemsSource = names, SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle, MaxHeight = 180 }
                : new ComboBox { ItemsSource = names, PlaceholderText = "choose a column" };
            picker.HorizontalAlignment = HorizontalAlignment.Stretch;
            pickers[slot.name] = picker;
            var label = new TextBlock { Text = slot.label, TextWrapping = TextWrapping.Wrap };
            if (variants.All(t => t.slots.Any(s => s.name == slot.name)))
                body.Children.Add(label);
            else   // optional: tick to use it
            {
                var use = new CheckBox { Content = label };
                picker.IsEnabled = false;
                use.IsCheckedChanged += (_, _) =>
                {
                    picker.IsEnabled = use.IsChecked == true;
                    if (!picker.IsEnabled) picker.SelectedIndex = -1;
                };
                body.Children.Add(use);
            }
            body.Children.Add(picker);
            if (names.Count == 0)
                body.Children.Add(Note(slot.pick == "order"
                    ? "No number or date column. Dates read as text? Add Change type, then ask from that node."
                    : "No suitable column. Numbers read as text? Add Change type, then ask from that node."));
            if (slot.pick is "groups" or "columns") body.Children.Add(info);
            picker.SelectionChanged += (_, _) => ShowInfo();
        }
        bool onlyLists = slots.All(s => s.pick == "columns");
        if ((onlyLists ? nameable : usable).Count < all.Count)
            body.Children.Add(Note(onlyLists ? "Not offered: names with a comma or outer spaces."
                                             : "Not offered: list columns, and names with a comma or outer spaces."));

        var ok = new Button { Content = "Add steps", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        body.Children.Add(message);
        body.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, ok },
        });
        var dlg = new Window
        {
            Title = button, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = body,
        };
        cancel.Click += (_, _) => dlg.Close();
        ok.Click += (_, _) =>
        {
            try
            {
                var asked = pickers.Where(kv => kv.Value.IsEnabled).Select(kv => kv.Key).ToList();
                if (asked.FirstOrDefault(s => Chosen(s) is null) is { } empty)
                {
                    message.Text = $"Choose a column for: {slots.First(s => s.name == empty).label}";
                    return;
                }
                var columns = asked.ToDictionary(s => s, s => Chosen(s)!);
                if (columns.Values.Distinct().Count() < columns.Count)
                {
                    message.Text = "Each question needs a different column.";
                    return;
                }
                if (Rows(table, DropMissing(columns.Values)) == 0)   // every template drops blank rows first
                {
                    message.Text = "No row has a value in all of the chosen columns.";
                    return;
                }
                var candidates = variants.Where(t => t.slots.Select(s => s.name).ToHashSet().SetEquals(asked)).ToList();
                var counts = slots.Where(s => s.pick == "groups" && asked.Contains(s.name))
                    .ToDictionary(s => s.name, s => Groups(table, columns[s.name], columns.Values).Count);
                QuestionTemplate? match = candidates.FirstOrDefault(t =>
                    t.slots.Where(s => s.pick == "groups").All(s => counts[s.name] >= s.min && counts[s.name] <= s.max));
                if (match is null)
                {
                    var wanted = candidates.SelectMany(t => t.slots).Where(s => s.pick == "groups").ToList();
                    message.Text = wanted.Count == 0 ? "No template fits these choices."
                        : $"{counts.Values.First()} group(s) found; this needs {wanted.Min(s => s.min)} to {wanted.Max(s => s.max)}.";
                    return;
                }

                string? warning = null;
                if (match.slots.FirstOrDefault(s => s.pick == "subject") is { } id
                    && match.slots.FirstOrDefault(s => s.pick == "groups") is { } grouping)
                {
                    (long complete, long total) = Subjects(table, columns[id.name], columns[grouping.name], columns.Values, counts[grouping.name]);
                    if (complete < 2)
                    {
                        message.Text = $"Only {complete} of {total} '{columns[id.name]}' values appear in every group. Is it the subject column?";
                        return;
                    }
                    if (complete < total) warning = $"{total - complete} of {total} subjects lack a group: left out of the tests";
                }
                dlg.Close(new Filled(match, columns, warning));
            }
            catch (Exception ex) { message.Text = ex.Message; }
        };
        return await dlg.ShowDialog<Filled?>(this);
    }

    // copy the template below what is already there, wire it to the table, run it
    private void InsertTemplate(QuestionTemplate t, (NodeInstance Node, string Output) table,
                                Dictionary<string, string> columns, NodeInstance? profile)
    {
        var steps = t.nodes.Where(n => n.id != "src").ToList();
        if (steps.FirstOrDefault(n => _allTypes.All(x => x.Kind != n.kind)) is { } unknown)
        {
            SetStatus($"template needs node '{unknown.kind}', which this backend lacks", StatusKind.Error);
            return;
        }
        string Fill(string s) => Regex.Replace(s, @"\{(\w+)\}", m => columns.GetValueOrDefault(m.Groups[1].Value, m.Value));

        Snapshot();   // one undo step for the whole template
        NodeCanvas.UpdateLayout();
        double left = table.Node.X;
        double top = NodeCanvas.Children.OfType<Border>().Where(b => b.Tag is NodeInstance or GroupBox or TextNote)
            .Max(b => Canvas.GetTop(b) + b.Bounds.Height) + 60;
        // positions count from the template's own top-left corner, so a saved graph can be used as it is
        var boxes = t.boxes ?? new();
        double x0 = steps.Select(n => n.x).Concat(boxes.Select(b => b.x)).Min();
        double y0 = steps.Select(n => n.y).Concat(boxes.Select(b => b.y)).Min();
        var added = steps.ToDictionary(n => n.id, n => AddNode(
            _allTypes.First(x => x.Kind == n.kind), left + n.x - x0, top + n.y - y0, $"n{_nextId++}•",
            n.@params.ToDictionary(kv => kv.Key, kv =>
                kv.Value is JsonElement { ValueKind: JsonValueKind.String } v ? Fill(v.GetString()!) : kv.Value),
            n.collapsed));
        NodeCanvas.UpdateLayout();

        // node sizes depend on their widgets: push columns right and nodes down until nothing overlaps
        var stacks = new List<List<SavedNode>>();   // nodes less than 150 apart sideways share a column
        foreach (SavedNode n in steps.OrderBy(n => n.x))
        {
            if (stacks.Count == 0 || n.x - stacks[^1][0].x > 150) stacks.Add(new());
            stacks[^1].Add(n);
        }
        var columnX = new Dictionary<double, double>();   // template x -> canvas x
        double right = double.MinValue;
        foreach (List<SavedNode> column in stacks)
        {
            double x = Math.Max(left + column[0].x - x0, right + 40), bottom = double.MinValue;
            columnX[column[0].x] = x;
            foreach (NodeInstance n in column.OrderBy(s => s.y).Select(s => added[s.id]))
            {
                Border box = NodeBox(n)!;
                (n.X, n.Y) = (x, Math.Max(n.Y, bottom + 30));
                Canvas.SetLeft(box, n.X);
                Canvas.SetTop(box, n.Y);
                bottom = n.Y + box.Bounds.Height;
                right = Math.Max(right, x + box.Bounds.Width);
            }
        }
        NodeCanvas.UpdateLayout();   // wires need the dots' final positions

        WithoutChipRefresh(() =>
        {
            foreach (SavedEdge e in t.edges)
            {
                bool fromTable = e.sourceId == "src";
                Shape? from = FindDot(fromTable ? table.Node : added[e.sourceId], fromTable ? table.Output : e.sourceOut, isInput: false);
                Shape? to = FindDot(added[e.targetId], e.targetIn, isInput: true);
                if (from is not null && to is not null) AddWire(from, to);
            }
        });
        double reach = 0;
        foreach (SavedBox b in boxes)
        {
            double bx = columnX.GetValueOrDefault(b.x, left + b.x - x0), by = top + b.y - y0;
            if (b.type == "text") AddTextNote(bx, by, b.w, b.h, Fill(b.name));
            else AddBox(bx, by, b.w, b.h, Fill(b.name), b.colorIdx);
            reach = Math.Max(reach, bx + b.w);
        }

        ZoomToFit(added.Values.ToList(), added.Values.Min(n => n.Y) - top, reach);
        // only the new steps (and the Profile they came from): running everything could re-fire Write nodes
        _ = RunAll(profile is null ? added.Values : added.Values.Append(profile));
        if (NodeBox(added[t.result]) is { } result) SelectNode(result, additive: false);
    }
}
