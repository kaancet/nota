using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nota;

// Validates the proposal without reading a source, evaluating a graph, or touching the canvas.
internal static class WorkflowProposal
{
    public const string Table = "$table";
    internal const int Version = 1, MaxKiB = 32, MaxNodes = 32, MaxEdges = 96;
    internal const int MaxParameterLength = 512;
    private const int MinPreviewRows = 0, MaxPreviewRows = 1000;
    private const string AggregateFunctions = "mean|median|sum|min|max|sd|var|sem|count|n_unique|missing|first|last";
    private static readonly string[] KeepChoices = { "first", "last", "any", "none" };
    private static readonly Regex LocalId = new(@"\A[A-Za-z][A-Za-z0-9_-]{0,31}\z");
    private const string Column = @"[A-Za-z0-9_](?:[A-Za-z0-9_ -]{0,62}[A-Za-z0-9_-])?";
    private static readonly Regex ColumnName = new(@"\A" + Column + @"\z");
    private static readonly Regex SortDirection = new(@" (?:asc|desc)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Metric = new(@"\A(n|" + AggregateFunctions + @")\( *(" + Column
        + @")? *\)(?: as (" + Column + @"))?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed record Node(string Id, string Kind, Dictionary<string, JsonElement> Params);
    private sealed record Document(int Version, List<Node> Nodes, List<Edge> Edges);
    internal sealed record Step(string Id, NodeType Type, Dictionary<string, object?> Params, int Depth);
    internal sealed record Plan(IReadOnlyList<Step> Steps, IReadOnlyList<Edge> Edges);
    internal sealed record CatalogueNode(string Kind, string Name, string Description, IReadOnlyList<CataloguePort> Inputs,
                                       IReadOnlyList<CataloguePort> Outputs, IReadOnlyList<CatalogueParameter> Parameters);
    internal sealed record CataloguePort(string Name, string Type, bool Optional, bool Variadic);
    internal sealed record CatalogueParameter(string Name, string Type, bool Required, JsonElement Default,
                                            string Constraint, IReadOnlyList<string>? Choices);
    private enum Shape { Column, Columns, SortColumns, Metrics, Keep, Rows }
    private sealed record Rule(string Name, Shape Shape, bool Blank = false)
    {
        public string Type => Shape == Shape.Rows ? "int" : "str";
    }

    internal static Plan Validate(string json, IReadOnlyList<NodeType> catalogue, Port tableOutput)
    {
        Document doc = Read(json);
        if (tableOutput.Type != "frame") throw new FormatException("The bound table must have a frame output.");

        var types = new Dictionary<string, NodeType>(StringComparer.Ordinal);
        foreach (Node n in doc.Nodes)
        {
            if (n?.Id is not string id || !LocalId.IsMatch(id))
                throw new FormatException("Each node needs an ID of 1–32 letters, digits, underscores or hyphens, starting with a letter.");
            if (types.ContainsKey(id)) throw new FormatException($"Duplicate node ID '{id}'.");
            NodeType type = catalogue.FirstOrDefault(t => t.Kind == n.Kind)
                ?? throw new FormatException($"Node '{id}' uses a kind absent from the current node catalogue.");
            Rule[] reviewed = ReviewedParameters(type.Kind)
                ?? throw new FormatException($"Node '{id}' uses '{type.Kind}', which workflow proposals do not permit.");
            ValidateParameters(n, type, reviewed);
            types.Add(id, type);
        }

        var inbound = new Dictionary<(string Node, string Port), int>();
        var seen = new HashSet<Edge>();
        foreach (Edge e in doc.Edges)
        {
            if (e?.TargetId is not string target || !types.TryGetValue(target, out NodeType? targetType))
                throw new FormatException("Every edge must target a proposed node. Check its targetId.");
            Port to = targetType.Inputs.FirstOrDefault(p => p.Name == e.TargetIn)
                ?? throw new FormatException($"An edge into '{target}' names an unknown input port.");
            Port from;
            if (e.SourceId == Table)
            {
                if (e.SourceOut != "out") throw new FormatException("The $table reference has one output named 'out'.");
                from = tableOutput;
            }
            else
            {
                if (e.SourceId is not string source || !types.TryGetValue(source, out NodeType? sourceType))
                    throw new FormatException($"An edge into '{target}' names an unknown source. Use $table for the bound table.");
                from = sourceType.Outputs.FirstOrDefault(p => p.Name == e.SourceOut)
                    ?? throw new FormatException($"An edge from '{source}' names an unknown output port.");
            }
            if (!MainWindow.TypesMatch(from.Type, to.Type))
                throw new FormatException($"Cannot connect {from.Type} to '{target}.{to.Name}' ({to.Type}).");
            if (!seen.Add(e)) throw new FormatException($"Duplicate connection into '{target}.{to.Name}'.");
            var input = (target, to.Name);
            int count = inbound.GetValueOrDefault(input) + 1;
            if (!to.Variadic && count > 1) throw new FormatException($"'{target}.{to.Name}' takes one connection.");
            inbound[input] = count;
        }

        foreach (Node n in doc.Nodes)
            foreach (Port p in types[n.Id].Inputs)
                if (RequiresWire(n.Kind, p) && !inbound.ContainsKey((n.Id, p.Name)))
                    throw new FormatException($"Connect the required input '{n.Id}.{p.Name}'.");

        Dictionary<string, int> depths = LayoutDepths(doc);
        return new Plan(doc.Nodes.Select(n => new Step(n.Id, types[n.Id],
            n.Params.ToDictionary(p => p.Key, p => (object?)p.Value), depths[n.Id])).ToList(), doc.Edges);
    }

    private static Document Read(string json)
    {
        Document doc = WorkflowJson.Read<Document>(json, MaxKiB, "workflow", 8);
        if (doc.Version != Version) throw new FormatException($"Expected workflow proposal version {Version}.");
        if (doc.Nodes is null || doc.Nodes.Count is < 1 or > MaxNodes || doc.Edges is null || doc.Edges.Count > MaxEdges)
            throw new FormatException($"Include 1–{MaxNodes} nodes and no more than {MaxEdges} edges.");
        return doc;
    }

    // Review both the operation and its accepted values. A new manifest parameter needs review too.
    private static Rule[]? ReviewedParameters(string kind) => kind switch
    {
        "simple.drop_missing" => new[] { new Rule("columns", Shape.Columns, Blank: true) },
        "simple.keep_columns" => new[] { new Rule("columns", Shape.Columns) },
        "simple.remove_duplicates" => new[] { new Rule("columns", Shape.Columns, Blank: true), new Rule("keep", Shape.Keep) },
        "simple.summarize" => new[] { new Rule("by", Shape.Columns, Blank: true), new Rule("metrics", Shape.Metrics) },
        "simple.sort" => new[] { new Rule("by", Shape.SortColumns) },
        "expr.column" => new[] { new Rule("name", Shape.Column) },
        "LazyFrame.select" => Array.Empty<Rule>(),
        "sink.preview" => new[] { new Rule("n", Shape.Rows) },
        _ => null,
    };

    private static bool RequiresWire(string kind, Port port) =>
        !port.Optional || kind == "LazyFrame.select" && port.Name == "exprs";

    private static bool IsWireParameter(NodeType type, ParamSpec spec) =>
        spec.Default is null && type.Inputs.Any(p => p.Name == spec.Name);

    private static bool MatchesReviewedManifest(NodeType type, Rule[] rules) =>
        rules.All(rule => type.Params.Any(p => p.Name == rule.Name && p.Type == rule.Type &&
            (p.Choices is null || rule.Shape == Shape.Keep)) &&
            !type.Inputs.Any(p => p.Name == rule.Name)) &&
        type.Params.All(p => IsWireParameter(type, p) || rules.Any(rule => rule.Name == p.Name && rule.Type == p.Type));

    private static void ValidateParameters(Node n, NodeType type, Rule[] reviewed)
    {
        if (n.Params is null) throw new FormatException($"Node '{n.Id}' needs a params object, even when empty.");
        if (!MatchesReviewedManifest(type, reviewed))
            throw new FormatException($"Node '{n.Id}' has parameters outside its reviewed manifest.");
        foreach (string name in n.Params.Keys)
        {
            if (type.Inputs.Any(p => p.Name == name))
                throw new FormatException($"Use a wire for '{n.Id}.{name}'. Literal table or expression inputs are unavailable in proposals.");
            if (!reviewed.Any(r => r.Name == name))
                throw new FormatException($"Node '{n.Id}' contains a parameter outside its reviewed manifest.");
        }

        foreach (Rule rule in reviewed)
        {
            ParamSpec spec = type.Params.First(p => p.Name == rule.Name);
            if (!n.Params.TryGetValue(spec.Name, out JsonElement value))
            {
                if (spec.Required) throw new FormatException($"Set the required parameter '{n.Id}.{spec.Name}'.");
                value = JsonSerializer.SerializeToElement(spec.Default);
            }

            string field = $"{n.Id}.{spec.Name}";
            if (ValidValue(rule, spec, value)) continue;
            string expected = rule.Shape switch
            {
                Shape.Rows => $"an integer from {MinPreviewRows} to {MaxPreviewRows}",
                Shape.Metrics => "a short list of reviewed metrics, for example n(), mean(score)",
                Shape.Keep => "one of first, last, any or none",
                _ => "a supported column name or column list",
            };
            throw new FormatException($"Set '{field}' to {expected}.");
        }

        if (n.Kind == "simple.summarize")
        {
            string Effective(string name) => n.Params.TryGetValue(name, out JsonElement value) ? value.GetString()! : (string)type.Params.First(p => p.Name == name).Default!;
            var names = new HashSet<string>(Split(Effective("by")).Where(s => s.Length > 0), StringComparer.Ordinal);
            foreach (Match m in Split(Effective("metrics")).Select(s => Metric.Match(s)))
            {
                string fn = m.Groups[1].Value.ToLowerInvariant();
                string output = m.Groups[3].Success ? m.Groups[3].Value : fn == "n" ? "n" : $"{m.Groups[2].Value}_{fn}";
                if (!names.Add(output)) throw new FormatException($"Metrics on '{n.Id}' must have distinct output names apart from grouping columns.");
            }
        }
    }

    private static bool ValidValue(Rule rule, ParamSpec spec, JsonElement value)
    {
        if (rule.Shape == Shape.Rows)
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) && n is >= MinPreviewRows and <= MaxPreviewRows;
        return value.ValueKind == JsonValueKind.String && value.GetString() is string text &&
            (spec.Choices is null || spec.Choices.Contains(text)) && ValidText(rule, text);
    }

    private static bool ValidText(Rule rule, string text) => text.Length <= MaxParameterLength && !text.Any(char.IsControl) &&
        (rule.Blank && string.IsNullOrWhiteSpace(text) || rule.Shape switch
    {
        Shape.Column => IsColumnName(text),
        Shape.Columns => ColumnList(text),
        Shape.SortColumns => ColumnList(text, sort: true),
        Shape.Keep => KeepChoices.Contains(text),
        Shape.Metrics => Split(text).All(s => Metric.Match(s) is { Success: true } m &&
            (m.Groups[1].Value.Equals("n", StringComparison.OrdinalIgnoreCase) != m.Groups[2].Success)),
        _ => false,
    });

    internal static bool IsColumnName(string name) => ColumnName.IsMatch(name);

    internal static CatalogueNode[] BuildCatalogue(IReadOnlyList<NodeType> manifest)
    {
        var result = new List<CatalogueNode>();
        foreach (NodeType type in manifest.OrderBy(t => t.Kind, StringComparer.Ordinal))
        {
            if (ReviewedParameters(type.Kind) is not { } rules || !MatchesReviewedManifest(type, rules)) continue;
            var parameters = new List<CatalogueParameter>();
            foreach (Rule rule in rules.OrderBy(r => r.Name, StringComparer.Ordinal))
            {
                ParamSpec spec = type.Params.First(p => p.Name == rule.Name);
                JsonElement defaultValue = JsonSerializer.SerializeToElement(spec.Default);
                bool required = spec.Required || !ValidValue(rule, spec, defaultValue);
                IReadOnlyList<string>? choices = rule.Shape == Shape.Keep
                    ? Array.AsReadOnly(KeepChoices.Where(c => spec.Choices is null || spec.Choices.Contains(c)).ToArray())
                    : null;
                parameters.Add(new CatalogueParameter(rule.Name, rule.Type, required,
                    required ? JsonSerializer.SerializeToElement<object?>(null) : defaultValue, Describe(rule), choices));
            }
            string description = type.Doc.Trim().Split(new[] { "\n\n", "\r\n\r\n" }, 2, StringSplitOptions.None)[0];
            result.Add(new CatalogueNode(type.Kind, type.Label, description[..Math.Min(description.Length, 360)],
                Array.AsReadOnly(type.Inputs.OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => new CataloguePort(p.Name, p.Type, !RequiresWire(type.Kind, p), p.Variadic)).ToArray()),
                Array.AsReadOnly(type.Outputs.OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => new CataloguePort(p.Name, p.Type, p.Optional, p.Variadic)).ToArray()),
                parameters.AsReadOnly()));
        }
        return result.ToArray();
    }

