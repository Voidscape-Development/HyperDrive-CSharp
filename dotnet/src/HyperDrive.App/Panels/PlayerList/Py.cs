using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using HyperDrive.Core;

namespace HyperDrive.App.Panels;

/// <summary>Python's truth and int() on JSON values, for the panels and their actions.</summary>
internal static class Py
{
    public static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.String => v.GetValue<string>() != "",
            JsonValueKind.Number => Json.Number(v) != 0,
            _ => true,
        },
        _ => true,
    };

    /// <summary>int(value): numbers truncated, texts of a whole number, booleans; null otherwise
    /// (WebDashboard.py's Number).</summary>
    public static int? Int(JsonNode? node) => node is not JsonValue v ? null : v.GetValueKind() switch
    {
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        JsonValueKind.Number => Json.Number(v) is { } d && Math.Abs(d) < int.MaxValue ? (int)d : null,
        JsonValueKind.String => Int(v.GetValue<string>()),
        _ => null,
    };

    public static int? Int(string? text) =>
        int.TryParse(text?.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>Runs a dashboard action on the UI thread, as WebDashboard.py's gui_thread_sync.</summary>
    public static object? Gui(Services.AppServices app, Func<object?> fn) => app.Ui.Invoke(fn, TimeSpan.FromSeconds(30));

    /// <summary>Runs fn on the UI thread now, or later from another thread.</summary>
    public static void OnUi(Action fn)
    {
        if (Dispatcher.UIThread.CheckAccess()) fn();
        else Dispatcher.UIThread.Post(fn);
    }
}
