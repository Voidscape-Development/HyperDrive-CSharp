using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using HyperDrive.Core;

namespace HyperDrive.App;

/// <summary>Python's ways with the JSON-shaped values the panels handle (truth is Json.Truthy),
/// and running code on the UI thread.</summary>
public static class Py
{
    /// <summary>A string value, "" for anything else.</summary>
    public static string Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : "";

    /// <summary>str() of a value, "" for null.</summary>
    public static string Str(JsonNode? node) => node is null ? "" : Json.PyText(node);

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

    public static bool? Bool(JsonNode? node) => node is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False
        ? v.GetValue<bool>() : node is null ? null : Json.Truthy(node);

    /// <summary>Python's ==: 5 and 5.0 are the same, 5 and "5" aren't.</summary>
    public static bool Same(JsonNode? a, JsonNode? b) =>
        Json.Number(a) is { } x && Json.Number(b) is { } y ? x == y : Json.SameValue(a, b);

    /// <summary>str(a) == str(b), None for null.</summary>
    public static bool SameText(JsonNode? a, JsonNode? b) => Json.PyText(a) == Json.PyText(b);

    /// <summary>"{0}" in a translated text.</summary>
    public static string Format(string text, params object?[] values)
    {
        for (var i = 0; i < values.Length; i++)
            text = text.Replace("{" + i.ToString(CultureInfo.InvariantCulture) + "}", Convert.ToString(values[i], CultureInfo.InvariantCulture));
        return text;
    }

    public static string App(string text, params object?[] values) => Format(Tr.App(text), values);

    /// <summary>Runs a dashboard action on the UI thread, as WebDashboard.py's gui_thread_sync.</summary>
    public static object? Gui(Services.AppServices app, Func<object?> fn) => app.Ui.Invoke(fn, TimeSpan.FromSeconds(30));

    /// <summary>Runs fn on the UI thread now, or later from another thread.</summary>
    public static void OnUi(Action fn)
    {
        if (Dispatcher.UIThread.CheckAccess()) fn();
        else Dispatcher.UIThread.Post(fn);
    }
}
