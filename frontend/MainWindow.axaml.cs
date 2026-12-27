using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Stream = System.IO.Stream;             // avoid System.IO.Path clashing with the Avalonia Path shape
using StreamReader = System.IO.StreamReader;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;   // Popup
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;    // FuncDataTemplate
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;   // Bitmap (node icons)
using Avalonia.Platform;        // AssetLoader
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Nota;

public partial class MainWindow : Window
{
    // one Backend for the app's lifetime -> Python starts once and stays running (null if start failed)
    private Backend? _backend;   // replaced by Stop (kill + restart)

    // the full node catalog from the manifest (unfiltered) -> the palette filters/groups this
    private List<NodeType> _allTypes = new();

    // palette drag-to-canvas state (Avalonia 12 DnD: DataTransfer + typed DataFormat)
    private static readonly DataFormat<string> NodeKindFormat =
        DataFormat.CreateStringApplicationFormat("nota.nodekind");
    private NodeType? _paletteDragCandidate;              // row pressed, may become a drag
    private Point _paletteDragStart;                      // press point (screen) -> threshold
    private PointerPressedEventArgs? _paletteDragPress;   // the press that DoDragDropAsync needs
    private bool _paletteDragActive;                      // a DoDragDropAsync loop is running
    private Control? _dragGhost;                          // floating preview following the cursor

    // the frontend's copy of the graph: every node dropped on the canvas
    private readonly List<NodeInstance> _nodes = new();
    private int _nextId;      // used to hand out unique ids: n0, n1, n2, ...

    private Border? _dragging;   // the node currently being dragged (null = none)
    private Point _grabOffset;   // where inside the node the pointer grabbed it
    private bool _nodeMoved;     // did the current press actually drag, or was it a click?

    // node resizing state
    private const double ResizeEdge = 8, ResizeMinW = 150;
    private Border? _resizing;
    private Point _resizeStartPos;
    private double _resizeStartW;
    private double _natW;   // node's natural content width -> the narrowest it may shrink to

    // current selection (sets -> marquee/shift can select many) -> Delete removes all
    private readonly HashSet<Border> _selNodes = new();
    private readonly HashSet<Wire> _selWires = new();

    // canvas zoom/pan (#10): NodeCanvas carries a Scale+Translate render transform
    private readonly ScaleTransform _zoom = new();
    private readonly TranslateTransform _pan = new();
    private bool _panning;          // middle-drag pans the viewport
    private Point _panStart;        // pointer screen pos where the pan began
    private Point _panOrigin;       // translate values when the pan began

    // marquee (#9): left-drag on empty canvas selects intersecting nodes
    private Rectangle? _marquee;
    private Point _marqueeStart;    // world-space anchor of the rubber rect
    private bool _marqueeing;

    // group boxes: right-drag on the canvas draws a colored region (behind nodes/wires) for
    // organizing big graphs. Purely visual -> selectable/movable/deletable, never affects nodes.
    private sealed class GroupBox { public int ColorIdx; public TextBox Name = null!; public Button Swatch = null!; }
    private sealed class TextNote { public TextBox Text = null!; }
    private static readonly Color[] _boxColors =
    {
        Color.FromRgb(0x42, 0x85, 0xF4), Color.FromRgb(0x0F, 0x9D, 0x58),
        Color.FromRgb(0xF4, 0xB4, 0x00), Color.FromRgb(0xDB, 0x44, 0x37),
        Color.FromRgb(0xAB, 0x47, 0xBC), Color.FromRgb(0x00, 0x89, 0x7B),
    };
    private readonly HashSet<Border> _selBoxes = new();
    private Border? _drawingBox;    // box being rubber-banded by the current right-drag
    private Point _boxStart;        // world anchor of that draw
    private Border? _draggingBox;   // box being moved
    private Point _boxDragStart;    // world pos where a box move began
    private Point _boxDragOrigin;   // box (left,top) when the move began
    private int _boxColorIdx;       // cycles the default color for each new box
    private static IBrush BoxFill(Color c) => new SolidColorBrush(Color.FromArgb(38, c.R, c.G, c.B));

