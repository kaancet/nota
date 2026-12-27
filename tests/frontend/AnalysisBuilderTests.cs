using System.Net;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Nota;

static partial class WorkflowProposalSmoke
{
    private const string UiDraft = "Drop rows missing [[score_measure]]. Summarize counts and means by [[cohort_tag]] and show a two-row preview in a separate branch.";
    private const string UiSchema = "cohort_tag | text\nscore_measure | number\nrecord_marker | integer";

    private static async Task CheckAnalysisBuilder(MainWindow window, string repo, string output, string trace)
    {
        Console.WriteLine("CHECKS native Generate Analysis (mock transport only)");
        string artifacts = Path.Combine(output, "analysis-ui");
        string ledger = Path.Combine(output, "phase-v-mock-ledger");
        Directory.CreateDirectory(artifacts);
        Directory.CreateDirectory(ledger);
        Environment.SetEnvironmentVariable("NOTA_AI_BUDGET_DIR", ledger);
        window.AnalysisClient = () => throw new InvalidOperationException("The UI smoke test requires a mock transport.");
        string source = ExampleSource(artifacts);
        string csv = Path.Combine(artifacts, "fictional-source.csv");
        string seed = File.ReadAllText(csv);
        File.AppendAllText(csv, "fictional_private_category,9876543210,971\n");
        var manifest = Field<List<NodeType>>(window, "_allTypes");
        var budgetPayload = PrepareExperiments(manifest, ExampleAliases(), OpenAIWorkflowModel.Select(OpenAIWorkflowModel.Snapshot))[0].Payload;
        using (var budget = new OpenAIWorkflowBudget(ledger))
        {
            budget.Reserve("existing-harness-case", budgetPayload);
            budget.Finish("existing-harness-case", budgetPayload, null);
        }

        string empty = """{"version":1,"nodes":[],"edges":[]}""";
        Require((bool)Invoke(window, "LoadGraph", empty)!, "open an empty graph for UI entry test");
        var entry = window.FindControl<Button>("GenerateAnalysisButton")!;
        Require(entry.Content as string == "Generate Analysis…" && NativeMenu.GetMenu(window)!.Items.OfType<NativeMenuItem>()
            .Any(m => m.Header == "Edit" && m.Menu!.Items.OfType<NativeMenuItem>().Any(item => item.Header == "Generate Analysis…")),
            "Generate Analysis is discoverable in the palette and Edit menu");
        Click(entry);
        Require(Field<AnalysisBuilderWindow?>(window, "_analysisBuilder") is null &&
            window.FindControl<TextBlock>("StatusText")!.Text!.Contains("table output"), "entry explains the missing table");
        LoadSource(window, source);

        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        string originalRpc = File.ReadAllText(trace);
        var ui = OpenBuilder(window, entry);
        Require(ControlOf<TextBox>(ui, "AnalysisSchema").Text == "" && File.ReadAllText(trace) == originalRpc,
            "opening without cached metadata offers manual declaration and performs zero requests");
        Require(ControlOf<TextBlock>(ui, "AnalysisSource").Text!.Contains("fictional-source.csv"),
            "source identity appears locally");
        ui.Close();
        Require(Field<AnalysisBuilderWindow?>(window, "_analysisBuilder") is null, "closing clears the active builder");

        await RunButton(window);
        Select(window, Nodes(window).Single());
        string baseline = Saved(window), rpc = File.ReadAllText(trace);
        var history = History(window);
        await CaptureUi(window, artifacts, "01-entry-dark");
        ui = OpenBuilder(window, entry);
        Require(ui.ActualThemeVariant == ThemeVariant.Dark &&
            ControlOf<TextBox>(ui, "AnalysisSchema").Text == UiSchema.Replace("score_measure | number", "score_measure | integer"),
            "dark theme uses the last available names and types");
        Require(File.ReadAllText(trace) == rpc, "cached structural context needs no execution");
        await CaptureUi(ui, artifacts, "02-builder-dark");

        await SetMockKey(ui, MockKey);
        Require(ControlOf<TextBlock>(ui, "AnalysisKeyStatus").Text!.StartsWith("Key configured"), "masked entry configures a session key");
        await SetMockKey(ui, null);
        Require(ControlOf<TextBlock>(ui, "AnalysisKeyStatus").Text!.StartsWith("No key"), "clear removes the session key");
        await SetMockKey(ui, MockKey);
        await SetMockKey(ui, MockKey);

        var external = ControlOf<TextBox>(ui, "AnalysisExternal");
        Require(string.IsNullOrEmpty(external.Text), "the local draft does not populate external instructions automatically");
        external.Text = "Use score_measure from /private/fictional-source.csv.";
        Click(ControlOf<Button>(ui, "ReviewAnalysis"));
        Require(ControlOf<TextBlock>(ui, "AnalysisNotice").Text!.Contains("artificial"), "declared real columns are blocked from review");
        external.Text = "Use /private/fictional-source.csv.";
        Click(ControlOf<Button>(ui, "ReviewAnalysis"));
        Require(ControlOf<TextBlock>(ui, "AnalysisNotice").Text!.Contains("paths"), "local paths are blocked from review");
        external.Text = MockKey;
        Click(ControlOf<Button>(ui, "ReviewAnalysis"));
        Require(ControlOf<TextBlock>(ui, "AnalysisNotice").Text!.Contains("API key"), "credential text is blocked from review");

        ControlOf<ComboBox>(ui, "AnalysisColumnPicker").SelectedIndex = 1;
        Click(ControlOf<Button>(ui, "InsertAnalysisColumn"));
        Require(ControlOf<TextBox>(ui, "AnalysisDraft").Text == "[[score_measure]]", "column picker inserts an explicit local reference");
        PrepareUiText(ui);
        Require(external.Text!.Contains("column_002") && external.Text.Contains("column_001") &&
            !external.Text.Contains("score_measure"), "marked references translate to aliases before review");
        Click(ControlOf<Button>(ui, "ReviewAnalysis"));
        string reviewed = ReadUiPayload(ui);
        Require(!new[] { MockKey, "score_measure", "cohort_tag", "record_marker", csv, "9876543210", "fictional_private_category" }
            .Any(text => reviewed.Contains(text, StringComparison.Ordinal)), "exact outbound JSON excludes local fixture data, names, paths and key");
        Require(ControlOf<TextBlock>(ui, "AnalysisAllowance").Text!.Contains("11 attempts"),
            "review observes the earlier harness attempt in the shared ledger");
        Require(!ControlOf<Button>(ui, "SendAnalysis").IsEnabled, "explicit privacy approval is required to send");
        Click(ControlOf<Button>(ui, "EditAnalysis"));
        Require(ControlOf<TextBox>(ui, "AnalysisDraft").Text == UiDraft && File.ReadAllText(trace) == rpc,
            "back from review preserves the local draft and performs no backend request");

        string? bytes = null;
        int sent = 0;
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Close();
        window.AnalysisClient = () => new OpenAIWorkflowClient(new MockResponses(async (request, _) =>
        {
            sent++;
            var content = await request.Content!.ReadAsByteArrayAsync();
            bytes = Encoding.UTF8.GetString(content);
            Require(request.Headers.Authorization?.Parameter == MockKey && request.RequestUri == OpenAIWorkflowClient.Endpoint,
                "UI mock receives authorization solely in the endpoint header");
            return await response.Task;
        }));
        LoadSource(window, source);
        File.WriteAllText(csv, seed);
        baseline = Saved(window);
        history = History(window);
        rpc = File.ReadAllText(trace);
        ui = OpenBuilder(window, entry);
        PrepareUiText(ui);
        Click(ControlOf<Button>(ui, "ReviewAnalysis"));
        Require(ReadUiPayload(ui) == reviewed, "reopened builder produces the same exact body for the same reviewed inputs");
        await CaptureUi(ui, artifacts, "03-privacy-review-dark");
        ControlOf<Expander>(ui, "AnalysisPayloadDetails").IsExpanded = true;
        await CaptureUi(ui, artifacts, "04-exact-json-dark");
        var send = ControlOf<Button>(ui, "SendAnalysis");
        ControlOf<CheckBox>(ui, "ApproveAnalysisPrivacy").IsChecked = true;
        Require(send.IsEnabled, "approval enables the explicit send action");
        Click(send);
        Click(send);
        await Until(() => sent == 1, "one active mocked UI generation starts");
        Require(Visible<ProgressBar>(ui, "AnalysisProgress") is { IsIndeterminate: true },
            "pending generation uses a native progress indicator");
        Throws<IOException>(() => new OpenAIWorkflowBudget(ledger).Dispose(), "shared budget locks out the other runner while generating");
        await CaptureUi(ui, artifacts, "05-progress-dark");
        response.SetResult(Reply(HttpStatusCode.OK, ModelReply(MockCase)));
        await Until(() => Visible<TextBlock>(ui, "AnalysisOutcome")?.Text == "Workflow ready to review",
            "structured success reaches the native proposal page");
        Require(Encoding.UTF8.GetBytes(reviewed).SequenceEqual(Encoding.UTF8.GetBytes(bytes!)) && sent == 1,
            "approved request sends the identical JSON exactly once");
        Require(Saved(window) == baseline && History(window) == history && File.ReadAllText(trace) == rpc,
            "proposal display preserves the canvas and backend boundary");
        Require(ControlOf<TextBlock>(ui, "AnalysisUsage").Text!.Contains("2000 input") &&
            ControlOf<TextBlock>(ui, "AnalysisUsage").Text!.Contains("1024 cached"), "result shows usage and shared allowance");
        Require(ControlOf<SelectableTextBlock>(ui, "AnalysisResultText").Text!.Contains("score_measure"),
            "proposal displays locally resolved parameter references");
        await CaptureUi(ui, artifacts, "06-proposal-dark");
        Click(ControlOf<Button>(ui, "ApplyAnalysis"));
        Require(Field<AnalysisBuilderWindow?>(window, "_analysisBuilder") is null, "explicit apply closes the builder");
        var native = await VerifyNativeExperiment(window, repo, artifacts, trace, "branching", baseline, rpc, default);
        Require(native.NoImplicitRpc && native.Layout && native.UndoRedo && native.Reopened && native.EditablePreview == true,
            "UI-triggered proposal inserts normal editable nodes with atomic undo and save/reopen");
        Require(native.DesktopExecution && native.DesktopMatchesExpected && native.CliExecution && native.CliMatchesExpected,
            "explicit desktop and CLI actions produce independent expected grouped statistics");

        Application.Current.RequestedThemeVariant = ThemeVariant.Light;
        LoadSource(window, source);
        ui = OpenBuilder(window, entry);
        Require(ui.ActualThemeVariant == ThemeVariant.Light, "builder follows light theme");
        await CaptureUi(ui, artifacts, "07-builder-light");
        ui.Close();

        foreach (var (http, modelText, title, words) in new[]
        {
            (HttpStatusCode.OK, ModelReply(Clarification), "Clarification needed", "Which grouping?"),
            (HttpStatusCode.OK, ModelReply(Unsupported), "Analysis unavailable", "catalogue cannot perform"),
            (HttpStatusCode.Unauthorized, MockKey, "Generation stopped", "rejected the key"),
            (HttpStatusCode.OK, ModelReply(MockCase.Replace("column_002", "column_999")), "Proposal rejected", "could not be resolved"),
        })
        {
            window.AnalysisClient = () => new OpenAIWorkflowClient(new MockResponses((_, _) => Task.FromResult(Reply(http, modelText))));
            LoadSource(window, source);
            baseline = Saved(window);
            history = History(window);
            rpc = File.ReadAllText(trace);
            ui = OpenBuilder(window, entry);
            SubmitUi(ui);
            await Until(() => Visible<TextBlock>(ui, "AnalysisOutcome")?.Text == title, "UI presents " + title);
            Require(ControlOf<SelectableTextBlock>(ui, "AnalysisResultText").Text!.Contains(words) &&
                !ControlOf<SelectableTextBlock>(ui, "AnalysisResultText").Text!.Contains(MockKey) && Visible<Button>(ui, "ApplyAnalysis") is null,
                title + " gives safe feedback without Apply");
            Require(Saved(window) == baseline && History(window) == history && File.ReadAllText(trace) == rpc, title + " leaves graph and backend alone");
            Click(ControlOf<Button>(ui, "ReviseAnalysis"));
            Require(ControlOf<TextBox>(ui, "AnalysisDraft").Text == UiDraft, "result can return to editing without a new request");
            ui.Close();
        }

        foreach (string interruption in new[] { "cancel", "stale", "close" })
        {
            var late = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.AnalysisClient = () => new OpenAIWorkflowClient(new MockResponses((_, _) => { requestStarted.SetResult(); return late.Task; }));
            LoadSource(window, source);
            ui = OpenBuilder(window, entry);
            SubmitUi(ui);
            await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
            if (interruption == "cancel") Click(ControlOf<Button>(ui, "CancelAnalysis"));
            if (interruption == "close") ui.Close();
            if (interruption == "stale")
            {
                LoadSource(window, source.Replace("\"id\":\"source\"", "\"id\":\"changed\""));
                Select(window, Nodes(window).Single());
            }
            baseline = Saved(window);
            history = History(window);
            rpc = File.ReadAllText(trace);
            late.SetResult(Reply(HttpStatusCode.OK, ModelReply(MockCase)));
            if (interruption != "close")
            {
                await Until(() => Visible<TextBlock>(ui, "AnalysisOutcome")?.Text == "Generation stopped", interruption + " rejects the late result");
                Require(Visible<Button>(ui, "ApplyAnalysis") is null, interruption + " does not offer Apply");
                ui.Close();
            }
            await Until(() => CanOpenBudget(ledger), interruption + " settles the shared attempt");
            Require(Saved(window) == baseline && History(window) == history && File.ReadAllText(trace) == rpc,
                interruption + " preserves the current graph and makes no execution request");
        }

        using (var budget = new OpenAIWorkflowBudget(ledger))
        {
            Require(budget.Count == 9, "shared ledger counted harness use, UI sends, and interrupted requests once");
            while (budget.RemainingAttempts > 0) budget.Reserve("limit-" + budget.Count, budgetPayload);
        }
        LoadSource(window, source);
        ui = OpenBuilder(window, entry);
        PrepareUiText(ui);
        Click(ControlOf<Button>(ui, "ReviewAnalysis"));
        ControlOf<CheckBox>(ui, "ApproveAnalysisPrivacy").IsChecked = true;
        Require(!ControlOf<Button>(ui, "SendAnalysis").IsEnabled &&
            ControlOf<TextBlock>(ui, "AnalysisNotice").Text!.Contains("attempt limit"), "exhausted shared ledger blocks approval in native UI");
        ui.Close();
        string ledgerText = File.ReadAllText(Path.Combine(ledger, "attempts.json"));
        Require(!ledgerText.Contains(MockKey) && !ledgerText.Contains("column_002") && !ledgerText.Contains("score_measure") &&
            !File.ReadAllText(trace).Contains(MockKey), "shared ledger and backend trace exclude credentials and request content");
        Environment.SetEnvironmentVariable("NOTA_AI_BUDGET_DIR", null);
    }

