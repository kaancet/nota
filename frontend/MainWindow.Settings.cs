using System;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;   // ToggleButton
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;     // LaunchDirectoryInfoAsync
using Avalonia.Styling;               // ThemeVariant

namespace Nota;

// Settings window (nota > Settings… on macOS, Edit > Settings… elsewhere) + ~/.nota/settings.json.
// Planned settings per tab: _misc/SETTINGS.md.
public partial class MainWindow
{
    // theme: "light" | "dark" | "system". apa_*: read by the backend (nota/nodes/apa.py, decimals()).
    // Defaults on every field after theme: an older settings.json without the key still loads.
    // plot_row_limit: nota/nodes/plots.py, row_limit(). plot_window: "app" | "browser" (ShowPlot).
    // copy_*, decimal_sep ("." | "," | "system"), excel_numbers ("styled" | "plain"): Copy / Save… (Export.cs).
    // replace_then_run: ReplaceSource (DataFile.cs). data_cache, data_cache_mb: nota/nodes/sources.py, _cached().
    // preview_rows: nota/core/preview.py, preview_rows() (tables and arrays in the output panel).
    private sealed record NotaSettings(string theme, int apa_decimals = 2, int apa_p_decimals = 3,
                                       int plot_row_limit = 10_000, string plot_window = "app",
                                       bool copy_all_or_nothing = true, int copy_row_limit = 100_000,
                                       string decimal_sep = ".", string excel_numbers = "styled",
                                       bool replace_then_run = false,
                                       bool data_cache = true, int data_cache_mb = 6144, int preview_rows = 50);

    // the decimal separator Copy and Save… as CSV use
    private string DecimalSep => _settings.decimal_sep == "system"
        ? CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator
        : _settings.decimal_sep;

    private NotaSettings _settings = new("system");
    private Window? _settingsWindow;

    private static string SettingsPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nota", "settings.json");

    private void LoadSettings()
    {
        try
        {
            if (System.IO.File.Exists(SettingsPath))
                _settings = JsonSerializer.Deserialize<NotaSettings>(System.IO.File.ReadAllText(SettingsPath)) ?? _settings;
        }
        catch { /* corrupt/missing settings -> defaults */ }
        ApplyTheme(_settings.theme);
    }

