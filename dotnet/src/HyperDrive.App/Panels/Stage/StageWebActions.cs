using System.Text.Json.Nodes;
using HyperDrive.App.Panels.Stage;
using HyperDrive.Core;
using HyperDrive.Core.Helpers;
using HyperDrive.Server;

namespace HyperDrive.App.Web;

/// <summary>The stage strike's web actions (WebServerActions.py), for the stage strike and
/// character select pages. A page for one team (?team=1 or 2) only acts on its turn and undoes
/// its own actions.</summary>
public sealed partial class WebActions
{
    StageStrikes? _stage;

    /// <summary>The scoreboards' stage strikes and the ruleset editor's state (the Stage panel's).</summary>
    public StageStrikes Stage => _stage ??= new StageStrikes(app);

    /// <summary>A scoreboard number for stage striking, 1 without one; 404 if there's no such scoreboard.</summary>
    int StrikeNumber(int scoreboard) =>
        app.Scoreboards.Get(scoreboard) is null ? throw new ActionError($"Scoreboard {scoreboard} not found", 404) : scoreboard;

    StageStrikeLogic Logic(int scoreboard) => Stage.GetLogic(StrikeNumber(scoreboard));

    /// <summary>HyperDrive's team number (1 or 2) a page is for, or null for both.</summary>
    static int? TeamNumber(JsonNode? team) =>
        team is not null && int.TryParse(Json.PyText(team), out var t) && t is 1 or 2 ? t : null;

    static int WholeNumber(JsonNode? value) =>
        value is not null && int.TryParse(Json.PyText(value), out var n) ? n : throw new ActionError($"{(value is null ? "None" : Json.PyText(value))} is not a whole number");

    /// <summary>Whether a page for one team tries to act on the other team's turn. The stage
    /// strike's players are the teams as shown, so swapped teams strike as the other player.</summary>
    bool NotYourTurn(int scoreboard, JsonNode? team)
    {
        if (TeamNumber(team) is not { } t) return false;
        var swapped = app.Scoreboards.Get(StrikeNumber(scoreboard))!.TeamsSwapped;
        return Logic(scoreboard).CurrentState().CurrPlayer != (swapped ? 2 - t : t - 1);
    }

    /// <summary>Runs a stage strike action, recording which team's page did it.</summary>
    T Act<T>(int scoreboard, JsonNode? team, Func<StageStrikeLogic, T> action)
    {
        var logic = Logic(scoreboard);
        logic.Actor = TeamNumber(team);
        try { return action(logic); }
        finally { logic.Actor = null; }
    }

    static readonly Reply NotYourTurnReply = new("NOT_YOUR_TURN", 409);

