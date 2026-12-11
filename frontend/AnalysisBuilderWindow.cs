using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Nota;

internal sealed class AnalysisBuilderWindow : Window
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(45);

    private readonly MainWindow _editor;
    private readonly MainWindow.WorkflowTarget _target;
    private readonly Port _output;
    private readonly IReadOnlyList<NodeType> _manifest;
    private readonly string[] _knownColumnNames;
    private readonly Func<string?> _key;
    private readonly Action<string?> _setKey;
    private readonly Func<OpenAIWorkflowClient> _client;
    private readonly string? _budgetDirectory = Environment.GetEnvironmentVariable("NOTA_AI_BUDGET_DIR");

    private readonly ContentControl _page = new();
    private readonly TextBlock _notice = Note("", "AnalysisNotice");
    private readonly TextBox _schema = Box("AnalysisSchema", 92, 12_000);
    private readonly TextBox _draft = Box("AnalysisDraft", 78, 4_000);
    private readonly TextBox _external = Box("AnalysisExternal", 78, 4_000);
    private readonly ComboBox _columns = new() { Name = "AnalysisColumnPicker", PlaceholderText = "Choose a local column", MinWidth = 210 };
    private readonly Button _credential = ActionButton("API key…", "AnalysisKey");
    private readonly TextBlock _keyStatus = Note("", "AnalysisKeyStatus");
    private StackPanel? _form;
    private CancellationTokenSource? _pending;
    private bool _closed;

    internal AnalysisBuilderWindow(MainWindow editor, MainWindow.WorkflowTarget target, Port output, string source,
        IReadOnlyList<(string Name, WorkflowColumnType? Type)> schema, IReadOnlyList<NodeType> manifest,
        Func<string?> key, Action<string?> setKey, Func<OpenAIWorkflowClient> client)
    {
        _editor = editor;
        _target = target;
        _output = output;
        _manifest = manifest;
        _key = key;
        _setKey = setKey;
        _client = client;
        _knownColumnNames = schema.Select(c => c.Name).ToArray();
        Title = "Generate Analysis";
        Width = 620;
        Height = 660;
        MinWidth = 475;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        void SetSurface()
        {
            if (Application.Current?.TryGetResource("NotaSurface", ActualThemeVariant, out object? resource) == true &&
                resource is IBrush surface) Background = surface;
        }
        SetSurface();
        ActualThemeVariantChanged += (_, _) => SetSurface();
        var sourceLabel = Note(source, "AnalysisSource");
        var header = new StackPanel
        {
            Margin = new Thickness(18, 14, 18, 10), Spacing = 5,
            Children = { Heading("Generate Analysis"), sourceLabel, Row(_credential, _keyStatus) },
        };
        var footer = new Border { Padding = new Thickness(18, 6, 18, 12), Child = _notice };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        Content = new DockPanel
        {
            Children = { header, footer, new ScrollViewer { Content = _page, Padding = new Thickness(18, 0, 18, 12) } },
        };
        _credential.Click += async (_, _) => await ChangeKeyAsync();
        UpdateKeyStatus();
        var usable = schema.Where(c => c.Type is not null && WorkflowProposal.IsColumnName(c.Name)).Take(128).ToList();
        _schema.Text = string.Join("\n", usable.Select(c => $"{c.Name} | {c.Type!.Value.ToString().ToLowerInvariant()}"));
        _schema.TextChanged += (_, _) => UpdateColumnPicker();
        UpdateColumnPicker();
        _draft.PlaceholderText = "Describe what you want to find out.";
        _external.PlaceholderText = "Write the instructions to send, using column aliases.";
        _schema.PlaceholderText = "group_name | text\nmeasurement | number";
        ShowForm(usable.Count > 0
            ? "Columns from the last local run. Confirm or edit them before sending."
            : "Enter column names and types, or close this window and Run locally to obtain the schema.");
        Closed += (_, _) => { _closed = true; _pending?.Cancel(); };
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            if (_pending is null) Close();
            else CancelRequest();
        };
    }

    private void ShowForm(string message = "")
    {
        _form ??= MakeForm();
        _notice.Text = message;
        _page.Content = _form;
    }

    private StackPanel MakeForm()
    {
        var addColumn = ActionButton("Insert reference", "InsertAnalysisColumn");
        addColumn.Click += (_, _) =>
        {
            if (_columns.SelectedItem is not string name) return;
            string draft = _draft.Text ?? "";
            int start = Math.Min(_draft.SelectionStart, _draft.SelectionEnd);
            int end = Math.Max(_draft.SelectionStart, _draft.SelectionEnd);
            string reference = $"[[{name}]]";
            _draft.Text = draft[..start] + reference + draft[end..];
            _draft.CaretIndex = start + reference.Length;
            _draft.Focus();
        };
        var prepare = ActionButton("Use draft with aliases", "PrepareAnalysisDraft");
        prepare.Click += (_, _) =>
        {
            try
            {
                _external.Text = new WorkflowColumnAliases(ReadColumns()).ExpandDraft(_draft.Text ?? "");
                _notice.Text = "Check the external instructions and remove any sensitive text before review.";
                _external.Focus();
            }
            catch (FormatException ex) { _notice.Text = ex.Message; }
        };
        var review = ActionButton("Review request…", "ReviewAnalysis", accent: true);
        review.Click += (_, _) => ReviewRequest();
        var close = ActionButton("Close", "CloseAnalysis");
        close.Click += (_, _) => Close();
        return new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Label("Columns · local only"),
                Note("One column per line as name | type. Types: text, integer, number, boolean, date, datetime."),
                _schema,
                Label("Analysis draft · local only"),
                _draft,
                Row(_columns, addColumn),
                Label("External instructions"),
                Note("Use column aliases. Remove observations, category values, file paths and identifying details. Review your edits before sending."),
                _external,
                Row(prepare, review, close),
            },
        };
    }

    private LocalWorkflowColumn[] ReadColumns()
    {
        string[] lines = (_schema.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length is < 1 or > 128) throw new FormatException("Declare 1–128 columns for the selected table.");
        return lines.Select(line =>
        {
            string[] parts = line.Split('|', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !WorkflowProposal.IsColumnName(parts[0]) ||
                !Enum.GetNames<WorkflowColumnType>().Contains(parts[1], StringComparer.OrdinalIgnoreCase))
                throw new FormatException("Use one supported column per line, for example measurement | number.");
            return new LocalWorkflowColumn(parts[0], Enum.Parse<WorkflowColumnType>(parts[1], ignoreCase: true));
        }).ToArray();
    }

    private void UpdateColumnPicker()
    {
        try { _columns.ItemsSource = ReadColumns().Select(c => c.Name).ToArray(); }
        catch (FormatException) { _columns.ItemsSource = Array.Empty<string>(); }
    }

    private void ReviewRequest()
    {
        if (!_editor.IsWorkflowTargetCurrent(_target)) { _notice.Text = Stale(); return; }
        try
        {
            var aliases = new WorkflowColumnAliases(ReadColumns());
            string external = _external.Text ?? "";
            if (external.Contains("[[", StringComparison.Ordinal) || external.Contains("]]", StringComparison.Ordinal))
                throw new FormatException("Use draft with aliases to replace marked column references before review.");
            WorkflowColumnAliases.CheckReviewedText(external, _knownColumnNames);
            if (_key() is { } key && external.Contains(key, StringComparison.Ordinal))
                throw new FormatException("Remove the API key from the external instructions.");
            var instructions = ApprovedWorkflowInstructions.FromExplicitApproval(external);
            var request = WorkflowGenerationRequest.Prepare(instructions, aliases, _manifest);
            ShowReview(OpenAIWorkflowPayload.Prepare(request, OpenAIWorkflowModel.Select(OpenAIWorkflowModel.Snapshot)), aliases);
        }
        catch (FormatException ex) { _notice.Text = ex.Message; }
        catch (InvalidOperationException) { _notice.Text = "The permitted node catalogue is unavailable."; }
    }

    private void ShowReview(OpenAIWorkflowPayload payload, WorkflowColumnAliases aliases)
    {
        var agree = new CheckBox { Name = "ApproveAnalysisPrivacy", Content = "I checked that these instructions contain no private data." };
        var send = ActionButton("Approve and generate", "SendAnalysis", accent: true);
        var back = ActionButton("Back to editing", "EditAnalysis");
        var allowance = Note("", "AnalysisAllowance");
        string? budgetProblem = null;
        try
        {
            using var budget = OpenBudget();
            allowance.Text = Allowance(budget);
            budget.CheckBatch(1, payload.MaximumEstimatedCost);
        }
        catch (InvalidOperationException ex) { budgetProblem = ex.Message; }
        catch (IOException) { budgetProblem = "The shared budget is busy or unavailable. Close the other runner and review again."; }
        catch (UnauthorizedAccessException) { budgetProblem = "The shared budget cannot be accessed."; }
        catch (JsonException) { budgetProblem = "The saved phase budget could not be read."; }

        void UpdateApproval() => send.IsEnabled = agree.IsChecked == true && _key() is not null && budgetProblem is null;
        agree.IsCheckedChanged += (_, _) => UpdateApproval();
        send.Click += async (_, _) => { if (agree.IsChecked == true) await GenerateAsync(payload, aliases); };
        back.Click += (_, _) => ShowForm();
        _keyStatus.PropertyChanged += Recheck;
        void Recheck(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == TextBlock.TextProperty) UpdateApproval();
        }
        send.DetachedFromVisualTree += (_, _) => _keyStatus.PropertyChanged -= Recheck;
        UpdateApproval();
        var json = Box("AnalysisPayloadJson", 230, max: 0);
        json.IsReadOnly = true;
        json.Text = payload.Json;
        _notice.Text = budgetProblem ?? "";
        _page.Content = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Heading("Review external request"),
                Note("Only the reviewed instructions, column aliases and types, and permitted node definitions are sent. No observations or attachments are included."),
                Label("Instructions"), new SelectableTextBlock { Text = payload.Request.Instructions, TextWrapping = TextWrapping.Wrap },
                Label("Column aliases and types"),
                Note(string.Join("   ·   ", payload.Request.Columns.Select(c => $"{c.Id} ({c.Type})")), "AnalysisReviewedAliases"),
                Note($"OpenAI · {payload.Model.Id}\nEstimated maximum {Dollars(payload.MaximumEstimatedCost)} USD", "AnalysisEstimatedCost"),
                allowance,
                new Expander { Name = "AnalysisPayloadDetails", Header = "Exact JSON body", Content = json },
                agree, Row(back, send),
            },
        };
    }

    private OpenAIWorkflowBudget OpenBudget()
    {
        if (string.IsNullOrWhiteSpace(_budgetDirectory) || !Path.IsPathFullyQualified(_budgetDirectory) ||
            !Directory.Exists(_budgetDirectory))
            throw new InvalidOperationException("Start Nota with the shared testing ledger (NOTA_AI_BUDGET_DIR) to approve a request.");
        return new OpenAIWorkflowBudget(_budgetDirectory);
    }

    private async Task GenerateAsync(OpenAIWorkflowPayload payload, WorkflowColumnAliases aliases)
    {
        if (_pending is not null || _closed || _key() is not { } key) return;
        if (!_editor.IsWorkflowTargetCurrent(_target)) { _notice.Text = Stale(); return; }
        // Also check a newly configured key against the frozen review before using it.
        if (payload.Json.Contains(key, StringComparison.Ordinal))
        { _notice.Text = "Remove the API key from the reviewed instructions."; return; }

        using var cancellation = new CancellationTokenSource();
        CancellationToken requestToken = cancellation.Token;
        _pending = cancellation;
        _credential.IsEnabled = false;
        _notice.Text = "";
        var cancel = ActionButton("Cancel", "CancelAnalysis");
        cancel.Click += (_, _) => { cancel.IsEnabled = false; CancelRequest(); };
        _page.Content = new StackPanel
        {
            Spacing = 12,
            Children = { Heading("Generating analysis"), new ProgressBar { Name = "AnalysisProgress", IsIndeterminate = true },
                Note("Waiting for OpenAI. You can continue using the editor."), cancel },
        };

        OpenAIWorkflowReply? reply = null;
        WorkflowGenerationResult? result = null;
        string? error = null;
        string usageText = "";
        try
        {
            using var budget = OpenBudget();
            using var client = _client();
            string attempt = "ui-" + Guid.NewGuid().ToString("N");
            budget.Reserve(attempt, payload);
            Task<OpenAIWorkflowReply>? transport = null;

            try
            {
                result = await WorkflowGeneration.GenerateAsync(payload.Request, async (_, token) =>
                {
                    transport = client.SendAsync(payload, key, token);
                    var response = await transport.ConfigureAwait(false);
                    if (response.ModelText is not { } modelText) throw new InvalidOperationException("No structured result.");
                    return payload.ToWorkflowResult(modelText);
                }, Deadline, requestToken);
            }
            catch (TimeoutException) { error = "OpenAI did not respond before the deadline. The attempt may still be billable."; }
            catch (OperationCanceledException) { error = "Stopped waiting. The attempt may still be billable."; }
            catch (FormatException) { error = "The response did not match Nota's workflow format."; }
            catch (InvalidOperationException) { error = "OpenAI did not return a workflow result."; }
            finally
            {
                // Keep the shared lock until the local HTTP operation has stopped, even when the
                // UI deadline wins before the transport completes. A late reply can only settle cost.
                if (transport is not null)
                {
                    try { reply = await transport; }
                    catch (Exception) { }   // the unavailable usage leaves the worst-case reservation charged
                }
                decimal charged = budget.Finish(attempt, payload, reply?.Usage);
                usageText = UsageText(reply, charged, budget);
            }
            if (error == "OpenAI did not return a workflow result." && reply is not null) error = ResponseError(reply.Status);
            if (reply?.Usage is { } used && (used.InputTokens > payload.InputTokenBound || used.OutputTokens > OpenAIWorkflowModel.MaxOutputTokens))
                error = "The response exceeded the local token bound. Further requests are blocked by the shared ledger.";
        }
        catch (IOException) { error = "The shared budget is busy or could not be saved."; }
        catch (UnauthorizedAccessException) { error = "The shared budget cannot be accessed."; }
        catch (JsonException) { error = "The saved phase budget could not be read."; }
        catch (InvalidOperationException) { error = "The shared testing allowance does not permit this request."; }
        catch (Exception) { error = "The request stopped before Nota could finish processing it."; }
        finally
        {
            _pending = null;
            if (!_closed) _credential.IsEnabled = true;
        }

        if (_closed) return;
        if (cancellation.IsCancellationRequested)
            error = "Stopped waiting. The attempt may still be billable.";
        else if (!_editor.IsWorkflowTargetCurrent(_target)) error = Stale();
        if (error is not null || result is null) { ShowOutcome("Generation stopped", error ?? "No response.", usageText, reply); return; }
        if (result.Outcome != WorkflowOutcome.Proposal)
        {
            ShowOutcome(result.Outcome == WorkflowOutcome.ClarificationRequired ? "Clarification needed" : "Analysis unavailable",
                Explanation(result), usageText, reply);
            return;
        }

        try
        {
            string resolved = aliases.ResolveProposal(result.ProposalJson!);
            var plan = WorkflowProposal.Validate(resolved, _manifest, _output);
            var apply = ActionButton("Apply to canvas", "ApplyAnalysis", accent: true);
            apply.Click += (_, _) =>
            {
                if (_closed || requestToken.IsCancellationRequested) return;
                if (!_editor.IsWorkflowTargetCurrent(_target)) { _notice.Text = Stale(); apply.IsEnabled = false; return; }
                try { _editor.InsertReviewedWorkflow(_target, resolved, approved: true, requestToken); Close(); }
                catch (InvalidOperationException) { _notice.Text = "The graph changed or the workflow could not be inserted."; }
                catch (FormatException) { _notice.Text = "The proposal no longer validates against the graph."; }
            };
            // The token source is disposed after generation; the token itself remains safe to use.
            ShowOutcome("Workflow ready to review",
                string.Join("\n", plan.Steps.Select((s, i) => $"{i + 1}. {s.Type.Label}" +
                    (s.Params.Count == 0 ? "" : $" · {string.Join(" · ", s.Params.Select(p => $"{p.Key} = {p.Value}"))}"))) +
                $"\n\n{plan.Edges.Count} connections. Apply adds the workflow. Use Run when you want to execute it." +
                (Explanation(result) is { Length: > 0 } text ? "\n\n" + text : ""),
                usageText, reply, apply);
        }
        catch (FormatException)
        {
            ShowOutcome("Proposal rejected", "The response could not be resolved or validated for this table. Try revising the instructions.", usageText, reply);
        }
    }

    private void CancelRequest()
    {
        _pending?.Cancel();
        _notice.Text = "Stopping local waiting. The attempt may still be billable.";
    }

    private void ShowOutcome(string title, string message, string usage, OpenAIWorkflowReply? reply, Button? apply = null)
    {
        var back = ActionButton("Edit instructions", "ReviseAnalysis");
        back.Click += (_, _) => ShowForm();
        var close = ActionButton("Close", "CloseAnalysisResult");
        close.Click += (_, _) => Close();
        var actions = Row(back, close);
        if (apply is not null) actions.Children.Insert(0, apply);
        var content = new StackPanel
        {
            Spacing = 10, Children = { Heading(title, "AnalysisOutcome"),
                new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Name = "AnalysisResultText" },
                Note(usage, "AnalysisUsage"), actions },
        };
        if (reply is not null)
            content.Children.Insert(3, new Expander { Header = "Request details",
                Content = Note($"{reply.Status} · HTTP {reply.HttpStatus?.ToString() ?? "—"} · {reply.ElapsedMilliseconds:F0} ms" +
                    (reply.ResponseId is { } id ? $" · {id}" : "") + (reply.Detail is { } detail ? $" · {detail}" : "")) });
        _notice.Text = "";
        _page.Content = content;
    }

    private async Task ChangeKeyAsync()
    {
        if (_closed || _pending is not null) return;
        var prompt = new Window
        {
            Name = "AnalysisCredentialWindow", Title = "OpenAI API key", Width = 420, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var box = new TextBox { Name = "AnalysisCredential", PasswordChar = '●', IsUndoEnabled = false, MaxLength = 512,
            PlaceholderText = "Paste the dedicated Nota key" };
        var note = Note("The key stays in this Nota session.");
        var save = ActionButton("Use key", "UseAnalysisKey", accent: true);
        save.IsDefault = true;
        var clear = ActionButton("Clear key", "ClearAnalysisKey");
        clear.IsEnabled = _key() is not null;
        var cancel = ActionButton("Cancel", "DismissAnalysisKey");
        save.Click += (_, _) =>
        {
            if (_closed) { prompt.Close(); return; }
            if (box.Text is not { } value || !OpenAIWorkflowClient.IsKey(value))
            { note.Text = "Enter a valid OpenAI API key."; return; }
            _setKey(value);
            prompt.Close();
        };
        clear.Click += (_, _) => { _setKey(null); prompt.Close(); };
        cancel.Click += (_, _) => prompt.Close();
        prompt.Closed += (_, _) => box.Text = "";
        prompt.Opened += (_, _) => box.Focus();
        prompt.Content = new StackPanel { Margin = new Thickness(16), Spacing = 10, Children = { note, box, Row(save, clear, cancel) } };
        await prompt.ShowDialog(this);
        if (!_closed) UpdateKeyStatus();
    }

    private void UpdateKeyStatus() => _keyStatus.Text = _key() is null ? "No key configured" : "Key configured for this session";
    private static string Stale() => "The source or graph changed. Close this window and open Generate Analysis for the current table.";
    private static string Dollars(decimal usd) => "$" + usd.ToString("0.000000", CultureInfo.InvariantCulture);
    private static string Allowance(OpenAIWorkflowBudget budget) =>
        $"Shared testing allowance remaining: {budget.RemainingAttempts} attempts · {Dollars(budget.RemainingUsd)} USD.";
    private static string UsageText(OpenAIWorkflowReply? reply, decimal charged, OpenAIWorkflowBudget budget) =>
        (reply?.Usage is { } u ? $"{u.InputTokens} input · {u.CachedInputTokens?.ToString() ?? "—"} cached · {u.OutputTokens} output tokens\nEstimated cost {Dollars(charged)} USD."
            : $"Usage unavailable. {Dollars(charged)} USD reserved.") + "\n" + Allowance(budget);
    private static string Explanation(WorkflowGenerationResult r) => string.Join("\n", new[] { r.Message }
        .OfType<string>().Concat(r.Assumptions.Select(a => "Assumption: " + a)));
    private static string ResponseError(OpenAIWorkflowStatus status) => status switch
    {
        OpenAIWorkflowStatus.Authentication => "OpenAI rejected the key or project access. Check the key and project permissions.",
        OpenAIWorkflowStatus.RateLimit or OpenAIWorkflowStatus.ExpenditureLimit => "OpenAI limited this project. Check its usage and billing before trying again.",
        OpenAIWorkflowStatus.Refused => "OpenAI declined the request. You can edit the instructions.",
        OpenAIWorkflowStatus.Incomplete => "OpenAI returned an incomplete response. Try a simpler analysis.",
        OpenAIWorkflowStatus.NetworkError => "Could not reach OpenAI. Check your connection.",
        OpenAIWorkflowStatus.ServerError => "OpenAI reported a server error. The graph is unchanged.",
        OpenAIWorkflowStatus.Rejected or OpenAIWorkflowStatus.UnexpectedModel => "OpenAI could not fulfill the reviewed request with the configured model.",
        _ => "OpenAI returned a response that Nota could not use.",
    };

    private static StackPanel Row(params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (Control control in controls) row.Children.Add(control);
        return row;
    }
    private static TextBlock Heading(string text, string? name = null) =>
        new() { Name = name, Text = text, FontSize = 17, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Label(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };
    private static TextBlock Note(string text, string? name = null) =>
        new() { Name = name, Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private static TextBox Box(string name, double height, int max) =>
        new() { Name = name, Height = height, MaxLength = max, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
    private static Button ActionButton(string text, string name, bool accent = false)
    {
        var button = new Button { Content = text, Name = name };
        if (accent) button.Classes.Add("accent");
        return button;
    }
}
