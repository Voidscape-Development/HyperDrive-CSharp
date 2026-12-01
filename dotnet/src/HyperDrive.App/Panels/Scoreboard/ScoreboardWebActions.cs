using System.Text.Json.Nodes;
using Avalonia.Threading;
using HyperDrive.App.Panels.Scoreboard;
using HyperDrive.Server;

namespace HyperDrive.App.Web;

/// <summary>The scoreboards' web actions (WebServerActions.py). The scoreboard number is checked by
/// the registry already; actions it doesn't mark Gui reach the scoreboard on the UI thread here, as
/// Python's signals did.</summary>
public sealed partial class WebActions
{
    ScoreboardView Board(int number) => app.Scoreboards.Get(number) as ScoreboardView
        ?? throw new ActionError($"Scoreboard {number} not found", 404);

    /// <summary>Runs action on the UI thread: now when on it, else once it gets to it.</summary>
    static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    // =====================================================
    // SCORE AND TEAMS
    // =====================================================
    public override object? PostScore(int scoreboard, JsonObject body)
    {
        var data = body.DeepClone().AsObject();
        // Scores from the web API are in on-screen order (team 1 is the left side)
        data["as_displayed"] = true;
        Board(scoreboard).ChangeSetData(data);
        return "OK";
    }

    public override object? TeamScoreup(int scoreboard, int team)
    {
        Board(scoreboard).CommandScoreChange(team == 1 ? 0 : 1, 1);
        return "OK";
    }

    public override object? TeamScoredown(int scoreboard, int team)
    {
        Board(scoreboard).CommandScoreChange(team == 1 ? 0 : 1, -1);
        return "OK";
    }

    public override object? TeamColor(int scoreboard, int team, string color)
    {
        var board = Board(scoreboard);
        OnUi(() => board.CommandTeamColor(team == 1 ? 0 : 1, color));
        return "OK";
    }

    /// <summary>{"name"?, "losers"?, "color"?: "#rrggbb"}</summary>
    public override object? TeamInfo(int scoreboard, int team, JsonObject body)
    {
        Board(scoreboard).CommandTeamInfo(team - 1, body);
        return "OK";
    }

    // =====================================================
    // SCOREBOARD DATA
    // =====================================================
    public override object? GetScoreboard(int scoreboard) => app.State.Get($"score.{Board(scoreboard).Number}");

    public override object? SetRoute(int scoreboard, int? bestOf, JsonNode? phase, JsonNode? match, int? players, int? characters, bool? losers, JsonNode? team)
    {
        var board = Board(scoreboard);
        if (bestOf is { } b) board.ChangeSetData(new JsonObject { ["bestOf"] = b });
        // An empty phase or match clears it: ChangeSetData leaves empty ones
        if (phase is not null && Core.Json.PyText(phase) == "") board.SetPhaseOrMatch("phase", "");
        else if (phase is not null) board.ChangeSetData(new JsonObject { ["tournament_phase"] = phase.DeepClone() });
        if (match is not null && Core.Json.PyText(match) == "") board.SetPhaseOrMatch("match", "");
        else if (match is not null) board.ChangeSetData(new JsonObject { ["round_name"] = match.DeepClone() });
        if (players is { } p) board.SetPlayerCount(p);
        if (characters is { } c) board.SetCharacterCount(c);
        if (losers is { } l)
            board.ChangeSetData(new JsonObject { [$"team{(team is null ? "None" : Core.Json.PyText(team))}losers"] = l, ["as_displayed"] = true });
        return "OK";
    }

    /// <summary>A character given by its codename, as its en_name.</summary>
    string ResolveCharacter(JsonNode? name)
    {
        var text = Py.Str(name);
        return app.Games.Characters.FirstOrDefault(c => Py.Str(c.Value?["codename"]) == text).Key ?? text;
    }

    JsonNode? ResolveMains(JsonNode? mains)
    {
        JsonArray Entries(JsonArray entries) => [.. entries.Select(e => e is JsonArray { Count: > 0 } entry
            ? new JsonArray([ResolveCharacter(entry[0]), .. entry.Skip(1).Select(v => v?.DeepClone())]) : e?.DeepClone())];
        return mains switch
        {
            JsonArray list => Entries(list),
            JsonObject byGame => new JsonObject(byGame.Select(g => KeyValuePair.Create(g.Key, g.Value is JsonArray a ? Entries(a) : g.Value?.DeepClone()))),
            _ => mains?.DeepClone(),
        };
    }

    public override object? SetTeamData(int scoreboard, int team, int player, JsonObject body)
    {
        var data = body.DeepClone().AsObject();
        // Characters can be given by their codename
        if (data.ContainsKey("mains")) data["mains"] = ResolveMains(data["mains"]);
        var board = Board(scoreboard);
        OnUi(() => board.ChangeSetData(new JsonObject { ["team"] = team, ["player"] = player, ["data"] = data }));
        return "OK";
    }

    // =====================================================
    // SWAPPING AND LOADING SETS
    // =====================================================
    public override object? SwapTeams(int scoreboard)
    {
        var board = Board(scoreboard);
        OnUi(board.SwapTeams);
        return "OK";
    }

    public override object? GetSwap(int scoreboard) => Board(scoreboard).TeamsSwapped ? "True" : "False";