    public override object? Ruleset(JsonNode? scoreboard)
    {
        var data = new JsonObject { ["basedir"] = app.Root };
        if (app.Scoreboards.Count < 1)
        {
            data["ruleset"] = app.State.Get("score.ruleset")?.DeepClone() ?? new JsonObject();
            return data;
        }
        // The page may still ask for a scoreboard that was removed
        var n = scoreboard is not null && int.TryParse(Json.PyText(scoreboard), out var asked) && app.Scoreboards.Get(asked) is not null ? asked : 1;
        var s = $"score.{n}";
        JsonNode? Get(string key) => app.State.Get(key)?.DeepClone();

        data["scoreboard"] = n;
        data["scoreboards"] = new JsonArray([.. app.Scoreboards.Numbers.Select(i => (JsonNode)new JsonObject { ["number"] = i, ["name"] = app.Scoreboards.Name(i) })]);
        data["ruleset"] = Rulesets.Truthy(app.State.Get($"{s}.ruleset")) ? Get($"{s}.ruleset") : Get("score.ruleset") ?? new JsonObject();
        data["game"] = Get("game.codename");
        // Whether the page opens the character select once a game's winner is reported
        data["ask_characters"] = app.Settings.Get("general.stage_strike_ask_characters", (JsonNode?)true)?.DeepClone();

        var sb = app.Scoreboards.Get(n)!;
        data["characters_per_player"] = sb.CharactersPerPlayer;
        data["players_per_team"] = sb.PlayersPerTeam;

        int[] teams = sb.TeamsSwapped ? [2, 1] : [1, 2];
        var teamList = new JsonArray(null, null);
        for (var i = 0; i < 2; i++)
        {
            var t = teams[i];
            var team = $"{s}.team.{i + 1}";
            var players = app.State.Get($"{team}.player") as JsonObject ?? [];
            data[$"p{t}"] = Rulesets.Truthy(app.State.Get($"{team}.teamName")) ? Get($"{team}.teamName")
                : string.Join(" / ", players.Select(p => p.Value?["name"]).Where(Rulesets.Truthy).Select(Json.PyText));
            // Country code of the first player on this team (for per-player language)
            data[$"p{t}_country"] = (app.State.Get($"{team}.player.1.country") as JsonObject)?["code"]?.DeepClone();

            // The team's players and their characters, for reporting characters. "team" is the team
            // number used by /scoreboard<n>-update-team-<team>-<player>
            var list = new JsonArray();
            foreach (var (key, node) in players.OrderBy(p => int.TryParse(p.Key, out var k) ? k : 0))
            {
                var player = node as JsonObject ?? [];
                var characters = new JsonArray();
                foreach (var (_, c) in (player["character"] as JsonObject ?? []).OrderBy(p => int.TryParse(p.Key, out var k) ? k : 0))
                {
                    if (c is JsonObject ch && (Rulesets.Truthy(ch["codename"]) || Rulesets.Truthy(ch["en_name"])))
                        characters.Add(new JsonObject
                        {
                            // en_name may be a skin's, as some skins are other characters
                            ["codename"] = ch["codename"]?.DeepClone(),
                            ["en_name"] = ch["en_name"]?.DeepClone(),
                            ["skin"] = Json.Number(ch["skin"]) is { } skin && skin >= 0 && skin == Math.Floor(skin) ? (int)skin : 0,
                        });
                    else characters.Add(null);
                }
                list.Add(new JsonObject
                {
                    ["player"] = int.TryParse(key, out var k) ? k : key,
                    ["name"] = Rulesets.Truthy(player["name"]) ? player["name"]!.DeepClone() : "",
                    ["team"] = Rulesets.Truthy(player["team"]) ? player["team"]!.DeepClone() : "",
                    ["characters"] = characters,
                });
            }
            teamList[t - 1] = new JsonObject
            {
                ["team"] = i + 1,
                ["name"] = Rulesets.Truthy(app.State.Get($"{team}.teamName")) ? Get($"{team}.teamName") : "",
                ["color"] = Get($"{team}.color"),
                ["players"] = list,
            };
        }
        data["teams"] = teamList;

        data["best_of"] = Get($"{s}.best_of");
        data["match"] = Get($"{s}.match");
        data["phase"] = Get($"{s}.phase");
        data["state"] = Get($"{s}.stage_strike") ?? new JsonObject();

        // The score, and who already picked their characters for it on the character select page
        var logic = Stage.GetLogic(n);
        var score = logic.CurrentScore();
        data["score"] = new JsonArray([.. score.Select(x => (JsonNode)x)]);
        data["character_lock"] = logic.CharacterLockState(score);
        return data;
    }

    public override object? StageClicked(JsonObject body, int scoreboard, JsonNode? team)
    {
        if (NotYourTurn(scoreboard, team)) return NotYourTurnReply;
        Act(scoreboard, team, logic => { logic.StageClicked(body["codename"] is { } c ? Json.PyText(c) : null); return 0; });
        return "OK";
    }

    public override object? ConfirmClicked(int scoreboard, JsonNode? team)
    {
        if (NotYourTurn(scoreboard, team)) return NotYourTurnReply;
        Act(scoreboard, team, logic => { logic.ConfirmClicked(); return 0; });
        return "OK";
    }

    /// <summary>A page for one team only sends its own picks.</summary>
    static JsonObject CharacterPicks(JsonObject body, int? team)
    {
        var picks = body["characters"] as JsonObject ?? [];
        if (team is { } t) return new() { [t.ToString()] = picks[t.ToString()] is { } p && Rulesets.Truthy(p) ? p.DeepClone() : new JsonObject() };
        return picks.DeepClone().AsObject();
    }

