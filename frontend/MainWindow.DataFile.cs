using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;

namespace Nota;

public partial class MainWindow : Window
{
    // --- data-first entry: a data file becomes Source + Profile, already run ---
    // keep in sync with nota/nodes/sources.py _BY_EXT
    private static readonly string[] DataExts =
        { ".csv", ".tsv", ".parquet", ".pq", ".json", ".ndjson", ".arrow", ".ipc", ".feather", ".ods", ".xlsx", ".xls" };
    // labelled arrays (1.10): opened as Source + Preview (stats.profile reads tables only)
    private static readonly string[] ArrayExts = { ".npy", ".npz", ".nc" };
    private static readonly FilePickerFileType DataFileType =
        new("data file") { Patterns = DataExts.Concat(ArrayExts).Select(x => "*" + x).ToArray() };

    // --- replace a source's file: the same pipeline on new data ---
    // source kind -> extensions it reads; keep in sync with nota/cli.py _ACCEPTS
    private static readonly Dictionary<string, string[]> SourceExts = new()
    {
        ["source.auto"] = DataExts,
        ["source.csv"] = new[] { ".csv", ".tsv", ".txt" },
        ["source.parquet"] = new[] { ".parquet", ".pq" },
        ["source.ndjson"] = new[] { ".json", ".ndjson" },
        ["source.json"] = new[] { ".json" },
        ["source.ipc"] = new[] { ".arrow", ".ipc", ".feather" },
        ["source.excel"] = new[] { ".xlsx", ".xls", ".ods" },
        ["source.numpy"] = new[] { ".npy", ".npz" },
        ["source.netcdf"] = new[] { ".nc" },
    };

    // the topmost source node under a canvas point, if any
    private NodeInstance? SourceAt(Point world) =>
        NodeCanvas.Children.OfType<Border>().LastOrDefault(b => b.Tag is NodeInstance && b.Bounds.Contains(world))
            ?.Tag is NodeInstance n && SourceExts.ContainsKey(n.Type.Kind) ? n : null;

    // swap the path; no automatic run unless Settings say so -- it would overwrite what Write nodes produced last time
    private void ReplaceSource(NodeInstance node, string path)
    {
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (!SourceExts[node.Type.Kind].Contains(ext))
        {
            SetStatus($"{node.Type.Label} can't read {ext} files; use a Read File node", StatusKind.Warning);
            return;
        }
        string old = node.Params.GetValueOrDefault("path")?.ToString() ?? "";
        Snapshot();
        node.Params["path"] = path;
        TextBox? field = NodeBox(node)?.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault(t => t.Tag as string == "path");
        if (field is not null) field.Text = path;
        if (_settings.replace_then_run) { _ = RunAll(); return; }   // Settings > Input/Output > Workflow
        SetStatus($"replaced {System.IO.Path.GetFileName(old)} → {System.IO.Path.GetFileName(path)} · press Run", StatusKind.Success);
    }

    // File > Replace Data File…: the selected source node, or the only one on the canvas
    private async void OnReplaceDataFile(object? sender, EventArgs e)
    {
        TopLevel? top = GetTopLevel(this);
        if (top is null) return;
        var sources = _nodes.Where(n => SourceExts.ContainsKey(n.Type.Kind)).ToList();
        NodeInstance? node = SoleNode() is { } sel && sources.Contains(sel) ? sel : sources.Count == 1 ? sources[0] : null;
        if (node is null)
        {
            SetStatus(sources.Count == 0 ? "no data source to replace" : "select the source node to replace", StatusKind.Warning);
            return;
        }
        var type = new FilePickerFileType("data file") { Patterns = SourceExts[node.Type.Kind].Select(x => "*" + x).ToArray() };
        IReadOnlyList<IStorageFile> files = await top.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions { Title = $"Replace file for {node.Type.Label}", FileTypeFilter = new[] { type } });
        if (files.Count > 0) ReplaceSource(node, files[0].Path.LocalPath);
    }

    // File > Open Data File… (Cmd+Shift+O): drops the node pair near the top-left of the visible canvas
    private async void OnOpenDataFile(object? sender, EventArgs e) => await PickDataFile();

    private async Task PickDataFile()
    {
        TopLevel? top = GetTopLevel(this);
        if (top is null) return;
        IReadOnlyList<IStorageFile> files = await top.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions { Title = "Open data file", AllowMultiple = true, FileTypeFilter = new[] { DataFileType } });
        if (files.Count == 0) return;
        Point at = CanvasViewport.TranslatePoint(new Point(40, 40), NodeCanvas) ?? new Point(40, 40);
        OpenDataFiles(files.Select(f => f.Path.LocalPath), at.X, at.Y);
    }

    // one Source+Profile pair per file, stacked by node height; the last profile is selected and run
    private void OpenDataFiles(IEnumerable<string> paths, double x, double y)
    {
        List<string> list = paths.ToList();
        if (list.Count == 1 && list[0].EndsWith(".nota", StringComparison.OrdinalIgnoreCase))
        {
            _ = OpenGraphFile(list[0]);   // a dropped graph just loads
            return;
        }
        NodeType? prof = _allTypes.FirstOrDefault(t => t.Kind == "stats.profile");
        if (prof is null) { SetStatus("backend lacks stats.profile", StatusKind.Error); return; }

        var ok = list.Where(p => System.IO.Directory.Exists(p)
                                 || DataExts.Concat(ArrayExts).Contains(System.IO.Path.GetExtension(p).ToLowerInvariant())).ToList();
        foreach (string bad in list.Except(ok))
            SetStatus($"unsupported file type: {System.IO.Path.GetExtension(bad)}", StatusKind.Warning);
        if (ok.Count == 0) return;

        Snapshot();   // one undo step for the whole drop
        NodeInstance? lastProfile = null;
        var pairs = new List<(NodeInstance s, NodeInstance p)>();
        double yy = y;
        for (int i = 0; i < ok.Count; i++)
        {
            // the node for this format, so its own options (separator, sheet, ...) are right there
            bool folder = System.IO.Directory.Exists(ok[i]);   // -> Read folder
            string ext = System.IO.Path.GetExtension(ok[i]).ToLowerInvariant();
            string kind = folder ? "source.folder" : SourceExts.First(kv => kv.Key != "source.auto" && kv.Value.Contains(ext)).Key;
            NodeType src = _allTypes.First(t => t.Kind == kind);
            NodeInstance s = AddNode(src, x, yy, $"n{_nextId++}•", new() { [folder ? "folder" : "path"] = ok[i] });
            NodeType partner = ArrayExts.Contains(ext) ? _allTypes.First(t => t.Kind == "sink.preview") : prof;
            NodeInstance p = AddNode(partner, x + 320, yy, $"n{_nextId++}•");
            pairs.Add((s, p));
            lastProfile = p;
            NodeCanvas.UpdateLayout();   // source nodes differ in height (Read CSV is tall)
            yy += Math.Max(160, (NodeBox(s)?.Bounds.Height ?? 0) + 40);
        }
        NodeCanvas.UpdateLayout();   // dots only have positions after a layout pass
        foreach ((NodeInstance s, NodeInstance p) in pairs)
        {
            Shape? from = FindDot(s, "out", isInput: false);
            Shape? to = FindDot(p, "frame", isInput: true);
            if (from is not null && to is not null) AddWire(from, to);
        }

        Border? box = NodeCanvas.Children.OfType<Border>().FirstOrDefault(b => ReferenceEquals(b.Tag, lastProfile));
        if (box is not null) SelectNode(box, additive: false);
        _ = RunToNode(lastProfile!);
    }
}
