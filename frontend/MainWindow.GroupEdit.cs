using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Nota;

public partial class MainWindow : Window
{
    // --- group editor (_misc/MASTER-PLAN.md M7c): enter a group by swapping what the canvas shows ---
    // Enter: stash the parent graph + its undo stacks, load the group's inner graph onto the same canvas.
    // Leave: write the canvas back into the group's definition (_groups), reload the parent.
    // The interface (inputs/outputs) lives in the definition, so undo inside a group restores it with the canvas.
    // ponytail: one level only (no nested groups, D7); a stack so nesting can come later.

    private sealed record GroupScope(string Kind, string InstanceId, string ParentJson, List<string> Undo, List<string> Redo,
                                     Dictionary<string, JsonElement> ParentResults, JsonElement ParentRunDoc,
                                     double Zoom, double PanX, double PanY, List<(bool Input, string Old, string New)> Renames,
                                     string Before = "");

    private readonly List<GroupScope> _scopes = new();
    private GroupScope? Scope => _scopes.Count > 0 ? _scopes[^1] : null;
    private const string Plus = "+";   // the Group Input/Output socket that adds an interface item when wired

    private static bool IsGroupIo(string kind) => kind is "io.group_input" or "io.group_output";

    // node types on load: Group Input/Output get their sockets from the open group's interface
    private NodeType? TypeOf(string kind) =>
        Scope is not null && IsGroupIo(kind) ? GroupIoType(kind == "io.group_input") : _allTypes.FirstOrDefault(t => t.Kind == kind);

    private JsonObject GroupDef(string kind) => JsonNode.Parse(_groups[kind].GetRawText())!.AsObject();

    private static JsonArray FaceList(JsonObject def, bool inputs)
    {
        JsonObject face = def["interface"] as JsonObject ?? (JsonObject)(def["interface"] = new JsonObject());
        string side = inputs ? "inputs" : "outputs";
        return face[side] as JsonArray ?? (JsonArray)(face[side] = new JsonArray());
    }

    private static List<string> FaceNames(JsonObject def, bool inputs) =>
        FaceList(def, inputs).Select(x => x!["name"]!.GetValue<string>()).ToList();

    // Group Input: one output per interface input; Group Output: one input per interface output. Types come from
    // the group node's own schema (the backend derives them from the inner wires); plus the + socket.
    private NodeType GroupIoType(bool input)
    {
        string kind = Scope!.Kind;
        NodeType? inst = _allTypes.FirstOrDefault(t => t.Kind == kind);
        JsonArray list = FaceList(GroupDef(kind), input);
        var ports = list.Select(x =>
        {
            string n = x!["name"]!.GetValue<string>();
            string doc = x["doc"]?.GetValue<string>() ?? "";
            string type = input
                ? inst?.Inputs.FirstOrDefault(p => p.Name == n)?.Type ?? (inst?.Params.Any(p => p.Name == n) == true ? "scalar" : "any")
                : inst?.Outputs.FirstOrDefault(p => p.Name == n)?.Type ?? "any";
            return new Port(n, type, Variadic: false, Optional: true, Doc: doc);
        }).ToList();
        ports.Add(new Port(Plus, "any", false, true, input ? "drag to a port or param: adds a group input"
                                                          : "drag an output here: adds a group output"));
        return input
            ? new NodeType("io.group_input", "Group Input", "IO", "all", "The group's inputs, as the group node receives them.",
                           new(), ports, new())
            : new NodeType("io.group_output", "Group Output", "IO", "all", "What the group node gives out.",
                           ports, new(), new());
    }