    private void SaveSettings()
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsPath)!);
            System.IO.File.WriteAllText(SettingsPath, JsonSerializer.Serialize(_settings));
        }
        catch { /* best-effort persistence */ }
    }

    private static void ApplyTheme(string theme)
    {
        if (Application.Current is null) return;
        Application.Current.RequestedThemeVariant = theme switch   // -> ActualThemeVariantChanged -> SyncTheme
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }

    // macOS shows nota > Settings… (App.axaml); hide the Edit copy there so it is not listed twice
    private void HideSettingsItemOnMac()
    {
        if (!OperatingSystem.IsMacOS()) return;
        foreach (NativeMenuItem it in AllMenuItems(NativeMenu.GetMenu(this)))
            if (it.Header == "Settings…") it.IsVisible = false;
    }

    private void OnSettings(object? sender, EventArgs e) => OpenSettings();

    public void OpenSettings()
    {
        if (_settingsWindow is not null) { _settingsWindow.Activate(); return; }

        // left: page list; right: the selected page (Claude Desktop style)
        (string Name, Func<Control[]> Build)[] pages =
        {
            ("General", () => new[] { Section("Appearance", Row("Theme", ThemeToggle())), Section("Output panel", OutputRows()),
                                      Section("Data cache", DataCacheRows()),
                                      Section("AI integration", NotYet()) }),
            ("Input/Output", () => new[] { Section("Copy / export", CopyExportRows()), Section("Workflow", WorkflowRows()) }),
            ("Statistics", () => new[] { Section("APA results", ApaRows()) }),
            ("Plotting", () => new[] { Section("Plots", PlotRows()) }),
        };
        var page = new ContentControl();
        var nav = new ListBox { Background = Brushes.Transparent, Margin = new Thickness(8, 12) };
        foreach (var p in pages) nav.Items.Add(new ListBoxItem { Content = p.Name, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6) });
        nav.SelectionChanged += (_, _) =>
        {
            var (name, build) = pages[Math.Max(nav.SelectedIndex, 0)];
            var panel = new StackPanel { Margin = new Thickness(28, 20), Spacing = 22 };
            panel.Children.Add(new TextBlock { Text = name, FontSize = 20, FontWeight = FontWeight.SemiBold });
            panel.Children.AddRange(build());
            page.Content = new ScrollViewer { Content = panel };
        };
        nav.SelectedIndex = 0;

        var side = new Border
        {
            Width = 180, Child = nav,
            BorderBrush = ThemeBorder, BorderThickness = new Thickness(0, 0, 1, 0),
            [!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("NotaSurface"),
        };
        DockPanel.SetDock(side, Dock.Left);

        _settingsWindow = new Window
        {
            Title = "Settings", Width = 720, Height = 480, MinWidth = 520, MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new DockPanel { Children = { side, page } },
        };
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show(this);
    }

    // titled group of rows, separated from the next by a hairline
    private static Control Section(string title, params Control[] body)
    {
        var panel = new StackPanel { Spacing = 14 };
        panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.Bold });
        panel.Children.AddRange(body);
        panel.Children.Add(new Border { Height = 1, Background = ThemeBorder, Margin = new Thickness(0, 2, 0, 0) });
        return panel;
    }

    // label left, control right
    private static Control Row(string label, Control control)
    {
        var dock = new DockPanel();
        DockPanel.SetDock(control, Dock.Right);
        dock.Children.Add(control);
        dock.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        return dock;
    }

    // title + small description + example (left), control (right)
    private static Control SettingRow(string title, string description, TextBlock? example, Control control)
    {
        control.VerticalAlignment = VerticalAlignment.Center;
        control.Margin = new Thickness(16, 0, 0, 0);
        DockPanel.SetDock(control, Dock.Right);
        var left = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = title },
                new TextBlock { Text = description, FontSize = 12, Foreground = ThemeSubtext, TextWrapping = TextWrapping.Wrap },
            },
        };
        if (example is not null)
        {
            example.FontFamily = new FontFamily("Consolas, Menlo, monospace");
            example.FontSize = 12;
            example.Foreground = ThemeSubtext;
            example.TextWrapping = TextWrapping.Wrap;
            left.Children.Add(example);
        }
        return new DockPanel { Children = { control, left } };
    }

    private static NumericUpDown IntInput(int value, int min, int max, Action<int> changed, int step = 1, double width = 110)
    {
        var n = new NumericUpDown { Value = value, Minimum = min, Maximum = max, Increment = step, FormatString = "0", Width = width };
        n.ValueChanged += (_, e) => { if (e.NewValue is decimal v) changed((int)v); };
        return n;
    }

    // same rules as nota/nodes/apa.py: `_num` (bounded drops the leading zero) and `_p`
    private static string ApaNum(double v, int digits, bool bounded = false)
    {
        string s = v.ToString("F" + digits, CultureInfo.InvariantCulture);
        return bounded ? System.Text.RegularExpressions.Regex.Replace(s, @"^(-?)0\.", "$1.") : s;
    }

    private static string ApaP(double p, int k)
    {
        double lo = Math.Pow(10, -k);
        return p < lo ? $"p < {ApaNum(lo, k, true)}" : $"p = {ApaNum(p, k, true)}";
    }

    private Control[] ApaRows()
    {
        var statEx = new TextBlock();
        var pEx = new TextBlock();
        void Refresh()
        {
            int d = _settings.apa_decimals, k = _settings.apa_p_decimals;
            statEx.Text = $"t({ApaNum(25.4432, d)}) = {ApaNum(-2.39417, d)}, d = {ApaNum(0.81912, d)}, " +
                          $"ηp² = {ApaNum(0.00712, Math.Min(d + 1, 5), true)}";
            pEx.Text = $"{ApaP(0.024345, k)} · {ApaP(0.0000301, k)}";
        }
        Refresh();
        return new[]
        {
            SettingRow("Decimals", "Statistics, degrees of freedom and effect sizes. η² gets one more; CI bounds stay at 2 at most.",
                statEx, IntInput(_settings.apa_decimals, 1, 5, v => { _settings = _settings with { apa_decimals = v }; SaveSettings(); Refresh(); })),
            SettingRow("p-value decimals", "Below the smallest shown value, p is reported as a bound.",
                pEx, IntInput(_settings.apa_p_decimals, 2, 5, v => { _settings = _settings with { apa_p_decimals = v }; SaveSettings(); Refresh(); })),
        };
    }

    private static Control NotYet() =>
        new TextBlock { Text = "Not available yet.", Foreground = ThemeSubtext, FontSize = 12 };

    // segmented Light | Dark | System (Avalonia has no segmented control: ToggleButtons in a pill;
    // Fluent's :checked style paints the selected one with the accent color)
    private Control ThemeToggle() => Segmented(new[] { ("Light", "light"), ("Dark", "dark"), ("System", "system") },
        _settings.theme, v => { _settings = _settings with { theme = v }; ApplyTheme(v); SaveSettings(); });

    // segmented control (Avalonia has none: ToggleButtons in a pill; Fluent's :checked style
    // paints the selected one with the accent color). Exactly one is on.
    private static Control Segmented((string Label, string Value)[] options, string current, Action<string> changed)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach ((string label, string value) in options)
        {
            var b = new ToggleButton
            {
                Content = label, Tag = value, MinWidth = 72, HorizontalContentAlignment = HorizontalAlignment.Center,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 4), IsChecked = current == value,
            };
            b.Click += (_, _) =>
            {
                foreach (Control c in row.Children) ((ToggleButton)c).IsChecked = (string?)c.Tag == value;
                changed(value);
            };
            row.Children.Add(b);
        }
        return new Border
        {
            Child = row, Padding = new Thickness(2), CornerRadius = new CornerRadius(7),
            Background = ThemeField, BorderBrush = ThemeBorder, BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
    }

    private Control[] CopyExportRows()
    {
        var limitEx = new TextBlock();
        var sepEx = new TextBlock();
        var excelEx = new TextBlock();
        Control? limitRow = null;
        void Refresh()
        {
            int n = _settings.copy_row_limit;
            limitEx.Text = n >= 250_000 ? "a 250,000-row table is copied whole"
                : $"a 250,000-row table copies its first {n:N0} rows";
            string sep = DecimalSep;
            sepEx.Text = $"1234.5 → 1234{sep}5" + (sep == "," ? " · CSV fields are then separated by ;" : "");
            excelEx.Text = _settings.excel_numbers == "plain" ? "-1234.5 shows as -1234.5"
                : "-1234.5 shows as -1,234.500, in red";
            if (limitRow is not null)
            {
                limitRow.IsEnabled = !_settings.copy_all_or_nothing;   // the limit only applies to "Up to limit"
                limitRow.Opacity = _settings.copy_all_or_nothing ? 0.45 : 1;
            }
        }

        limitRow = SettingRow("Copy row limit", "Up to limit copies at most this many rows.",
            limitEx, IntInput(_settings.copy_row_limit, 1_000, 1_000_000, v =>
            {
                _settings = _settings with { copy_row_limit = v }; SaveSettings(); Refresh();
            }, step: 1_000, width: 140));
        Refresh();

        return new[]
        {
            SettingRow("Copy",
                $"All or nothing: a table over {SafeCopyRows:N0} rows or 100 columns is not copied (use Save…). " +
                "Up to limit: the first rows and columns are copied, and the status bar says what was left out.",
                null, Segmented(new[] { ("All or nothing", "all"), ("Up to limit", "limit") },
                    _settings.copy_all_or_nothing ? "all" : "limit",
                    v => { _settings = _settings with { copy_all_or_nothing = v == "all" }; SaveSettings(); Refresh(); })),
            limitRow,
            SettingRow("Decimal separator", "For Copy and Save… as CSV. Excel files store numbers, so Excel uses its own locale.",
                sepEx, Segmented(new[] { (".", "."), (",", ","), ("System", "system") }, _settings.decimal_sep,
                    v => { _settings = _settings with { decimal_sep = v }; SaveSettings(); Refresh(); })),
            SettingRow("Excel numbers", "For Save… as Excel. Display only: cells keep their full values.",
                excelEx, Segmented(new[] { ("Styled", "styled"), ("Plain", "plain") }, _settings.excel_numbers,
                    v => { _settings = _settings with { excel_numbers = v }; SaveSettings(); Refresh(); })),
        };
    }

    private Control[] OutputRows() => new[]
    {
        SettingRow("Preview rows",
            "Rows the output panel shows for a table or an array (arrays show up to 500 columns). Takes effect at the " +
            "next Run. More rows make every Run send more to the app.",
            null, IntInput(_settings.preview_rows, 10, 1000, v => { _settings = _settings with { preview_rows = v }; SaveSettings(); },
                step: 10, width: 110)),
    };

    private Control[] WorkflowRows() => new[]
    {
        SettingRow("Run after replacing a data file",
            "File › Replace Data File… and dropping a file on a source node run the graph straight away. " +
            "Write nodes then overwrite the files they wrote last time.",
            null, Segmented(new[] { ("Off", "off"), ("On", "on") }, _settings.replace_then_run ? "on" : "off",
                v => { _settings = _settings with { replace_then_run = v == "on" }; SaveSettings(); })),
    };

    // installed RAM (0 if unknown) and the highest memory limit: 80% of it in 256 MB steps, 8 GB if unknown.
    // Same rule as nota/nodes/sources.py, max_cache_mb().
    private static long RamBytes => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
    private static int MaxCacheMb => RamBytes > 0 ? Math.Max(512, (int)((long)(RamBytes * 0.8) / (1 << 20)) / 256 * 256) : 8192;

    // the backend reads both keys at every file read, so a change applies at the next Run without a restart
    private Control[] DataCacheRows()
    {
        int max = MaxCacheMb;
        double ramGb = RamBytes / (double)(1L << 30);
        int Limit() => Math.Clamp(_settings.data_cache_mb, 512, max);   // what the backend uses
        static string Gb(double mb) => $"{mb / 1024:0.##} GB";

        var size = new TextBlock { Width = 72, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
        var slider = new Slider
        {
            Minimum = 512, Maximum = max, TickFrequency = 256, IsSnapToTickEnabled = true, Value = Limit(), Width = 200,
        };
        var limit = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { slider, size } };
        var warning = new TextBlock
        {
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("#FB8C00"),
            Text = $"Over half of this computer's memory ({ramGb:0.#} GB). A Run needs memory of its own on top of the " +
                   "kept data, and so do nota and other apps: with large files the computer can slow down or the Run can " +
                   "fail. Set it to about what your files need.",
        };
        void Refresh()
        {
            size.Text = Gb(Limit());
            limit.IsEnabled = _settings.data_cache;   // the limit only matters while the cache is on
            limit.Opacity = _settings.data_cache ? 1 : 0.45;
            warning.IsVisible = _settings.data_cache && RamBytes > 0 && Limit() * (double)(1 << 20) > RamBytes / 2.0;
        }
        slider.ValueChanged += (_, e) =>
        {
            int mb = (int)e.NewValue;
            if (mb == _settings.data_cache_mb) return;
            _settings = _settings with { data_cache_mb = mb }; SaveSettings(); Refresh();
        };
        Refresh();

        return new[]
        {
            SettingRow("Keep loaded data in memory",
                "Each data file is read once and kept until it changes on disk, so the next Run, column lists and " +
                "statistics nodes skip reading it. Stop and quitting nota free the memory. nota run never keeps data.",
                null, Segmented(new[] { ("Off", "off"), ("On", "on") }, _settings.data_cache ? "on" : "off",
                    v => { _settings = _settings with { data_cache = v == "on" }; SaveSettings(); Refresh(); })),
            SettingRow("Memory limit",
                "Least recently used files are dropped to stay under it. A file whose table is bigger than the limit " +
                "is read from disk every time. A loaded table is often several times bigger than the file. " +
                "Arrays from the last Run are kept separately (to change their view without a Run) and are not counted here.",
                null, limit),
            warning,
        };
    }

    private Control[] PlotRows()
    {
        var limitEx = new TextBlock();
        void Refresh() => limitEx.Text = $"a 250,000-row table plots its first {Math.Min(_settings.plot_row_limit, 250_000):N0} rows";
        Refresh();

        var open = new Button { Content = "Open presets folder" };
        open.Click += async (_, _) =>
        {
            string dir = FigurePresetsDir();
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                if (!await Launcher.LaunchDirectoryInfoAsync(new System.IO.DirectoryInfo(dir)))
                    SetStatus($"figure presets are in {dir}", StatusKind.Warning);
                else if (System.IO.Directory.GetFiles(dir, "*.json").Length == 0)
                    SetStatus("the preset files are created the first time a plot runs", StatusKind.Warning);
            }
            catch (Exception ex) { SetStatus($"figure presets are in {dir} ({ex.Message})", StatusKind.Warning); }
        };

        return new[]
        {
            SettingRow("Row limit", "A plot draws at most this many rows; the rest is left out. Takes effect at the next Run.",
                limitEx, IntInput(_settings.plot_row_limit, 1_000, 1_000_000, v =>
                {
                    _settings = _settings with { plot_row_limit = v }; SaveSettings(); Refresh();
                }, step: 1_000, width: 140)),
            SettingRow("Open plots in", "The app window can save PNG, SVG and PDF; the browser uses its own tools.",
                null, Segmented(new[] { ("App", "app"), ("Browser", "browser") }, _settings.plot_window,
                    v => { _settings = _settings with { plot_window = v }; SaveSettings(); })),
            SettingRow("Figure size",
                "Each plot type has its own file, <plot>.json (bar.json, scatter.json, …). Change \"figsize\" " +
                "inside \"figure\": [width, height] in inches, at 96 px per inch, so 5.21 is 500 px. " +
                "A plot node with an empty preset uses its file; the file also sets title, fonts and colors.",
                new TextBlock { Text = "\"figsize\": [8, 4]  → 768 px wide × 384 px tall\n" +
                                       "\"figsize\": [5.21, 5.21]  → 500 × 500 px (default)" }, open),
        };
    }
}
