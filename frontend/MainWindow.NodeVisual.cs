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
    // --- dragging + resizing a node ---

    private void OnNodePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border box) return;
        // pressing inside a param field -> let it take focus/edit; don't drag or steal focus
        if (e.Source is Control c && c.FindAncestorOfType<TextBox>(includeSelf: true) is not null) return;
        if (e.Source is Control c2 && c2.FindAncestorOfType<ComboBox>(includeSelf: true) is not null) return;
        if (!e.GetCurrentPoint(box).Properties.IsLeftButtonPressed) return;   // right button = pan (tunnel)
        if (e.ClickCount == 2 && box.Tag is NodeInstance gn && gn.Type.Kind.StartsWith("composite."))
        {
            EnterGroup(gn);   // double-click a group node: edit it
            e.Handled = true;
            return;
        }
        NodeCanvas.Focus();   // grabbing the node body commits + deselects any open param field
        Point local = e.GetPosition(box);
        bool sizable = box.Tag is NodeInstance { Collapsed: false };   // collapsed node: drag only
        if (sizable && local.X >= box.Bounds.Width - ResizeEdge)   // grabbed the right edge -> resize (width only; height follows content)
        {
            _resizing = box;
            _resizeStartPos = e.GetPosition(NodeCanvas);
            _resizeStartW = box.Bounds.Width;

            // measure the content unconstrained -> the narrowest width that still fits everything (+ border)
            box.Child?.Measure(Size.Infinity);
            _natW = (box.Child?.DesiredSize.Width ?? 0) + 2;

            e.Pointer.Capture(box);
            return;
        }

        // otherwise -> drag. grabbing an unselected node (no shift) makes it the sole selection,
        // so multi-move below includes it; grabbing one already in a multi-selection moves the group.
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift) && !_selNodes.Contains(box))
            SelectNode(box, additive: false);
        _dragging = box;
        _nodeMoved = false;                 // reset; a press with no move is a click (select)
        _preDrag = SerializeGraph();        // captured now; pushed on release only if the node actually moved
        _grabOffset = e.GetPosition(box);   // pointer position WITHIN the node
        e.Pointer.Capture(box);
    }

    private void OnNodeMoved(object? sender, PointerEventArgs e)
    {
        // resizing in progress
        if (_resizing is not null)
        {
            Point rp = e.GetPosition(NodeCanvas);
            double minW = Math.Max(ResizeMinW, _natW);   // never below the content's natural width
            _resizing.Width = Math.Max(minW, _resizeStartW + (rp.X - _resizeStartPos.X));
            RedrawWiresLive();   // ports move as the node grows -> redraw from live positions
            return;
        }

        // not dragging: give edge-hover cursor feedback
        if (_dragging is null)
        {
            if (sender is Border h)
            {
                Point l = e.GetPosition(h);
                bool sizable = h.Tag is NodeInstance { Collapsed: false };
                h.Cursor = sizable && l.X >= h.Bounds.Width - ResizeEdge
                    ? new Cursor(StandardCursorType.SizeWestEast) : Cursor.Default;
            }
            return;
        }

        // dragging: move the whole selection by the same delta (no clamp -> content may pass the viewport, #10)
        _nodeMoved = true;
        Point p = e.GetPosition(NodeCanvas);
        var dn = (NodeInstance)_dragging.Tag!;
        double dx = (p.X - _grabOffset.X) - dn.X;
        double dy = (p.Y - _grabOffset.Y) - dn.Y;

        IEnumerable<Border> moving = _selNodes.Contains(_dragging) ? _selNodes : new[] { _dragging };
        foreach (Border b in moving)
        {
            var n = (NodeInstance)b.Tag!;
            n.X += dx;
            n.Y += dy;
            Canvas.SetLeft(b, n.X);
            Canvas.SetTop(b, n.Y);
        }
        UpdateWires();
    }

    private void OnNodeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_resizing is not null)
        {
            RecomputeOffsets(_resizing);   // ports settled at new positions -> refresh cached offsets
            UpdateWires();
            _resizing = null;
            e.Pointer.Capture(null);
            return;
        }

        if (!_nodeMoved && _dragging is not null)
            SelectNode(_dragging, e.KeyModifiers.HasFlag(KeyModifiers.Shift));   // click (no drag) selects
        if (_nodeMoved && _preDrag is not null) PushUndo(_preDrag);              // a real move is undoable
        _preDrag = null;
        _dragging = null;
        e.Pointer.Capture(null);
    }

    // redraw every wire from its dots' live positions (used mid-resize; may lag a frame, snaps on release)
    private void RedrawWiresLive()
    {
        foreach (Wire w in _wires)
            w.Path.Data = BezierGeometry(DotCenter(w.From), DotCenter(w.To));
    }

    // after a resize, recompute the cached offsets for wires touching this node
    private void RecomputeOffsets(Border box)
    {
        if (box.Tag is not NodeInstance node) return;
        foreach (Wire w in _wires)
        {
            if (DotNode(w.From) == node) w.FromOffset = LocalOffset(w.From);
            if (DotNode(w.To) == node) w.ToOffset = LocalOffset(w.To);
        }
    }

    // --- building a node's visual: header on top, input ports left, output ports right ---

    private Border BuildNodeVisual(NodeInstance node)
    {
        Border box = null!;                       // assigned at the end; captured by the collapse toggle
        var detail = new List<Control>();         // params + port labels -> hidden when collapsed (dots stay)

        // chevron toggles the node body; ▾ = expanded, ▸ = collapsed
        var chevron = new TextBlock
        {
            Text = "▾",
            Foreground = Brushes.White,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        double sizedW = double.NaN;   // user-resized width, put back on expand
        void ToggleCollapse()
        {
            node.Collapsed = !node.Collapsed;
            chevron.Text = node.Collapsed ? "▸" : "▾";
            if (node.Collapsed) { sizedW = box.Width; box.Width = double.NaN; }
            else box.Width = sizedW;
            foreach (Control c in detail) c.IsVisible = !node.Collapsed;
            NodeCanvas.UpdateLayout();             // ports settle at new positions before we cache them
            RecomputeOffsets(box);
            UpdateWires();
        }
        chevron.PointerPressed += (_, ev) => { ev.Handled = true; ToggleCollapse(); };   // don't start a node drag

        // ▶ runs this node and its ancestors (same as Cmd+Shift+R on the selection)
        // ponytail: theme Button gives hover/press states; Button marks the press handled, so no node drag
        var runTo = new Button
        {
            Content = "▶",
            FontSize = 9,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Colors.White, 0.15),
            BorderBrush = new SolidColorBrush(Colors.White, 0.6),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1),
            MinHeight = 0,
            Margin = new Thickness(8, 0, 6, 0),   // gap from title text
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(runTo, "Run to this node");
        runTo.Click += (_, _) => _ = RunAll(new[] { node });   // node + ancestors; keeps every upstream result

        // colored title bar: label (fills) + run-to + chevron (right)
        var titleGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        var titleText = new TextBlock
        {
            Text = node.Type.Label,
            Foreground = Brushes.White,
            FontWeight = FontWeight.DemiBold,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(titleText, 0);
        Grid.SetColumn(runTo, 1);
        Grid.SetColumn(chevron, 2);
        titleGrid.Children.Add(titleText);
        titleGrid.Children.Add(runTo);
        titleGrid.Children.Add(chevron);
        var titleBar = new Border
        {
            Background = CategoryBrush(node.Type.Category),
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            Padding = new Thickness(10, 4),
            Child = titleGrid,
        };

        // input rows (left), output rows (right); each row's name label is a collapsible detail
        var inputs = new StackPanel { Spacing = 4 };
        foreach (Port p in node.Type.Inputs)
            inputs.Children.Add(PortRow(node, p, isInput: true, detail));

        var outputs = new StackPanel
        {
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right,   // hug the right edge of its column
            Margin = new Thickness(24, 0, 0, 0),               // minimum gap from the inputs
        };
        foreach (Port p in node.Type.Outputs)
            outputs.Children.Add(PortRow(node, p, isInput: false, detail));

        // Auto column = inputs (left); star column takes the rest so outputs pin to the node's right edge
        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(0, 6, 0, 6),
        };
        Grid.SetColumn(inputs, 0);
        Grid.SetColumn(outputs, 1);
        body.Children.Add(inputs);
        body.Children.Add(outputs);

        var content = new StackPanel();
        content.Children.Add(titleBar);
        Action refreshLayout = () => { NodeCanvas.UpdateLayout(); RecomputeOffsets(box); UpdateWires(); };
        Control? paramsPanel = BuildParams(node, refreshLayout);
        if (paramsPanel is not null) { content.Children.Add(paramsPanel); detail.Add(paramsPanel); }
        content.Children.Add(body);

        // plot nodes (any figure output, imported ones too) carry an "Open plot ↗" button that pops the last run's figure into a window
        if (node.Type.Outputs.Any(o => o.Type == "figure"))
        {
            var plotBtn = new Button
            {
                Content = "Open plot ↗",
                FontSize = 11,
                Margin = new Thickness(10, 0, 10, 8),
                Padding = new Thickness(6, 2),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
            };
            plotBtn.Click += (_, _) => OpenPlotFor(node);   // default Button styling -> theme-legible text
            content.Children.Add(plotBtn);
            detail.Add(plotBtn);   // hidden when the node is collapsed, like the other body widgets
        }

        box = new Border
        {
            Background = ThemeNodeBg,
            BorderBrush = Brushes.SteelBlue,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(0),        // no padding: title bar + dots reach the edges
            ClipToBounds = false,              // let the port dots overflow past the border
            MinWidth = ResizeMinW,             // never so narrow that labels/params overlap
            Tag = node,                        // visual -> model link
            Child = content,
        };
        // any height change (chips getting their types after a Run, a wired param's label, ...) moves the ports
        // below it: re-measure this node's wire ends so wires stay on their dots
        box.SizeChanged += (_, _) => { RecomputeOffsets(box); UpdateWires(); };
        if (node.Collapsed) { chevron.Text = "▸"; foreach (Control c in detail) c.IsVisible = false; }  // restore saved state
        return box;
    }

    // --- param widgets on the node body ---

    private Control? BuildParams(NodeInstance node, Action? refreshLayout = null)
    {
        // skip params that are ALSO input ports (the "port-or-literal" ones) -> no double UI
        var portNames = node.Type.Inputs.Select(i => i.Name).ToHashSet();
        bool wirable = !node.Type.Kind.StartsWith("source.") && !node.Type.Kind.StartsWith("value.");   // values start there
        var panel = new StackPanel { Spacing = 3, Margin = new Thickness(10, 4, 10, 2) };
        foreach (ParamSpec p in node.Type.Params)
            if (!portNames.Contains(p.Name))
                panel.Children.Add(wirable ? ParamSocket(node, p, ParamRow(node, p, refreshLayout)) : ParamRow(node, p, refreshLayout));
        return panel.Children.Count == 0 ? null : panel;
    }

    // a param row with a socket on the node's left edge (protocol 1.9): a wire into it overrides the typed value.
    // cell children: [editor, wired label, dot] -- ShowParamWired swaps the first two.
    private Control ParamSocket(NodeInstance node, ParamSpec p, Control editor)
    {
        Shape dot = PortDot(node, new Port(p.Name, "scalar", Variadic: false, Optional: true, Doc: p.Doc), isInput: true, isParam: true);
        dot.HorizontalAlignment = HorizontalAlignment.Left;
        // label above the field (code, kvlist, metrics): on the label's line; else centred like the row's label.
        // x = the panel's 10 px margin + half the dot: on the node's left edge
        bool labelOnTop = p.Widget is "code" or "kvlist" or "metrics" or "metrics_where";
        dot.VerticalAlignment = labelOnTop ? VerticalAlignment.Top : VerticalAlignment.Center;
        dot.Margin = new Thickness(-10 - ParamSize / 2, labelOnTop ? 2 : 0, 0, 0);
        var wired = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeSubtext,
            IsVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MinHeight = 22,
        };
        var cell = new Grid();
        cell.Children.Add(editor);
        cell.Children.Add(wired);
        cell.Children.Add(dot);
        return cell;
    }

    private Control ParamRow(NodeInstance node, ParamSpec p, Action? refreshLayout = null)
    {
        if (p.Widget is "metrics" or "metrics_where") return MetricsWidget(node, p, refreshLayout);   // Summarize metric rows
        if (IsChipWidget(p)) return ChipWidget(node, p, refreshLayout);   // column / columns / sort chips
        if (p.Widget == "kvlist") return BuildKvList(node, p, refreshLayout);   // dynamic key/value row editor (dict.build)
        if (p.Widget == "code") return CodeWidget(node, p);   // multiline editor (transform.sql/python, expr.sql)
        if (p.Type == "bool") return BoolWidget(node, p);   // checkbox carries its own label

        // one compact row: grey label on the left, a slim flat field on the right
        var label = new TextBlock
        {
            Text = p.Name,
            FontSize = 11,
            Foreground = ThemeSubtext,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            MaxWidth = 92,                                     // a long label truncates, never widens the node
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTip.SetTip(label, DocTip(p.Doc, p.Name));         // hover shows the param's blurb (or its name)

        // an enum param (curated `choices`) -> a dropdown instead of a free-text field (#3)
        if (p.Choices is not null)
        {
            var combo = ChoiceWidget(node, p);
            var crow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            Grid.SetColumn(label, 0);
            Grid.SetColumn(combo, 1);
            crow.Children.Add(label);
            crow.Children.Add(combo);
            return crow;
        }

        // a string/any param that names a column -> an AutoCompleteBox fed by the `columns` RPC (4.5)
        if (WantsColumnComplete(p)) return ColumnRow(node, p, label);

        bool isList = p.Default is List<object?>;   // e.g. describe.percentiles: show/edit as "0.25, 0.5, 0.75"
        TextBox field = CompactBox(isList ? ListText(node.Params[p.Name]) : node.Params[p.Name]?.ToString() ?? "");
        field.TextChanged += (_, _) => node.Params[p.Name] = isList ? ParseList(field.Text ?? "", p.Type) : Coerce(field.Text ?? "", p.Type);
        AddEditHistory(field);   // one undo entry per focus session, not per keystroke

        // a "path" param gets a Browse… button that opens the OS file picker
        bool isPath = p.Name is "path" or "preset" or "folder";
        field.Tag = p.Name;   // lets ReplaceSource find the path field
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions(isPath ? "Auto,*,Auto" : "Auto,*") };
        Grid.SetColumn(label, 0);
        // a long path scrolls inside the field instead of widening the node, yet the field follows a resized node
        Control cell = isPath ? new CappedWidth { Child = field } : field;
        Grid.SetColumn(cell, 1);
        row.Children.Add(label);
        row.Children.Add(cell);
        if (isPath)
        {
            var browse = new Button
            {
                Content = "…", FontSize = 11, Height = 22, MinHeight = 0,
                Padding = new Thickness(6, 0), Margin = new Thickness(4, 0, 0, 0),
            };
            browse.Click += (_, _) =>   // fire the async picker
            {
                if (p.Name == "folder") BrowseForFolder(field);
                else if (p.Name == "path" && WriteExtension(node.Type.Kind) is { } ext) BrowseForSavePath(field, ext);
                else BrowseForPath(field, p.Name == "preset");
            };
            Grid.SetColumn(browse, 2);
            row.Children.Add(browse);
        }
        return row;
    }

    // asks for at most Cap px when the node sizes itself, but fills whatever width it is then given
    private sealed class CappedWidth : Decorator
    {
        private const double Cap = 130;

        protected override Size MeasureOverride(Size available)
        {
            Size wanted = base.MeasureOverride(available.WithWidth(Math.Min(available.Width, Cap)));
            return wanted.WithWidth(Math.Min(wanted.Width, Cap));
        }
    }

    // params that take free text but are NOT column names -> keep a plain textbox (no column dropdown)
    private static readonly HashSet<string> _notColumns = new() { "path", "preset", "separator", "sheet_name", "null_values", "folder" };

    // a string/any param with no fixed choices and no special widget is (probably) a column name
    private static bool WantsColumnComplete(ParamSpec p) =>
        p.Type is "str" or "any" && p.Choices is null && p.Widget is null && !_notColumns.Contains(p.Name);

    // a column-name field: an AutoCompleteBox whose suggestions come from the `columns` RPC on focus.
    // ponytail: one RPC per field focus (runs ancestors, plan-only for lazy nodes). Cache per run if slow.
    private Control ColumnRow(NodeInstance node, ParamSpec p, TextBlock label)
    {
        var acb = new AutoCompleteBox
        {
            Text = node.Params[p.Name]?.ToString() ?? "",
            FontSize = 11, MinWidth = 0, MinHeight = 24,   // no fixed Height: forcing it clipped the templated text
            Background = ThemeField, Foreground = ThemeText,
            BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(3),
            FilterMode = AutoCompleteFilterMode.Contains,
            MinimumPrefixLength = 0,            // empty field -> the whole column list matches
            IsTextCompletionEnabled = false,    // suggestions only -> free text (a not-yet-existing column, an expr) still allowed
        };
        // center + pad the inner editable TextBox so text isn't clipped at a small height
        acb.Styles.Add(new Style(s => s.OfType<AutoCompleteBox>().Template().OfType<TextBox>())
        {
            Setters =
            {
                new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Center),
                new Setter(TextBox.PaddingProperty, new Thickness(6, 1)),
            },
        });
        acb.GotFocus += (_, _) =>
        {
            var cols = FetchColumns(node);
            acb.ItemsSource = cols;
            acb.PlaceholderText = cols.Count > 0 ? null
                : HasFrameInput(node) ? "connect a table to see its columns"
                : "wire this into a node that has a table to see its columns";   // suggestions come only from wired frames
            // post the open: setting it synchronously in GotFocus gets overridden by the control's own focus handling
            if (cols.Count > 0)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => acb.IsDropDownOpen = true);
        };
        acb.TextChanged += (_, _) => node.Params[p.Name] = Coerce(acb.Text ?? "", p.Type);
        AddEditHistory(acb, () => acb.Text ?? "");

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        Grid.SetColumn(label, 0);
        Grid.SetColumn(acb, 1);
        row.Children.Add(label);
        row.Children.Add(acb);
        return row;
    }

    // ask the backend which columns this node could mean (walks to the frame it feeds); [] on any error
    private List<string> FetchColumns(NodeInstance node)
    {
        try
        {
            JsonElement? r = BackendRequest("columns", new { graph = ScopedDoc(), node_id = ScopePrefix + node.Id });
            if (r is null || !r.Value.TryGetProperty("result", out JsonElement res) || res.ValueKind != JsonValueKind.Array)
                return new List<string>();
            return res.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0).ToList();
        }
        catch { return new List<string>(); }
    }

    // ~/.nota/figure_presets (NOTA_FIGURE_PRESETS overrides it, as in the backend)
    private static string FigurePresetsDir() =>
        Environment.GetEnvironmentVariable("NOTA_FIGURE_PRESETS") is { Length: > 0 } d
            ? d
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nota", "figure_presets");

    // open the OS file picker and drop the chosen path into the field (async: don't freeze the UI);
    // a figure-preset field opens in the presets folder and shows only .json files
    private static async void BrowseForFolder(TextBox field)
    {
        if (TopLevel.GetTopLevel(field) is not { } top) return;
        IReadOnlyList<IStorageFolder> folders = await top.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "Select a folder", AllowMultiple = false });
        if (folders.Count > 0) field.Text = folders[0].Path.LocalPath;
    }

    // a node that writes a file (sink.write_csv, LazyFrame.sink_parquet, ...) -> the file's extension, else null
    private static string? WriteExtension(string kind)
    {
        string name = kind[(kind.LastIndexOf('.') + 1)..];
        if (!name.StartsWith("write_") && !name.StartsWith("sink_")) return null;
        string fmt = name[(name.IndexOf('_') + 1)..];
        return fmt switch { "excel" => "xlsx", "ipc" => "arrow", "numpy" => "npy", "netcdf" => "nc", "" => null, _ => fmt };
    }

    // writers: a Save dialog, so a new file name can be typed (the Open dialog only accepts existing files)
    private static async void BrowseForSavePath(TextBox field, string ext)
    {
        if (TopLevel.GetTopLevel(field) is not { } top) return;
        string current = field.Text ?? "";
        var options = new FilePickerSaveOptions
        {
            Title = "Save as",
            DefaultExtension = ext,
            SuggestedFileName = current.Length > 0 ? System.IO.Path.GetFileName(current) : $"output.{ext}",
            FileTypeChoices = new[] { new FilePickerFileType(ext.ToUpperInvariant()) { Patterns = new[] { "*." + ext } } },
        };
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(current);
            if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir))
                options.SuggestedStartLocation = await top.StorageProvider.TryGetFolderFromPathAsync(dir);
        }
        catch { /* not a usable path -> the dialog's own default */ }
        IStorageFile? file = await top.StorageProvider.SaveFilePickerAsync(options);
        if (file is not null) field.Text = file.Path.LocalPath;   // fires TextChanged -> node.Params
    }

    private static async void BrowseForPath(TextBox field, bool preset = false)
    {
        TopLevel? top = TopLevel.GetTopLevel(field);   // the window this field lives in
        if (top is null) return;

        var options = new FilePickerOpenOptions { Title = "Select a file", AllowMultiple = false };
        if (preset)
        {
            options.Title = "Select a figure preset";
            options.FileTypeFilter = new[] { new FilePickerFileType("Figure preset") { Patterns = new[] { "*.json" } } };
            try
            {
                string dir = FigurePresetsDir();
                System.IO.Directory.CreateDirectory(dir);   // the backend seeds it too; this just guarantees the dialog can start there
                options.SuggestedStartLocation = await top.StorageProvider.TryGetFolderFromPathAsync(dir);
            }
            catch { /* no folder -> the dialog's own default */ }
        }
        IReadOnlyList<IStorageFile> files = await top.StorageProvider.OpenFilePickerAsync(options);

        if (files.Count > 0)
            field.Text = files[0].Path.LocalPath;   // setting Text fires TextChanged -> updates node.Params
    }

    // a multiline monospace code editor: label on top, box below (full node width). Enter = newline.
    private Control CodeWidget(NodeInstance node, ParamSpec p)
    {
        TextBox box = CompactBox(node.Params[p.Name]?.ToString() ?? "");
        box.AcceptsReturn = true;
        box.TextWrapping = TextWrapping.Wrap;
        box.MinHeight = 60;
        box.Height = double.NaN;
        box.MinWidth = 220;
        box.FontFamily = new FontFamily("Consolas, Menlo, monospace");
        box.TextChanged += (_, _) => node.Params[p.Name] = Coerce(box.Text ?? "", p.Type);
        AddEditHistory(box);

        var label = new TextBlock
        {
            Text = p.Name, FontSize = 11, Foreground = ThemeSubtext, Margin = new Thickness(0, 0, 0, 2),
        };
        ToolTip.SetTip(label, DocTip(p.Doc, p.Name));
        return new StackPanel { Children = { label, box } };
    }

    // a slim, flat, borderless input field (Blender-ish)
    private static TextBox CompactBox(string text) => new TextBox
    {
        Text = text,
        FontSize = 11,
        MinHeight = 0,
        MinWidth = 0,      // override Fluent's large default so the field yields to the label
        Height = 22,
        Padding = new Thickness(6, 1),
        Background = ThemeField,
        Foreground = ThemeText,
        BorderThickness = new Thickness(0),
        CornerRadius = new CornerRadius(3),
        VerticalContentAlignment = VerticalAlignment.Center,
    };

    private Control BoolWidget(NodeInstance node, ParamSpec p)
    {
        var cb = new CheckBox
        {
            Content = p.Name,
            IsChecked = node.Params[p.Name] as bool? ?? false,   // set before the handler -> no spurious snapshot
            FontSize = 11,
            MinHeight = 0,
            Padding = new Thickness(4, 0, 0, 0),
        };
        cb.IsCheckedChanged += (_, _) => { Snapshot(); node.Params[p.Name] = cb.IsChecked; };
        return cb;
    }

    // enum param -> a dropdown of its curated choices (#3)
    private Control ChoiceWidget(NodeInstance node, ParamSpec p)
    {
        var combo = new ComboBox
        {
            ItemsSource = p.Choices,
            SelectedItem = node.Params[p.Name]?.ToString(),   // set before the handler -> no spurious snapshot
            FontSize = 11,
            MinHeight = 0,
            Height = 24,
            Padding = new Thickness(6, 1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        combo.SelectionChanged += (_, _) => { Snapshot(); node.Params[p.Name] = combo.SelectedItem as string; };
        return combo;
    }

    // a param/port's blurb for a tooltip, falling back to its name when undocumented
    private static string DocTip(string doc, string fallback) => string.IsNullOrWhiteSpace(doc) ? fallback : doc;

    // --- kvlist widget: a dynamic key/value/type row editor (dict.build's `entries`) ---

    private static readonly string[] KvTypes = { "auto", "str", "int", "float", "bool", "json" };

    private Control BuildKvList(NodeInstance node, ParamSpec p, Action? refreshLayout = null)
    {
        var rowsPanel = new StackPanel { Spacing = 3 };
        var rows = new List<(TextBox Key, TextBox Val, ComboBox Type)>();

        void Commit()
        {
            var entries = new List<object?>();
            foreach ((TextBox k, TextBox v, ComboBox t) in rows)
            {
                string type = t.SelectedItem as string ?? "auto";
                entries.Add(new List<object?> { k.Text ?? "", CoerceKv(v.Text ?? "", type), type });
            }
            node.Params[p.Name] = entries;   // list of [key, typed value, type] -> sent as-is / saved
        }

        void AddRow(string key, string val, string type)
        {
            TextBox k = CompactBox(key); k.Width = 74;
            TextBox v = CompactBox(val);
            var ty = new ComboBox
            {
                ItemsSource = KvTypes,
                SelectedItem = KvTypes.Contains(type) ? type : "auto",
                FontSize = 11, MinHeight = 0, Height = 22, Padding = new Thickness(4, 0),
            };
            var del = new Button { Content = "✕", FontSize = 10, Height = 22, MinHeight = 0, Padding = new Thickness(5, 0) };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 3 };
            Grid.SetColumn(k, 0); Grid.SetColumn(v, 1); Grid.SetColumn(ty, 2); Grid.SetColumn(del, 3);
            row.Children.Add(k); row.Children.Add(v); row.Children.Add(ty); row.Children.Add(del);

            var entry = (k, v, ty);
            rows.Add(entry);
            k.TextChanged += (_, _) => Commit();
            v.TextChanged += (_, _) => Commit();
            ty.SelectionChanged += (_, _) => Commit();
            del.Click += (_, _) => { Snapshot(); rows.Remove(entry); rowsPanel.Children.Remove(row); Commit(); refreshLayout?.Invoke(); };
            rowsPanel.Children.Add(row);
        }

        // seed existing rows (e.g. from a loaded .nota file): entries = [[key, value, type], ...]
        if (node.Params.TryGetValue(p.Name, out object? existing) && existing is IEnumerable<object?> saved)
            foreach (object? r in saved)
                if (r is IReadOnlyList<object?> cells && cells.Count >= 1)
                {
                    string type = cells.Count >= 3 ? cells[2]?.ToString() ?? "auto" : InferKvType(cells.Count >= 2 ? cells[1] : null);
                    AddRow(cells[0]?.ToString() ?? "", ToKvText(cells.Count >= 2 ? cells[1] : null, type), type);
                }

        var add = new Button
        {
            Content = "+ add row", FontSize = 11, Padding = new Thickness(6, 2),
            Margin = new Thickness(0, 2, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
        };
        add.Click += (_, _) => { Snapshot(); AddRow("", "", "auto"); refreshLayout?.Invoke(); };

        var panel = new StackPanel { Spacing = 3, Margin = new Thickness(10, 4, 10, 4) };
        panel.Children.Add(new TextBlock { Text = p.Name, FontSize = 11, Foreground = ThemeSubtext });
        panel.Children.Add(rowsPanel);
        panel.Children.Add(add);
        return panel;
    }

    // one kvlist cell's text -> a typed value (matches the row's type dropdown)
    private static object? CoerceKv(string text, string type) => type switch
    {
        "str" => text,
        "int" => long.TryParse(text, out long l) ? l : (object?)null,
        "float" => TryNumber(text, out double d) ? d : (object?)null,
        "bool" => bool.TryParse(text, out bool b) ? b : (object?)null,
        "json" => TryJson(text),
        _ => ParseLoose(text),   // "auto"
    };

    private static object? TryJson(string s)
    {
        try { using var doc = JsonDocument.Parse(s); return JsonToValue(doc.RootElement); }
        catch { return s; }   // invalid JSON -> keep the raw text
    }

    // a loaded typed value -> the text to show in the cell
    private static string ToKvText(object? v, string type) => v is null ? ""
        : type == "json" ? JsonSerializer.Serialize(v)
        : v.ToString() ?? "";

    private static string InferKvType(object? v) => v switch
    {
        long or int => "int",
        double or float => "float",
        bool => "bool",
        string => "str",
        _ => "auto",
    };

    // text -> a value of the param's type (empty/invalid -> null)
    private static object? Coerce(string s, string type) => type switch
    {
        "int" => long.TryParse(s, out long l) ? l : (object?)null,
        "float" => TryNumber(s, out double d) ? d : (object?)null,
        "any" => ParseLoose(s),
        _ => s,   // str
    };

    // list value -> "a, b, c" (invariant culture, so 0.5 never becomes 0,5)
    private static string ListText(object? v) => v is List<object?> l
        ? string.Join(", ", l.Select(x => Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture)))
        : v?.ToString() ?? "";

    // "a, b, c" -> list of typed values; any bad item keeps the raw text so the backend reports it
    private static object? ParseList(string s, string type)
    {
        var items = new List<object?>();
        foreach (string t in s.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            object? v = type switch
            {
                "float" => double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : null,
                "int" => long.TryParse(t, out long l) ? l : null,
                "bool" => bool.TryParse(t, out bool b) ? b : null,
                _ => t,
            };
            if (v is null) return s;
            items.Add(v);
        }
        return items;
    }

    // "any"-typed text: try to read it as a number/bool, else keep the string
    // "0.5" and "0,5" are both a half, whatever the system locale (a plain TryParse reads "0.5" as 5 on comma locales)
    private static bool TryNumber(string s, out double d) => double.TryParse(
        s.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d);

    private static object? ParseLoose(string s)
    {
        if (long.TryParse(s, out long l)) return l;
        if (TryNumber(s, out double d)) return d;
        if (bool.TryParse(s, out bool b)) return b;
        return s;
    }

    // category -> title-bar color (foundation for the color-coding idea; palette coloring is TBD)
    private static IBrush CategoryBrush(string category) => category switch
    {
        "Source" => Brush("#2E7D32"),
        "Sink" => Brush("#6A1B9A"),
        "Transform" => Brush("#1565C0"),
        "Basics" => Brush("#1565C0"),      // simple.* nodes
        "Aggregate" => Brush("#EF6C00"),
        "Column" => Brush("#00838F"),
        "Literal" => Brush("#546E7A"),
        "Expression" => Brush("#5E35B1"),
        "Compare" => Brush("#AD1457"),
        "Logic" => Brush("#C62828"),
        "String" => Brush("#00695C"),
        "Date" => Brush("#4527A0"),
        "List" => Brush("#37474F"),
        "Dict" => Brush("#6D4C41"),
        "Plot" => Brush("#3949AB"),
        "Imported" => Brush("#00897B"),
        "User generated" => Brush("#7B1FA2"),
        "Stats" => Brush("#00796B"),
        "Pinned" => Brush("#C2185B"),
        "Recent" => Brush("#607D8B"),
        _ => Brush("#455A64"),
    };

    private static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex));

    // --- theme: brush instances stay fixed; SyncTheme() recolors them from the App resources on
    // theme change, so every control using them repaints. Keys live in App.axaml ThemeDictionaries. ---
    private static readonly SolidColorBrush ThemeNodeBg = new(Color.Parse("#2D2D30"));
    private static readonly SolidColorBrush ThemeField = new(Color.Parse("#3A3A3D"));
    private static readonly SolidColorBrush ThemeText = new(Color.Parse("#DCDCDC"));
    private static readonly SolidColorBrush ThemeSubtext = new(Color.Parse("#9AA0A6"));
    private static readonly SolidColorBrush ThemeBorder = new(Color.Parse("#3C3C40"));
    private static readonly SolidColorBrush ThemeGrid = new(Color.Parse("#2A2A2E"));
    private static readonly SolidColorBrush ThemeTableHeader = new(Color.Parse("#333338"));
    private static readonly SolidColorBrush ThemeTableZebra = new(Color.Parse("#2A2A2E"));
    private static readonly SolidColorBrush ThemeAccent = new(Color.Parse("#4C8DFF"));

    private static void SyncTheme()
    {
        Application? app = Application.Current;
        if (app is null) return;
        ThemeVariant v = app.ActualThemeVariant;
        void S(SolidColorBrush b, string key)
        {
            if (app.TryGetResource(key, v, out object? r) && r is SolidColorBrush s) b.Color = s.Color;
        }
        S(ThemeNodeBg, "NotaNodeBg"); S(ThemeField, "NotaField"); S(ThemeText, "NotaText");
        S(ThemeSubtext, "NotaSubtext"); S(ThemeBorder, "NotaBorder"); S(ThemeGrid, "NotaGrid");
        S(ThemeTableHeader, "NotaTableHeader"); S(ThemeTableZebra, "NotaTableZebra"); S(ThemeAccent, "NotaAccent");
    }

    // gestures are written "Cmd+..." (= Meta); off macOS that is the Windows key, so use Ctrl there
    private void UseCtrlGestures()
    {
        if (OperatingSystem.IsMacOS()) return;
        foreach (NativeMenuItem it in AllMenuItems(NativeMenu.GetMenu(this)))
            if (it.Gesture is { } g && g.KeyModifiers.HasFlag(KeyModifiers.Meta))
                it.Gesture = new KeyGesture(g.Key, (g.KeyModifiers & ~KeyModifiers.Meta) | KeyModifiers.Control);
    }

    private static IEnumerable<NativeMenuItem> AllMenuItems(NativeMenu? menu)
    {
        if (menu is null) yield break;
        foreach (var e in menu.Items)
            if (e is NativeMenuItem it)
            {
                yield return it;
                foreach (NativeMenuItem c in AllMenuItems(it.Menu)) yield return c;
            }
    }

    // Ports: SHAPE = the structure (frame diamond, series triangle, scalar square, figure 2x2 grid, array 3 bars,
    // expression upright bar, any circle); COLOR = the value type (DtypeFamilies border, grey when mixed/none/unknown);
    // filled = required input or any output, hollow = optional input or a param socket.
    private const double PortSize = 12, ParamSize = 10;

    // a structure's own color, for chips that name a structure (info panel, composite dialog): only tables and arrays
    private static IBrush TypeColor(string type) =>
        Brush(type switch { "frame" => FrameWire, "array" => ArrayWire, _ => AnyColor });

    private static IBrush FamilyBrush(string? dtype) =>
        DtypeFamily(dtype) is int f and >= 0 ? Brush(DtypeFamilies[f].Border) : Brush(AnyColor);

    // a structure's outline in an s x s box (0.75 inset: a 1.5 stroke stays inside)
    private static Geometry PortGeometry(string structure, double s)
    {
        var g = new StreamGeometry();
        using (StreamGeometryContext c = g.Open())
        {
            double a = 0.75, b = s - a, m = s / 2, w = b - a, gap = 1.5;
            void Poly(params Point[] pts)
            {
                c.BeginFigure(pts[0], true);
                foreach (Point p in pts.Skip(1)) c.LineTo(p);
                c.EndFigure(true);
            }
            void Rect(double x, double y, double rw, double rh) =>
                Poly(new Point(x, y), new Point(x + rw, y), new Point(x + rw, y + rh), new Point(x, y + rh));
            switch (structure)
            {
                case "frame": Poly(new Point(m, a), new Point(b, m), new Point(m, b), new Point(a, m)); break;
                case "series": Poly(new Point(m, a), new Point(b, b), new Point(a, b)); break;
                case "scalar": Rect(a, a, w, w); break;
                case "figure":
                    double q = (w - gap) / 2;
                    foreach (double y in new[] { a, a + q + gap })
                        foreach (double x in new[] { a, a + q + gap }) Rect(x, y, q, q);
                    break;
                case "array":
                    double h = (w - 2 * gap) / 3;
                    for (int i = 0; i < 3; i++) Rect(a, a + i * (h + gap), w, h);
                    break;
                case "expr": Rect(m - 2, a, 4, w); break;
                default:   // any: a circle
                    var r = new Size(w / 2, w / 2);
                    c.BeginFigure(new Point(a, m), true);
                    c.ArcTo(new Point(b, m), r, 0, false, SweepDirection.Clockwise);
                    c.ArcTo(new Point(a, m), r, 0, false, SweepDirection.Clockwise);
                    c.EndFigure(true);
                    break;
            }
        }
        return g;
    }

    // a port's value type: a scalar's annotation (1.11), else the last run's result for that port; null = unknown
    private string? OutDtype(PortRef src)
    {
        if (src.Port.Type is not ("scalar" or "series" or "array")) return null;   // frame mixes types; figure/expr/any have none
        if (src.Port.Dtype is not null) return src.Port.Dtype;
        if (!_results.TryGetValue(src.Node.Id, out JsonElement p) || p.ValueKind != JsonValueKind.Object
            || p.TryGetProperty("error", out _)) return null;
        JsonElement o = OutputOf(p, src.Port.Name);
        if (o.TryGetProperty("dtype", out JsonElement dt) && dt.ValueKind == JsonValueKind.String) return dt.GetString();
        if (o.TryGetProperty("schema", out JsonElement sch) && sch.ValueKind == JsonValueKind.Object)   // a series comes as a 1-column table
            foreach (JsonProperty col in sch.EnumerateObject()) return col.Value.GetString();
        return null;
    }

    // a wire: teal for a table, red for an array, else its source port's color
    private IBrush WireBrush(PortRef src) => src.Port.Type switch
    {
        "frame" => Brush(FrameWire),
        "array" => Brush(ArrayWire),
        _ => FamilyBrush(OutDtype(src)),
    };

    // what a dot shows now. An input copies the port wired into it: its color always, its shape too when the
    // input itself says nothing (any, or a param socket); unwired those are a hollow grey circle.
    private (string Shape, IBrush Color, bool Hollow) DotLook(Shape dot)
    {
        var pr = (PortRef)dot.Tag!;
        if (!pr.IsInput) return (pr.Port.Type, FamilyBrush(OutDtype(pr)), false);
        var src = _wires.FirstOrDefault(w => ReferenceEquals(w.To, dot))?.From.Tag as PortRef;
        string shape = pr.IsParam || pr.Port.Type == "any" ? src?.Port.Type ?? "any" : pr.Port.Type;
        return (shape, src is null ? Brush(AnyColor) : FamilyBrush(OutDtype(src)), pr.IsParam || pr.Port.Optional);
    }

    // (re)draw a dot at rest: shape + fill from DotLook; filled = thin dark edge, hollow = colored outline
    private void PaintDot(Shape dot)
    {
        var (shape, color, hollow) = DotLook(dot);
        var path = (Path)dot;
        path.Data = PortGeometry(shape, path.Width);
        path.Fill = hollow ? ThemeNodeBg : color;
        SetPortEdge(path, hollow ? color : Brush("#1E1E1E"), hollow ? 1.5 : 1);
    }

    // after a run, a load or a wiring change: every dot and wire takes its current look
    private void RepaintPorts()
    {
        foreach (Shape dot in NodeCanvas.GetVisualDescendants().OfType<Shape>().Where(s => s.Tag is PortRef).ToList())
            PaintDot(dot);
        foreach (Wire w in _wires)
            if (!_selWires.Contains(w)) w.Path.Stroke = WireColor(w);
    }

    // one port: a small dot + its name. Input = dot then name (left); output = name then dot (right).
    // The name label is added to `collapsibles` so a collapsed node can hide it while the dot stays.
    private Shape PortDot(NodeInstance node, Port port, bool isInput, bool isParam = false)
    {
        double s = isParam ? ParamSize : PortSize;
        var dot = new Path { Width = s, Height = s, Tag = new PortRef(node, port, isInput, isParam) };
        PaintDot(dot);
        dot.VerticalAlignment = VerticalAlignment.Center;
        // poke halfway past the box edge: input dot leftwards, output dot rightwards
        dot.Margin = isInput ? new Thickness(-s / 2, 0, 0, 0) : new Thickness(0, 0, -s / 2, 0);

        dot.PointerPressed += OnPortPressed;          // pressing a dot starts a wire, NOT a node drag
        dot.PointerMoved += OnPortMoved;              // while wiring: move the rubber-band
        dot.PointerReleased += OnPortReleased;        // release: try to complete the wire
        dot.PointerEntered += OnPortEnter;            // hover highlight
        dot.PointerExited += OnPortExit;
        ToolTip.SetTip(dot, DocTip(port.Doc, port.Name));   // hover a port dot -> its blurb (#4)
        return dot;
    }

    private Control PortRow(NodeInstance node, Port port, bool isInput, List<Control>? collapsibles = null)
    {
        Shape dot = PortDot(node, port, isInput);
        var name = new TextBlock
        {
            Text = PortLabel(port),
            Foreground = ThemeText,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };
        collapsibles?.Add(name);                            // hidden when the node collapses (#6)

        // display-only label: show the receiver ("self") by its type, keep other names as-is.
        // The real port name (Port.Name) is unchanged -- that's what connect() uses.
        static string PortLabel(Port p) => p.Name == "self" ? TypeLabel(p.Type) : p.Name;
        static string TypeLabel(string type) => type switch
        {
            "frame" => "DataFrame",
            "expr" => "Expr",
            "series" => "Series",
            "array" => "Array",
            _ => type,
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        if (isInput)
        {
            row.Children.Add(dot);
            row.Children.Add(name);
        }
        else
        {
            row.Children.Add(name);
            row.Children.Add(dot);
            row.HorizontalAlignment = HorizontalAlignment.Right;
        }
        return row;
    }

    private Window? _legendWindow;

    private void OnShowPortLegend(object? sender, EventArgs e)
    {
        if (_legendWindow is not null) { _legendWindow.Activate(); return; }

        TextBlock Note(string text) => new()
        {
            Text = text, FontSize = 12, Foreground = ThemeSubtext, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        };
        Grid Rows(string note, IEnumerable<(Control Sample, string Label)> rows, string? footer = null)
        {
            var g = new Grid { Margin = new Thickness(16), ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            void Add(Control c, int col, int span = 1)
            {
                if (col == 0) g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Grid.SetRow(c, g.RowDefinitions.Count - 1); Grid.SetColumn(c, col); Grid.SetColumnSpan(c, span);
                g.Children.Add(c);
            }
            Add(Note(note), 0, 2);
            foreach (var (sample, label) in rows)
            {
                Add(sample, 0);
                Add(new TextBlock { Text = label, FontSize = 13, Foreground = ThemeSubtext, VerticalAlignment = VerticalAlignment.Center }, 1);
            }
            if (footer is not null) { var f = Note(footer); f.Margin = new Thickness(0, 12, 0, 0); Add(f, 0, 2); }
            return g;
        }
        Control Swatch(string fill, string border, string name) => new Border
        {
            Background = Brush(fill), BorderBrush = Brush(border), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 3), Margin = new Thickness(0, 3, 12, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = name, FontSize = 12, Foreground = Brushes.Black },
        };
        Control Line(string color) => new Border
        {
            Width = 60, Height = 3, CornerRadius = new CornerRadius(2), Background = Brush(color),
            Margin = new Thickness(0, 10, 12, 10), VerticalAlignment = VerticalAlignment.Center,
        };

        var shapes = new (string Type, string Label)[]
        {
            ("frame", "Frame (DataFrame / LazyFrame)"), ("series", "Series"), ("scalar", "Scalar"),
            ("figure", "Figure"), ("array", "Array"), ("expr", "Expression"), ("any", "Any / Unknown"),
        };
        Grid grid = Rows("The shape is the structure; the color is the value type. A hollow shape is optional.",
            shapes.Select(t => ((Control)new Path
            {
                Width = 16, Height = 16, Data = PortGeometry(t.Type, 16), Fill = ThemeText,
                Margin = new Thickness(4, 4, 20, 4), VerticalAlignment = VerticalAlignment.Center,
            }, t.Label)),
            "A series, scalar or array port takes the color of its values once they are known (an array of decimals " +
            "is green). Tables, figures and expressions stay grey. An any-type input or a param socket is a hollow grey " +
            "circle until something is wired in; then it copies that port.");

        Grid dtGrid = Rows("Column chips, ports and wires take the color of their data type.",
            DtypeFamilies.Select(f => (Swatch(f.Fill, f.Border, f.Family), f.Dtypes))
                .Append((Swatch(AnyFill, AnyColor, "Any"), "Any / unknown / mixed"))
                .Append((Line(FrameWire), "Table wire"))
                .Append((Line(ArrayWire), "Array wire")),
            "Other wires take the color of their source port.");

        _legendWindow = new Window
        {
            Title = "Legend", Width = 460, SizeToContent = SizeToContent.Height,
            Content = new TabControl
            {
                Items =
                {
                    new TabItem { Header = "Port types", Content = grid },
                    new TabItem { Header = "Data types", Content = dtGrid },
                },
            },
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        _legendWindow.Closed += (_, _) => _legendWindow = null;
        _legendWindow.Show(this);
    }

}