    // double-click a group node (or Tab with it selected)
    private void EnterGroup(NodeInstance inst)
    {
        string kind = inst.Type.Kind;
        if (_busy) { SetStatus("busy — wait for the run to finish", StatusKind.Warning); return; }
        if (Scope is not null) { SetStatus("groups inside groups are not supported yet", StatusKind.Warning); return; }
        if (!_groups.ContainsKey(kind)) { SetStatus("a library group can't be edited here yet", StatusKind.Warning); return; }
        if (GroupDef(kind)["edges"] is not JsonArray)
        {
            SetStatus("this group's definition has no `edges` (not in .nota form): can't open it", StatusKind.Warning);
            return;
        }
        _scopes.Add(new GroupScope(kind, inst.Id, SerializeGraph(), new(_undo), new(_redo), _results, _lastRunDoc,
                                   _zoom.ScaleX, _pan.X, _pan.Y, new()));
        _undo.Clear();
        _redo.Clear();
        LoadInner();
        _scopes[^1] = Scope! with { Before = CanvasDef() };   // what leaving compares against: same form, real edits only
        ZoomToFit(_nodes.ToList());
        UpdateBreadcrumb();
        SetStatus($"editing {GroupDef(kind)["name"]} · Shift+Tab or Main (top left) to leave", StatusKind.Neutral);
    }

    private void OnLeaveGroup(object? sender, RoutedEventArgs e) => LeaveGroup();

    private void LeaveGroup()
    {
        if (Scope is not GroupScope s) return;
        if (_busy) { SetStatus("busy — wait for the run to finish", StatusKind.Warning); return; }
        bool changed = CanvasDef() != s.Before;
        if (changed) CommitGroup(GroupDef(s.Kind), reload: false);
        string parent = ParentWithGroups(s);
        int lost = LostWires(JsonSerializer.Deserialize<SavedGraph>(parent)!, s.Kind, GroupDef(s.Kind));
        _scopes.RemoveAt(_scopes.Count - 1);

        _restoring = true;
        try { LoadGraph(parent); } finally { _restoring = false; }
        _undo.Clear(); _undo.AddRange(s.Undo);
        _redo.Clear(); _redo.AddRange(s.Redo);
        if (changed) { _undo.Add(s.ParentJson); _redo.Clear(); }   // one "edit group" step in the parent (R6)
        else { _results = s.ParentResults; _lastRunDoc = s.ParentRunDoc; RefreshHighlights(); RefreshOutput(); }   // nothing changed: keep the last run (Q5: runs inside are dropped)
        _zoom.ScaleX = _zoom.ScaleY = s.Zoom;
        _pan.X = s.PanX;
        _pan.Y = s.PanY;
        UpdateBreadcrumb();
        string left = $"left {GroupDef(s.Kind)["name"]}" + (changed ? " · group updated" : "");
        if (lost > 0) SetStatus($"{left} · {lost} outside wire(s) removed (deleted inputs/outputs)", StatusKind.Warning);
        else SetStatus(left, StatusKind.Neutral);
    }

    // the parent's wires on this group's nodes whose input/output is gone from the interface: LoadGraph skips them
    private static int LostWires(SavedGraph parent, string kind, JsonObject def)
    {
        List<string> ins = FaceNames(def, true), outs = FaceNames(def, false);
        var ids = parent.nodes.Where(n => n.kind == kind).Select(n => n.id).ToHashSet();
        return parent.edges.Count(e => (ids.Contains(e.targetId) && !ins.Contains(e.targetIn))
                                    || (ids.Contains(e.sourceId) && !outs.Contains(e.sourceOut)));
    }

    // the open group's inner graph onto the canvas (enter, and after every interface change)
    private void LoadInner()
    {
        JsonObject def = GroupDef(Scope!.Kind);
        var doc = new SavedGraph(SaveVersion, def["nodes"].Deserialize<List<SavedNode>>() ?? new(),
                                 def["edges"].Deserialize<List<SavedEdge>>() ?? new(), null, new(_groups));
        _restoring = true;
        try { LoadGraph(JsonSerializer.Serialize(doc)); } finally { _restoring = false; }
    }

