using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nota;

static partial class WorkflowProposalSmoke
{
    private const string MockKey = "sk-proj-REDACTED_MOCK_ONLY_901734";
    private const string Clarification = """{"version":1,"outcome":"clarification_required","proposal":null,"message":"Which grouping?","assumptions":[]}""";
    private const string Unsupported = """{"version":1,"outcome":"unsupported_analysis","proposal":null,"message":"The catalogue cannot perform this analysis.","assumptions":[]}""";
    private const string Incomplete = """{"status":"incomplete","model":"gpt-5.4-mini-2026-03-17"}""";
    private const string MockCase = """
        {"version":1,"outcome":"proposal","proposal":{"version":1,"nodes":[
        {"id":"complete","kind":"simple.drop_missing","params":[{"name":"columns","value":"column_002"}]},
        {"id":"means","kind":"simple.summarize","params":[{"name":"by","value":"column_001"},{"name":"metrics","value":"n(), mean(column_002) as average"}]},
        {"id":"rows","kind":"sink.preview","params":[{"name":"n","value":2}]}],
        "edges":[{"sourceId":"$table","sourceOut":"out","targetId":"complete","targetIn":"frame"},
        {"sourceId":"complete","sourceOut":"out","targetId":"means","targetIn":"frame"},
        {"sourceId":"complete","sourceOut":"out","targetId":"rows","targetIn":"frame"}]},"message":null,"assumptions":[]}
        """;

    private sealed class MockResponses(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => respond(request, token);
    }

    private static HttpResponseMessage Reply(HttpStatusCode code, string content) =>
        new(code) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    private static string ModelReply(string text, string type = "output_text") => JsonSerializer.Serialize(new
    {
        id = "resp_offline123", model = OpenAIWorkflowModel.Snapshot, status = "completed",
        output = new[] { new { type = "message", role = "assistant", content = new[] { new { type, text } } } },
        usage = new { input_tokens = 2000, input_tokens_details = new { cached_tokens = 1024 },
            output_tokens = 430, output_tokens_details = new { reasoning_tokens = 130 } },
    });

