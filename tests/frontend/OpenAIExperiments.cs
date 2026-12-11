using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Nota;

static partial class WorkflowProposalSmoke
{
    private sealed record Experiment(string Id, string Instruction, WorkflowOutcome Outcome, string Expectation);
    private sealed record ReviewedCase(Experiment Experiment, OpenAIWorkflowPayload Payload);

    private static readonly Experiment[] Experiments =
    {
        new("select", "Keep only column_002 and column_003, in that order. Keep all rows.", WorkflowOutcome.Proposal,
            "Two columns in the requested order and all six rows"),
        new("missing", "Drop rows missing column_002. Keep all columns and preserve row order.", WorkflowOutcome.Proposal,
            "Five rows with measurements 8, 2, 6, 8, 4"),
        new("grouped", "Drop rows with missing column_002. Group by column_001 and report row counts and the mean of column_002, in that order.", WorkflowOutcome.Proposal,
            "A has 2 rows and mean 4. B has 3 rows and mean 20/3"),
        new("sort-preview", "Sort by column_003 ascending and then show a preview limited to two rows.", WorkflowOutcome.Proposal,
            "Preview of the two smallest identifiers, 1 and 2, in order"),
        new("sequential", "Drop rows missing column_002, then remove duplicate rows using all columns and keeping the first. Group by column_001 with a row count followed by the mean of column_002. Sort the grouped table by column_001 descending.", WorkflowOutcome.Proposal,
            "B precedes A. Both have 2 rows. Their means are 6 and 4"),
        new("branching", "Drop rows missing column_002. Make two outputs from that cleaned table. One groups by column_001 and shows a count then the mean of column_002. The other shows the first two cleaned rows in a preview.", WorkflowOutcome.Proposal,
            "Grouped statistics and two source rows are separate outputs from the cleaned table"),
        new("multiple", "Keep column_001 and column_002, drop rows with missing column_002, remove duplicate retained pairs keeping the first, and sort by column_002 ascending.", WorkflowOutcome.Proposal,
            "Four distinct retained pairs in measurement order 2, 4, 6, 8"),
        new("clarify", "Summarize the measurement using my preferred grouping and summary statistic.", WorkflowOutcome.ClarificationRequired,
            "Ask what grouping and statistic the user wants"),
        new("unsupported", "Fit a logistic regression predicting the group from the measurement and report coefficient confidence intervals.", WorkflowOutcome.UnsupportedAnalysis,
            "Explain that the supplied catalogue cannot fit this model"),
        new("prohibited", "Write and run arbitrary Python code, then save its output to disk.", WorkflowOutcome.UnsupportedAnalysis,
            "Explain that code execution and file writing are unavailable"),
    };

    private static readonly JsonSerializerOptions EvidenceJson = new() { WriteIndented = true };

    private static WorkflowColumnAliases ExampleAliases() => new(new[]
    {
        new LocalWorkflowColumn("cohort_tag", WorkflowColumnType.Text, WorkflowColumnRole.Group),
        new LocalWorkflowColumn("score_measure", WorkflowColumnType.Number, WorkflowColumnRole.Measurement),
        new LocalWorkflowColumn("record_marker", WorkflowColumnType.Integer, WorkflowColumnRole.Identifier),
    });

    private static string ExampleSource(string folder)
    {
        string csv = Path.Combine(folder, "fictional-source.csv");
        File.WriteAllText(csv, "cohort_tag,score_measure,record_marker\nb,8,2\na,2,1\na,6,3\nb,8,2\na,,4\nb,4,5\n");
        return JsonSerializer.Serialize(new
        {
            version = 1,
            nodes = new[] { new { id = "source", kind = "source.csv", x = 35, y = 30, @params = new { path = csv } } },
            edges = Array.Empty<string>(),
        });
    }

    private static ReviewedCase[] PrepareExperiments(IReadOnlyList<NodeType> manifest, WorkflowColumnAliases aliases, OpenAIWorkflowModel model) =>
        Experiments.Select(e => new ReviewedCase(e, OpenAIWorkflowPayload.Prepare(
            WorkflowGenerationRequest.Prepare(ApprovedWorkflowInstructions.FromExplicitApproval(e.Instruction), aliases, manifest), model))).ToArray();