    // canvas + `def` (name/doc/interface) -> the group's definition; the backend checks it and re-types the group node
    private void CommitGroup(JsonObject def, bool reload)
    {
        def["nodes"] = JsonSerializer.SerializeToNode(CanvasNodes());
        def["edges"] = JsonSerializer.SerializeToNode(CanvasEdges());
        AddGroup(Scope!.Kind, JsonSerializer.SerializeToElement(def));
        if (reload) LoadInner();
    }

    // the open group's definition with the canvas as its graph, as text: compared on leave to see if anything changed
    private string CanvasDef()
    {
        JsonObject d = GroupDef(Scope!.Kind);
        d["nodes"] = JsonSerializer.SerializeToNode(CanvasNodes());
        d["edges"] = JsonSerializer.SerializeToNode(CanvasEdges());
        return d.ToJsonString();
    }

    private List<SavedNode> CanvasNodes() =>
        _nodes.Select(n => new SavedNode(n.Id, n.Type.Kind, n.X, n.Y, new(n.Params), n.Collapsed)).ToList();

    private List<SavedEdge> CanvasEdges() => _edges.Where(e => e.SourceOut != Plus && e.TargetIn != Plus)
        .Select(e => new SavedEdge(e.SourceId, e.SourceOut, e.TargetId, e.TargetIn)).ToList();

    // --- M7d: inline a group node (Run inside a group, Alt+G) ---

    // ids of inner nodes in the graph that runs while inside a group ("" at the top level)
    private string ScopePrefix => Scope is null ? "" : Scope.InstanceId + "/";

    // what the backend runs (and chips ask about): the canvas, or inside a group the whole file with the group node
    // you entered through inlined, so inner nodes get its real data (R2). `targets` + their ancestors only, if given.
    // ponytail: other nodes of the same group run its last committed definition, not the canvas.
    private object ScopedDoc(IEnumerable<NodeInstance>? targets = null)
    {
        if (Scope is not GroupScope s) return BuildGraphDoc(targets is null ? null : WithAncestors(targets));
        SavedGraph root = JsonSerializer.Deserialize<SavedGraph>(ParentWithGroups(s))!;
        string pre = ScopePrefix;
        (SavedGraph g, _) = Inline(root, s.InstanceId, CanvasNodes(), CanvasEdges(), GroupDef(s.Kind), id => pre + id, place: false);
        HashSet<string>? keep = targets?.Select(n => pre + n.Id).ToHashSet();
        for (int before = -1; keep is not null && before != keep.Count;)
        {
            before = keep.Count;
            keep.UnionWith(g.edges.Where(e => keep.Contains(e.targetId)).Select(e => e.sourceId).ToList());
        }
        return new
        {
            nodes = g.nodes.Where(n => keep is null || keep.Contains(n.id)).Select(n => (object)new
            {
                id = n.id, kind = n.kind, @params = n.@params,
                inputs = g.edges.Where(e => e.targetId == n.id).GroupBy(e => e.targetIn)
                                .ToDictionary(k => k.Key, k => k.Select(e => new[] { e.sourceId, e.sourceOut }).ToList()),
            }).ToList(),
            groups = g.groups,
        };
    }

