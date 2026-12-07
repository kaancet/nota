using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input.Platform;   // ClipboardExtensions.SetTextAsync
using Avalonia.Platform.Storage;
using IOPath = System.IO.Path;

namespace Nota;

public partial class MainWindow : Window
{
    // --- Help menu: what a tester needs to attach to a bug report ---

    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string LogDir = IOPath.Combine(Home, ".nota", "logs");

    private static string Tilde(string text) => Home.Length > 1 ? text.Replace(Home, "~") : text;

    private async void OnRevealLogs(object? sender, EventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(LogDir);
            if (!await Launcher.LaunchDirectoryInfoAsync(new System.IO.DirectoryInfo(LogDir)))
                SetStatus($"logs are in {LogDir}", StatusKind.Warning);
        }
        catch (Exception ex) { SetStatus($"logs are in {LogDir} ({ex.Message})", StatusKind.Warning); }
    }

    private async void OnCopyDiagnostics(object? sender, EventArgs e)
    {
        if (Clipboard is null) return;
        try
        {
            await Clipboard.SetTextAsync(Diagnostics());
            SetStatus("diagnostics copied · read them before sharing: errors can name files and values", StatusKind.Success);
        }
        catch (Exception ex) { SetStatus($"copy error: {ex.Message}", StatusKind.Error); }
    }

    private string Diagnostics()
    {
        var lines = new List<string>
        {
            $"nota {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} · protocol {_protocol ?? "?"}",
            $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture} · {RuntimeInformation.FrameworkDescription}",
            $"last error: {_lastError ?? "none"}",
        };
        foreach (NodeInstance n in _nodes)
            if (_results.TryGetValue(n.Id, out JsonElement p) && p.TryGetProperty("error", out JsonElement err))
                lines.Add($"  {n.Id} {n.Type.Kind}: {err}");

        // the newest session log: its first line has the python/polars versions
        string? session = System.IO.Directory.Exists(LogDir)
            ? System.IO.Directory.GetFiles(LogDir, "nota-*.log").OrderBy(f => f).LastOrDefault() : null;
        foreach (string? log in new[] { session, IOPath.Combine(LogDir, "backend-stderr.log") })
        {
            if (log is null || !System.IO.File.Exists(log)) continue;
            List<string> all = ReadShared(log).ToList();
            lines.Add($"--- {IOPath.GetFileName(log)}");
            if (log == session && all.Count > 30) lines.Add(all[0]);
            lines.AddRange(all.TakeLast(30));
        }
        return Tilde(string.Join('\n', lines));
    }

    // the logs are still open for writing (Windows refuses a plain read)
    private static IEnumerable<string> ReadShared(string path)
    {
        using var stream = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
        using var reader = new System.IO.StreamReader(stream);
        while (reader.ReadLine() is { } line) yield return line;
    }
}
