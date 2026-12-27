using System.Text.Json;
using System.Text.Json.Nodes;
using Nota;

static partial class WorkflowProposalSmoke
{
    private static async Task CheckOfflineGeneration(MainWindow window, string repo, string output, string trace)
    {
        Console.WriteLine("OFFLINE GENERATION");
        const string participant = "private_participant_identifier", condition = "private_experimental_condition";
        const string measurement = "private_reaction_time_ms", date = "private_record_date";
        const string categoryA = "SENTINEL_PRIVATE_ARM_A", categoryB = "SENTINEL_PRIVATE_ARM_B";
        const string participantValue = "SENTINEL_PRIVATE_PARTICIPANT";
        const string localDraft = "SENTINEL_LOCAL_DRAFT_WITH_RESEARCH_VALUES";
        string csv = Path.Combine(output, "SENTINEL_LOCAL_STUDY_PATH.csv");
        File.WriteAllText(csv, $"{participant},{condition},{measurement},{date}\n" +
            $"{participantValue},{categoryB},876543219,2098-01-03\n" +
            $"p2,{categoryA},876543210,2098-01-04\n" +
            $"p3,{categoryA},876543214,2098-01-05\n" +
            $"p4,{categoryB},876543219,2098-01-06\n" +
            $"p5,{categoryA},,2098-01-07\n");
        string source = JsonSerializer.Serialize(new
        {
            version = 1,
            nodes = new[] { new { id = "source", kind = "source.csv", x = 35, y = 30, @params = new { path = csv } } },
            edges = Array.Empty<object>(),
        });
        Require((bool)Invoke(window, "LoadGraph", source)!, "offline synthetic source loaded");
        Invoke(window, "Snapshot");
        Invoke(window, "Snapshot");
        Invoke(window, "Undo");
        string saved = Saved(window), rpc = File.ReadAllText(trace);
        var history = History(window);

        var declared = new[]
        {
            new LocalWorkflowColumn(participant, WorkflowColumnType.Text, WorkflowColumnRole.Identifier),
            new LocalWorkflowColumn(condition, WorkflowColumnType.Text, WorkflowColumnRole.Group),
            new LocalWorkflowColumn(measurement, WorkflowColumnType.Number, WorkflowColumnRole.Measurement),
            new LocalWorkflowColumn(date, WorkflowColumnType.Date, WorkflowColumnRole.Time),
        };
        var aliases = new WorkflowColumnAliases(declared);
        NodeType[] manifest = Field<List<NodeType>>(window, "_allTypes").ToArray();
        var approval = ApprovedWorkflowInstructions.FromExplicitApproval("Summarize column_003 by column_002 using a mean and count.");
        WorkflowGenerationRequest request = WorkflowGenerationRequest.Prepare(approval, aliases, manifest);
        string prepared = request.ToJson();
        File.WriteAllText(Path.Combine(output, "prepared-request.json"), prepared);

        Require(prepared == WorkflowGenerationRequest.Prepare(approval, new WorkflowColumnAliases(declared), manifest.Reverse().ToArray()).ToJson(),
            "offline request and catalogue serialize deterministically across manifest order");
        string[] kinds = { "LazyFrame.select", "expr.column", "simple.drop_missing", "simple.keep_columns", "simple.remove_duplicates", "simple.sort", "simple.summarize", "sink.preview" };
        Require(request.Nodes.Select(n => n.Kind).SequenceEqual(kinds), "catalogue contains exactly the eight reviewed kinds");
        Require(request.Nodes.Single(n => n.Kind == "simple.keep_columns").Parameters.Single().Required &&
            request.Nodes.Single(n => n.Kind == "LazyFrame.select").Inputs.Any(p => p.Name == "exprs" && !p.Optional && p.Variadic) &&
            request.Nodes.Single(n => n.Kind == "sink.preview").Parameters.Single().Default.GetInt32() == 0 &&
            request.Nodes.Single(n => n.Kind == "simple.remove_duplicates").Parameters.Single(p => p.Name == "keep").Choices!.SequenceEqual(new[] { "first", "last", "any", "none" }),
            "catalogue uses the validator's effective required flags, defaults and choices");
        NodeType preview = manifest.Single(n => n.Kind == "sink.preview");
        NodeType drift = preview with { Params = preview.Params.Append(new ParamSpec("path", "str", "/private/unreviewed", false)).ToList() };
        Require(WorkflowProposal.BuildCatalogue(manifest.Where(n => n != preview).Append(drift).ToArray()).All(n => n.Kind != preview.Kind),
            "catalogue omits a reviewed kind when the manifest adds an unreviewed parameter");
        Require(request.Columns.SequenceEqual(new[]
        {
            new WorkflowColumn("column_001", "text", "identifier"), new WorkflowColumn("column_002", "text", "group"),
            new WorkflowColumn("column_003", "number", "measurement"), new WorkflowColumn("column_004", "date", "time"),
        }), "prepared structure exposes only deterministic identifiers, types and declared roles");
        Require(new WorkflowColumnAliases(new[] { new LocalWorkflowColumn("column_001", WorkflowColumnType.Text) }).Columns.Single().Id == "column_002",
            "public alias avoids an identical local column name");
        using (JsonDocument doc = JsonDocument.Parse(prepared))
            Require(doc.RootElement.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[] { "columns", "graphRules", "instructions", "nodes", "version" }),
                "request has only the reviewed schema fields");
        Require(new[] { participant, condition, measurement, date, participantValue, categoryA, categoryB, "876543219",
            "2098-01-03", "876543212", csv, Path.GetFileName(csv), localDraft, "SENTINEL_CREDENTIAL" }.All(s => !prepared.Contains(s, StringComparison.Ordinal)),
            "prepared JSON contains no local names, dataset sentinels, local intentions, credentials or paths");
        Throws<FormatException>(() => ApprovedWorkflowInstructions.FromExplicitApproval("Use /private/study.csv"), "review rejects a path");
        Throws<FormatException>(() => ApprovedWorkflowInstructions.FromExplicitApproval("Use data/study.csv"), "review rejects a relative dataset path");
        Throws<FormatException>(() => ApprovedWorkflowInstructions.FromExplicitApproval("api key: SENTINEL_CREDENTIAL"), "review rejects credential-like text");
        Throws<FormatException>(() => WorkflowGenerationRequest.Prepare(ApprovedWorkflowInstructions.FromExplicitApproval($"Use {measurement}"), aliases, manifest),
            "request rejects an approved string containing a known local column name");
        Throws<FormatException>(() => new WorkflowColumnAliases(new[] { declared[0], declared[0] with { Name = participant.ToUpperInvariant() } }),
            "ambiguous declared names are rejected");
        Throws<FormatException>(() => new WorkflowColumnAliases(new[] { declared[0] with { Name = "bad,column" } }), "invalid local column grammar is rejected");