    // `g` with group node `instId` replaced by the group's inner nodes (`inner`/`innerEdges`, Group I/O dropped):
    // a Group Input wire takes the group node's incoming wires on that input, else its value (else the interface
    // default) goes into the inner param; a Group Output wire takes the group node's outgoing wires on that output.
    // `newId` names the inner nodes; `place` centres them on the group node. Returns the outside wires dropped
    // because their output isn't wired inside (Q3).
    // ponytail: an input wired straight to an output passes only wires, not a value.
    private static (SavedGraph, int Dropped) Inline(SavedGraph g, string instId, List<SavedNode> inner, List<SavedEdge> innerEdges,
                                                    JsonObject def, Func<string, string> newId, bool place)
    {
        SavedNode inst = g.nodes.First(n => n.id == instId);
        var gi = inner.Where(n => n.kind == "io.group_input").Select(n => n.id).ToHashSet();
        var go = inner.Where(n => n.kind == "io.group_output").Select(n => n.id).ToHashSet();
        List<SavedNode> body = inner.Where(n => !gi.Contains(n.id) && !go.Contains(n.id)).ToList();
        var ids = body.ToDictionary(n => n.id, n => newId(n.id));
        double dx = place && body.Count > 0 ? inst.x - body.Average(n => n.x) : 0;
        double dy = place && body.Count > 0 ? inst.y - body.Average(n => n.y) : 0;
        var added = body.Select(n => n with { id = ids[n.id], x = n.x + dx, y = n.y + dy, @params = new(n.@params) })
                        .ToDictionary(n => n.id);
        List<SavedNode> nodes = g.nodes.Where(n => n.id != instId).Concat(added.Values).ToList();
        List<SavedEdge> into = g.edges.Where(e => e.targetId == instId).ToList();
        List<SavedEdge> outOf = g.edges.Where(e => e.sourceId == instId).ToList();
        List<SavedEdge> edges = g.edges.Where(e => e.targetId != instId && e.sourceId != instId).ToList();
        var defaults = FaceList(def, true).ToDictionary(x => x!["name"]!.GetValue<string>(), x => x!["default"]);
        var used = new HashSet<string>();   // group outputs wired inside

        foreach (SavedEdge e in innerEdges)
        {
            bool fromGi = gi.Contains(e.sourceId), toGo = go.Contains(e.targetId);
            if ((!fromGi && !ids.ContainsKey(e.sourceId)) || (!toGo && !ids.ContainsKey(e.targetId))) continue;
            var srcs = fromGi ? into.Where(w => w.targetIn == e.sourceOut).Select(w => (w.sourceId, w.sourceOut)).ToList()
                              : new() { (ids[e.sourceId], e.sourceOut) };
            var tgts = toGo ? outOf.Where(w => w.sourceOut == e.targetIn).Select(w => (w.targetId, w.targetIn)).ToList()
                            : new() { (ids[e.targetId], e.targetIn) };
            if (toGo) used.Add(e.targetIn);
            if (fromGi && srcs.Count == 0 && !toGo)
            {
                object? v = inst.@params.TryGetValue(e.sourceOut, out object? pv) && pv is not null ? pv
                          : defaults.GetValueOrDefault(e.sourceOut) is JsonNode dn ? dn.Deserialize<JsonElement>() : null;
                if (v is not null) added[ids[e.targetId]].@params[e.targetIn] = v;
            }
            foreach (var s in srcs)
                foreach (var t in tgts)
                    edges.Add(new SavedEdge(s.Item1, s.Item2, t.Item1, t.Item2));
        }
        return (g with { nodes = nodes, edges = edges }, outOf.Count(w => !used.Contains(w.sourceOut)));
    }

    // Cmd+Shift+G: the selected group nodes become their inner nodes again (one undo step); definitions stay in the file (Q2)
    private void OnUngroup(object? sender, EventArgs e)
    {
        if (Scope is not null) { SetStatus("ungroup: leave the group first (Shift+Tab)", StatusKind.Warning); return; }
        List<NodeInstance> sel = _selNodes.Select(b => b.Tag).OfType<NodeInstance>()
                                          .Where(n => n.Type.Kind.StartsWith("composite.")).ToList();
        if (sel.Count == 0) { SetStatus("ungroup: select a group node first", StatusKind.Warning); return; }
        if (sel.Any(n => !_groups.ContainsKey(n.Type.Kind) || GroupDef(n.Type.Kind)["edges"] is not JsonArray))
        {
            SetStatus("ungroup: a library group can't be ungrouped here yet", StatusKind.Warning);
            return;
        }
        Snapshot();
        SavedGraph g = BuildSavedGraph();
        int before = g.nodes.Count, dropped = 0;
        foreach (NodeInstance inst in sel)
        {
            JsonObject def = GroupDef(inst.Type.Kind);
            (g, int d) = Inline(g, inst.Id, def["nodes"].Deserialize<List<SavedNode>>() ?? new(),
                                def["edges"].Deserialize<List<SavedEdge>>() ?? new(), def, _ => $"n{_nextId++}•", place: true);
            dropped += d;
        }
        _restoring = true;
        try { LoadGraph(JsonSerializer.Serialize(g)); } finally { _restoring = false; }
        string msg = $"ungrouped {sel.Count} group node(s) · {g.nodes.Count - before + sel.Count} nodes back";
        if (dropped > 0) SetStatus($"{msg} · {dropped} wire(s) dropped (output not wired inside)", StatusKind.Warning);
        else SetStatus(msg, StatusKind.Success);
    }

