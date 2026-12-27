using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nota;

internal sealed class OpenAIWorkflowModel
{
    internal const string Snapshot = "gpt-5.4-mini-2026-03-17";
    internal const int MaxOutputTokens = 2048;
    internal string Id { get; }
    private OpenAIWorkflowModel(string id) => Id = id;

    internal static OpenAIWorkflowModel Select(string id) => id is Snapshot or "gpt-5.4-mini"
        ? new OpenAIWorkflowModel(id) : throw new ArgumentException("Choose a reviewed GPT-5.4 mini model or its pinned snapshot.");

    // Standard Responses prices, USD per million tokens, checked 2026-12-11.
    internal decimal Estimate(int input, int output, int cached = 0) =>
        ((input - cached) * 0.75m + cached * 0.075m + output * 4.50m) / 1_000_000;

    internal bool Accepts(string returnedModel) =>
        Id == returnedModel || Id == "gpt-5.4-mini" && returnedModel == Snapshot;
}

// Created exclusively from the prepared request. The same immutable string is displayed,
// hashed, and sent as UTF-8. Nothing from the editor or local binding can be added at send time.
internal sealed class OpenAIWorkflowPayload
{
    private const int MaxBodyBytes = 16 * 1024;
    private const string Instructions =
        "Construct a Nota workflow, not an analytical answer. Use only supplied kinds and actual port names. " +
        "Only reference declared artificial column IDs in column positions. Never ask for data rows or files. " +
        "Do not emit executable code, SQL, file or network operations, or invent capabilities. " +
        "Choose a simple appropriate graph with named edges, preserving wire order. " +
        "Emit parameters as an array of distinct name/value entries (empty for no overrides). " +
        "For a successful workflow use outcome proposal with a v1 graph; use null for an absent message. " +
        "When a consequential choice is ambiguous, ask a focused clarification. When the task is outside the catalogue, " +
        "report unsupported_analysis. Use null proposal and a short message in either case. " +
        "Put assumptions in the separate assumptions array. All proposed steps will be validated independently.";
    private static readonly JsonSerializerOptions ReviewJson = new(WorkflowJson.Options) { WriteIndented = true };

    internal WorkflowGenerationRequest Request { get; }
    internal OpenAIWorkflowModel Model { get; }
    internal string Json { get; }
    internal string Sha256 { get; }
    internal int InputTokenBound { get; }
    internal decimal MaximumEstimatedCost => Model.Estimate(InputTokenBound, OpenAIWorkflowModel.MaxOutputTokens);

    private OpenAIWorkflowPayload(WorkflowGenerationRequest request, OpenAIWorkflowModel model)
    {
        Request = request;
        Model = model;
        string prefix = Instructions + "\n" + JsonSerializer.Serialize(new { request.GraphRules, request.Nodes }, WorkflowJson.Options);
        string task = JsonSerializer.Serialize(new { request.Version, request.Columns, request.Instructions }, WorkflowJson.Options);
        Json = JsonSerializer.Serialize(new
        {
            model = model.Id,
            input = new[] { new { role = "developer", content = prefix }, new { role = "user", content = task } },
            reasoning = new { effort = "low" },
            text = new { format = new { type = "json_schema", name = "nota_workflow_v1", strict = true, schema = Schema(request) } },
            max_output_tokens = OpenAIWorkflowModel.MaxOutputTokens,
            store = false,
            background = false,
            stream = false,
            service_tier = "default",
            truncation = "disabled",
            tools = Array.Empty<object>(),
            prompt_cache_key = "nota-offline-workflow-v1",
            prompt_cache_retention = "in_memory",
        }, ReviewJson);
        byte[] bytes = Encoding.UTF8.GetBytes(Json);
        if (bytes.Length > MaxBodyBytes) throw new FormatException("The prepared OpenAI request exceeds 16 KiB.");
        Sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        // Full wire bytes (including escaping and schema), doubled plus a cushion for service framing.
        // Admission is uncached and includes the complete configured output/reasoning allowance.
        InputTokenBound = bytes.Length * 2 + 4096;
    }

    internal static OpenAIWorkflowPayload Prepare(WorkflowGenerationRequest request, OpenAIWorkflowModel model) => new(request, model);

    private static object Schema(WorkflowGenerationRequest request)
    {
        object str = new { type = "string" }, integer = new { type = "integer" }, nil = new { type = "null" };
        object version = new { type = "integer", @enum = new[] { WorkflowProposal.Version } };
        object ArrayOf(object items) => new { type = "array", items };
        object Any(params object[] variants) => new { anyOf = variants };
        object Obj(params (string Name, object Spec)[] fields) => new
        {
            type = "object",
            properties = fields.ToDictionary(f => f.Name, f => f.Spec),
            required = fields.Select(f => f.Name).ToArray(),
            additionalProperties = false,
        };
        object Enums(IEnumerable<string> values) => new { type = "string", @enum = values };
        object param = Obj(("name", Enums(request.Nodes.SelectMany(n => n.Parameters).Select(p => p.Name).Distinct().OrderBy(x => x, StringComparer.Ordinal))),
            ("value", Any(str, integer)));
        object node = Obj(("id", str), ("kind", Enums(request.Nodes.Select(n => n.Kind))), ("params", ArrayOf(param)));
        object edge = Obj(("sourceId", str), ("sourceOut", str), ("targetId", str), ("targetIn", str));
        object graph = Obj(("version", version), ("nodes", ArrayOf(node)), ("edges", ArrayOf(edge)));
        return Obj(("version", version), ("outcome", Enums(new[] { "proposal", "clarification_required", "unsupported_analysis" })),
            ("proposal", Any(graph, nil)), ("message", Any(str, nil)), ("assumptions", ArrayOf(str)));
    }

    private sealed record Parameter(string Name, JsonElement Value);
    private sealed record Node(string Id, string Kind, List<Parameter> Params);
    private sealed record Graph(int Version, List<Node> Nodes, List<Edge> Edges);
    private sealed record Result(int Version, string Outcome, Graph? Proposal, string? Message, string[] Assumptions);

    internal string ToWorkflowResult(string modelText)
    {
        Result result = WorkflowJson.Read<Result>(modelText, WorkflowProposal.MaxKiB + 8, "OpenAI workflow result", 12);
        if (result.Assumptions is null) throw new FormatException("The structured result requires an assumptions array.");
        if (result.Proposal is not { } graph) return JsonSerializer.Serialize(result, WorkflowJson.Options);
        if (graph.Nodes is null || graph.Edges is null) throw new FormatException("The structured graph requires nodes and edges.");
        var nodes = graph.Nodes.Select(n =>
        {
            if (n?.Params is null) throw new FormatException("A structured node requires a parameter array.");
            if (!Request.Nodes.Any(kind => kind.Kind == n.Kind))
                throw new FormatException("The response uses a node outside the reviewed catalogue.");
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (Parameter p in n.Params)
                if (p?.Name is null || (p.Value.ValueKind != JsonValueKind.String &&
                    (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out _))) || !values.TryAdd(p.Name, p.Value))
                    throw new FormatException("The structured node has a repeated or invalid parameter entry.");
            return new { n.Id, n.Kind, @params = values };
        }).ToArray();
        return JsonSerializer.Serialize(new
        {
            result.Version, result.Outcome, result.Message, result.Assumptions,
            proposal = new { graph.Version, nodes, graph.Edges },
        }, WorkflowJson.Options);
    }
}