        string Fixture(string name) => File.ReadAllText(Path.Combine(repo, "tests/frontend/fixtures/generated-" + name + ".json"));
        Task<WorkflowGenerationResult> Simulate(string fixture, Task? gate = null) =>
            WorkflowGeneration.GenerateAsync(request, async (input, callToken) =>
            {
                if (input.ToJson() != prepared) throw new InvalidOperationException("Generator received a different request.");
                if (gate is not null) await gate.WaitAsync(callToken).ConfigureAwait(false);
                return await WorkflowGeneration.SimulateAsync(fixture, TimeSpan.FromMilliseconds(30), callToken).ConfigureAwait(false);
            }, TimeSpan.FromSeconds(2), default);

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Simulate(Fixture("sequential"), start.Task);
        Require(!pending.IsCompleted && Saved(window) == saved, "fixture generation yields without changing the graph");
        start.SetResult();
        WorkflowGenerationResult success = await pending;
        Require(success.Outcome == WorkflowOutcome.Proposal && success.ProposalJson is not null && success.Assumptions.Count == 1,
            "successful response keeps a proposal and separate assumptions");
        var clarification = await Simulate(Fixture("clarification"));
        Require(clarification.Outcome == WorkflowOutcome.ClarificationRequired && clarification.ProposalJson is null && clarification.Message!.EndsWith('?'),
            "clarification returns a question without a graph");
        var unsupported = await Simulate(Fixture("unsupported"));
        Require(unsupported.Outcome == WorkflowOutcome.UnsupportedAnalysis && unsupported.ProposalJson is null && unsupported.Message is not null,
            "unsupported analysis returns an explanation without a graph");

