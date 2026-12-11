using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Nota;

public partial class MainWindow : Window
{
    private AnalysisBuilderWindow? _analysisBuilder;
    private string? _analysisKey;
    // The smoke harness replaces only the HTTP transport in the real window.
    internal Func<OpenAIWorkflowClient> AnalysisClient { get; set; } = () => new OpenAIWorkflowClient();

    private void OnGenerateAnalysis(object? sender, RoutedEventArgs e) => OpenAnalysisBuilder();
    private void OnGenerateAnalysisMenu(object? sender, EventArgs e) => OpenAnalysisBuilder();

    private void OpenAnalysisBuilder()
    {
        if (_analysisBuilder is { } existing) { existing.Activate(); return; }
        if (AnalysisTable() is not { } binding ||
            binding.Node.Type.Outputs.FirstOrDefault(p => p.Name == binding.Output && p.Type == "frame") is not { } output)
        {
            SetStatus("select a node with a table output to generate an analysis", StatusKind.Warning);
            return;
        }
        if (_allTypes.Count == 0)
        {
            SetStatus("the node catalogue must be loaded before generating an analysis", StatusKind.Warning);
            return;
        }
        var target = CaptureWorkflowTarget();
        string source = $"{binding.Node.Type.Label} · {binding.Node.Id}.{binding.Output}";
        if (binding.Node.Params.TryGetValue("path", out object? path) && path is string file && file.Length > 0)
            source += $" · {System.IO.Path.GetFileName(file)}";
        var schema = CachedAnalysisColumns(binding.Node);
        var dialog = new AnalysisBuilderWindow(this, target, output, source, schema, _allTypes,
            () => _analysisKey, key => _analysisKey = key, AnalysisClient);
        _analysisBuilder = dialog;
        dialog.Closed += (_, _) => _analysisBuilder = null;
        dialog.Show(this);
    }

    private IReadOnlyList<(string Name, WorkflowColumnType? Type)> CachedAnalysisColumns(NodeInstance node)
    {
        // A preview describes the first output. A single-output table makes that binding unambiguous.
        // Pull only the already-available names and types. Do not query or inspect rows.
        if (node.Type.Outputs.Count != 1 || !_results.TryGetValue(node.Id, out JsonElement cached) ||
            cached.ValueKind != JsonValueKind.Object || !cached.TryGetProperty("schema", out JsonElement schema) ||
            schema.ValueKind != JsonValueKind.Object)
            return Array.Empty<(string, WorkflowColumnType?)>();

        return schema.EnumerateObject().Select(column => (column.Name,
            column.Value.ValueKind == JsonValueKind.String ? AnalysisColumnType(column.Value.GetString()!) : null)).ToList();
    }

    private static WorkflowColumnType? AnalysisColumnType(string type)
    {
        if (type is "Boolean") return WorkflowColumnType.Boolean;
        if (type is "String" or "Utf8" || type.StartsWith("Categorical", StringComparison.Ordinal) ||
            type.StartsWith("Enum", StringComparison.Ordinal)) return WorkflowColumnType.Text;
        if (type is "Date") return WorkflowColumnType.Date;
        if (type.StartsWith("Datetime", StringComparison.Ordinal)) return WorkflowColumnType.DateTime;
        if (type.StartsWith("Int", StringComparison.Ordinal) || type.StartsWith("UInt", StringComparison.Ordinal)) return WorkflowColumnType.Integer;
        if (type.StartsWith("Float", StringComparison.Ordinal) || type.StartsWith("Decimal", StringComparison.Ordinal)) return WorkflowColumnType.Number;
        return null;
    }
}
