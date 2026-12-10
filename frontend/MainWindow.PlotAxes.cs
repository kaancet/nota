using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Nota;

public partial class MainWindow
{
    // --- plot window: axes panel (limits, scale, ticks, invert, label, grid), view only ---
    // Edits the live bokeh figure in the page: nothing goes back to the node, a reload resets it, Save… keeps it.
    private sealed partial class PlotWindow
    {
        private const double AxesWidth = 250;
        private readonly Dictionary<string, AxisRow> _axes = new();
        private Control _axesPanel = null!;
        private StackPanel _axesBody = null!;
        private TextBlock _axesNote = null!;
        private bool _filling;   // true while code fills the fields -> their change events send nothing
        private int _shift;      // px the window moved left when the panel opened (less at the screen edge)

        // The page side. Keeps each axis's original range/scale/ticker/formatter/grid tickers, and every set()
        // starts from them, so "empty" = auto = the original object and a reset is just a set() with defaults.
        // Messages to C#: "axes:{...}" once ready, "axes-range:{...}" on zoom/pan, "axes-error:<text>".
        private const string AxesScript = """
            (async () => {
              const sleep = ms => new Promise(r => setTimeout(r, ms));
              const roots = () => Bokeh.index.roots || Object.values(Bokeh.index);
              for (let i = 0; i < 100 && !(window.Bokeh && Bokeh.index && roots().length); i++) await sleep(50);
              const send = s => invokeCSharpAction(s);
              const make = (n, o) => new (Bokeh.Models.get(n))(o || {});
              const m = roots()[0].model, ax = {};
              if (m.type === "Figure") for (const [k, dim] of [["x", 0], ["y", 1]]) {
                const axis = (dim ? m.left.concat(m.right) : m.below.concat(m.above)).find(a => a.ticker !== undefined);
                if (!axis) continue;
                const rk = k + "_range", sk = k + "_scale", range = m[rk], scale = m[sk];
                const grids = m.center.filter(g => g.type === "Grid" && g.dimension === dim);
                ax[k] = {axis, rk, sk, grids,
                  o: {range, scale, flipped: range.flipped, ticker: axis.ticker, formatter: axis.formatter,
                      gridTickers: grids.map(g => g.ticker), gridVis: grids.map(g => g.visible)},
                  scale: scale.type === "LogScale" ? "log" : scale.type === "LinearScale" ? "linear" : "other",
                  kind: range.type === "FactorRange" ? "category" : axis.type === "DatetimeAxis" ? "datetime" : "number",
                  label: typeof axis.axis_label === "string" ? axis.axis_label : ""};
              }
              if (!Object.keys(ax).length) { send("axes:" + JSON.stringify({ok: false})); return; }

              const timers = {}, seen = new WeakSet();
              const push = k => { clearTimeout(timers[k]); timers[k] = setTimeout(() => {
                const r = m[ax[k].rk];
                if (r.start != null) send("axes-range:" + JSON.stringify({axis: k, start: Math.min(r.start, r.end), end: Math.max(r.start, r.end)}));
              }, 150); };
              const watch = k => { const r = m[ax[k].rk]; if (!seen.has(r)) { seen.add(r); r.change.connect(() => push(k)); } push(k); };

              const set = (k, st) => {
                const a = ax[k]; if (!a) return;
                if (a.kind === "number") {
                  const r = a.o.range, log = st.scale === "log", swap = a.scale !== "other" && st.scale !== a.scale;
                  const s = st.min ?? Math.min(r.start, r.end), e = st.max ?? Math.max(r.start, r.end);
                  if (!(s < e)) return send("axes-error:" + k + ": min must be below max");
                  if (log && !(s > 0)) return send("axes-error:" + k + ": log scale needs min > 0");
                  if (st.min == null && st.max == null) {
                    if (r.type === "DataRange1d") { r.flipped = st.invert ? !a.o.flipped : a.o.flipped; m[a.rk] = r; }
                    else m[a.rk] = st.invert ? make("Range1d", {start: r.end, end: r.start}) : r;
                  } else m[a.rk] = make("Range1d", st.invert ? {start: e, end: s} : {start: s, end: e});
                  m[a.sk] = swap ? make(log ? "LogScale" : "LinearScale") : a.o.scale;
                  const T = log ? "LogTicker" : "BasicTicker";
                  const ticker = Array.isArray(st.ticks) ? make("FixedTicker", {ticks: st.ticks})
                    : st.ticks ? make(T, {desired_num_ticks: st.ticks}) : swap ? make(T) : a.o.ticker;
                  a.axis.setv({ticker, formatter: swap ? make(log ? "LogTickFormatter" : "BasicTickFormatter") : a.o.formatter});
                  a.grids.forEach((g, i) => { if (a.o.gridTickers[i]) g.ticker = ticker === a.o.ticker ? a.o.gridTickers[i] : ticker; });
                }
                a.axis.axis_label = st.label;
                a.grids.forEach(g => g.visible = st.grid);
                watch(k);
              };

              window.__axes = {set};
              const info = k => ax[k] && {kind: ax[k].kind, scale: ax[k].scale, label: ax[k].label, grid: ax[k].o.gridVis.some(v => v)};
              send("axes:" + JSON.stringify({ok: true, x: info("x"), y: info("y")}));
              for (const k in ax) watch(k);
            })(); "started";
            """;

