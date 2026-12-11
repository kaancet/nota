using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Nota;

// The caller must pass the exact instructions approved for external processing, never draft/local intent.
internal sealed class ApprovedWorkflowInstructions
{
    private static readonly Regex ObviousDisclosure = new(
        @"(?:^|[\s""'(=])(?:[A-Za-z]:[\\/]|~?/|\\\\)|\b(?:https?|file)://|\b(?:authorization|api[_ -]?key|password|token)\s*[:=]|\bsk-[A-Za-z0-9_-]{10,}|" +
        @"\b[\w.-]+\.(?:csv|tsv|xlsx?|ods|parquet|arrow|ipc|ndjson|json|sav|dta)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal string Text { get; }

    private ApprovedWorkflowInstructions(string text) => Text = text;

    internal static ApprovedWorkflowInstructions FromExplicitApproval(string reviewedText)
    {
        if (string.IsNullOrWhiteSpace(reviewedText) || reviewedText.Length > 4000 ||
            reviewedText.Any(c => char.IsControl(c) && c is not ('\n' or '\r')))
            throw new FormatException("Supply non-empty reviewed instructions of at most 4000 characters.");
        if (ObviousDisclosure.IsMatch(reviewedText))
            throw new FormatException("Remove paths, links and credential-like text from the reviewed instructions.");
        return new ApprovedWorkflowInstructions(reviewedText);
    }
}

internal sealed record WorkflowGraphRules(int ProposalVersion, int MaxProposalKiB, int MaxNodes, int MaxEdges,
                                        int MaxParameterLength, string TableReference, string Instructions);

// The only model passed to the generator. A later request version can add a separately
// typed synthetic reference. This version has room only for declared schema and instructions.
internal sealed class WorkflowGenerationRequest
{
    public int Version => 1;
    public string Instructions { get; }
    public IReadOnlyList<WorkflowColumn> Columns { get; }
    public IReadOnlyList<WorkflowProposal.CatalogueNode> Nodes { get; }
    public WorkflowGraphRules GraphRules { get; } = new(
        WorkflowProposal.Version, WorkflowProposal.MaxKiB, WorkflowProposal.MaxNodes, WorkflowProposal.MaxEdges,
        WorkflowProposal.MaxParameterLength, WorkflowProposal.Table + ".out",
        "Use v1 nodes with id, kind and params, and edges with sourceId, sourceOut, targetId and targetIn. " +
        "Bind the table only through $table.out. Connect every required input by wire. Use only declared column IDs " +
        "for column references, preserve variadic order and keep the graph acyclic. Use a new name for a metric's output label.");

    private WorkflowGenerationRequest(ApprovedWorkflowInstructions instructions, WorkflowColumnAliases aliases,
                                      IReadOnlyList<NodeType> manifest)
    {
        aliases.CheckReviewedText(instructions.Text);
        Instructions = instructions.Text;
        Columns = aliases.Columns;
        Nodes = Array.AsReadOnly(WorkflowProposal.BuildCatalogue(manifest));
        if (Nodes.Count == 0) throw new InvalidOperationException("The current manifest has no reviewed workflow nodes.");
    }

    internal static WorkflowGenerationRequest Prepare(ApprovedWorkflowInstructions instructions, WorkflowColumnAliases aliases,
                                                       IReadOnlyList<NodeType> manifest) => new(instructions, aliases, manifest);

    internal string ToJson() => JsonSerializer.Serialize(this, WorkflowJson.Options);
}

internal enum WorkflowOutcome { Proposal, ClarificationRequired, UnsupportedAnalysis }
internal sealed record WorkflowGenerationResult(WorkflowOutcome Outcome, string? ProposalJson, string? Message,
                                                IReadOnlyList<string> Assumptions);

internal static class WorkflowGeneration
{
    private sealed record Envelope(int Version, string Outcome, JsonElement? Proposal = null,
                                   string? Message = null, string[]? Assumptions = null);

    // The delegate sees only the prepared request. It can later be the adapter for an async HTTP service.
    // It never sees the alias map, editor, source binding or a backend connection.
    internal static async Task<WorkflowGenerationResult> GenerateAsync(WorkflowGenerationRequest request,
        Func<WorkflowGenerationRequest, CancellationToken, Task<string>> generate, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            string json = await generate(request, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            WorkflowGenerationResult result = Interpret(json);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Workflow generation timed out.");
        }
    }

    internal static async Task<string> SimulateAsync(string fixture, TimeSpan duration, CancellationToken cancellationToken)
    {
        await Task.Delay(duration, cancellationToken).ConfigureAwait(false);
        return fixture;
    }

    private static WorkflowGenerationResult Interpret(string json)
    {
        Envelope reply = WorkflowJson.Read<Envelope>(json, WorkflowProposal.MaxKiB + 8, "workflow response", 12);
        if (reply.Version != 1) throw new FormatException("Expected workflow response version 1.");
        WorkflowOutcome outcome = reply.Outcome switch
        {
            "proposal" => WorkflowOutcome.Proposal,
            "clarification_required" => WorkflowOutcome.ClarificationRequired,
            "unsupported_analysis" => WorkflowOutcome.UnsupportedAnalysis,
            _ => throw new FormatException("Unknown workflow response outcome."),
        };
        string[] assumptions = reply.Assumptions ?? Array.Empty<string>();
        if (assumptions.Length > 8 || assumptions.Any(a => !ShortText(a)) ||
            reply.Message is not null && !ShortText(reply.Message))
            throw new FormatException("Use short text for the response explanation and assumptions.");
        if (outcome == WorkflowOutcome.Proposal && reply.Proposal is not { ValueKind: JsonValueKind.Object })
            throw new FormatException("The successful response needs a proposal object.");
        if (outcome != WorkflowOutcome.Proposal && (reply.Proposal is not null || reply.Message is null))
            throw new FormatException("A clarification or unsupported response needs an explanation and no proposal.");
        return new WorkflowGenerationResult(outcome, reply.Proposal?.GetRawText(), reply.Message, Array.AsReadOnly(assumptions));
    }

    private static bool ShortText(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 512 && !text.Any(char.IsControl);
}
