using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;

namespace Nota;

public partial class MainWindow : Window
{
    // --- groups (protocol 2.0, _misc/MASTER-PLAN.md M7) ---
    // A group = a sub-graph shown as one node. Its definition (a .nota graph + interface, PROTOCOL.md Shape 1b)
    // lives in the open file (`groups` in SavedGraph 3) and goes with every graph doc sent to the backend.

    private Dictionary<string, JsonElement> _groups = new();        // kind -> definition, saved in the .nota
    private readonly Dictionary<string, string> _groupSrc = new();  // kind -> the definition text its NodeType came from

    // replace the file's groups (load, undo/redo, new): drop the old ones' palette entries, register the new ones
    private void SetGroups(Dictionary<string, JsonElement>? groups)
    {
        foreach (string k in _groups.Keys.Where(k => groups is null || !groups.ContainsKey(k)).ToList())
        {
            _allTypes.RemoveAll(t => t.Kind == k);
            if (_libTypes.TryGetValue(k, out NodeType? lt)) _allTypes.Add(lt);   // the library's entry comes back
            _groupSrc.Remove(k);
        }
        _groups = new();
        foreach ((string kind, JsonElement def) in groups ?? new()) AddGroup(kind, def);
        RebuildPalette(SearchBox.Text ?? "");
    }

    // add/replace one definition; the backend validates it and returns the node type its instances are drawn from.
    // null = refused (status says why). ponytail: an invalid definition keeps its data in the file, but its
    // instances can't be placed; fine until the group editor (M7c) can produce one.
    private NodeType? AddGroup(string kind, JsonElement def)
    {
        JsonObject obj = JsonNode.Parse(def.GetRawText())!.AsObject();
        obj["kind"] = kind;   // the key is the kind, whatever the definition says
        def = JsonSerializer.SerializeToElement(obj);
        _groups[kind] = def;
        string raw = def.GetRawText();
        NodeType? had = _allTypes.FirstOrDefault(t => t.Kind == kind);
        if (had is not null && _groupSrc.TryGetValue(kind, out string? was) && was == raw) return had;   // undo/redo: no round trip

        JsonElement? r = BackendRequest("group_info", new { definition = def });
        if (r is null) return had;   // backend busy (a run in flight): keep the type we have
        if (r.Value.TryGetProperty("error", out JsonElement err))
        {
            SetStatus($"group {kind}: {err.GetProperty("message").GetString()}", StatusKind.Error);
            return null;
        }
        NodeType t = ParseNodeType(r.Value.GetProperty("result"));
        _allTypes.RemoveAll(x => x.Kind == kind);
        _allTypes.Add(t);
        _groupSrc[kind] = raw;
        return t;
    }