        private Control BuildAxesPanel()
        {
            _axesNote = new TextBlock
            {
                Text = "Only a single plot can be edited here (not a joint plot or other grid).",
                TextWrapping = TextWrapping.Wrap, IsVisible = false,
            };
            _axesBody = new StackPanel { Spacing = 10 };
            foreach (string k in new[] { "x", "y" })
            {
                var a = new AxisRow(k, this);
                _axes[k] = a;
                _axesBody.Children.Add(a.View);
            }
            return new Border
            {
                Width = AxesWidth, IsVisible = false, Padding = new Thickness(8),
                BorderThickness = new Thickness(0, 0, 1, 0), BorderBrush = Brushes.LightGray,
                Child = new ScrollViewer { Content = new StackPanel { Children = { _axesNote, _axesBody } } },
            };
        }

        // the window grows/shrinks on its left side, so the figure keeps its size and place
        private void ShowAxes(bool open)
        {
            if (open == _axesPanel.IsVisible) return;
            if (open)
            {
                int want = (int)Math.Round(AxesWidth * DesktopScaling);
                int left = Screens.ScreenFromWindow(this)?.WorkingArea.X ?? int.MinValue;
                _shift = Math.Clamp(Position.X - left, 0, want);   // at the screen edge it grows to the right instead
                Position = new PixelPoint(Position.X - _shift, Position.Y);
                Width = ClientSize.Width + AxesWidth;
            }
            else
            {
                Width = ClientSize.Width - AxesWidth;
                Position = new PixelPoint(Position.X + _shift, Position.Y);
            }
            _axesPanel.IsVisible = open;
        }

        private void OnAxesMessage(string type, string body)
        {
            if (type == "axes-error") { _status.Text = body; return; }
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement r = doc.RootElement;
            if (type == "axes-range")
            {
                if (_axes.TryGetValue(r.GetProperty("axis").GetString() ?? "", out AxisRow? a)
                    && r.GetProperty("start").ValueKind == JsonValueKind.Number && r.GetProperty("end").ValueKind == JsonValueKind.Number)
                    a.ShowRange(r.GetProperty("start").GetDouble(), r.GetProperty("end").GetDouble());
                return;
            }
            if (type != "axes") return;
            bool ok = r.GetProperty("ok").GetBoolean();   // a new page: every field back to the figure's own values
            _axesBody.IsVisible = ok;
            _axesNote.IsVisible = !ok;
            if (!ok) return;
            foreach (var (k, a) in _axes)
                a.Init(r.TryGetProperty(k, out JsonElement e) && e.ValueKind == JsonValueKind.Object ? e : null);
        }

        private async void SendAxis(string k)
        {
            object? st = _axes[k].Read();
            if (st is null) return;   // a field is invalid (red) or half typed: the figure keeps its last good state
            _status.Text = "";
            try { await _web.InvokeScript($"window.__axes && __axes.set(\"{k}\", {JsonSerializer.Serialize(st)}); \"ok\""); }
            catch { /* page reloading: the new page resets the panel anyway */ }
        }

        // one axis section: header with its own reset, then min / max / scale / ticks / label / invert + grid
        private sealed class AxisRow
        {
            private readonly string _k;
            private readonly PlotWindow _w;
            private readonly TextBox _min = Box("auto"), _max = Box("auto"), _label = Box("");
            private readonly TextBox _ticks = Box("number of ticks or ticks separated w/ commas");
            private readonly ComboBox _scale = new() { ItemsSource = new[] { "linear", "log" }, HorizontalAlignment = HorizontalAlignment.Stretch };
            private readonly CheckBox _invert = new() { Content = "invert" }, _grid = new() { Content = "grid" };
            private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
            private string _origScale = "linear", _origLabel = "";
            private bool _origGrid = true;

            public Control View { get; }

            public AxisRow(string k, PlotWindow w)
            {
                _k = k; _w = w;
                _ticks.TextWrapping = TextWrapping.Wrap;   // the long hint wraps instead of being cut off
                ToolTip.SetTip(_min, "empty = automatic");
                ToolTip.SetTip(_max, "empty = automatic");
                ToolTip.SetTip(_ticks, "5 = about five ticks; 0, 0.5, 1 = ticks at exactly these values; empty = automatic");

                var reset = new Button { Content = "↺", Padding = new Thickness(6, 0), FontSize = 13 };
                ToolTip.SetTip(reset, $"Reset the {k} axis");
                reset.Click += (_, _) => Reset(send: true);
                var head = new DockPanel();
                DockPanel.SetDock(reset, Dock.Right);
                head.Children.Add(reset);
                head.Children.Add(new TextBlock { Text = $"{k.ToUpperInvariant()} axis", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });

                View = new StackPanel
                {
                    Spacing = 3,
                    Children =
                    {
                        head, Row("min", _min), Row("max", _max), Row("scale", _scale), Row("ticks", _ticks), Row("label", _label),
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(44, 0, 0, 0), Children = { _invert, _grid } },
                    },
                };