    private static async Task CheckOpenAIAdapter(MainWindow window, string repo, string output, string trace)
    {
        Console.WriteLine("CHECKS OpenAI adapter (mock transport only)");
        var aliases = ExampleAliases();
        var manifest = Field<List<NodeType>>(window, "_allTypes");
        var model = OpenAIWorkflowModel.Select(OpenAIWorkflowModel.Snapshot);
        var plan = PrepareExperiments(manifest, aliases, model);
        OpenAIWorkflowPayload payload = plan[0].Payload;
        JsonObject body = JsonNode.Parse(payload.Json)!.AsObject();
        var input = body["input"]!.AsArray();
        var schema = body["text"]!["format"]!["schema"]!.AsObject();
        var graphSchema = schema["properties"]!["proposal"]!["anyOf"]![0]!;
        string[] kinds = graphSchema["properties"]!["nodes"]!["items"]!["properties"]!["kind"]!["enum"]!
            .AsArray().Select(c => c!.GetValue<string>()).ToArray();
        Require(plan.Length == 10 && plan.Select(c => c.Payload.Sha256).Distinct().Count() == 10 &&
            plan.Sum(c => c.Payload.MaximumEstimatedCost) < 1m, "ten distinct fictional payloads fit the worst-case batch limit");
        Require(kinds.Length == 8 && kinds.SequenceEqual(payload.Request.Nodes.Select(n => n.Kind)) &&
            body["text"]!["format"]!["strict"]!.GetValue<bool>() && !schema["additionalProperties"]!.GetValue<bool>() &&
            schema["required"]!.AsArray().Count == schema["properties"]!.AsObject().Count,
            "strict schema uses exactly the reviewed runtime node kinds");
        Require(body["store"]!.GetValue<bool>() == false && body["tools"]!.AsArray().Count == 0 &&
            body["background"]!.GetValue<bool>() == false && body["prompt_cache_retention"]!.GetValue<string>() == "in_memory" &&
            body["reasoning"]!["effort"]!.GetValue<string>() == "low" && body["previous_response_id"] is null,
            "payload has no tools, retention opt-in, or conversation threading");
        string source = ExampleSource(output);
        Require(plan.All(c => new[] { "cohort_tag", "score_measure", "record_marker", "fictional-source.csv", output, "b,8,2", MockKey }
            .All(s => !c.Payload.Json.Contains(s, StringComparison.Ordinal))), "no fixture content, local names, paths, or credentials in outbound bodies");
        Require(plan.Skip(1).All(c => JsonNode.DeepEquals(input[0], JsonNode.Parse(c.Payload.Json)!["input"]![0])) &&
            PrepareExperiments(manifest, aliases, model).Select(c => c.Payload.Json).SequenceEqual(plan.Select(c => c.Payload.Json)),
            "payloads are deterministic and share the complete leading instruction/catalogue message");
        Require(model.Estimate(2000, 430, 1024) == 0.0027438m, "usage accounting separates cached input and includes all output tokens");
        Throws<ArgumentException>(() => OpenAIWorkflowModel.Select("some-other-model"), "no unreviewed model or fallback");
        Throws<FormatException>(() => ApprovedWorkflowInstructions.FromExplicitApproval("Read /private/local/file.csv"),
            "path-looking instructions cannot reach the payload");

        using var success = new OpenAIWorkflowClient(new MockResponses(async (request, ct) =>
        {
            Require(request.Method == HttpMethod.Post && request.RequestUri == OpenAIWorkflowClient.Endpoint &&
                request.Headers.Authorization?.Scheme == "Bearer" && request.Headers.Authorization.Parameter == MockKey,
                "authentication is confined to the official endpoint header");
            Require((await request.Content!.ReadAsByteArrayAsync(ct)).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(payload.Json)),
                "mock transport receives the exact reviewed UTF-8 bytes");
            return Reply(HttpStatusCode.OK, ModelReply(MockCase));
        }));
        async Task<WorkflowGenerationResult> Generate(OpenAIWorkflowClient client, CancellationToken token = default, TimeSpan? timeout = null)
            => await WorkflowGeneration.GenerateAsync(payload.Request, async (_, ct) =>
            {
                var reply = await client.SendAsync(payload, MockKey, ct);
                return payload.ToWorkflowResult(reply.ModelText ?? throw new FormatException("No structured content."));
            }, timeout ?? TimeSpan.FromSeconds(2), token);
        var successful = await Generate(success);
        Require(successful.Outcome == WorkflowOutcome.Proposal &&
            JsonNode.Parse(successful.ProposalJson!)!["nodes"]![2]!["params"]!["n"]!.GetValue<int>() == 2,
            "transport preserves heterogeneous parameters while converting to native proposal format");

