using System.Text.Json.Nodes;
using HyperDrive.App.Panels;
using HyperDrive.Server;
using HyperDrive.Core;

namespace HyperDrive.App.Web;

/// <summary>The Crew/Team Battle's web actions (WebServerActions.py). They run on the UI thread.</summary>
public sealed partial class WebActions
{
    TeamBattle Battle => app.TeamBattle;

    /// <summary>HyperDrive's team number (1 or 2), or an error.</summary>
    static int BattleTeam(JsonNode? team) =>
        Py.Int(team) is { } n and (1 or 2) ? n : throw new ActionError("ERROR : team must be 1 or 2", 400);

    public override object? TeamBattleScoreup(JsonNode? team)
    {
        // Stock Pool: the other team's active player loses a stock. First To: the team's active player wins a game
        Battle.TeamScored(BattleTeam(team));
        return "OK";
    }

    public override object? TeamBattleScoredown(JsonNode? team)
    {
        Battle.UndoTeamScored(BattleTeam(team));
        return "OK";
    }

    public override object? TeamBattleNextPlayer(JsonNode? team)
    {
        Battle.NextActivePlayer(BattleTeam(team));
        return "OK";
    }

    /// <summary>player: the player's number in the team, from 1.</summary>
    public override object? TeamBattleSetActive(JsonNode? team, JsonNode? player)
    {
        var t = BattleTeam(team);
        var index = (Py.Int(player) ?? 0) - 1;
        if (index < 0 || index >= Battle.Players(t).Count) return new Reply("ERROR : no such player", 400);
        Battle.SetActivePlayer(t, index);
        return "OK";
    }

    public override object? TeamBattleResetStocks()
    {
        Battle.ResetAllStocks();
        return "OK";
    }

    public override object? TeamBattleReset()
    {
        Battle.ResetEverything();
        return "OK";
    }

    public override object? GetTeamBattle()
    {
        _ = Battle;
        return app.State.Get("team_battle") ?? new JsonObject();
    }
}

/// <summary>The Crew/Team Battle's dashboard actions (WebDashboard.py), on the UI thread.</summary>
public sealed partial class DashboardActions
{
    public override object? TeamBattleOptions() => Py.Gui(app, () =>
    {
        var battle = app.TeamBattle;
        return new JsonObject
        {
            // The scoring mode, and whether only some players play
            ["mode"] = battle.Mode.Base().StateName(),
            ["limited"] = battle.Mode.Limited(),
            ["plays"] = battle.PlaysValue,
            ["players"] = battle.PlayersPerTeam,
            ["characters"] = battle.CharacterCount,
            ["battleValue"] = battle.BattleValue,
            ["autoAdvance"] = battle.AutoAdvance,
        };
    });

    public override object? TeamBattleSetOptions(JsonObject body) => Py.Gui(app, () =>
    {
        var battle = app.TeamBattle;
        var mode = battle.Mode;
        // A scoring mode keeps limited plays unless "limited" says otherwise
        if (TeamBattleModes.FromStateName(body["mode"] is JsonValue m && m.TryGetValue(out string? name) ? name : null) is { } picked)
            mode = picked.WithLimited(mode.Limited());
        if (body.ContainsKey("limited")) mode = mode.WithLimited(Json.Truthy(body["limited"]));
        if (mode != battle.Mode) battle.SwitchBattleMode(mode);
        if (Py.Int(body["players"]) is { } players) battle.SetPlayersPerTeam(Math.Max(1, players));
        if (Py.Int(body["plays"]) is { } plays) battle.SetPlays(Math.Max(1, plays));
        if (Py.Int(body["characters"]) is { } characters) battle.SetCharacterCount(Math.Max(0, characters));
        if (Py.Int(body["battleValue"]) is { } value) battle.SetBattleValue(Math.Max(1, value));
        if (body.ContainsKey("autoAdvance")) battle.AutoAdvance = Json.Truthy(body["autoAdvance"]);
        return "OK";
    });

    public override object? TeamBattleSetTeam(string team, JsonObject body) => Py.Gui(app, () =>
    {
        if (Py.Int(team) is not { } t || t is not (1 or 2)) return new Reply("NO_TEAM", 404);
        if (body.ContainsKey("name")) app.TeamBattle.SetTeamName(t, Json.Truthy(body["name"]) ? Core.Json.PyText(body["name"]) : "");
        return "OK";
    });

    public override object? TeamBattleSetPlayer(string team, string player, JsonObject body) => Py.Gui(app, () =>
    {
        if (Py.Int(team) is not { } t || t is not (1 or 2)) return new Reply("NO_TEAM", 404);
        var players = app.TeamBattle.Players(t);
        if (Py.Int(player) is not { } p || p < 1 || p > players.Count) return new Reply("NO_PLAYER", 404);
        // Loading a player into the slot keeps their stocks/games
        players[p - 1].Entry.SetData(body);
        return "OK";
    });
}