                foreach (TextBox t in new[] { _min, _max, _ticks, _label }) t.TextChanged += (_, _) => Changed(typed: true);
                _scale.SelectionChanged += (_, _) => Changed(typed: false);
                _invert.IsCheckedChanged += (_, _) => Changed(typed: false);
                _grid.IsCheckedChanged += (_, _) => Changed(typed: false);
                _debounce.Tick += (_, _) => { _debounce.Stop(); _w.SendAxis(_k); };
            }

            private static TextBox Box(string hint) => new() { PlaceholderText = hint, FontSize = 12, MinHeight = 24, Padding = new Thickness(4, 2) };

            private static Control Row(string name, Control field)
            {
                var g = new Grid { ColumnDefinitions = new ColumnDefinitions("44,*") };
                var label = new TextBlock { Text = name, FontSize = 11, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(field, 1);
                g.Children.Add(label);
                g.Children.Add(field);
                return g;
            }

            // typing waits for a 300 ms pause; a click (dropdown, checkbox) applies at once
            private void Changed(bool typed)
            {
                if (_w._filling) return;
                _debounce.Stop();
                if (typed) _debounce.Start();
                else _w.SendAxis(_k);
            }

            // a new page: remember the figure's own values and show them
            public void Init(JsonElement? e)
            {
                View.IsVisible = e is not null;
                if (e is not JsonElement j) return;
                bool number = j.GetProperty("kind").GetString() == "number";
                _origScale = j.GetProperty("scale").GetString() ?? "linear";
                _origLabel = j.GetProperty("label").GetString() ?? "";
                _origGrid = j.GetProperty("grid").GetBoolean();
                foreach (Control c in new Control[] { _min, _max, _ticks, _invert }) c.IsEnabled = number;   // category/date axes: label + grid only
                _scale.IsEnabled = number && _origScale != "other";   // ponytail: a preset's bilog scale can't be rebuilt in the page
                Reset(send: false);
            }

            public void Reset(bool send)
            {
                _debounce.Stop();
                bool was = _w._filling;
                _w._filling = true;
                _min.Text = _max.Text = _ticks.Text = "";
                _label.Text = _origLabel;
                _scale.SelectedItem = _origScale == "log" ? "log" : "linear";
                _invert.IsChecked = false;
                _grid.IsChecked = _origGrid;
                foreach (TextBox t in new[] { _min, _max, _ticks }) t.ClearValue(TextBox.BorderBrushProperty);
                _w._filling = was;
                if (send) _w.SendAxis(_k);
            }

            // live range (zoom/pan included) as the grey hint of the empty min/max boxes
            public void ShowRange(double start, double end)
            {
                _min.PlaceholderText = "auto · " + start.ToString("G4", CultureInfo.InvariantCulture);
                _max.PlaceholderText = "auto · " + end.ToString("G4", CultureInfo.InvariantCulture);
            }

            // the fields as the page's set() wants them, or null when something is invalid or half typed
            public object? Read()
            {
                bool ok = true;
                double? min = Num(_min), max = Num(_max);

                object? ticks = null;
                string ts = (_ticks.Text ?? "").Trim();
                bool ticksOk = true;
                if (ts.Length > 0)
                {
                    if (int.TryParse(ts, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0) ticks = n;
                    else
                    {
                        var list = new List<double>();
                        foreach (string p in ts.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (TryNum(p, out double d)) list.Add(d);
                            else { ticksOk = false; break; }
                        }
                        ticks = list;
                    }
                }
                Mark(_ticks, ticksOk);
                ok &= ticksOk;

                return ok
                    ? new
                    {
                        min, max,
                        scale = _scale.IsEnabled ? (string?)_scale.SelectedItem ?? "linear" : _origScale,
                        ticks,
                        invert = _invert.IsChecked == true,
                        label = _label.Text ?? "",
                        grid = _grid.IsChecked == true,
                    }
                    : null;

                double? Num(TextBox t)
                {
                    string s = (t.Text ?? "").Trim();
                    if (s.Length == 0) { Mark(t, true); return null; }
                    if (TryNum(s, out double d)) { Mark(t, true); return d; }
                    Mark(t, s is "-" or "." or "-." || s.EndsWith('e') || s.EndsWith("e-"));   // half typed: not red, just not applied
                    ok = false;
                    return null;
                }
            }

            // dot decimals in every locale: the comma separates ticks
            private static bool TryNum(string s, out double d) =>
                double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && double.IsFinite(d);

            private static void Mark(TextBox t, bool good)
            {
                if (good) t.ClearValue(TextBox.BorderBrushProperty);
                else t.BorderBrush = Brushes.Red;
            }
        }
    }
}