        await ThrowsAsync<FormatException>(() => Simulate("{"), "malformed response fails");
        await ThrowsAsync<FormatException>(() => Simulate("""{"version":1,"outcome":"unknown"}"""), "unknown outcome fails");
        await ThrowsAsync<FormatException>(() => Simulate("""{"version":1,"outcome":"clarification_required","message":"Choose a column.","proposal":{}}"""),
            "clarification cannot carry an executable proposal");
        await ThrowsAsync<FormatException>(() => Simulate("""{"version":1,"outcome":"proposal","proposal":{},"path":"local-file.csv"}"""),
            "response rejects unrecognised payload fields");
        using (var cancellation = new CancellationTokenSource())
        {
            var waiting = WorkflowGeneration.GenerateAsync(request,
                (_, token) => WorkflowGeneration.SimulateAsync(Fixture("sequential"), TimeSpan.FromSeconds(1), token),
                TimeSpan.FromSeconds(2), cancellation.Token);
            cancellation.Cancel();
            await ThrowsAsync<OperationCanceledException>(() => waiting, "in-flight generation is cancelled");
        }
        bool providerStarted = false;
        await ThrowsAsync<OperationCanceledException>(() => WorkflowGeneration.GenerateAsync(request, (_, _) =>
        {
            providerStarted = true;
            return Task.FromResult(Fixture("sequential"));
        }, TimeSpan.FromSeconds(2), new CancellationToken(true)), "pre-cancelled generation returns cancellation");
        Require(!providerStarted, "pre-cancelled generation never starts the adapter");
        using (var cancellation = new CancellationTokenSource())
            await ThrowsAsync<OperationCanceledException>(() => WorkflowGeneration.GenerateAsync(request, (_, _) =>
            {
                cancellation.Cancel();
                return Task.FromResult(Fixture("sequential"));
            }, TimeSpan.FromSeconds(2), cancellation.Token), "a response arriving after cancellation is discarded");
        await ThrowsAsync<TimeoutException>(() => WorkflowGeneration.GenerateAsync(request,
            (_, _) => new TaskCompletionSource<string>().Task, TimeSpan.FromMilliseconds(20), default),
            "generation deadline bounds an adapter that ignores cancellation");
        await ThrowsAsync<IOException>(() => WorkflowGeneration.GenerateAsync(request,
            (_, _) => Task.FromException<string>(new IOException("fixture generator failure")), TimeSpan.FromSeconds(2), default),
            "adapter failure remains distinct from timeout and cancellation");

        string aliased = success.ProposalJson!;
        Throws<FormatException>(() => aliases.ResolveProposal(Mutate(aliased, p => Params(p, 0)["columns"] = "column_999")), "unknown alias is rejected");
        Throws<FormatException>(() => aliases.ResolveProposal(Mutate(aliased, p => Params(p, 2)["metrics"] = "mean(column_003) where 1=1")),
            "conditional metric syntax cannot bypass alias resolution");
        Throws<FormatException>(() => aliases.ResolveProposal(Mutate(aliased, p => Params(p, 2)["metrics"] = "mean(column_003) as column_002")),
            "metric output cannot shadow the alias namespace");
        Throws<FormatException>(() => aliases.ResolveProposal(Mutate(aliased, p => Node(p, 0)["kind"] = "transform.python")),
            "unsupported kind in a successful response is rejected locally");
        Throws<FormatException>(() => window.InsertWorkflowProposal(aliases.ResolveProposal(Mutate(aliased, p => Params(p, 0)["path"] = csv))),
            "unsafe parameter cannot pass from a response to the canvas");
        Require(Saved(window) == saved && History(window) == history && File.ReadAllText(trace) == rpc,
            "timeouts, failures, rejections and non-proposals preserve graph and history and issue zero RPCs");