    private static string Describe(Rule rule) => rule.Shape switch
    {
        Shape.Column => "One column identifier.",
        Shape.Columns => rule.Blank ? "Comma-separated distinct column identifiers, or blank." : "One or more comma-separated distinct column identifiers.",
        Shape.SortColumns => "Comma-separated distinct column identifiers. Each can end with asc or desc.",
        Shape.Metrics => $"Comma-separated n() or function(column), optionally followed by as new_name. Functions: {AggregateFunctions.Replace("|", ", ")}. Output names must be distinct.",
        Shape.Keep => "Use one of the listed choices.",
        Shape.Rows => $"Integer from {MinPreviewRows} to {MaxPreviewRows}.",
        _ => throw new InvalidOperationException("Unknown reviewed parameter shape."),
    };

    // Rewrite only syntax positions that refer to input columns. A metric's optional "as"
    // names its output, and a sort direction is an option, so neither is a column reference.
    internal static string ResolveColumns(string json, Func<string, string> resolve)
    {
        Document doc = Read(json);
        foreach (Node n in doc.Nodes)
        {
            if (n?.Params is null || ReviewedParameters(n.Kind) is not { } rules)
                throw new FormatException("Each proposal node needs a permitted kind and a params object.");
            foreach (Rule rule in rules.Where(r => r.Shape is Shape.Column or Shape.Columns or Shape.SortColumns or Shape.Metrics))
            {
                if (!n.Params.TryGetValue(rule.Name, out JsonElement value)) continue;
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not string text || !ValidText(rule, text))
                    throw new FormatException($"Invalid column references in '{n.Id}.{rule.Name}'. {Describe(rule)}");
                if (rule.Blank && string.IsNullOrWhiteSpace(text)) continue;
                string rewritten = rule.Shape switch
                {
                    Shape.Column => resolve(text),
                    Shape.Columns => string.Join(", ", Split(text).Select(resolve)),
                    Shape.SortColumns => string.Join(", ", Split(text).Select(item =>
                    {
                        Match direction = SortDirection.Match(item);
                        string name = direction.Success ? item[..direction.Index].TrimEnd() : item;
                        return resolve(name) + (direction.Success ? direction.Value : " asc");
                    })),
                    Shape.Metrics => string.Join(", ", Split(text).Select(item =>
                    {
                        Match metric = Metric.Match(item);
                        string fn = metric.Groups[1].Value;
                        string col = metric.Groups[2].Success ? resolve(metric.Groups[2].Value) : "";
                        string label = metric.Groups[3].Value;
                        if (label.StartsWith(WorkflowColumnAliases.Prefix, StringComparison.OrdinalIgnoreCase))
                            throw new FormatException("Use a new metric output name outside the column_ alias namespace.");
                        return $"{fn}({col})" + (label.Length > 0 ? $" as {label}" : "");
                    })),
                    _ => throw new InvalidOperationException("Unknown column parameter shape."),
                };
                n.Params[rule.Name] = JsonSerializer.SerializeToElement(rewritten);
            }
        }
        return JsonSerializer.Serialize(doc, WorkflowJson.Options);
    }

    private static string[] Split(string text) => text.Split(',', StringSplitOptions.TrimEntries);

    private static bool ColumnList(string text, bool sort = false)
    {
        string[] names = Split(text);
        if (sort) names = names.Select(s => SortDirection.Replace(s, "").TrimEnd()).ToArray();
        return names.All(ColumnName.IsMatch) && names.Distinct(StringComparer.Ordinal).Count() == names.Length;
    }

    private static Dictionary<string, int> LayoutDepths(Document doc)
    {
        var adjacent = doc.Edges.SelectMany(e => new[] { (e.SourceId, e.TargetId), (e.TargetId, e.SourceId) })
            .ToLookup(pair => pair.Item1, pair => pair.Item2);
        var visited = new HashSet<string> { Table };
        var connected = new Queue<string>();
        connected.Enqueue(Table);
        while (connected.TryDequeue(out string? id))
            foreach (string next in adjacent[id])
                if (visited.Add(next)) connected.Enqueue(next);

        var incoming = doc.Nodes.ToDictionary(n => n.Id, _ => 0);
        var depths = doc.Nodes.ToDictionary(n => n.Id, _ => 0);
        ILookup<string, string> outgoing = doc.Edges.ToLookup(e => e.SourceId, e => e.TargetId);
        foreach (Edge e in doc.Edges.Where(e => e.SourceId != Table)) incoming[e.TargetId]++;
        var ready = new Queue<string>(doc.Nodes.Select(n => n.Id).Where(id => incoming[id] == 0));
        int ordered = 0;
        while (ready.TryDequeue(out string? id))
        {
            ordered++;
            foreach (string next in outgoing[id])
            {
                depths[next] = Math.Max(depths[next], depths[id] + 1);
                if (--incoming[next] == 0) ready.Enqueue(next);
            }
        }
        if (ordered != doc.Nodes.Count) throw new FormatException("The workflow has a circular dependency.");
        if (visited.Count != doc.Nodes.Count + 1) throw new FormatException("Every proposed node must be connected to the $table workflow.");
        return depths;
    }
}