    // wire-dragging state (null when not dragging a wire)
    private PortRef? _wireSource;      // the output port we started from
    private Shape? _wireSourceDot;   // its dot (for the wire's start point)
    private Path? _rubberBand;         // the bezier wire following the cursor
    private Point _wireStart;          // fixed source-dot center for the duration of a wire drag
    private Shape? _wireHoverDot;      // input dot highlighted under the cursor during a wire drag

    // the last run's per-node results (node id -> preview payload)
    private Dictionary<string, JsonElement> _results = new();

    // multi-output nodes (protocol 1.8): the port the output panel shows, by node id; absent = the primary (first)
    private readonly Dictionary<string, string> _outPort = new();

    // the frontend graph's connections + the wire visuals (visual kept for M8c)
    private readonly List<Edge> _edges = new();
    private readonly List<Wire> _wires = new();
    private sealed record Wire(Path Path, Shape From, Shape To)
    {
        public Point FromOffset { get; set; }   // dot centers relative to their node top-left;
        public Point ToOffset { get; set; }      // mutable so a resize can refresh them
    }

    public MainWindow()
    {
        InitializeComponent();

        LoadSettings();                                  // saved theme, before the first SyncTheme
        SyncTheme();                                     // pull theme colors into the shared brushes
        ActualThemeVariantChanged += (_, _) => SyncTheme();   // recolor on Dark/Light/System change
        UseCtrlGestures();
        HideSettingsItemOnMac();

        // zoom + pan: transform the canvas content; the viewport Border clips it (#10)
        NodeCanvas.RenderTransform = new TransformGroup { Children = { _zoom, _pan } };
        NodeCanvas.RenderTransformOrigin = RelativePoint.TopLeft;   // scale about the canvas origin -> simple math
        InsertGrid();   // faint world-space grid behind the nodes -> zoom/pan is visible

        // canvas-level pointer handlers live on the VIEWPORT, not NodeCanvas: NodeCanvas only
        // hit-tests its own (untransformed) bounds, so panned-in regions would otherwise be dead.
        CanvasViewport.PointerWheelChanged += OnCanvasWheel;
        CanvasViewport.AddHandler(PointerPressedEvent, OnPanPressed, RoutingStrategies.Tunnel);  // right-drag pan, even over nodes
        CanvasViewport.PointerPressed += OnCanvasPressed;   // left-drag empty canvas -> marquee / deselect
        CanvasViewport.PointerMoved += OnCanvasMoved;
        CanvasViewport.PointerReleased += OnCanvasReleased;

        // drag a palette row onto the canvas -> drop a node where released (separate event
        // channel from the pointer handlers above, so it can't interfere with them)
        DragDrop.SetAllowDrop(CanvasViewport, true);
        CanvasViewport.AddHandler(DragDrop.DragOverEvent, OnCanvasDragOver);
        CanvasViewport.AddHandler(DragDrop.DropEvent, OnCanvasDrop);
        // window is a drop target too, so DragOver fires everywhere -> the ghost tracks the cursor
        // over the palette as well as the canvas (drops are still only accepted on the canvas).
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnWindowDragOver);