    // the parent graph with the current groups and this group's renames (its nodes' wires and param values follow)
    private string ParentWithGroups(GroupScope s)
    {
        SavedGraph doc = JsonSerializer.Deserialize<SavedGraph>(s.ParentJson)!;
        JsonObject def = GroupDef(s.Kind);
        var ids = doc.nodes.Where(n => n.kind == s.Kind).Select(n => n.id).ToHashSet();
        foreach ((bool input, string old, string now) in s.Renames)
        {
            List<string> names = FaceNames(def, input);
            if (!names.Contains(now) || names.Contains(old)) continue;   // undone since, or renamed again
            if (input)
                foreach (SavedNode n in doc.nodes.Where(n => ids.Contains(n.id) && n.@params.ContainsKey(old)))
                {
                    n.@params[now] = n.@params[old];
                    n.@params.Remove(old);
                }
            for (int i = 0; i < doc.edges.Count; i++)
            {
                SavedEdge e = doc.edges[i];
                if (input && ids.Contains(e.targetId) && e.targetIn == old) doc.edges[i] = e with { targetIn = now };
                if (!input && ids.Contains(e.sourceId) && e.sourceOut == old) doc.edges[i] = e with { sourceOut = now };
            }
        }
        return JsonSerializer.Serialize(doc with { groups = new Dictionary<string, JsonElement>(_groups) }, SaveOpts);
    }

    // the whole file, also while inside a group: what Save writes and the unsaved-work check compares
    private SavedGraph RootGraph()
    {
        if (Scope is null) return BuildSavedGraph();
        CommitGroup(GroupDef(Scope.Kind), reload: false);
        return JsonSerializer.Deserialize<SavedGraph>(ParentWithGroups(_scopes[0]))!;
    }

    // a new file replaces everything: no group stays open
    private void DropScopes()
    {
        _scopes.Clear();
        UpdateBreadcrumb();
    }

    private void UpdateBreadcrumb()
    {
        Breadcrumb.IsVisible = Scope is not null;
        if (Scope is not null) BreadcrumbGroup.Text = GroupDef(Scope.Kind)["name"]?.GetValue<string>() ?? Scope.Kind;
    }

    // a wire just made to/from a + socket becomes a new interface item, named from the other end
    private void AfterWire(PortRef src, PortRef tgt)
    {
        if (Scope is null) return;
        bool fromPlus = src.Node.Type.Kind == "io.group_input" && src.Port.Name == Plus;
        bool toPlus = tgt.Node.Type.Kind == "io.group_output" && tgt.Port.Name == Plus;
        if (!fromPlus && !toPlus) return;
        JsonObject def = GroupDef(Scope.Kind);
        string want = fromPlus
            ? (tgt.Port.Name == "self" ? (tgt.Port.Type == "frame" ? "df" : tgt.Port.Type) : tgt.Port.Name)
            : (src.Port.Name == "out" ? Slug(src.Node.Type.Label) : src.Port.Name);
        string name = UniqueKey(FaceNames(def, fromPlus), want);
        FaceList(def, fromPlus).Add(new JsonObject { ["name"] = name });
        int i = _edges.FindLastIndex(e => fromPlus ? e.SourceId == src.Node.Id && e.SourceOut == Plus
                                                   : e.TargetId == tgt.Node.Id && e.TargetIn == Plus);
        if (i >= 0) _edges[i] = fromPlus ? _edges[i] with { SourceOut = name } : _edges[i] with { TargetIn = name };
        CommitGroup(def, reload: true);
        SetStatus($"added group {(fromPlus ? "input" : "output")} '{name}'", StatusKind.Success);
    }