        var directional = new WorkflowColumnAliases(new[] { new LocalWorkflowColumn("measurement desc", WorkflowColumnType.Number) });
        var resolvedSort = JsonNode.Parse(directional.ResolveProposal("""
            {"version":1,"nodes":[{"id":"s","kind":"simple.sort","params":{"by":"column_001"}}],"edges":[]}
            """))!.AsObject();
        Require(Params(resolvedSort, 0)["by"]!.GetValue<string>() == "measurement desc asc", "suffix is separate from the resolved column name");
        string sequential = aliases.ResolveProposal(aliased);
        var local = JsonNode.Parse(sequential)!.AsObject();
        Require(Params(local, 1)["columns"]!.GetValue<string>() == $"{condition}, {measurement}" &&
            Params(local, 2)["metrics"]!.GetValue<string>() == $"n(), mean({measurement}) as average_time" &&
            Params(local, 3)["by"]!.GetValue<string>() == $"{condition} desc",
            "alias resolver maps list and metric operands and preserves output names and sort direction");

        window.InsertWorkflowProposal(sequential);
        string inserted = Saved(window);
        Invoke(window, "Undo");
        Require(Saved(window) == saved, "offline generated workflow is removed with one undo");
        Invoke(window, "Redo");
        Require(Saved(window) == inserted && File.ReadAllText(trace) == rpc, "redo restores the offline workflow without contacting the backend");
        await RunButton(window);
        CheckMeans(Result(window, Nodes(window).Last()), (categoryA, 2, 876543212), (categoryB, 1, 876543219));
        Require(Result(window, Nodes(window).Last()).GetProperty("rows")[0][0].GetString() == categoryB, "aliased descending sort is applied");
        string seqFile = Save(window, output, "offline-sequential", Nodes(window).Last());
        await (Task)Invoke(window, "OpenGraphFile", seqFile)!;
        Require(Saved(window) == inserted, "offline sequential document reopens exactly");

        Require((bool)Invoke(window, "LoadGraph", source)!, "synthetic table restored before branching generation");
        string beforeBranch = File.ReadAllText(trace);
        var branching = await Simulate(Fixture("branching"));
        window.InsertWorkflowProposal(aliases.ResolveProposal(branching.ProposalJson!));
        var branchNodes = Nodes(window).Skip(1).ToList();
        var projection = branchNodes.Single(n => n.Type.Kind == "LazyFrame.select");
        Require(Edges(window).Count(e => e.TargetId == projection.Id && e.TargetIn == "exprs") == 2 &&
            branchNodes.Where(n => n.Type.Kind == "expr.column").Select(n => n.Params["name"]).SequenceEqual(new object[] { condition, measurement }),
            "branching offline proposal resolves column expressions and retains variadic wires");
        Require(File.ReadAllText(trace) == beforeBranch, "branching offline generation and insertion use no backend requests");
        await RunButton(window);
        var means = branchNodes.Single(n => n.Type.Kind == "simple.summarize");
        CheckMeans(Result(window, means), (categoryA, 2, 876543212), (categoryB, 2, 876543219));
        string branchFile = Save(window, output, "offline-branching", means);
        string branchSaved = Saved(window);
        await (Task)Invoke(window, "OpenGraphFile", branchFile)!;
        Require(Saved(window) == branchSaved, "offline branching document reopens exactly");
    }

    private static void Throws<T>(Action action, string description) where T : Exception
    {
        try { action(); }
        catch (T) { Console.WriteLine("PASS " + description); return; }
        throw new Exception("Expected failure: " + description);
    }

    private static async Task ThrowsAsync<T>(Func<Task> action, string description) where T : Exception
    {
        try { await action(); }
        catch (T) { Console.WriteLine("PASS " + description); return; }
        throw new Exception("Expected async failure: " + description);
    }
}