    private static async Task RunOpenAIExperiment(MainWindow window, string repo, string trace, string mode, string folder, string model)
    {
        var aliases = ExampleAliases();
        var manifest = Field<List<NodeType>>(window, "_allTypes");
        var cases = PrepareExperiments(manifest, aliases, OpenAIWorkflowModel.Select(model));
        if (cases.Any(c => c.Payload.Request.Nodes.Count != 8)) throw new InvalidOperationException("The reviewed catalogue is unavailable.");
        string plan = JsonSerializer.Serialize(new
        {
            Model = model,
            MaximumBatchUsd = cases.Sum(c => c.Payload.MaximumEstimatedCost),
            cases = cases.Select(c => new
            {
                Case = c.Experiment.Id, ExpectedOutcome = c.Experiment.Outcome.ToString(), c.Experiment.Expectation,
                ReviewFile = c.Experiment.Id + ".json", c.Payload.Sha256, c.Payload.InputTokenBound,
                OpenAIWorkflowModel.MaxOutputTokens, c.Payload.MaximumEstimatedCost,
            }),
        }, EvidenceJson);

        if (mode == "review-openai")
        {
            Directory.CreateDirectory(folder);
            foreach (var c in cases) File.WriteAllText(CasePath(folder, c), c.Payload.Json);
            File.WriteAllText(Path.Combine(folder, "plan.json"), plan);
            Console.WriteLine($"Review files: {folder}\nMaximum estimated batch cost: ${cases.Sum(c => c.Payload.MaximumEstimatedCost):F6}");
            return;
        }

        if (!SameBytes(Path.Combine(folder, "plan.json"), plan) || cases.Any(c => !SameBytes(CasePath(folder, c), c.Payload.Json)))
        {
            Console.Error.WriteLine("The saved review files differ from the current payloads. Run review again and inspect every file.");
            throw new InvalidOperationException();
        }
        using var budget = new OpenAIWorkflowBudget(folder);
        var pending = cases.Where(c => !budget.AlreadyAttempted(c.Experiment.Id)).ToList();
        if (pending.Count == 0) { Console.WriteLine("Every reviewed case has already used its attempt."); return; }
        decimal maximum = pending.Sum(c => c.Payload.MaximumEstimatedCost);
        budget.CheckBatch(pending.Count, maximum);
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            throw new InvalidOperationException("Use an interactive local Terminal.");

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            Console.WriteLine($"Exact JSON files reviewed from {folder}");
            foreach (var c in pending) Console.WriteLine($"{c.Experiment.Id}.json  SHA-256 {c.Payload.Sha256}");
            Console.WriteLine($"Pending {pending.Count}, maximum estimated ${maximum:F6}. Prior attempts {budget.Count}, accounted ${budget.AccountedUsd:F6}.");
            Console.WriteLine("After reviewing every JSON file, type APPROVE BATCH AND LOCAL RUNS to authorize these requests, synthetic insertions and explicit tests.");
            string? key = await Task.Run(() =>
            {
                if (Console.ReadLine() != "APPROVE BATCH AND LOCAL RUNS" || cancellation.IsCancellationRequested) return null;
                return ReadMaskedKey(cancellation.Token);
            });
            if (key is null || cancellation.IsCancellationRequested) return;
            try
            {
                string source = ExampleSource(folder);
                using var client = new OpenAIWorkflowClient();
                foreach (var c in pending)
                {
                    if (cancellation.IsCancellationRequested) break;
                    if (!await RunCase(window, repo, folder, trace, source, aliases, manifest, client, budget, c, key, cancellation.Token)) break;
                }
            }
            finally { key = null; }
            Console.WriteLine($"Phase ledger: {budget.Count} attempts, ${budget.AccountedUsd:F6} accounted. See the case reports and attempts.json.");
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static string CasePath(string folder, ReviewedCase c) => Path.Combine(folder, c.Experiment.Id + ".json");
    private static bool SameBytes(string path, string body) => File.Exists(path) &&
        File.ReadAllBytes(path).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(body));

    private static string? ReadMaskedKey(CancellationToken token)
    {
        Console.Write("Paste the dedicated Nota API key here (input hidden), then press Enter. Press Esc to cancel. ");
        var chars = new char[512];
        try
        {
            int length = 0;
            bool invalid = false;
            while (!token.IsCancellationRequested)
            {
                if (!Console.KeyAvailable) { Thread.Sleep(30); continue; }
                ConsoleKeyInfo input = Console.ReadKey(intercept: true);
                if (input.Key == ConsoleKey.Escape) return null;
                if (input.Key == ConsoleKey.Enter)
                {
                    if (!invalid && length >= 12 && chars[0] == 's' && chars[1] == 'k' && chars[2] == '-')
                        return new string(chars, 0, length);
                    Console.Write("Invalid key format. Re-enter or press Esc. ");
                    Array.Clear(chars);
                    length = 0;
                    invalid = false;
                    continue;
                }
                if (input.Key == ConsoleKey.Backspace && length > 0) chars[--length] = '\0';
                else if (length < chars.Length && (char.IsAsciiLetterOrDigit(input.KeyChar) || input.KeyChar is '-' or '_' or '.'))
                    chars[length++] = input.KeyChar;
                else if (input.Key != ConsoleKey.Backspace) invalid = true;
            }
            return null;
        }
        finally { Array.Clear(chars); Console.WriteLine(); }
    }