    public override object? OpenSets(int scoreboard)
    {
        var board = Board(scoreboard);
        OnUi(board.OpenSetSelection);
        return "OK";
    }

    // Python's signal for it was never connected to anything
    public override object? PullStreamSet(int scoreboard)
    {
        Board(scoreboard);
        return "OK";
    }

    public override object? LoadSet(int scoreboard, JsonNode? set, bool noMains)
    {
        if (!noMains) noMains = app.Settings.Get("general.force_no_mains_on_new_set_loads", false);
        if (set is not null)
            Board(scoreboard).NewSetSelected(new JsonObject
            {
                ["id"] = set is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String ? set.DeepClone() : "0",
                ["auto_update"] = SetInfo.ModeSet,
                ["no_mains"] = noMains,
            });
        return "OK";
    }

    public override object? GetSet(int scoreboard) => Board(scoreboard).LastSetSelected is { } id ? Core.Json.PyText(id) : "0";

    // =====================================================
    // PLAYER STATS
    // =====================================================
    public override object? StatsRecentSets(int scoreboard)
    {
        Board(scoreboard).Stats.GetRecentSets();
        return "OK";
    }

    public override object? StatsUpsetFactor(int scoreboard)
    {
        Board(scoreboard).Stats.GetSetUpsetFactor();
        return "OK";
    }

    static IEnumerable<int> StatsPlayers(JsonNode? player) => (player is null ? "" : Core.Json.PyText(player)) switch
    {
        "1" => [1],
        "2" => [2],
        "both" => [1, 2],
        _ => [],
    };

    public override object? StatsLastSets(int scoreboard, JsonNode? player)
    {
        var board = Board(scoreboard);
        foreach (var p in StatsPlayers(player)) board.Stats.GetLastSets(p);
        return "OK";
    }

    public override object? StatsHistorySets(int scoreboard, JsonNode? player)
    {
        var board = Board(scoreboard);
        foreach (var p in StatsPlayers(player)) board.Stats.GetPlayerHistoryStandings(p);
        return "OK";
    }

    /// <summary>Every stat of the scoreboard's players again.</summary>
    public override object? StatsRefresh(int scoreboard)
    {
        var stats = Board(scoreboard).Stats;
        stats.GetRecentSets();
        foreach (var p in new[] { 1, 2 })
        {
            stats.GetLastSets(p);
            stats.GetPlayerHistoryStandings(p);
        }
        stats.GetSetUpsetFactor();
        return "OK";
    }

    // =====================================================
    // RESETTING
    // =====================================================
    public override object? ResetScores(int scoreboard)
    {
        Board(scoreboard).ResetScore();
        return "OK";
    }

    public override object? ResetMatch(int scoreboard)
    {
        var board = Board(scoreboard);
        board.ClearScore();
        board.SetBestOf(0);
        return "OK";
    }

    public override object? ResetPlayers(int scoreboard)
    {
        Board(scoreboard).CommandClearAll();
        return "OK";
    }

    public override object? ClearAll(int scoreboard)
    {
        var board = Board(scoreboard);
        board.ClearScore();
        board.SetBestOf(0);
        board.SetPlayerCount(1);
        board.SetCharacterCount(1);
        board.CommandClearAll();
        return "OK";
    }

    // =====================================================
    // SETS
    // =====================================================
    public override object? GetSets(bool getFinished) => app.Tournament.Provider?.GetMatches(getFinished) ?? [];

    public override object? GetMatch(int setId) =>
        app.Tournament.Provider is { } provider ? provider.GetMatch(setId) : new Reply("NO_TOURNAMENT", 409);

    // =====================================================
    // PLAYERS AND STAGES
    // =====================================================
    public override object? LoadPlayerFromTag(int scoreboard, string? tag, int team, int player, bool noMains)
    {
        if (tag is null) return "No tag provided";
        return Board(scoreboard).LoadPlayerFromTag(tag, team, player, noMains) ? "OK" : "ERROR";
    }

    public override object? SetCurrentStage(int scoreboard, JsonNode? codename)
    {
        var board = Board(scoreboard);
        var key = codename is null ? "" : Core.Json.PyText(codename);
        var stage = key != "" ? app.State.Get($"game.stages.{key}") : null;
        using (app.State.SaveBlock())
        {
            app.State.Set($"score.{board.Number}.stage_strike.selectedStage", codename?.DeepClone());
            app.State.Set($"score.{board.Number}.stage_strike.selectedStageData", stage);
        }
        board.GamesController.SetStage(Math.Max(0, board.Games.CurrentGameIndex()), key);
        return "OK";
    }
}

/// <summary>The scoreboards' dashboard actions (WebDashboard.py).</summary>
public sealed partial class DashboardActions
{
    /// <summary>Stops following the set, stream or station (the set stays on the scoreboard).</summary>
    public override object? ScoreboardStopTracking(string number)
    {
        var n = int.TryParse(number, out var parsed) ? parsed : 1;
        if (app.Scoreboards.Get(n) is not ScoreboardView board) return new Reply("NO_SCOREBOARD", 404);
        app.Ui.Invoke(() =>
        {
            board.StopAutoUpdate();
            return null;
        }, ActionRegistry.GuiTimeout);
        return "OK";
    }
}
