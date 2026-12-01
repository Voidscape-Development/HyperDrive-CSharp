using System.Text.Json.Nodes;
using HyperDrive.App.Panels;
using HyperDrive.Core.Helpers;
using HyperDrive.Server;
using HyperDrive.Core;

namespace HyperDrive.App.Web;

/// <summary>The player list's dashboard actions (WebDashboard.py), on the UI thread.</summary>
public sealed partial class DashboardActions
{
    public override object? PlayerListOptions() => Py.Gui(app, () =>
    {
        var list = app.PlayerList;
        return new JsonObject
        {
            ["slots"] = list.Slots.Count,
            ["playersPerSlot"] = list.PlayersPerTeam,
            ["charactersPerPlayer"] = list.CharactersPerPlayer,
            ["showScores"] = list.ScoresVisible,
        };
    });

    public override object? PlayerListSetOptions(JsonObject body) => Py.Gui(app, () =>
    {
        var list = app.PlayerList;
        if (Py.Int(body["slots"]) is { } slots) list.SetSlotNumber(slots);
        if (Py.Int(body["playersPerSlot"]) is { } players) list.SetPlayersPerTeam(players);
        if (Py.Int(body["charactersPerPlayer"]) is { } characters) list.SetCharactersPerPlayer(characters);
        if (body.ContainsKey("showScores")) list.SetScoresVisible(Json.Truthy(body["showScores"]));
        return "OK";
    });

    public override object? PlayerListLoadStandings() => Py.Gui(app, () =>
    {
        if (app.Tournament.Provider is null) return new Reply("NO_TOURNAMENT", 409);
        app.PlayerList.LoadStandings();
        return "OK";
    });

    static PlayerListSlot? PlayerListSlotAt(PlayerList list, string number) =>
        Py.Int(number) is { } n && n >= 1 && n <= list.Slots.Count ? list.Slots[n - 1] : null;

    public override object? PlayerListSetSlot(string number, JsonObject body) => Py.Gui(app, () =>
    {
        if (PlayerListSlotAt(app.PlayerList, number) is not { } slot) return new Reply("NO_SLOT", 404);
        if (body.ContainsKey("name")) slot.SetName(Json.Truthy(body["name"]) ? Core.Json.PyText(body["name"]) : "");
        if (Py.Int(body["score"]) is { } score) slot.SetScore(score);
        return "OK";
    });

    public override object? PlayerListSetPlayer(string number, string player, JsonObject body) => Py.Gui(app, () =>
    {
        var slot = PlayerListSlotAt(app.PlayerList, number);
        if (slot is null || Py.Int(player) is not { } p || p < 1 || p > slot.Players.Count) return new Reply("NO_PLAYER", 404);
        slot.Players[p - 1].SetData(body, clear: false);
        return "OK";
    });

    public override object? PlayerListResults(string? mode)
    {
        var altText = new AltText(app.Settings, app.State, app.Translations);
        var options = altText.LoadOptions();
        if (mode is "simple" or "template") options["mode"] = mode;
        JsonObject data;
        try { data = altText.LoadProgramState(); }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { data = []; }
        var text = altText.Generate(data, options, (string?)(app.Settings.Get("TOURNAMENT_URL") as JsonValue) ?? "");
        return new JsonObject { ["text"] = text, ["options"] = options.DeepClone() };
    }

    public override object? PlayerListSetResultsOptions(JsonObject body)
    {
        var altText = new AltText(app.Settings, app.State, app.Translations);
        var options = altText.LoadOptions();
        if (Json.Truthy(body["resetTemplates"]))
            foreach (var (part, text) in altText.DefaultTemplates()) options[$"template_{part}"] = text;
        foreach (var (key, value) in body["options"] as JsonObject ?? [])
            // Only the options the results text has
            if (options.ContainsKey(key) || key.StartsWith("template_") || key.StartsWith("show_"))
                options[key] = value?.DeepClone();
        altText.SaveOptions(options);
        return "OK";
    }
}