    /// <summary>Puts the picks on the scoreboard, once every team sent theirs.</summary>
    void ApplyCharacters(StageStrikeLogic logic, Dictionary<int, JsonNode?>? ready)
    {
        if (ready is null || ready.Count == 0) return;
        var game = app.State.Get("game.codename") is { } g ? Json.PyText(g) : "None";
        foreach (var (t, players) in ready)
            foreach (var (p, characters) in players as JsonObject ?? [])
                SetTeamData(logic.ScoreboardNumber, t, int.Parse(p), new JsonObject
                {
                    ["mains"] = new JsonObject
                    {
                        [game] = new JsonArray([.. (characters as JsonArray ?? []).Where(Rulesets.Truthy).Select(c => c!.DeepClone())]),
                    },
                });
        logic.ExportState();
    }

    public override object? ReportCharacters(JsonObject body, int scoreboard, JsonNode? team)
    {
        var logic = Logic(scoreboard);
        var t = TeamNumber(team);
        ApplyCharacters(logic, logic.ReportCharacters(CharacterPicks(body, t), t));
        return "OK";
    }

    public override object? CharacterSelectReport(JsonObject body, int scoreboard, JsonNode? team)
    {
        var logic = Logic(scoreboard);
        var t = TeamNumber(team);
        var (accepted, ready) = logic.SelectCharacters(CharacterPicks(body, t), t);
        if (!accepted) return new Reply("ALREADY_PICKED", 409);
        ApplyCharacters(logic, ready);
        return "OK";
    }

    public override object? RpsWin(JsonNode? winner, int scoreboard, JsonNode? team)
    {
        var w = WholeNumber(winner);
        Act(scoreboard, team, logic => { logic.RpsResult(w); return 0; });
        return "OK";
    }

    /// <summary>A game's winner. From a team's page, it waits for the other team to report the
    /// same winner (-1 takes the report back).</summary>
    public override object? MatchWin(JsonNode? winner, int scoreboard, JsonNode? team)
    {
        var w = WholeNumber(winner);
        var t = TeamNumber(team);
        if (!Act(scoreboard, team, logic => logic.ReportWinner(w, t))) return "WAITING_FOR_OTHER_TEAM";
        UpdateScore(scoreboard);
        return "OK";
    }

    public override object? SetGentlemans(JsonNode? value, int scoreboard, JsonNode? team)
    {
        // It clears the game's strikes, so a team's page can't do it on the other team's turn
        if (NotYourTurn(scoreboard, team)) return NotYourTurnReply;
        Act(scoreboard, team, logic => { logic.SetGentlemans(Rulesets.Truthy(value)); return 0; });
        return "OK";
    }

    public override object? StageStrikeUndo(int scoreboard, JsonNode? team)
    {
        var logic = Logic(scoreboard);
        if (!logic.CanUndo(TeamNumber(team))) return new Reply("NOT_YOUR_ACTION", 409);
        logic.Undo();
        UpdateScore(scoreboard);
        return "OK";
    }

    public override object? StageStrikeRedo(int scoreboard, JsonNode? team)
    {
        var logic = Logic(scoreboard);
        if (!logic.CanRedo(TeamNumber(team))) return new Reply("NOT_YOUR_ACTION", 409);
        logic.Redo();
        UpdateScore(scoreboard);
        return "OK";
    }

    public override object? Reset(int scoreboard, JsonNode? team)
    {
        // Restarting the whole set is left to the page for both teams
        if (TeamNumber(team) is not null) return new Reply("NOT_ALLOWED", 403);
        Logic(scoreboard).Initialize();
        UpdateScore(scoreboard);
        var sb = app.Scoreboards.Get(scoreboard)!;
        for (var i = 0; i < sb.Games.Games.Count; i++) sb.Games.SetStage(i, null);
        sb.GamesEdited();
        return "OK";
    }

    /// <summary>The scoreboard's score from the games each player won, unless turned off.</summary>
    void UpdateScore(int scoreboard)
    {
        if (!Rulesets.Truthy(app.Settings.Get("general.control_score_from_stage_strike", (JsonNode?)true))) return;
        var won = Logic(scoreboard).CurrentState().StagesWon;
        app.Scoreboards.Get(scoreboard)!.SetScore(won[0].Count, won[1].Count);
    }
}