    // Edit > Group into Node (Cmd+G): the selection becomes one group node, no dialog.
    // Interface from the wires crossing the selection: each outside source feeding it = one input (plus one per
    // unwired required port); each outside-read output = one output (none: the selection's terminal nodes).
    // Inner params stay as they are; exposing more is the group editor's job (M7c).
    private void OnGroupNodes(object? sender, EventArgs e)
    {
        List<NodeInstance> sel = _selNodes.Select(b => b.Tag as NodeInstance).OfType<NodeInstance>().ToList();
        if (sel.Count == 0) { SetStatus("group: select one or more nodes first", StatusKind.Warning); return; }
        if (Scope is not null) { SetStatus("groups inside groups are not supported yet", StatusKind.Warning); return; }
        if (sel.Any(n => n.Type.Kind.StartsWith("composite.") || n.Type.Kind.StartsWith("io.group_")))
        {
            SetStatus("group: groups inside groups are not supported yet", StatusKind.Warning);
            return;
        }
        var S = sel.Select(n => n.Id).ToHashSet();

        // inputs: name, the outside (node, port) feeding it (null: an unwired required port), inner targets
        var ins = new List<(string Name, (string Id, string Out)? Src, List<(string Id, string Port)> Targets)>();
        foreach (NodeInstance n in sel)
            foreach (Port p in n.Type.Inputs.Concat(ParamPorts(n)))
            {
                List<Edge> srcs = _edges.Where(x => x.TargetId == n.Id && x.TargetIn == p.Name).ToList();
                string want = p.Name == "self" ? (p.Type == "frame" ? "df" : p.Type) : p.Name;
                foreach (Edge x in srcs.Where(x => !S.Contains(x.SourceId)))
                {
                    int i = ins.FindIndex(a => a.Src == (x.SourceId, x.SourceOut));   // one input per outside source
                    if (i >= 0) ins[i].Targets.Add((n.Id, p.Name));
                    else ins.Add((UniqueKey(ins.Select(a => a.Name), want), (x.SourceId, x.SourceOut), new() { (n.Id, p.Name) }));
                }
                if (srcs.Count == 0 && !p.Optional)
                    ins.Add((UniqueKey(ins.Select(a => a.Name), want), null, new() { (n.Id, p.Name) }));
            }

        // outputs: each (inner node, port) read from outside, with the outside wires it feeds
        List<Edge> leaving = _edges.Where(x => S.Contains(x.SourceId) && !S.Contains(x.TargetId)).ToList();
        List<(string Id, string Out)> srcOuts = leaving.Select(x => (x.SourceId, x.SourceOut)).Distinct().ToList();
        if (srcOuts.Count == 0)   // nothing leaves: the selection's end nodes are the outputs (D10: at least one)
            srcOuts = sel.Where(n => n.Type.Outputs.Count > 0 && !_edges.Any(x => x.SourceId == n.Id))
                         .Select(n => (n.Id, n.Type.Outputs[0].Name)).ToList();
        if (srcOuts.Count == 0) { SetStatus("group: the selection has no output", StatusKind.Warning); return; }
        var outs = new List<(string Name, string Id, string Out)>();
        foreach ((string id, string o) in srcOuts)
        {
            string want = o == "out" ? Slug(sel.First(n => n.Id == id).Type.Label) : o;
            outs.Add((UniqueKey(outs.Select(a => a.Name), want), id, o));
        }

        int k = 1;
        while (_groups.ContainsKey($"composite.group_{k}") || _allTypes.Any(t => t.Kind == $"composite.group_{k}")) k++;
        string kind = $"composite.group_{k}", name = $"Group {k}";

        double minX = sel.Min(n => n.X), maxX = sel.Max(n => n.X), midY = sel.Average(n => n.Y);
        var nodes = new List<SavedNode> { new("__gi", "io.group_input", minX - 260, midY, new()) };
        nodes.AddRange(sel.Select(n => new SavedNode(n.Id, n.Type.Kind, n.X, n.Y, n.Params, n.Collapsed)));
        nodes.Add(new SavedNode("__go", "io.group_output", maxX + 320, midY, new()));
        var edges = _edges.Where(x => S.Contains(x.SourceId) && S.Contains(x.TargetId))
                          .Select(x => new SavedEdge(x.SourceId, x.SourceOut, x.TargetId, x.TargetIn)).ToList();
        foreach (var a in ins)
            edges.AddRange(a.Targets.Select(t => new SavedEdge("__gi", a.Name, t.Id, t.Port)));
        edges.AddRange(outs.Select(o => new SavedEdge(o.Id, o.Out, "__go", o.Name)));
        JsonElement def = JsonSerializer.SerializeToElement(new
        {
            name, kind, doc = "",
            @interface = new
            {
                inputs = ins.Select(a => new { name = a.Name }),
                outputs = outs.Select(o => new { name = o.Name }),
            },
            nodes, edges,
        });

        Snapshot();
        NodeType? type = AddGroup(kind, def);
        if (type is null)
        {
            _groups.Remove(kind);
            _undo.RemoveAt(_undo.Count - 1);   // nothing changed
            return;
        }

        // swap the selection for one instance, re-wired to the outside
        WithoutChipRefresh(() =>
        {
            foreach (NodeInstance n in sel) if (NodeBox(n) is Border b) RemoveNode(b);
        });
        NodeInstance inst = AddNode(type, sel.Average(n => n.X), midY, $"n{_nextId++}•");
        NodeCanvas.UpdateLayout();   // dots need a layout pass before wiring
        WithoutChipRefresh(() =>
        {
            void Wire(NodeInstance? from, string fromPort, NodeInstance? to, string toPort)
            {
                Shape? a = from is null ? null : FindDot(from, fromPort, isInput: false);
                Shape? b = to is null ? null : FindDot(to, toPort, isInput: true);
                if (a is not null && b is not null) AddWire(a, b);
            }
            foreach (var a in ins.Where(a => a.Src is not null))
                Wire(_nodes.FirstOrDefault(n => n.Id == a.Src!.Value.Id), a.Src!.Value.Out, inst, a.Name);
            foreach (Edge x in leaving)
                Wire(inst, outs.First(o => o.Id == x.SourceId && o.Out == x.SourceOut).Name,
                     _nodes.FirstOrDefault(n => n.Id == x.TargetId), x.TargetIn);
        });
        RebuildPalette(SearchBox.Text ?? "");
        ClearSelection();
        if (NodeBox(inst) is Border box) SelectNode(box, additive: false);
        SetStatus($"grouped {sel.Count} nodes into {name} · {ins.Count} in, {outs.Count} out", StatusKind.Success);
    }

    // "Drop missing" -> "drop_missing": an output name from a node label
    private static string Slug(string s) =>
        Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_') is { Length: > 0 } x ? x : "out";

    // a key not already in `taken` (append _2, _3, … on collision)
    private static string UniqueKey(IEnumerable<string> taken, string want)
    {
        var set = new HashSet<string>(taken);
        if (!set.Contains(want)) return want;
        for (int i = 2; ; i++) if (!set.Contains($"{want}_{i}")) return $"{want}_{i}";
    }

    // a node's param sockets as optional scalar ports (a param that is also a port has none)
    private static IEnumerable<Port> ParamPorts(NodeInstance n) =>
        n.Type.Params.Where(p => n.Type.Inputs.All(i => i.Name != p.Name))
            .Select(p => new Port(p.Name, "scalar", Variadic: false, Optional: true, Doc: p.Doc));
}