        async Task<OpenAIWorkflowReply> CheckStatus(HttpStatusCode http, string response, OpenAIWorkflowStatus expected)
        {
            using var client = new OpenAIWorkflowClient(new MockResponses((_, _) => Task.FromResult(Reply(http, response))));
            var reply = await client.SendAsync(payload, MockKey, default);
            Require(reply.Status == expected, "mocked " + expected);
            return reply;
        }
        foreach (var (http, response, expected) in new[]
        {
            (HttpStatusCode.Unauthorized, MockKey, OpenAIWorkflowStatus.Authentication),
            (HttpStatusCode.TooManyRequests, """{"error":{"code":"rate_limit_exceeded"}}""", OpenAIWorkflowStatus.RateLimit),
            (HttpStatusCode.TooManyRequests, """{"error":{"code":"insufficient_quota"}}""", OpenAIWorkflowStatus.ExpenditureLimit),
            (HttpStatusCode.ServiceUnavailable, "temporary", OpenAIWorkflowStatus.ServerError),
            (HttpStatusCode.BadRequest, MockKey, OpenAIWorkflowStatus.Rejected),
            (HttpStatusCode.Redirect, "redirect", OpenAIWorkflowStatus.Redirect),
            (HttpStatusCode.OK, "{", OpenAIWorkflowStatus.MalformedResponse),
            (HttpStatusCode.OK, Incomplete, OpenAIWorkflowStatus.Incomplete),
            (HttpStatusCode.OK, Incomplete.Replace("incomplete", "completed"), OpenAIWorkflowStatus.MissingOutput),
            (HttpStatusCode.OK, ModelReply("refusal text", "refusal"), OpenAIWorkflowStatus.Refused),
            (HttpStatusCode.OK, ModelReply("forbidden tool", "function_call"), OpenAIWorkflowStatus.UnexpectedOutput),
            (HttpStatusCode.OK, ModelReply(MockCase).Replace(OpenAIWorkflowModel.Snapshot, "different-model"), OpenAIWorkflowStatus.UnexpectedModel),
            (HttpStatusCode.OK, new string('a', 256 * 1024 + 1), OpenAIWorkflowStatus.TooLarge),
            (HttpStatusCode.OK, ModelReply(Clarification.Replace("Which grouping?", "\\u0073" + MockKey[1..])), OpenAIWorkflowStatus.SensitiveOutput),
        })
        {
            var reply = await CheckStatus(http, response, expected);
            if (expected is OpenAIWorkflowStatus.Authentication or OpenAIWorkflowStatus.Rejected or OpenAIWorkflowStatus.SensitiveOutput)
                Require(reply.ModelText is null && !reply.ToString().Contains(MockKey, StringComparison.Ordinal), "failure discards credential-like response content");
        }
        using var failedNetwork = new OpenAIWorkflowClient(new MockResponses((_, _) => throw new HttpRequestException(MockKey)));
        var networkReply = await failedNetwork.SendAsync(payload, MockKey, default);
        Require(networkReply.Status == OpenAIWorkflowStatus.NetworkError && !networkReply.ToString().Contains(MockKey), "network diagnostics never echo transport exceptions");
        foreach (var (content, outcome) in new[] { (Clarification, WorkflowOutcome.ClarificationRequired), (Unsupported, WorkflowOutcome.UnsupportedAnalysis) })
        {
            using var client = new OpenAIWorkflowClient(new MockResponses((_, _) => Task.FromResult(Reply(HttpStatusCode.OK, ModelReply(content)))));
            var transportReply = await client.SendAsync(payload, MockKey, default);
            Require(transportReply.Usage is { InputTokens: 2000, CachedInputTokens: 1024, OutputTokens: 430, ReasoningTokens: 130 },
                "mock usage preserves cached and reasoning token counts");
            var result = await Generate(client);
            Require(result.Outcome == outcome && result.ProposalJson is null, "model outcome remains non-executable " + outcome);
        }

        foreach (string malformed in new[] { "{", Clarification.Replace("\"assumptions\":[]", "\"unexpected\":[]"),
            MockCase.Replace("{\"name\":\"n\",\"value\":2}", "{\"name\":\"n\",\"value\":2},{\"name\":\"n\",\"value\":3}"),
            MockCase.Replace("\"value\":2", "\"value\":true") })
            Throws<FormatException>(() => payload.ToWorkflowResult(malformed), "malformed structured output rejected");
        Throws<FormatException>(() => payload.ToWorkflowResult(MockCase.Replace("simple.summarize", "transform.python")),
            "out-of-catalogue kind also fails at the transport boundary");