    // --- interface editor: the Info panel while Group Input or Group Output is selected (R4) ---

    private Control BuildInterfaceEditor(bool inputs)
    {
        string kind = Scope!.Kind;
        JsonObject def = GroupDef(kind);
        var root = new StackPanel { Spacing = 6 };
        root.Children.Add(new TextBlock { Text = "Group", FontWeight = FontWeight.Bold, FontSize = 16, Foreground = ThemeText });

        TextBox nameBox = CommitBox(def["name"]?.GetValue<string>() ?? "", "group name", text =>
        {
            if (text.Trim().Length == 0) return false;
            JsonObject d = GroupDef(kind);
            d["name"] = text.Trim();
            CommitGroup(d, reload: false);
            UpdateBreadcrumb();
            return true;
        });
        TextBox docBox = CommitBox(def["doc"]?.GetValue<string>() ?? "", "what this group does (Info panel)", text =>
        {
            JsonObject d = GroupDef(kind);
            d["doc"] = text.Trim();
            CommitGroup(d, reload: false);
            return true;
        });
        docBox.AcceptsReturn = true;
        docBox.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(nameBox);
        root.Children.Add(docBox);

        root.Children.Add(new TextBlock { Text = inputs ? "Inputs" : "Outputs", FontWeight = FontWeight.SemiBold,
                                          Margin = new Thickness(0, 6, 0, 0), Foreground = ThemeText });
        JsonArray list = FaceList(def, inputs);
        for (int idx = 0; idx < list.Count; idx++)
        {
            int i = idx;
            string name = list[i]!["name"]!.GetValue<string>();
            var row = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 0, 6) };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            TextBox nb = CommitBox(name, "name", text => RenameItem(inputs, name, text.Trim()));
            nb.MinWidth = 120;
            foreach ((string arrow, int delta) in new[] { ("↑", -1), ("↓", 1) })
            {
                var mv = new Button { Content = arrow, Padding = new Thickness(6, 0), IsEnabled = i + delta >= 0 && i + delta < list.Count };
                ToolTip.SetTip(mv, delta < 0 ? "move up (earlier on the group node)" : "move down");
                mv.Click += (_, _) => MoveItem(inputs, name, delta);
                line.Children.Add(mv);
            }
            var del = new Button { Content = "✕", Padding = new Thickness(6, 0) };
            ToolTip.SetTip(del, "remove (its wires inside the group go too)");
            del.Click += (_, _) => RemoveItem(inputs, name);
            line.Children.Add(nb);
            line.Children.Add(del);
            row.Children.Add(line);
            if (inputs)
            {
                string dflt = list[i]!["default"] is JsonNode dn ? (dn is JsonValue v && v.TryGetValue(out string? s) ? s : dn.ToJsonString()) : "";
                row.Children.Add(CommitBox(dflt, "default (empty: the inner node's value)", text => SetItem(inputs, name, "default",
                    text.Trim().Length == 0 ? null : LooseValue(text.Trim()))));
            }
            row.Children.Add(CommitBox(list[i]!["doc"]?.GetValue<string>() ?? "", "description", text =>
                SetItem(inputs, name, "doc", text.Trim().Length == 0 ? null : JsonValue.Create(text.Trim()))));
            root.Children.Add(row);
        }
        root.Children.Add(new TextBlock
        {
            Text = inputs ? "Drag from + to a port or param inside the group to add an input."
                          : "Drag an inner output to + to add an output.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = ThemeSubtext,
        });
        return root;
    }

    // a text box that applies its text when it loses focus (one undo step); apply returns false to refuse
    private TextBox CommitBox(string text, string hint, Func<string, bool> apply)
    {
        var box = new TextBox { Text = text, PlaceholderText = hint, MinWidth = 180 };
        string start = text;
        box.GotFocus += (_, _) => start = box.Text ?? "";
        box.LostFocus += (_, _) =>
        {
            string now = box.Text ?? "";
            if (now == start) return;
            string snap = SerializeGraph();
            if (apply(now)) { PushUndo(snap); start = now; }
            else box.Text = start;
        };
        return box;
    }

    private bool RenameItem(bool inputs, string old, string now)
    {
        JsonObject def = GroupDef(Scope!.Kind);
        if (now.Length == 0 || now == Plus || FaceNames(def, inputs).Contains(now))
        {
            SetStatus($"'{now}' is empty or already used", StatusKind.Warning);
            return false;
        }
        FaceList(def, inputs).First(x => x!["name"]!.GetValue<string>() == old)!["name"] = now;
        string io = inputs ? "io.group_input" : "io.group_output";
        var ioIds = _nodes.Where(n => n.Type.Kind == io).Select(n => n.Id).ToHashSet();
        for (int i = 0; i < _edges.Count; i++)
        {
            Edge e = _edges[i];
            if (inputs && ioIds.Contains(e.SourceId) && e.SourceOut == old) _edges[i] = e with { SourceOut = now };
            if (!inputs && ioIds.Contains(e.TargetId) && e.TargetIn == old) _edges[i] = e with { TargetIn = now };
        }
        Scope!.Renames.Add((inputs, old, now));
        CommitGroup(def, reload: true);
        ReselectIo(io);
        return true;
    }

    private void RemoveItem(bool inputs, string name)
    {
        Snapshot();
        JsonObject def = GroupDef(Scope!.Kind);
        JsonArray list = FaceList(def, inputs);
        list.Remove(list.First(x => x!["name"]!.GetValue<string>() == name));
        string io = inputs ? "io.group_input" : "io.group_output";
        var ioIds = _nodes.Where(n => n.Type.Kind == io).Select(n => n.Id).ToHashSet();
        _edges.RemoveAll(e => inputs ? ioIds.Contains(e.SourceId) && e.SourceOut == name
                                     : ioIds.Contains(e.TargetId) && e.TargetIn == name);
        CommitGroup(def, reload: true);
        ReselectIo(io);
    }

    // reorder: the group node's ports/params and the Group I/O sockets follow the interface order
    private void MoveItem(bool inputs, string name, int delta)
    {
        Snapshot();
        JsonObject def = GroupDef(Scope!.Kind);
        JsonArray list = FaceList(def, inputs);
        JsonNode item = list.First(x => x!["name"]!.GetValue<string>() == name)!;
        int i = list.IndexOf(item);
        list.RemoveAt(i);
        list.Insert(i + delta, item);
        CommitGroup(def, reload: true);
        ReselectIo(inputs ? "io.group_input" : "io.group_output");
    }

    private bool SetItem(bool inputs, string name, string field, JsonNode? value)
    {
        JsonObject def = GroupDef(Scope!.Kind);
        var item = (JsonObject)FaceList(def, inputs).First(x => x!["name"]!.GetValue<string>() == name)!;
        if (value is null) item.Remove(field); else item[field] = value;
        CommitGroup(def, reload: false);
        return true;
    }

    // after an interface change the canvas is rebuilt: select the I/O node again so its editor stays open
    private void ReselectIo(string kind)
    {
        if (_nodes.FirstOrDefault(n => n.Type.Kind == kind) is NodeInstance n && NodeBox(n) is Border b)
            SelectNode(b, additive: false);
    }

    // typed text -> a JSON value: number, true/false, else text
    private static JsonNode LooseValue(string s) =>
        long.TryParse(s, out long l) ? JsonValue.Create(l)
        : double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? JsonValue.Create(d)
        : bool.TryParse(s, out bool b) ? JsonValue.Create(b)
        : JsonValue.Create(s);
}