    private static void LoadSource(MainWindow window, string source)
    {
        if (!(bool)Invoke(window, "LoadGraph", source)!) throw new InvalidOperationException("Could not load the fictional source.");
        Select(window, Nodes(window).Single());
    }

    private static AnalysisBuilderWindow OpenBuilder(MainWindow window, Button entry)
    {
        Click(entry);
        return Field<AnalysisBuilderWindow?>(window, "_analysisBuilder") ?? throw new InvalidOperationException("Builder did not open.");
    }

    private static async Task SetMockKey(AnalysisBuilderWindow ui, string? key)
    {
        Click(ControlOf<Button>(ui, "AnalysisKey"));
        var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        var prompt = desktop.Windows.Single(w => w.Name == "AnalysisCredentialWindow");
        var field = ControlOf<TextBox>(prompt, "AnalysisCredential");
        Require(field.PasswordChar != '\0' && !field.RevealPassword && !field.IsUndoEnabled && string.IsNullOrEmpty(field.Text),
            "credential dialog is masked and opens without exposing the current key");
        if (key is null) Click(ControlOf<Button>(prompt, "ClearAnalysisKey"));
        else { field.Text = key; Click(ControlOf<Button>(prompt, "UseAnalysisKey")); }
        string state = key is null ? "No key" : "Key configured";
        await Until(() => !prompt.IsVisible && ControlOf<TextBlock>(ui, "AnalysisKeyStatus").Text!.StartsWith(state),
            "credential dialog closes and updates the session status", report: false);
    }

