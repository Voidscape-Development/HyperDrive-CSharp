using System.Text.Json.Nodes;
using Avalonia.Threading;
using HyperDrive.App.Panels.Commentary;
using HyperDrive.Core;
using HyperDrive.Server;

namespace HyperDrive.App.Web;

/// <summary>The commentators' web actions (WebServerActions.py). Like Python's signals, setting a
/// commentator's data is done on the UI thread after the answer.</summary>
public sealed partial class WebActions
{
    Commentators? _commentary;
    Core.Tournament.CommentaryPreview? _preview;

    /// <summary>The commentators (the Commentary panel's).</summary>
    public Commentators Commentary => _commentary ??= new Commentators(app);

    public override object? SetCommentaryData(int commentator, JsonObject body)
    {
        var index = commentator - 1;
        if (index < 0) return "ERROR : index can't be lower than 1";
        var data = body.DeepClone().AsObject();
        Dispatcher.UIThread.Post(() => Commentary.SetData(index, data));
        return "OK";
    }

    public override object? LoadCommentatorFromTag(int commentator, string? tag, bool noMains)
    {
        if (tag is null) return "No tag provided";
        var index = commentator - 1;
        if (index < 0) return "ERROR : index can't be lower than 1";
        Dispatcher.UIThread.Post(() => Commentary.LoadFromTag(index, tag, noMains));
        return "OK";
    }

    public override object? GetComms() => app.State.Get("commentary")?.DeepClone();

    /// <summary>The players of a set that isn't on a scoreboard, for the commentary dashboard:
    /// {"teams": [[player...], [player...]]}.</summary>
    public override object? CommentaryPreview(JsonObject body)
    {
        _preview ??= new(() => app.Tournament.Provider, app.State, app.Media, app.Export, app.Log);
        return _preview.Preview(body["teams"]);
    }
}

/// <summary>The commentary dashboard's options (WebDashboard.py).</summary>
public sealed partial class DashboardActions
{
    T OnUi<T>(Func<T> fn) => (T)app.Ui.Invoke(() => fn(), ActionRegistry.GuiTimeout)!;

    public override object? CommentaryOptions() => OnUi(() => new JsonObject
    {
        ["commentators"] = app.WebActions.Commentary.Count,
        ["characters"] = app.WebActions.Commentary.CharactersPerPlayer,
    });

    // Python's int(): whole numbers and their text, else nothing
    static int? Number(JsonNode? value) => value switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.Number => Json.Number(v) is { } n ? (int)Math.Truncate(n) : null,
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String && int.TryParse(Json.PyText(v).Trim(), out var n) => n,
        JsonValue v when v.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => v.GetValue<bool>() ? 1 : 0,
        _ => null,
    };

    public override object? CommentarySetOptions(JsonObject body) => OnUi<object?>(() =>
    {
        var commentary = app.WebActions.Commentary;
        if (Number(body["commentators"]) is { } count) commentary.SetCount(Math.Max(1, count));
        if (Number(body["characters"]) is { } characters) commentary.SetCharacters(Math.Max(0, characters));
        return "OK";
    });
}
