using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Nota;

static partial class WorkflowProposalSmoke
{
    private sealed record NativeEvidence(bool NoImplicitRpc, bool Layout, bool UndoRedo, bool Reopened, bool? EditablePreview,
                                         bool DesktopExecution, bool DesktopMatchesExpected, bool CliExecution, bool CliMatchesExpected,
                                         int AddedNodes, int Connections, string[] NodeKinds);

    private static async Task<NativeEvidence> VerifyNativeExperiment(MainWindow window, string repo, string folder,
        string trace, string id, string before, string rpc, CancellationToken token)
    {
        string inserted = Saved(window);
        var nodes = Nodes(window).Skip(1).ToArray();
        var edges = Edges(window).ToArray();
        var positions = nodes.ToDictionary(n => n.Id);
        bool layout = nodes.Length > 0 && nodes.All(n => double.IsFinite(n.X) && n.Y > Nodes(window)[0].Y) &&
            nodes.Select(n => (n.X, n.Y)).Distinct().Count() == nodes.Length &&
            edges.Where(e => positions.ContainsKey(e.SourceId)).All(e => positions[e.SourceId].X < positions[e.TargetId].X);
        Invoke(window, "Undo");
        bool undone = Saved(window) == before;
        Invoke(window, "Redo");
        bool undoRedo = undone && Saved(window) == inserted;
        bool noImplicitRpc = File.ReadAllText(trace) == rpc;
        if (!undoRedo || !noImplicitRpc) throw new InvalidOperationException("The generated graph did not preserve native history or the execution boundary.");

        string document = Path.Combine(folder, id + ".nota");
        File.WriteAllText(document, inserted);
        SetField(window, "_cleanState", inserted);
        await (Task)Invoke(window, "OpenGraphFile", document)!;
        bool reopened = Saved(window) == inserted;
        if (!reopened) throw new InvalidOperationException("The generated document did not reopen.");
        token.ThrowIfCancellationRequested();

        // This is a separate, approved synthetic acceptance check. Insertion never calls it.
        window.FindControl<Button>("RunButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        while (Field<bool>(window, "_busy")) await Task.Delay(25, token);
        var results = Field<Dictionary<string, JsonElement>>(window, "_results");
        bool desktop = results.Count == Nodes(window).Count && results.Values.All(r => !r.TryGetProperty("error", out _));
        bool desktopExpected = desktop && ExpectedExperimentResult(id, nodes, edges, results);
        if (desktop)
        {
            Select(window, Nodes(window).Last());
            Invoke(window, "ZoomToFit", Nodes(window), 0.0, 0.0);
            await Task.Delay(100, token);
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height), new Vector(96, 96));
            bitmap.Render(window);
            bitmap.Save(Path.Combine(folder, id + ".png"), PngBitmapEncoderOptions.Default);
        }

        bool? editable = null;
        NodeInstance? preview = Nodes(window).FirstOrDefault(n => n.Type.Kind == "sink.preview");
        if (preview is not null && ((Border)Invoke(window, "NodeBox", preview)!).GetVisualDescendants()
                .OfType<TextBox>().FirstOrDefault(b => b.Tag is "n") is { } rows)
        {
            string previous = rows.Text ?? "";
            string afterRun = File.ReadAllText(trace);
            string different = previous == "1" ? "2" : "1";
            rows.Text = different;
            await Task.Delay(50, token);
            editable = Convert.ToInt64(preview.Params["n"]) == long.Parse(different) && File.ReadAllText(trace) == afterRun;
            rows.Text = previous;
        }

