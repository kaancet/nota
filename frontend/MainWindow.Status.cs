using System.Linq;
using System.Text.Json;
using Avalonia.Controls;

namespace Nota;

public partial class MainWindow : Window
{
    // --- bottom status bar ---

    // Warning = the action was refused or finished incompletely; Error = it failed
    private enum StatusKind { Neutral, Success, Warning, Error }

    private string? _lastError;   // for Help > Copy Diagnostics

    private void SetStatus(string text, StatusKind kind)
    {
        if (kind == StatusKind.Error) _lastError = text;
        StatusText.Text = text;
        string? color = kind switch   // same red/amber as the failed-node borders
        {
            StatusKind.Success => "#43A047",
            StatusKind.Warning => "#FB8C00",
            StatusKind.Error => "#E53935",
            _ => null,
        };
        if (color is null) StatusText.ClearValue(TextBlock.ForegroundProperty);   // follow the theme
        else StatusText.Foreground = Brush(color);
    }

    // warnings captured by the backend in a node's log, one "warning: ..." line each
    private static int WarningCount(JsonElement payload) =>
        payload.TryGetProperty("log", out JsonElement log)
            ? log.GetString()!.Split('\n').Count(line => line.StartsWith("warning: "))
            : 0;
}
