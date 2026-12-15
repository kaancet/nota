using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input.Platform;   // ClipboardExtensions.SetTextAsync
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace Nota;

public partial class MainWindow : Window
{
    // --- export the selected node's table (Output panel: Copy / Save…) ---

    private const int SafeCopyRows = 100_000;   // "All or nothing" copies tables up to this size (Settings > Input/Output)

    // the graph doc behind _results: export what is on screen, not later canvas edits
    private JsonElement _lastRunDoc;

    // the last-run graph + the node and output port to export for the current selection
    // (Out: the port the output panel shows on a multi-output node, else the port a wire reads; "out" when single)
    private (JsonElement Graph, string Id, string Out)? ExportTarget()
    {
        string? id = SoleNode()?.Id;
        if (id is null || !_results.TryGetValue(id, out JsonElement p)) return null;
        string port = p.TryGetProperty("outputs", out JsonElement outs) && outs.ValueKind == JsonValueKind.Object
            ? (_outPort.TryGetValue(id, out string? c) && outs.TryGetProperty(c, out _) ? c : outs.EnumerateObject().First().Name)
            : "out";
        id = ScopePrefix + id;   // inside a group the last run used prefixed inner ids
        var nodes = _lastRunDoc.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!);
        // sink.preview caps rows with its own `n` -> export what feeds it
        while (nodes[id].GetProperty("kind").GetString() == "sink.preview")
        {
            JsonElement wire = nodes[id].GetProperty("inputs").GetProperty("frame")[0];
            (id, port) = (wire[0].GetString()!, wire[1].GetString()!);
        }
        return (_lastRunDoc, id, port);
    }

    private static string? ExportError(JsonElement response) =>
        response.TryGetProperty("error", out JsonElement top) ? top.GetProperty("message").GetString()
        : response.GetProperty("result").TryGetProperty("error", out JsonElement node) ? node.GetString()
        : null;

    private static string TsvCell(JsonElement c, string decimalSep) => c.ValueKind switch
    {
        JsonValueKind.Null => "",
        JsonValueKind.Number => c.GetRawText().Replace(".", decimalSep),
        _ => CellText(c).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '),
    };

    // "All or nothing" (default): partial data never reaches the clipboard. "Up to limit": copy what fits, say what not.
    private async void OnCopyTable(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null || ExportTarget() is not { } target) return;
            bool all = _settings.copy_all_or_nothing;
            int limit = all ? SafeCopyRows : _settings.copy_row_limit;
            JsonElement? r = BackendRequest("preview", new { graph = target.Graph, node_id = target.Id, n = limit, @out = target.Out });
            if (r is null) return;
            if (ExportError(r.Value) is { } error) { SetStatus($"copy error: {error}", StatusKind.Error); return; }

            JsonElement p = r.Value.GetProperty("result");
            var cols = p.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!).ToList();
            int totalCols = p.GetProperty("shape")[1].GetInt32();
            bool rowsCut = p.GetProperty("truncated").GetBoolean(), colsCut = totalCols > cols.Count;
            if (all && (rowsCut || colsCut))
            {
                string over = rowsCut ? $"{limit:N0} rows" : $"{cols.Count} columns";
                SetStatus($"too large to copy (over {over}). Use Save…, or Settings › Input/Output › Up to limit", StatusKind.Warning);
                return;
            }

            string sep = DecimalSep;
            var lines = new List<string> { string.Join('\t', cols) };
            lines.AddRange(p.GetProperty("rows").EnumerateArray()
                .Select(row => string.Join('\t', row.EnumerateArray().Select(c => TsvCell(c, sep)))));
            await clipboard.SetTextAsync(string.Join('\n', lines));
            string left = (rowsCut ? $" · rows after {limit:N0} left out (limit)" : "")
                        + (colsCut ? $" · {totalCols - cols.Count} columns left out" : "");
            SetStatus($"copied {lines.Count - 1:N0} rows × {cols.Count} cols{left}",
                left.Length > 0 ? StatusKind.Warning : StatusKind.Success);
        }
        catch (Exception ex) { SetStatus($"copy error: {ex.Message}", StatusKind.Error); }
    }

    // the backend writes the full result itself: a temporary write node on the last-run graph
    private async void OnSaveTable(object? sender, RoutedEventArgs e)
    {
        try
        {
            TopLevel? top = TopLevel.GetTopLevel(this);
            if (top is null || _backend is null || ExportTarget() is not { } target) return;
            IStorageFile? file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save table",
                DefaultExtension = "csv",
                SuggestedFileName = "table",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("CSV") { Patterns = new[] { "*.csv" } },
                    new FilePickerFileType("Excel") { Patterns = new[] { "*.xlsx" } },
                },
            });
            if (file is null) return;   // cancelled

            string path = file.Path.LocalPath;
            if (IsGraphInput(target.Graph, path))
            {
                SetStatus("save refused: the graph reads that file. Pick another name.", StatusKind.Warning);
                return;
            }
            bool excel = path.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase);
            string kind = excel ? "sink.write_excel" : "sink.write_csv";
            // Settings > Input/Output: decimal comma (CSV, the node then uses ;) / plain numbers (Excel)
            object prm = excel ? new { path, plain_numbers = _settings.excel_numbers == "plain" }
                               : new { path, decimal_comma = DecimalSep == "," };
            var nodes = target.Graph.GetProperty("nodes").EnumerateArray().Cast<object>().ToList();
            nodes.Add(new { id = "__export", kind, @params = prm, inputs = new { frame = new[] { new[] { target.Id, target.Out } } } });
            JsonElement? groups = target.Graph.TryGetProperty("groups", out JsonElement g) ? g : null;
            JsonElement? r = BackendRequest("preview", new { graph = new { nodes, groups }, node_id = "__export" });
            if (r is null) return;
            if (ExportError(r.Value) is { } error) SetStatus($"save error: {error}", StatusKind.Error);
            else SetStatus($"saved → {file.Name}", StatusKind.Success);
        }
        catch (Exception ex) { SetStatus($"save error: {ex.Message}", StatusKind.Error); }
    }

    // Never write over an input: scans are lazy, so writing onto the file being read destroys it.
    // ponytail: compares string params only; globs, symlinks and paths built in Python code slip through
    private bool IsGraphInput(JsonElement graph, string target) =>
        graph.GetProperty("nodes").EnumerateArray()
            .Where(n => !n.GetProperty("kind").GetString()!.StartsWith("sink."))
            .SelectMany(n => n.GetProperty("params").EnumerateObject())
            .Any(p => p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } s
                && string.Equals(FullPath(s), target, StringComparison.OrdinalIgnoreCase));

    // resolve like the backend does: relative to its working dir, ~ = home
    private string FullPath(string s)
    {
        if (s.StartsWith("~/"))
            s = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), s[2..]);
        try { return System.IO.Path.GetFullPath(s, _backend!.RepoDir); }
        catch (ArgumentException) { return s; }   // not a path (e.g. a code param)
    }
}