        var command = new ProcessStartInfo(Path.Combine(repo, ".venv/bin/nota"))
        {
            WorkingDirectory = repo,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in new[] { "run", document, "--json" }) command.ArgumentList.Add(arg);
        using var cli = Process.Start(command) ?? throw new IOException("Could not start Nota CLI.");
        using var cliDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        cliDeadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            Task<string> stdout = cli.StandardOutput.ReadToEndAsync(cliDeadline.Token);
            Task<string> stderr = cli.StandardError.ReadToEndAsync(cliDeadline.Token);
            await cli.WaitForExitAsync(cliDeadline.Token);
            string json = await stdout;
            await stderr;
            bool cliExpected = false;
            if (cli.ExitCode == 0)
            {
                var output = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) ?? new();
                cliExpected = ExpectedExperimentResult(id, nodes, edges, output);
                File.WriteAllText(Path.Combine(folder, id + ".cli.json"), json);
            }
            return new NativeEvidence(noImplicitRpc, layout, undoRedo, reopened, editable, desktop, desktopExpected,
                cli.ExitCode == 0, cliExpected, nodes.Length, edges.Length, nodes.Select(n => n.Type.Kind).ToArray());
        }
        catch (OperationCanceledException)
        {
            if (!cli.HasExited) cli.Kill(entireProcessTree: true);
            throw;
        }
    }

    private static bool ExpectedExperimentResult(string id, NodeInstance[] nodes, Edge[] edges,
        IReadOnlyDictionary<string, JsonElement> results)
    {
        var leaves = nodes.Where(n => edges.All(e => e.SourceId != n.Id)).ToList();
        if (leaves.Any(n => !results.TryGetValue(n.Id, out var output) || !output.TryGetProperty("rows", out _))) return false;
        JsonElement[] Rows(NodeInstance n) => results[n.Id].GetProperty("rows").EnumerateArray().ToArray();
        bool Columns(NodeInstance n, params string[] expected) => results[n.Id].GetProperty("columns").EnumerateArray()
            .Select(c => c.GetString()).SequenceEqual(expected);
        bool Measurements(NodeInstance n, params int[] expected)
        {
            int index = Array.IndexOf(results[n.Id].GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToArray(), "score_measure");
            return index >= 0 && Rows(n).Select(r => r[index].ValueKind == JsonValueKind.Number ? r[index].GetDouble() : double.NaN)
                .SequenceEqual(expected.Select(n => (double)n));
        }
        bool Groups(NodeInstance n, bool deduplicated)
        {
            var rows = Rows(n);
            return rows.Length == 2 && rows.All(r => r.GetArrayLength() == 3 &&
                r[0].ValueKind == JsonValueKind.String && r[1].ValueKind == JsonValueKind.Number && r[2].ValueKind == JsonValueKind.Number) &&
                rows.Count(r => r[0].GetString() == "a" && r[1].GetDouble() == 2 && Math.Abs(r[2].GetDouble() - 4) < 1e-10) == 1 &&
                rows.Count(r => r[0].GetString() == "b" && r[1].GetDouble() == (deduplicated ? 2 : 3) &&
                    Math.Abs(r[2].GetDouble() - (deduplicated ? 6 : 20.0 / 3)) < 1e-10) == 1;
        }
        bool IsPreview(NodeInstance n, params int[] expected) => n.Type.Kind == "sink.preview" &&
            n.Params.TryGetValue("n", out object? limit) && Convert.ToInt64(limit) == 2 && Measurements(n, expected);
        if (id == "branching")
            return leaves.Count == 2 && leaves.Any(n => Groups(n, false)) && leaves.Any(n => IsPreview(n, 8, 2));
        if (leaves.Count != 1) return false;
        NodeInstance node = leaves[0];
        return id switch
        {
            "select" => Columns(node, "score_measure", "record_marker") && Rows(node).Length == 6 &&
                Rows(node).Select(r => r[0].ValueKind == JsonValueKind.Null ? (double?)null : r[0].GetDouble())
                    .SequenceEqual(new double?[] { 8, 2, 6, 8, null, 4 }),
            "missing" => Columns(node, "cohort_tag", "score_measure", "record_marker") && Measurements(node, 8, 2, 6, 8, 4),
            "grouped" => Groups(node, false),
            "sort-preview" => IsPreview(node, 2, 8) && Rows(node).Select(r => r[2].GetInt32()).SequenceEqual(new[] { 1, 2 }),
            "sequential" => Groups(node, true) && Rows(node)[0][0].GetString() == "b",
            "multiple" => Columns(node, "cohort_tag", "score_measure") && Measurements(node, 2, 4, 6, 8) &&
                Rows(node).Select(r => r[0].GetString()).SequenceEqual(new[] { "a", "b", "a", "b" }),
            _ => false,
        };
    }
}