        using var delayed = new OpenAIWorkflowClient(new MockResponses(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new UnreachableException();
        }));
        using var stop = new CancellationTokenSource();
        Task<WorkflowGenerationResult> cancelled = Generate(delayed, stop.Token);
        await ThrowsAsync<InvalidOperationException>(() => delayed.SendAsync(payload, MockKey, default), "second active request is rejected");
        stop.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => cancelled, "HTTP cancellation wins");
        var lateReply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lateClient = new OpenAIWorkflowClient(new MockResponses((_, _) => lateReply.Task));
        await ThrowsAsync<TimeoutException>(() => Generate(lateClient, timeout: TimeSpan.FromMilliseconds(20)), "timeout rejects a late response");
        lateReply.SetResult(Reply(HttpStatusCode.OK, ModelReply(MockCase)));

        string ledger = Path.Combine(output, "mock-ledger");
        using (var budget = new OpenAIWorkflowBudget(ledger))
        {
            Throws<InvalidOperationException>(() => budget.CheckBatch(13, 0), "13th attempt blocked");
            Throws<InvalidOperationException>(() => budget.CheckBatch(1, 1.01m), "uncached expenditure guard blocks overspend");
            budget.Reserve("interrupted", payload);
            Throws<IOException>(() => new OpenAIWorkflowBudget(ledger).Dispose(), "second harness cannot open the phase ledger");
        }
        using (var budget = new OpenAIWorkflowBudget(ledger))
        {
            Require(budget.Count == 1 && budget.AccountedUsd == payload.MaximumEstimatedCost, "unsettled reservation survives restart");
            Throws<InvalidOperationException>(() => budget.Reserve("interrupted", payload), "no retry of an attempted case");
            for (int i = 0; i < 10; i++)
            {
                budget.Reserve("test" + i, payload);
                budget.Finish("test" + i, payload, new OpenAIWorkflowUsage(0, 0, 0, 0));
            }
            budget.Reserve("unknown", payload);
            Require(budget.Finish("unknown", payload, null) == payload.MaximumEstimatedCost && budget.Count == 12,
                "missing usage keeps worst-case estimate");
            Throws<InvalidOperationException>(() => budget.Reserve("too-many", payload), "persistent ledger enforces 12 total attempts");
        }
        using (var budget = new OpenAIWorkflowBudget(Path.Combine(output, "mock-overrun")))
        {
            budget.Reserve("overrun", payload);
            budget.Finish("overrun", payload, new OpenAIWorkflowUsage(payload.InputTokenBound + 1, 0, 1, 0));
            Throws<InvalidOperationException>(() => budget.CheckBatch(1, 0m), "unanticipated token usage blocks further requests");
        }

        Require((bool)Invoke(window, "LoadGraph", source)!, "load synthetic OpenAI test source");
        Select(window, Nodes(window).Single());
        var stale = window.CaptureWorkflowTarget();
        Require((bool)Invoke(window, "LoadGraph", source)!, "same serialized source reopened as a new binding");
        Select(window, Nodes(window).Single());
        var current = window.CaptureWorkflowTarget();
        string resolved = aliases.ResolveProposal(successful.ProposalJson!);
        string before = Saved(window), rpc = File.ReadAllText(trace);
        var history = History(window);
        Throws<InvalidOperationException>(() => window.InsertReviewedWorkflow(stale, resolved, true, default), "stale binding rejected");
        Throws<InvalidOperationException>(() => window.InsertReviewedWorkflow(current, resolved, false, default), "no insertion until explicitly authorized");
        Throws<OperationCanceledException>(() => window.InsertReviewedWorkflow(current, resolved, true, stop.Token), "cancelled generation cannot apply");
        Throws<FormatException>(() => aliases.ResolveProposal(successful.ProposalJson!.Replace("simple.summarize", "transform.python")), "unsupported model proposal cannot reach the canvas");
        Throws<FormatException>(() => aliases.ResolveProposal(successful.ProposalJson!.Replace("column_002", "column_999")), "unrecognized aliases are rejected locally");
        Throws<FormatException>(() => window.InsertReviewedWorkflow(current, resolved.Replace("targetIn\":\"frame", "targetIn\":\"missing"), true, default),
            "structurally invalid model proposal cannot modify the canvas");
        Require(Saved(window) == before && History(window) == history && File.ReadAllText(trace) == rpc, "all rejected apply attempts preserve graph, history, and RPC boundary");

        string artifacts = Path.Combine(output, "mock-evidence");
        Directory.CreateDirectory(artifacts);
        var known = plan.Single(c => c.Experiment.Id == "branching");
        using var offline = new OpenAIWorkflowClient(new MockResponses((_, _) => Task.FromResult(Reply(HttpStatusCode.OK, ModelReply(MockCase)))));
        using var evidenceBudget = new OpenAIWorkflowBudget(artifacts);
        Require(await RunCase(window, repo, artifacts, trace, source, aliases, manifest, offline, evidenceBudget, known, MockKey, default),
            "the experiment runner can complete a reserved mocked case");
        string reportPath = Path.Combine(artifacts, "branching.report.json");
        var report = JsonNode.Parse(File.ReadAllText(reportPath))!.AsObject();
        var native = report["Native"]!.Deserialize<NativeEvidence>()!;
        Require(native.NoImplicitRpc && native.Layout && native.UndoRedo && native.Reopened && native.EditablePreview == true,
            "mocked OpenAI branching workflow edits, saves, reopens and undo/redoes without implicit execution");
        Require(native.DesktopExecution && native.DesktopMatchesExpected && native.CliExecution && native.CliMatchesExpected,
            "explicit desktop and CLI runs match independent synthetic expectations");
        Require(evidenceBudget.Count == 1 && evidenceBudget.AccountedUsd == model.Estimate(2000, 430, 1024) &&
            File.ReadAllText(Path.Combine(artifacts, "branching.model.json")) == MockCase && !File.ReadAllText(reportPath).Contains(MockKey),
            "per-case evidence preserves raw safe model text and reconciles usage without credentials");
    }
}