    private static void PrepareUiText(AnalysisBuilderWindow ui)
    {
        ControlOf<TextBox>(ui, "AnalysisSchema").Text = UiSchema;
        ControlOf<TextBox>(ui, "AnalysisDraft").Text = UiDraft;
        Click(ControlOf<Button>(ui, "PrepareAnalysisDraft"));
    }

    private static void SubmitUi(AnalysisBuilderWindow ui)
    {
        PrepareUiText(ui);
        Click(ControlOf<Button>(ui, "ReviewAnalysis"));
        ControlOf<CheckBox>(ui, "ApproveAnalysisPrivacy").IsChecked = true;
        var send = ControlOf<Button>(ui, "SendAnalysis");
        if (!send.IsEnabled) throw new InvalidOperationException("Test request unexpectedly could not be approved.");
        Click(send);
    }

    private static string ReadUiPayload(AnalysisBuilderWindow ui)
    {
        var expand = ControlOf<Expander>(ui, "AnalysisPayloadDetails");
        return ((TextBox)expand.Content!).Text!;
    }

    private static bool CanOpenBudget(string folder)
    {
        try { using var budget = new OpenAIWorkflowBudget(folder); return true; }
        catch (IOException) { return false; }
    }

    private static T? Visible<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);
    private static T ControlOf<T>(Window window, string name) where T : Control =>
        Visible<T>(window, name) ?? throw new InvalidOperationException("Missing visible control " + name);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task Until(Func<bool> condition, string description, bool report = true)
    {
        for (int i = 0; i < 80 && !condition(); i++) await Task.Delay(25);
        if (!condition()) throw new TimeoutException(description);
        if (report) Require(true, description);
    }

    private static async Task CaptureUi(Window window, string folder, string name)
    {
        await Task.Delay(100);
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height), new Vector(96, 96));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(folder, name + ".png"), PngBitmapEncoderOptions.Default);
    }
}
