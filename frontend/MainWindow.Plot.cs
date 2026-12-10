using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;   // ToggleButton
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SkiaSharp;
using Svg.Skia;
using File = System.IO.File;
using Path = System.IO.Path;

namespace Nota;

public partial class MainWindow : Window
{
    // --- plot window: bokeh in a native web view, Save… as PNG / SVG / PDF ---

    private readonly Dictionary<string, PlotWindow> _plotWindows = new();

    // one window per node: a second click reloads the same window with the latest run (or the browser, per Settings)
    private void ShowPlot(string id, string kind, string html)
    {
        if (_settings.plot_window == "browser") { OpenHtml(html); return; }   // Settings > Plotting
        if (_plotWindows.TryGetValue(id, out PlotWindow? open)) { open.Load(html); open.Activate(); return; }
        PlotWindow w;
        try { w = new PlotWindow($"{kind} · {id}", id, html, (text, ok) => SetStatus(text, ok ? StatusKind.Success : StatusKind.Error)); }
        catch { OpenHtml(html); return; }   // no web view on this machine -> browser, as before
        w.Failed += last => { w.Close(); OpenHtml(last); };
        w.Closed += (_, _) => _plotWindows.Remove(id);
        _plotWindows[id] = w;
        w.Show(this);
    }

    private sealed partial class PlotWindow : Window
    {
        private readonly NativeWebView _web = new();
        private readonly TextBlock _status = new() { Margin = new Thickness(8, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly Dictionary<string, TaskCompletionSource<string>> _pending = new();
        private readonly Action<string, bool> _report;
        private readonly string _name;
        private string _html = "";
        private string? _file;
        private bool _ready;

        public event Action<string>? Failed;   // web view never came up -> caller falls back to the browser

        public PlotWindow(string title, string name, string html, Action<string, bool> report)
        {
            Title = title; Width = 500; Height = 500;
            _name = name; _report = report;
            var save = new Button { Content = "Save Plot", Margin = new Thickness(6) };
            save.Click += async (_, _) => await Save();
            var gear = new ToggleButton { Content = "⚙", Margin = new Thickness(6, 6, 0, 6) };   // axes panel (MainWindow.PlotAxes.cs)
            ToolTip.SetTip(gear, "Axes: limits, scale, ticks, label, grid");
            gear.Click += (_, _) => ShowAxes(gear.IsChecked == true);
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Children = { gear, save, _status } };
            DockPanel.SetDock(bar, Dock.Bottom);
            _axesPanel = BuildAxesPanel();
            DockPanel.SetDock(_axesPanel, Dock.Left);
            Content = new DockPanel { Children = { bar, _axesPanel, _web } };

            _web.AdapterCreated += (_, _) => _ready = true;
            _web.WebMessageReceived += (_, e) =>   // "<type>:<payload>": export results (base64) and axes messages (json/text)
            {
                string body = e.Body ?? "";
                int i = body.IndexOf(':');
                if (i <= 0) return;
                string type = body[..i], rest = body[(i + 1)..];
                if (type.StartsWith("axes", StringComparison.Ordinal)) Dispatcher.UIThread.Post(() => OnAxesMessage(type, rest));
                else if (_pending.TryGetValue(type, out var t)) t.TrySetResult(rest);
            };
            Opened += (_, _) =>
            {
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                timer.Tick += (_, _) => { timer.Stop(); if (!_ready) Failed?.Invoke(_html); };
                timer.Start();
            };
            _web.NavigationCompleted += async (_, _) =>
            {
                try { await _web.InvokeScript(FitScript); } catch { /* page not ready: the figure stays at its preset size */ }
                try { await _web.InvokeScript(AxesScript); } catch { /* no axes panel for this page */ }
            };
            Closed += (_, _) => Cleanup();
            Load(html);
        }

        // Shrink/grow the figure to the window now and on every resize. Presets set the real size, so exports
        // put it back first (see Export). Bokeh's own scale_both ignores the window height, hence the maths here.
        private const string FitScript = """
            (async () => {
              const sleep = ms => new Promise(r => setTimeout(r, ms));
              const roots = () => Bokeh.index.roots || Object.values(Bokeh.index);
              for (let i = 0; i < 100 && !(window.Bokeh && Bokeh.index && roots().length); i++) await sleep(50);
              const v = roots()[0], m = v.model, W = m.width, H = m.height;
              const fit = () => {
                const k = Math.min((innerWidth - 4) / W, (innerHeight - 4) / H);
                m.setv({sizing_mode: "fixed", width: Math.floor(W * k), height: Math.floor(H * k)});
              };
              // centre the figure; the page behind it is white like the figure, not the window's black
              document.documentElement.style.background = "#fff";
              Object.assign(document.body.style, {margin: "0", minHeight: "100vh", display: "flex", justifyContent: "center", alignItems: "center"});
              if (!W || !H) return;   // ponytail: a grid (joint plot) has no size of its own -> shown at preset size, not fitted
              window.__nota = {v, m, W, H, fit, sleep};
              window.addEventListener("resize", fit);
              fit();
            })(); "started";
            """;

        // the HTML goes through a temp file: inline BokehJS is >1 MB, too big to hand over as a string everywhere
        public void Load(string html)
        {
            _html = html;
            Cleanup();
            _file = Path.Combine(Path.GetTempPath(), $"nota_plot_{Guid.NewGuid():N}.html");
            File.WriteAllText(_file, html);
            _web.Source = new Uri(_file);
            _status.Text = "";
        }

        private void Cleanup()
        {
            try { if (_file is not null) File.Delete(_file); } catch { /* temp dir, ignore */ }
            _file = null;
        }

        private async Task<byte[]> Export(string type)
        {
            var tcs = _pending[type] = new TaskCompletionSource<string>();
            // trailing string: WebKit rejects a script whose value is a Promise
            await _web.InvokeScript($$"""
                (async () => {
                  const v = Bokeh.index.roots ? Bokeh.index.roots[0] : Object.values(Bokeh.index)[0];
                  const n = window.__nota;
                  if (n) {   // export at the preset size, not the window-fitted size
                    n.m.setv({width: n.W, height: n.H});
                    for (let i = 0; i < 40 && Math.round(v.el.getBoundingClientRect().width) !== n.W; i++) await n.sleep(50);
                    await n.sleep(100);
                  }
                  const b = await v.export("{{type}}").to_blob();
                  if (n) n.fit();
                  const r = new FileReader();
                  r.onload = () => invokeCSharpAction("{{type}}:" + r.result.split(",")[1]);
                  r.readAsDataURL(b);
                })(); "started";
                """);
            return Convert.FromBase64String(await tcs.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        }

        // SVG -> PDF through Skia: stays vector, text stays text. px -> pt = 0.75
        private static byte[] SvgToPdf(string svg)
        {
            using var s = new SKSvg();
            s.FromSvg(svg);
            SKRect r = s.Picture!.CullRect;
            using var ms = new System.IO.MemoryStream();
            using (var doc = SKDocument.CreatePdf(ms))
            {
                using SKCanvas c = doc.BeginPage(r.Width * 0.75f, r.Height * 0.75f);
                c.Scale(0.75f);
                c.DrawPicture(s.Picture);
                doc.EndPage();
                doc.Close();
            }
            return ms.ToArray();
        }

        // the extension picks the format; anything else gets .png
        public async Task SaveTo(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".png" or ".svg" or ".pdf")) { path += ".png"; ext = ".png"; }
            byte[] bytes = ext switch
            {
                ".svg" => await Export("svg"),
                ".pdf" => SvgToPdf(System.Text.Encoding.UTF8.GetString(await Export("svg"))),
                _ => await Export("png"),
            };
            File.WriteAllBytes(path, bytes);
            _status.Text = $"saved → {Path.GetFileName(path)}";
            _report($"saved → {Path.GetFileName(path)}", true);
        }

        private async Task Save()
        {
            try
            {
                IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Save figure",
                    DefaultExtension = "png",
                    SuggestedFileName = _name,
                    FileTypeChoices = new[]
                    {
                        new FilePickerFileType("PNG") { Patterns = new[] { "*.png" } },
                        new FilePickerFileType("SVG") { Patterns = new[] { "*.svg" } },
                        new FilePickerFileType("PDF") { Patterns = new[] { "*.pdf" } },
                    },
                });
                if (file is null) return;   // cancelled
                await SaveTo(file.Path.LocalPath);
            }
            catch (Exception ex)
            {
                _status.Text = "save failed";
                _report($"save error: {ex.Message}", false);
            }
        }
    }
}
