using System.Collections;
using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nota;

// Development-only native smoke test. The app talks to a real Python backend through a
// transparent stdio trace that records method names, never graph or preview payloads.
static partial class WorkflowProposalSmoke
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static int _exitCode = 1;

    [STAThread]
    public static int Main(string[] args)
    {
        bool experiment = args.Length is 4 or 5 && args[2] is "review-openai" or "live-openai";
        if (args.Length != 2 && !experiment || OperatingSystem.IsWindows())
            throw new ArgumentException("Pass the Nota checkout and isolated test directory on macOS or Linux.");
        string repo = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[1]);
        Require(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) == Path.Combine(output, "home"),
            "isolated desktop profile");
        string trace = StartTrace(repo, output);

        var factory = typeof(MainWindow).Assembly.GetType("Nota.Program", true)!.GetMethod("BuildAvaloniaApp")!;
        var builder = (AppBuilder)factory.Invoke(null, null)!;
        builder.StartWithClassicDesktopLifetime(Array.Empty<string>(), lifetime =>
        {
            lifetime.Startup += (_, _) => Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    var window = (MainWindow)lifetime.MainWindow!;
                    if (experiment)
                        await RunOpenAIExperiment(window, repo, trace, args[2], Path.GetFullPath(args[3]),
                            args.Length == 5 ? args[4] : OpenAIWorkflowModel.Snapshot);
                    else
                        await Run(window, repo, output, trace);
                    _exitCode = 0;
                }
                catch (Exception ex)
                {
                    if (experiment) Console.Error.WriteLine("Experiment stopped. Review the local plan, attempt ledger, and case reports.");
                    else Console.Error.WriteLine(ex);
                }
                finally
                {
                    // This is a disposable window. An assertion failure must not open a save prompt.
                    SetField(lifetime.MainWindow!, "_quitting", true);
                    lifetime.Shutdown(_exitCode);
                }
            });
        });
        return _exitCode;
    }

    private static async Task Run(MainWindow window, string repo, string output, string trace)
    {
        string ReadFixture(string name) => File.ReadAllText(Path.Combine(repo, "tests/frontend/fixtures", name + ".json"));
        string sequential = ReadFixture("sequential"), branching = ReadFixture("branching");
        Require(Field<IList>(window, "_allTypes").Count > 0, "live backend manifest loaded");
        Reject(window, sequential, "Select an existing table", "unbound proposal on an empty canvas");

        string csv = Path.Combine(output, "study.csv");
        File.WriteAllText(csv, "group,score,extra\nb,8,2\na,2,1\na,6,3\nb,8,2\na,,4\nb,4,5\n");
        string initialFile = Path.Combine(output, "source.nota");
        File.WriteAllText(initialFile, JsonSerializer.Serialize(new
        {
            version = 1,
            nodes = new object[] {
                new { id = "source", kind = "source.csv", x = 35, y = 30, @params = new { path = csv } },
                new { id = "existing", kind = "simple.keep_columns", x = 420, y = 30, @params = new { columns = "extra" } },
            },
            edges = new[] { new { sourceId = "source", sourceOut = "out", targetId = "existing", targetIn = "frame" } },
        }));
        await (Task)Invoke(window, "OpenGraphFile", initialFile)!;
        Require(Nodes(window).Count == 2, "input document opened with its unrelated existing branch");
        Invoke(window, "Snapshot");
        Invoke(window, "Snapshot");
        Invoke(window, "Undo");
        NodeInstance source = Nodes(window)[0];
        Select(window, source);
        await RunButton(window);

        string original = Saved(window), rpc = File.ReadAllText(trace);
        var history = History(window);
        var canvas = window.FindControl<Canvas>("NodeCanvas")!;
        Control[] originalVisuals = canvas.Children.ToArray();
        var results = Field<Dictionary<string, JsonElement>>(window, "_results");
        int nextId = Field<int>(window, "_nextId"), chipViews = Field<IDictionary>(window, "_chipViews").Count;

        Reject(window, Mutate(sequential, d => Node(d, 0)["kind"] = "missing.kind"), "catalogue", "unknown kind");
        Reject(window, Mutate(sequential, d => Node(d, 0)["id"] = "$table"), "Each node needs an ID", "reserved ID");
        Reject(window, Mutate(sequential, d => Node(d, 0)["id"] = "unique"), "Duplicate node ID", "duplicate ID");
        Reject(window, Mutate(sequential, d => Params(d, 0)["extra"] = "secret"), "reviewed manifest", "unknown parameter");
        Reject(window, Mutate(sequential, d => Params(d, 0)["columns"] = new JsonArray("score")), "supported column", "invalid parameter shape");
        Reject(window, Mutate(sequential, d => Params(d, 1)["keep"] = "maybe"), "first, last", "invalid enum");
        Reject(window, Mutate(branching, d => Params(d, 5)["n"] = 1001), "0 to 1000", "numeric bound");
        Reject(window, Mutate(branching, d => Params(d, 0).Remove("name")), "required parameter", "missing parameter");
        Reject(window, Mutate(sequential, d => Params(d, 0)["columns"] = "/private/study.csv"), "supported column", "path parameter value");
        Reject(window, Mutate(sequential, d => Params(d, 2)["metrics"] = "n() where score > 0"), "reviewed metrics", "unsafe metric grammar");
        Reject(window, Mutate(sequential, d => Params(d, 2)["metrics"] = "n(), mean(score) as n"), "distinct output", "metric collision");
        Reject(window, Mutate(sequential, d => Params(d, 0)["frame"] = "research.csv"), "Use a wire", "literal table alternative");
        Reject(window, Mutate(sequential, d => Edges(d)[0]!["targetIn"] = "out"), "unknown input", "wrong target port direction");
        Reject(window, Mutate(sequential, d => Edges(d)[1]!["sourceOut"] = "frame"), "unknown output", "wrong source port direction");
        Reject(window, Mutate(branching, d => Edges(d)[0]!["sourceId"] = "score"), "Cannot connect expr", "incompatible ports");
        Reject(window, Mutate(sequential, d => Edges(d).Add(EdgeJson("$table", "means", "frame"))), "takes one connection", "non-variadic cardinality");
        Reject(window, Mutate(branching, d => Edges(d).Add(Edges(d)[1]!.DeepClone())), "Duplicate connection", "duplicate variadic edge");
        Reject(window, Mutate(branching, d => { Edges(d).RemoveAt(2); Edges(d).RemoveAt(1); }), "required input 'select.exprs'", "missing variadic input");
        Reject(window, Mutate(sequential, d => Edges(d).RemoveAt(0)), "required input", "missing table input");
        Reject(window, Mutate(sequential, d => Edges(d)[0]!["sourceId"] = "other"), "unknown source", "unresolved source reference");
        Reject(window, Mutate(sequential, d => Edges(d)[0]!["targetId"] = "other"), "target a proposed node", "unresolved target reference");
        Reject(window, Mutate(sequential, d => Edges(d)[0]!["sourceId"] = "ordered"), "circular dependency", "cycle");
        Reject(window, Mutate(branching, d => Edges(d).RemoveAt(2)), "connected to the $table", "detached expression");
        foreach (string kind in new[] { "sink.write_csv", "transform.python", "transform.sql", "source.auto" })
            Reject(window, Mutate(sequential, d => Node(d, 0)["kind"] = kind), "do not permit", kind);
        Reject(window, Mutate(sequential, d => { for (int i = 0; i < 32; i++) d["nodes"]!.AsArray().Add(Node(d, 0).DeepClone()); }), "1–32 nodes", "node cap");
        Reject(window, Mutate(sequential, d => { for (int i = 0; i < 96; i++) Edges(d).Add(Edges(d)[0]!.DeepClone()); }), "96 edges", "edge cap");
        Reject(window, sequential + new string(' ', 33000), "32 KiB", "byte cap");
        Reject(window, sequential.Replace("\"version\": 1", "\"version\": 1, \"version\": 1"), "repeated property", "duplicate JSON property");
        Reject(window, Mutate(sequential, d => d["data"] = new JsonArray(1, 2)), "Invalid workflow JSON", "unexpected payload field");
        Require(Saved(window) == original && History(window) == history, "all rejections preserve graph, undo and redo snapshots");

        int wireAdds = 0;
        NotifyCollectionChangedEventHandler fail = (_, e) =>
        {
            if (e.NewItems?.OfType<Avalonia.Controls.Shapes.Path>().Any() == true && ++wireAdds == 2)
                throw new InvalidOperationException("probe interrupted wire placement");
        };
        canvas.Children.CollectionChanged += fail;
        try
        {
            Insert(window, sequential);
            throw new Exception("Expected the test interruption.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "probe interrupted wire placement") { }
        finally { canvas.Children.CollectionChanged -= fail; }
        Require(wireAdds == 2 && Saved(window) == original && History(window) == history &&
            originalVisuals.SequenceEqual(canvas.Children) && ReferenceEquals(results, Field<object>(window, "_results")) &&
            ReferenceEquals(source, Invoke(window, "SoleNode")) && Field<int>(window, "_nextId") == nextId &&
            Field<IDictionary>(window, "_chipViews").Count == chipViews, "failed second wire restores graph, original visuals, selection, results and history");
        Require(File.ReadAllText(trace) == rpc, "rejections and partial insertion issue no backend requests");

        Insert(window, sequential);
        string inserted = Saved(window);
        var steps = Nodes(window).Skip(2).ToList();
        Require(steps.Count == 4 && Edges(window).Count == 5 && steps.Zip(steps.Skip(1)).All(p => p.First.X < p.Second.X),
            "sequential nodes, wires and dependency columns");
        Require(Field<IList>(window, "_undo").Count == 2 && Field<IList>(window, "_redo").Count == 0, "single successful history entry");
        Invoke(window, "Undo");
        Require(Saved(window) == original, "one undo removes the complete insertion");
        Invoke(window, "Redo");
        Require(Saved(window) == inserted, "one redo restores the exact graph");
        Require(File.ReadAllText(trace) == rpc, "insertion, undo and redo issue no backend requests");
        await RunButton(window);
        var seqNode = Nodes(window).Last();
        JsonElement seqResult = Result(window, seqNode);
        CheckMeans(seqResult, ("a", 2, 4), ("b", 2, 6));
        Require(seqResult.GetProperty("rows")[0][0].GetString() == "a", "generated sort orders the group rows");
        string seqSaved = Save(window, output, "sequential", seqNode);
        await (Task)Invoke(window, "OpenGraphFile", seqSaved)!;
        Require(Saved(window) == inserted, "ordinary sequential .nota reload is exact");

        Require((bool)Invoke(window, "LoadGraph", File.ReadAllText(initialFile))!, "reopened original source for branching case");
        source = Nodes(window)[0];
        Select(window, Nodes(window)[1]);   // the explicit binding must win over the selected branch
        string beforeBranch = File.ReadAllText(trace);
        double existingBottom = canvas.Children.OfType<Border>().Where(b => b.Tag is NodeInstance)
            .Max(b => Canvas.GetTop(b) + b.Bounds.Height);
        Insert(window, branching, (source, "out"));
        Require(File.ReadAllText(trace) == beforeBranch, "explicitly bound branching insertion issues no backend requests");
        var branch = Nodes(window).Skip(2).ToList();
        var select = branch.Single(n => n.Type.Kind == "LazyFrame.select");
        var mean = branch.Single(n => n.Type.Kind == "simple.summarize");
        var rows = branch.Single(n => n.Type.Kind == "sink.preview");
        Require(branch.Count == 6 && Edges(window).Count == 7 && branch.Min(n => n.Y) > existingBottom &&
            mean.X == rows.X && mean.Y != rows.Y, "branching layout sits below existing nodes with distinct rows");
        Require(Edges(window).Any(e => e.SourceId == source.Id && e.TargetId == select.Id && e.TargetIn == "self") &&
            Edges(window).Where(e => e.TargetId == select.Id && e.TargetIn == "exprs").Select(e => e.SourceId).SequenceEqual(branch.Take(2).Select(n => n.Id)),
            "local binding and ordered variadic wires preserved");
        TextBox rowCount = ((Border)Invoke(window, "NodeBox", rows)!).GetVisualDescendants().OfType<TextBox>().Single(b => b.Tag is "n");
        Require(rowCount.Text == "2", "parameter loaded into the native editor");
        rowCount.Text = "3";
        await Task.Delay(50);
        Require(Equals(rows.Params["n"], 3L) && File.ReadAllText(trace) == beforeBranch, "existing widget edits the generated parameter without running");
        await RunButton(window);
        CheckMeans(Result(window, mean), ("a", 2, 4), ("b", 3, 20.0 / 3));
        Require(Result(window, rows).GetProperty("rows").GetArrayLength() == 3, "explicit Run reads the edited preview count");
        Select(window, mean);
        await Task.Delay(50);
        var resultArea = window.FindControl<ContentControl>("OutputArea")!;
        Require(resultArea.GetVisualDescendants().OfType<DataGrid>().Any(g => g.ItemsSource.Cast<object>().Count() == 2), "result displayed in native DataGrid");
        string branchFile = Save(window, output, "branching", mean);
        string branchSaved = Saved(window);
        await (Task)Invoke(window, "OpenGraphFile", branchFile)!;
        Require(Saved(window) == branchSaved, "ordinary branching .nota reopens with the edited value");
        await RunButton(window);
        mean = Nodes(window).Single(n => n.Id == mean.Id);
        Select(window, mean);
        Invoke(window, "ZoomToFit", Nodes(window), 0.0, 0.0);
        await Task.Delay(100);
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height), new Vector(96, 96));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(output, "branching.png"), PngBitmapEncoderOptions.Default);
        await CheckOfflineGeneration(window, repo, output, trace);
        await CheckOpenAIAdapter(window, repo, output, trace);
        await CheckAnalysisBuilder(window, repo, output, trace);
    }

    private static string StartTrace(string repo, string output)
    {
        Directory.CreateDirectory(output);
        foreach (string name in new[] { "nodes", "presets", "mpl" }) Directory.CreateDirectory(Path.Combine(output, name));
        string wrapper = Path.Combine(output, "python-trace"), proxy = Path.Combine(output, "proxy.py"), trace = Path.Combine(output, "rpc.log");
        File.WriteAllText(wrapper, "#!/bin/sh\nexec \"$NOTA_PROBE_PYTHON\" \"$NOTA_PROBE_PROXY\" \"$@\"\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(proxy, """
            import json, os, subprocess, sys

            with subprocess.Popen([sys.executable, *sys.argv[1:]], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as backend:
                with open(os.environ['NOTA_PROBE_TRACE'], 'w', buffering=1) as trace:
                    for line in sys.stdin:
                        trace.write(json.loads(line)['method'] + '\n')
                        backend.stdin.write(line)
                        backend.stdin.flush()
                        reply = backend.stdout.readline()
                        if not reply:
                            break
                        print(reply, end='', flush=True)
                backend.stdin.close()
            sys.exit(backend.returncode)
            """);
        Environment.SetEnvironmentVariable("NOTA_REPO", repo);
        Environment.SetEnvironmentVariable("NOTA_PYTHON", wrapper);
        Environment.SetEnvironmentVariable("NOTA_PROBE_PYTHON", Path.Combine(repo, ".venv/bin/python"));
        Environment.SetEnvironmentVariable("NOTA_PROBE_PROXY", proxy);
        Environment.SetEnvironmentVariable("NOTA_PROBE_TRACE", trace);
        Environment.SetEnvironmentVariable("NOTA_USER_NODES", Path.Combine(output, "nodes"));
        Environment.SetEnvironmentVariable("NOTA_FIGURE_PRESETS", Path.Combine(output, "presets"));
        Environment.SetEnvironmentVariable("MPLCONFIGDIR", Path.Combine(output, "mpl"));
        return trace;
    }

    private static void CheckMeans(JsonElement result, params (string Group, int N, double Mean)[] expected)
    {
        var rows = result.GetProperty("rows").EnumerateArray().ToDictionary(r => r[0].GetString()!);
        Require(rows.Count == expected.Length && expected.All(e => rows.TryGetValue(e.Group, out JsonElement row)
            && row[1].GetInt32() == e.N && Math.Abs(row[2].GetDouble() - e.Mean) < 1e-10), "analytical counts and means match hand-calculated expectations");
    }

    private static string Save(MainWindow window, string output, string name, NodeInstance result)
    {
        string path = Path.Combine(output, name + ".nota");
        string snapshot = Saved(window);   // same serializer used by SaveGraph and undo
        File.WriteAllText(path, snapshot);
        SetField(window, "_cleanState", snapshot);   // SaveGraph records this after the file picker writes it
        File.WriteAllText(Path.Combine(output, name + "-result-id.txt"), result.Id);
        return path;
    }

    private static async Task RunButton(MainWindow window)
    {
        window.FindControl<Button>("RunButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (Field<bool>(window, "_busy")) await Task.Delay(25);
        var results = Field<Dictionary<string, JsonElement>>(window, "_results");
        Require(results.Count == Nodes(window).Count && results.Values.All(r => !r.TryGetProperty("error", out _)), "explicit Run completed every node");
    }

    private static void Reject(MainWindow window, string json, string expected, string name)
    {
        try { Insert(window, json); }
        catch (FormatException ex) when (ex.Message.Contains(expected, StringComparison.Ordinal))
        {
            Console.WriteLine($"PASS rejection: {name}");
            return;
        }
        throw new Exception($"Expected rejection: {name}");
    }

    private static void Require(bool ok, string description)
    {
        if (!ok) throw new Exception(description);
        Console.WriteLine("PASS " + description);
    }

    private static string Mutate(string json, Action<JsonObject> change)
    {
        var doc = JsonNode.Parse(json)!.AsObject();
        change(doc);
        return doc.ToJsonString();
    }

    private static JsonObject Node(JsonObject doc, int i) => doc["nodes"]![i]!.AsObject();
    private static JsonObject Params(JsonObject doc, int i) => Node(doc, i)["params"]!.AsObject();
    private static JsonArray Edges(JsonObject doc) => doc["edges"]!.AsArray();
    private static JsonObject EdgeJson(string source, string target, string input) =>
        new() { ["sourceId"] = source, ["sourceOut"] = "out", ["targetId"] = target, ["targetIn"] = input };

    private static (string Undo, string Redo) History(MainWindow w) =>
        (JsonSerializer.Serialize(Field<List<string>>(w, "_undo")), JsonSerializer.Serialize(Field<List<string>>(w, "_redo")));
    private static string Saved(MainWindow w) => (string)Invoke(w, "SerializeGraph")!;
    private static List<NodeInstance> Nodes(MainWindow w) => Field<List<NodeInstance>>(w, "_nodes");
    private static List<Edge> Edges(MainWindow w) => Field<List<Edge>>(w, "_edges");
    private static JsonElement Result(MainWindow w, NodeInstance n) => Field<Dictionary<string, JsonElement>>(w, "_results")[n.Id];
    private static void Select(MainWindow w, NodeInstance n) => Invoke(w, "SelectNode", Invoke(w, "NodeBox", n), false);
    private static void Insert(MainWindow w, string json, (NodeInstance Node, string Output)? binding = null) =>
        Invoke(w, "InsertWorkflowProposal", json, binding);
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, Instance)!.GetValue(target)!;
    private static void SetField(object target, string name, object value) => target.GetType().GetField(name, Instance)!.SetValue(target, value);

    private static object? Invoke(object target, string name, params object?[] args)
    {
        try { return target.GetType().GetMethod(name, Instance)!.Invoke(target, args); }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