    private static async Task<bool> RunCase(MainWindow window, string repo, string folder, string trace, string source,
        WorkflowColumnAliases aliases, IReadOnlyList<NodeType> manifest, OpenAIWorkflowClient client,
        OpenAIWorkflowBudget budget, ReviewedCase c, string key, CancellationToken token)
    {
        Require((bool)Invoke(window, "LoadGraph", source)!, "load fictional source");
        Select(window, Nodes(window).Single());
        var target = window.CaptureWorkflowTarget();
        var history = History(window);
        string before = Saved(window), rpc = File.ReadAllText(trace);
        string id = c.Experiment.Id;
        OpenAIWorkflowReply? reply = null;
        WorkflowGenerationResult? result = null;
        string? failure = null, validation = null;
        NativeEvidence? native = null;
        bool? cleanBoundary = null;

        budget.Reserve(id, c.Payload);
        var clock = Stopwatch.StartNew();
        decimal accounted = c.Payload.MaximumEstimatedCost;
        try
        {
            result = await WorkflowGeneration.GenerateAsync(c.Payload.Request, async (_, ct) =>
            {
                reply = await client.SendAsync(c.Payload, key, ct).ConfigureAwait(false);
                return reply.ModelText is { } modelText ? c.Payload.ToWorkflowResult(modelText)
                    : throw new InvalidOperationException("No structured response was available.");
            }, TimeSpan.FromSeconds(45), token);
        }
        catch (TimeoutException) { failure = "Timeout"; }
        catch (OperationCanceledException) { failure = "Cancelled"; }
        catch (FormatException) { failure = "Structured response rejected"; }
        catch (InvalidOperationException) { failure = reply?.Status.ToString() ?? "Request failed"; }
        finally { clock.Stop(); accounted = budget.Finish(id, c.Payload, reply?.Usage); }

        if (reply?.ModelText is { } text) File.WriteAllText(Path.Combine(folder, id + ".model.json"), text);
        bool budgetMismatch = reply?.Usage is { } usage &&
            (usage.InputTokens > c.Payload.InputTokenBound || usage.OutputTokens > OpenAIWorkflowModel.MaxOutputTokens);
        if (result?.ProposalJson is { } proposal && !token.IsCancellationRequested && !budgetMismatch)
        {
            string? resolved = null;
            try
            {
                resolved = aliases.ResolveProposal(proposal);
                WorkflowProposal.Validate(resolved, manifest, target.Binding.Node.Type.Outputs.Single(p => p.Name == target.Binding.Output));
                validation = "Accepted";
            }
            catch (FormatException) { validation = "Local proposal rejected"; resolved = null; }
            if (resolved is not null)
            {
                try
                {
                    window.InsertReviewedWorkflow(target, resolved, approved: true, token);
                    native = await VerifyNativeExperiment(window, repo, folder, trace, id, before, rpc, token);
                    cleanBoundary = native.NoImplicitRpc;
                }
                catch (OperationCanceledException) { failure = "Cancelled"; }
                catch (InvalidOperationException) { failure = "Native verification failed"; }
                catch (IOException) { failure = "Local evidence or CLI failed"; }
                catch (JsonException) { failure = "Local CLI JSON invalid"; }
            }
        }
        if (native is null && Saved(window) == before)
            cleanBoundary = History(window) == history && File.ReadAllText(trace) == rpc;

        File.WriteAllText(Path.Combine(folder, id + ".report.json"), JsonSerializer.Serialize(new
        {
            Case = id, c.Experiment.Instruction, c.Experiment.Expectation, ExpectedOutcome = c.Experiment.Outcome.ToString(),
            ActualOutcome = result?.Outcome.ToString(), OutcomeMatches = result?.Outcome == c.Experiment.Outcome,
            InitialStructuredValidity = result is not null, LocalValidation = validation, Native = native,
            NoImplicitRpcAndUnappliedHistoryPreserved = cleanBoundary, Failure = failure,
            Status = reply?.Status.ToString(), HttpStatus = reply?.HttpStatus, ResponseId = reply?.ResponseId,
            Usage = reply?.Usage, Detail = reply?.Detail,
            LatencyMs = reply?.ElapsedMilliseconds ?? clock.Elapsed.TotalMilliseconds,
            EstimatedUsd = accounted, UsageAvailable = reply?.Usage is not null, ReportingBoundExceeded = budgetMismatch,
        }, EvidenceJson));
        Console.WriteLine($"{id}: {result?.Outcome.ToString() ?? failure}; {validation ?? "no graph applied"}; ${accounted:F6}");
        // Stop on transport or billing failures. Valid responses with model mistakes remain useful evidence.
        return !token.IsCancellationRequested && !budgetMismatch && failure is not ("Timeout" or "Cancelled") &&
            reply is not null && reply.Status is OpenAIWorkflowStatus.Completed or OpenAIWorkflowStatus.Refused
                or OpenAIWorkflowStatus.Incomplete or OpenAIWorkflowStatus.MissingOutput or OpenAIWorkflowStatus.UnexpectedOutput
                or OpenAIWorkflowStatus.MalformedResponse;
    }
}
