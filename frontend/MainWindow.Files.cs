using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using File = System.IO.File;
using IOPath = System.IO.Path;   // Path is also an Avalonia shape

namespace Nota;

public partial class MainWindow : Window
{
    // --- the current pipeline: unsaved-work guard, New, recent files. The app always starts empty. ---

    private string? _cleanState;   // the graph as last saved or loaded
    private bool _confirming;      // the native menu stays clickable behind the dialog

    private bool HasUnsavedWork()
    {
        SavedGraph g = RootGraph();
        return (g.nodes.Count > 0 || g.boxes is { Count: > 0 }) && JsonSerializer.Serialize(g, SaveOpts) != _cleanState;
    }

    // true = go ahead and drop the canvas
    private async Task<bool> ConfirmDiscard(string question = "Are you sure? This will delete the current pipeline.")
    {
        if (!HasUnsavedWork()) return true;
        if (_confirming) return false;

        var yes = new Button { Content = "Yes" };
        var save = new Button { Content = "Save", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var dlg = new Window
        {
            Title = "Discard pipeline?", SizeToContent = SizeToContent.WidthAndHeight, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 16,
                Children =
                {
                    new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { cancel, save, yes },
                    },
                },
            },
        };
        yes.Click += (_, _) => dlg.Close("yes");
        save.Click += (_, _) => dlg.Close("save");
        cancel.Click += (_, _) => dlg.Close();

        _confirming = true;
        try
        {
            string? choice = await dlg.ShowDialog<string?>(this);   // closing the window = null = cancel
            return choice == "yes" || (choice == "save" && await SaveGraph());   // cancelled/failed save keeps the canvas
        }
        finally { _confirming = false; }
    }

    private bool _quitting;   // the question is answered, let the window close

    // window close button, Quit and logout all arrive here
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_quitting || !HasUnsavedWork()) return;
        e.Cancel = true;   // keep the window, ask, then close again
        Dispatcher.UIThread.Post(async () =>
        {
            if (!await ConfirmDiscard("Quit without saving? Unsaved changes will be lost.")) return;
            _quitting = true;
            Close();
        });
    }

    private async void OnNew(object? sender, EventArgs e)
    {
        if (!await ConfirmDiscard()) return;
        foreach (PlotWindow w in _plotWindows.Values.ToList()) w.Close();
        _undo.Clear(); _redo.Clear(); _colTypes.Clear();
        DropScopes();
        ClearGraph();
        SetGroups(null);
        _nextId = 0; _boxColorIdx = 0;
        _zoom.ScaleX = _zoom.ScaleY = 1;
        _pan.X = _pan.Y = 0;
        _cleanState = null;
        SetStatus("new pipeline", StatusKind.Neutral);
    }

    // every way of opening a .nota (Load, example, recent, drop) comes through here
    private async Task OpenGraphFile(string path)
    {
        try
        {
            string json = await File.ReadAllTextAsync(path);
            if (!await ConfirmDiscard()) return;
            DropScopes();
            _embedded = 0;
            if (!LoadGraph(json)) return;
            _cleanState = _embedded > 0 ? "" : SerializeGraph();   // library groups copied in: the file changed (Q6)
            if (_embedded > 0) SetStatus($"loaded · library group(s) copied into this file: save to keep them", StatusKind.Warning);
            Remember(path);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);   // full stack trace: terminal, or ~/.nota/logs/app-launch.log via Nota.app
            SetStatus($"load error: {ex.Message}", StatusKind.Error);
        }
    }

    // --- recent files: ~/.nota/recent.json ---

    private sealed record RecentDoc(List<string> files);

    private static readonly string RecentPath = IOPath.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nota", "recent.json");
    private const int RecentCap = 10;
    private RecentDoc _recentFiles = new(new List<string>());

    private void InitRecent()
    {
        try
        {
            if (JsonSerializer.Deserialize<RecentDoc>(File.ReadAllText(RecentPath)) is { files: not null } r) _recentFiles = r;
        }
        catch { /* none yet, or unreadable: start empty */ }
        BuildRecentMenu();
    }

    // shipped examples are not "your files": not listed
    private void Remember(string path)
    {
        bool example = _backend is not null && IOPath.GetFullPath(path).StartsWith(
            IOPath.Combine(_backend.RepoDir, "examples") + IOPath.DirectorySeparatorChar, StringComparison.Ordinal);
        if (!example) StoreRecent(new RecentDoc(_recentFiles.files.Where(f => f != path).Prepend(path).Take(RecentCap).ToList()));
    }

    private void Forget(string path)
    {
        StoreRecent(new RecentDoc(_recentFiles.files.Where(f => f != path).ToList()));
        SetStatus($"file not found: {path}", StatusKind.Warning);
    }

    private void StoreRecent(RecentDoc r)
    {
        _recentFiles = r;
        try
        {
            System.IO.Directory.CreateDirectory(IOPath.GetDirectoryName(RecentPath)!);
            File.WriteAllText(RecentPath, JsonSerializer.Serialize(r, SaveOpts));
        }
        catch { /* best effort */ }
        Dispatcher.UIThread.Post(BuildRecentMenu);   // not while one of its own items is being clicked
    }

    private void BuildRecentMenu()
    {
        NativeMenu? menu = AllMenuItems(NativeMenu.GetMenu(this)).FirstOrDefault(i => i.Header == "Open Recent")?.Menu;
        if (menu is null) return;
        menu.Items.Clear();
        foreach (string path in _recentFiles.files)
        {
            string header = $"{IOPath.GetFileName(path)}  —  {Tilde(IOPath.GetDirectoryName(path) ?? "")}";
            if (!OperatingSystem.IsMacOS()) header = header.Replace("_", "__");   // "_" marks an access key there
            var item = new NativeMenuItem(header);
            item.Click += async (_, _) =>
            {
                if (File.Exists(path)) await OpenGraphFile(path);
                else Forget(path);
            };
            menu.Items.Add(item);
        }
        if (_recentFiles.files.Count == 0) { menu.Items.Add(new NativeMenuItem("(none)") { IsEnabled = false }); return; }
        menu.Items.Add(new NativeMenuItemSeparator());
        var clear = new NativeMenuItem("Clear");
        clear.Click += (_, _) => StoreRecent(new RecentDoc(new List<string>()));
        menu.Items.Add(clear);
    }
}
