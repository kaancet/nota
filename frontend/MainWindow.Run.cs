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
    // --- run: serialize the graph, send it to the backend, show results ---

    // the graph-doc: nodes with their kind + inputs (edges live on the target). Shared by run/run-to-node.
    // groups (protocol 2.0): every doc carries the file's group definitions; the backend registers them per request
    private object BuildGraphDoc(IEnumerable<NodeInstance>? only = null) => new { nodes = GraphNodes(only ?? _nodes), groups = _groups };

    private List<object> GraphNodes(IEnumerable<NodeInstance> nodes) => nodes
        .Select(n => (object)new { id = n.Id, kind = n.Type.Kind, @params = n.Params, inputs = InputsFor(n) }).ToList();

    // `targets` plus everything feeding them
    private List<NodeInstance> WithAncestors(IEnumerable<NodeInstance> targets)
    {
        var ids = targets.Select(n => n.Id).ToHashSet();
        for (int before = 0; before != ids.Count;)
        {
            before = ids.Count;
            ids.UnionWith(_edges.Where(e => ids.Contains(e.TargetId)).Select(e => e.SourceId).ToList());
        }
        return _nodes.Where(n => ids.Contains(n.Id)).ToList();
    }

    private string NodeLabel(string id) => _nodes.FirstOrDefault(n => n.Id == id)?.Type.Label ?? id;

    // Run (button + Cmd+R) and Run to Selected Node (Cmd+Shift+R). NativeMenuItem.Click hands an
    // EventHandler (EventArgs), the Button a RoutedEventHandler -> thin adapters onto the real logic.
    private void OnRun(object? sender, RoutedEventArgs e) { if (_busy) StopRun(); else _ = RunAll(); }   // the button is Stop while busy
    private void OnRunMenu(object? sender, EventArgs e) => _ = RunAll();

    // the whole graph, or just `targets` and what feeds them
    // async: the UI stays live during the run. Fire-and-forget callers (`_ = RunAll()`) are safe: it catches everything.
    private async Task RunAll(IEnumerable<NodeInstance>? targets = null)
    {
        if (_busy) return;   // a run is already in flight (Run is disabled; Cmd+R lands here)
        if (Scope is not null)   // ponytail: M7d runs the root graph with this group inlined
        {
            SetStatus("Run inside a group comes next: leave the group (Shift+Tab) to run", StatusKind.Warning);
            return;
        }
        int gen = _runGen;
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            JsonElement doc = JsonSerializer.SerializeToElement(BuildGraphDoc(targets is null ? null : WithAncestors(targets)));   // snapshot: params are mutable
            JsonElement? rr = await BackendRequestAsync("run_graph", new { graph = doc });
            if (rr is null || gen != _runGen) return;   // graph was loaded/cleared meanwhile: drop stale results
            JsonElement resp = rr.Value;
            sw.Stop();
            if (resp.TryGetProperty("error", out JsonElement topErr))   // whole request failed (e.g. cycle)
            {
                SetStatus($"run error: {topErr.GetProperty("message").GetString()}", StatusKind.Error);
                return;
            }

            _results = new Dictionary<string, JsonElement>();
            _lastRunDoc = doc;
            int errors = 0;
            double slowestMs = -1; string slowest = "";
            foreach (JsonProperty node in resp.GetProperty("result").EnumerateObject())
            {
                _results[node.Name] = node.Value.Clone();
                if (node.Value.TryGetProperty("error", out _)) errors++;
                if (node.Value.TryGetProperty("ms", out JsonElement m) && m.ValueKind == JsonValueKind.Number
                    && m.GetDouble() > slowestMs) { slowestMs = m.GetDouble(); slowest = NodeLabel(node.Name); }
            }

            long total = sw.ElapsedMilliseconds;   // wall-clock for the whole run (backend ms is per-node compute)
            int warnings = _results.Values.Sum(WarningCount);
            if (errors > 0)
                SetStatus($"ran · {errors} error(s) · {total} ms" + (slowestMs >= 0 ? $" · slowest: {slowest} {slowestMs} ms" : ""), StatusKind.Error);
            else if (warnings > 0)
                SetStatus($"ran ✓ · {_results.Count} nodes · {warnings} warning(s) · {total} ms", StatusKind.Warning);
            else
                SetStatus($"ran ✓ · {_results.Count} nodes · {total} ms", StatusKind.Success);
            RefreshChipTypes();    // column chips: dtypes follow the new schemas
            RefreshHighlights();   // red/amber failed nodes
            RefreshOutput();       // update the output panel for whatever's selected
        }
        catch (Exception ex)
        {
            if (gen != _runGen) return;   // e.g. window closed mid-run: the backend went away
            SetStatus($"run error: {ex.Message}", StatusKind.Error);
        }
    }

    // Cmd+Shift+R: run the selected node and its ancestors; every one of them keeps its result.
    private void OnRunToNode(object? sender, EventArgs e)
    {
        NodeInstance? only = SoleNode();
        if (only is null) { SetStatus("select one node to run to", StatusKind.Warning); return; }
        _ = RunAll(new[] { only });
    }

    // run `only` and its ancestors via preview; shows just that node's result. Used by data-file open.
    private async Task RunToNode(NodeInstance only)
    {
        if (_busy) return;
        int gen = _runGen;
        try
        {
            JsonElement doc = JsonSerializer.SerializeToElement(BuildGraphDoc());
            JsonElement? rr = await BackendRequestAsync("preview", new { graph = doc, node_id = only.Id });
            if (rr is null || gen != _runGen) return;
            JsonElement resp = rr.Value;
            if (resp.TryGetProperty("error", out JsonElement topErr))
            {
                SetStatus($"run error: {topErr.GetProperty("message").GetString()}", StatusKind.Error);
                return;
            }
            JsonElement payload = resp.GetProperty("result");
            _results = new Dictionary<string, JsonElement> { [only.Id] = payload.Clone() };   // only this node; no stale others
            _lastRunDoc = doc;
            double ms = payload.TryGetProperty("ms", out JsonElement m) && m.ValueKind == JsonValueKind.Number ? m.GetDouble() : 0;
            int warnings = WarningCount(payload);
            if (payload.TryGetProperty("error", out _))
                SetStatus($"ran to {only.Type.Label}: error", StatusKind.Error);
            else if (warnings > 0)
                SetStatus($"ran to {only.Type.Label} · {warnings} warning(s) · {ms} ms", StatusKind.Warning);
            else
                SetStatus($"ran to {only.Type.Label} · {ms} ms", StatusKind.Success);
            RefreshChipTypes();
            RefreshHighlights();
            RefreshOutput();
        }
        catch (Exception ex)
        {
            if (gen != _runGen) return;   // e.g. window closed mid-run: the backend went away
            SetStatus($"run error: {ex.Message}", StatusKind.Error);
        }
    }

    // target port -> list of [sourceId, sourceOut], built from the edges pointing at this node
    private object InputsFor(NodeInstance n)
    {
        var inputs = new Dictionary<string, List<string[]>>();
        foreach (Edge edge in _edges.Where(edge => edge.TargetId == n.Id))
        {
            if (!inputs.TryGetValue(edge.TargetIn, out List<string[]>? list))
                inputs[edge.TargetIn] = list = new List<string[]>();
            list.Add(new[] { edge.SourceId, edge.SourceOut });
        }
        return inputs;
    }

}