        try
        {
            _backend = new Backend();
        }
        catch (Exception ex)
        {
            SetStatus($"backend failed: {ex.Message}", StatusKind.Error);
            RunButton.IsEnabled = false;
            return;
        }
        ShowProtocolVersion();
        LoadNodes();
        InitRecent();
        InitTemplates();
    }

    private JsonElement? BackendRequest(string method, object? parameters = null, TimeSpan? timeout = null)
    {
        if (_backend is null) { SetStatus("backend not connected", StatusKind.Error); return null; }
        if (_busy)   // one pipe: never interleave. Shown briefly; the run timer then puts "running…" back
        {
            SetStatus("busy — run in progress", StatusKind.Warning);
            _busyNoteUntil = DateTime.UtcNow.AddSeconds(2);
            return null;
        }
        return _backend.Request(method, parameters, timeout);
    }

    // Every request starts on the UI thread, so a plain flag gates the single stdio pipe (no lock needed).
    private bool _busy;    // a request is in flight off the UI thread
    private int _runGen;   // bumped by load/new/close: a late result for an older graph is dropped
    private DateTime _busyNoteUntil;   // the run timer leaves the status alone until then
    private bool _stopRequested;       // Stop pressed: the in-flight request's backend is being killed

    // run/preview off the UI thread; the continuation comes back on it (Avalonia sync context)
    private async Task<JsonElement?> BackendRequestAsync(string method, object? parameters)
    {
        if (_backend is null) { SetStatus("backend not connected", StatusKind.Error); return null; }
        if (_busy) return null;
        Backend backend = _backend;
        bool runEnabled = RunButton.IsEnabled;   // keep a protocol-mismatch disable
        _busy = true;
        RunButton.Content = "■ Stop";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _busyNoteUntil = default;
        void Tick() { if (!_stopRequested && DateTime.UtcNow >= _busyNoteUntil) SetStatus($"running… {sw.Elapsed.TotalSeconds:0.0} s", StatusKind.Neutral); }
        var timer = new Avalonia.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(100), Avalonia.Threading.DispatcherPriority.Background, (_, _) => Tick());
        Tick();
        timer.Start();   // no-op if the ctor already started it
        try
        {
            JsonElement? result = null;
            try { result = await Task.Run(() => backend.Request(method, parameters)); }
            catch (Exception) when (_stopRequested) { /* the kill broke the pipe */ }
            if (!_stopRequested) return result;
            timer.Stop();
            await RestartBackend(backend);   // still _busy: nothing else may touch the pipe meanwhile
            return null;                     // RunAll drops it anyway (StopRun bumped _runGen)
        }
        finally
        {
            timer.Stop();
            _busy = _stopRequested = false;
            RunButton.Content = "▶ Run";
            RunButton.IsEnabled = runEnabled;
        }
    }

    // Stop: kill the backend; BackendRequestAsync sees the broken request and restarts it.
    private void StopRun()
    {
        if (!_busy || _stopRequested || _backend is null) return;
        _stopRequested = true;
        _runGen++;   // whatever the killed run returns is dropped
        RunButton.IsEnabled = false;
        SetStatus("stopping…", StatusKind.Neutral);
        _backend.Kill();
    }

    // a fresh backend reloads imports + composites from ~/.nota at startup, so nothing is lost; same binary -> no protocol check
    private async Task RestartBackend(Backend old)
    {
        SetStatus("stopped · restarting backend…", StatusKind.Warning);
        int gen = _runGen;
        try
        {
            Backend fresh = await Task.Run(() =>
            {
                old.Dispose();
                var b = new Backend();
                try { b.Request("server_info", null, TimeSpan.FromSeconds(90)); return b; }
                catch { b.Dispose(); throw; }
            });
            if (gen != _runGen) { fresh.Dispose(); return; }   // window closed meanwhile: no orphan process
            _backend = fresh;
            SetStatus("stopped · backend restarted", StatusKind.Warning);
        }
        catch (Exception ex)
        {
            _backend = null;   // BackendRequest now says "backend not connected"
            SetStatus($"stopped · backend restart failed: {ex.Message}", StatusKind.Error);
        }
    }

    private const string ProtocolMajor = "2";   // PROTOCOL.md: the frontend refuses a MAJOR mismatch

    private string? _protocol;   // the server's, for diagnostics

    private void ShowProtocolVersion()
    {
        try
        {
            JsonElement response = BackendRequest("server_info", null, TimeSpan.FromSeconds(90)) ?? default;
            string? version = response
                .GetProperty("result")
                .GetProperty("protocol_version")
                .GetString();
            _protocol = version;
            string major = (version ?? "").Split('.')[0];
            if (major != ProtocolMajor)
            {
                SetStatus($"protocol mismatch (server {version}, app {ProtocolMajor}) — update", StatusKind.Error);
                RunButton.IsEnabled = false;   // stale protocol -> disable Run rather than send bad requests
            }
            else
            {
                SetStatus($"connected — protocol {version}", StatusKind.Success);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"backend error: {ex.Message}", StatusKind.Error);
        }
    }

    private void LoadNodes()
    {
        LoadPalettePrefs();
        FetchManifest(status: true);
    }

    // Edit > Nodes > Show All Nodes -> re-filter the palette (no refetch; we hold every tier).
    // Pinned/Recent/quick-add always resolve from the full set regardless of this toggle.
    private void OnToggleShowAll(object? sender, EventArgs e)
    {
        _showAll = !_showAll;
        if (sender is NativeMenuItem mi) mi.IsChecked = _showAll;
        _collapsed.Clear();
        if (_showAll) foreach (string c in _allTypes.Select(t => t.Category).Distinct()) _collapsed.Add(c);  // start collapsed
        RebuildPalette(SearchBox.Text ?? "");
    }

    // pull the full manifest once (every tier); the palette filters by tier for display.
    private void FetchManifest(bool status)
    {
        try
        {
            JsonElement? r = BackendRequest("get_manifest", new { tier = "all" });
            if (r is null) return;
            JsonElement response = r.Value;
            var types = new List<NodeType>();
            _library.Clear();
            _libTypes.Clear();
            foreach (JsonElement node in response.GetProperty("result").EnumerateArray())
            {
                NodeType t = ParseNodeType(node);
                types.Add(t);
                ReadLibrary(node, t);   // library groups (2.1): their definitions, for insert/update
            }

            _allTypes = types;
            RebuildPalette(SearchBox.Text ?? "");
            if (status) StatusText.Text += $" · {types.Count(t => t.Tier == "common")} common / {types.Count} nodes";
        }
        catch (Exception ex)
        {
            SetStatus($"manifest error: {ex.Message}", StatusKind.Error);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Shift+A -> quick-add search at the cursor (Blender-style), unless typing in a text field
        if (e.Key == Key.A && e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox)
        {
            OpenQuickAdd();
            e.Handled = true;
            return;
        }
        // Ctrl+Alt+. -> center viewport on the center-of-mass of all nodes
        if (e.Key == Key.OemPeriod
            && e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            CenterOnNodes();
            e.Handled = true;
            return;
        }
        bool typing = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox or SelectableTextBlock;
        // Cmd/Ctrl+Z undo, +Shift+Z redo, +C copy, +V paste -- but never while typing in a field
        if (!typing && Cmd(e))
        {
            if (e.Key == Key.Z && e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { Redo(); e.Handled = true; return; }
            if (e.Key == Key.Z) { Undo(); e.Handled = true; return; }
            if (e.Key == Key.C) { OnCopy(this, EventArgs.Empty); e.Handled = true; return; }
            if (e.Key == Key.V) { OnPaste(this, EventArgs.Empty); e.Handled = true; return; }
        }
        // Tab: edit the selected group node; Shift+Tab: leave the group
        if (!typing && e.Key == Key.Tab)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) LeaveGroup();
            else if (SoleNode() is NodeInstance g && g.Type.Kind.StartsWith("composite.")) EnterGroup(g);
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Delete or Key.Back)
        {
            if (_selWires.Count > 0 || _selNodes.Count > 0 || _selBoxes.Count > 0) Snapshot();
            foreach (Wire w in _selWires.ToList()) RemoveWire(w);
            if (_selNodes.Any(b => b.Tag is NodeInstance { Type.Kind: var gk } && IsGroupIo(gk)))
                SetStatus("Group Input/Output stay (one each per group): remove items with ✕ in the Info panel", StatusKind.Warning);
            foreach (Border b in _selNodes.Where(b => b.Tag is not NodeInstance { Type.Kind: var k } || !IsGroupIo(k)).ToList())
                RemoveNode(b);   // Group Input/Output stay: one each per group
            foreach (Border bx in _selBoxes.ToList()) { NodeCanvas.Children.Remove(bx); _selBoxes.Remove(bx); }
            SyncPanels();
        }
        base.OnKeyDown(e);
    }

    // runs when the window closes -> shut the Python backend down (no stray processes)
    protected override void OnClosed(EventArgs e)
    {
        _runGen++;   // an in-flight run fails when the backend goes; drop it quietly
        _analysisKey = null;
        _backend?.Dispose();
        base.OnClosed(e);
    }
}
