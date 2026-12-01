using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperDrive.Core;

namespace HyperDrive.Server;

/// <summary>A request's parameters: from the path, the query string and the JSON body. A
/// socket.io message only has a body.</summary>
public sealed record Source(
    IReadOnlyDictionary<string, string?> Path, IReadOnlyDictionary<string, string?> Query, JsonObject Body)
{
    static readonly Dictionary<string, string?> None = [];

    public static Source Socket(JsonNode? message) => new(None, None, Json.ParseObject(message));
}

/// <summary>Turns what the client sent into what the action gets, or throws ActionError.</summary>
public delegate object? Parser(IWebActions actions, JsonNode value);

/// <summary>A parameter, read by name from the path, the query string or the body; or the
/// whole body. Null (missing) takes the default.</summary>
public sealed record Param(string Name, string? PathKey = null, string[]? QueryKeys = null,
    string[]? BodyKeys = null, bool Whole = false, Parser? Parse = null, JsonNode? Default = null,
    bool Required = false)
{
    public object? Read(IWebActions actions, Source source)
    {
        if (Whole) return source.Body;
        var value = Find(source) ?? Default?.DeepClone();
        if (value is null)
            return Required ? throw new ActionError($"{Name} not specified") : null;
        return Parse is null ? value : Parse(actions, value);
    }

    JsonNode? Find(Source s)
    {
        if (PathKey is not null && s.Path.GetValueOrDefault(PathKey) is { } p) return p;
        foreach (var key in QueryKeys ?? [])
            if (s.Query.GetValueOrDefault(key) is { } q) return q;
        foreach (var key in BodyKeys ?? [])
            if (s.Body[key] is { } b) return b.DeepClone();
        return null;
    }
}

public sealed record Route(string Path, params string[] Methods);

/// <summary>An action: the IWebActions method it calls with its parameters, whether that runs on
/// the UI thread, and how clients reach it (its HTTP routes and its socket.io event, answered
/// with the Replies events: the same one unless given).</summary>
public sealed record WebAction(string Name, Param[] Params, Func<IWebActions, object?[], object?> Call,
    bool Gui = false, Route[]? Http = null, string? Socket = null, string[]? Replies = null, string Doc = "")
{
    public string[] ReplyEvents => Replies ?? (Socket is null ? [] : [Socket]);
}

/// <summary>The web server's actions, declared once (WebActionRegistry.py): the HTTP routes and
/// socket.io events are made from this table.</summary>
public static class ActionRegistry
{
    /// <summary>How long a request waits for the UI thread before it's answered with 503.</summary>
    public static readonly TimeSpan GuiTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Runs an action for a client. Parameters are checked before anything changes.</summary>
    public static object? Run(IWebActions actions, IUiDispatcher ui, WebAction action, Source source)
    {
        var args = action.Params.Select(p => p.Read(actions, source)).ToArray();
        if (!action.Gui) return action.Call(actions, args);
        try { return ui.Invoke(() => action.Call(actions, args), GuiTimeout); }
        catch (TimeoutException) { throw new ActionError("GUI_BUSY", 503); }
    }

    // =====================================================
    // PARAMETER TYPES
    // =====================================================
    static string Text(JsonNode v) => Json.PyText(v);

    /// <summary>The number of an existing scoreboard (404 otherwise).</summary>
    static object? Scoreboard(IWebActions a, JsonNode v)
    {
        var count = a.ScoreboardCount;
        if (count < 1) throw new ActionError("No scoreboard available", 503);
        var text = Text(v) == "" ? "1" : Text(v);
        var isInt = v.GetValueKind() is JsonValueKind.Number or JsonValueKind.String && text.All(char.IsAsciiDigit);
        if (isInt && int.TryParse(text, out var n) && n >= 1 && n <= count) return n;
        throw new ActionError($"Scoreboard {text} not found", 404);
    }

    static object? Team(IWebActions a, JsonNode v) =>
        Text(v) is "1" or "2" ? int.Parse(Text(v)) : throw new ActionError("team must be 1 or 2");

    static object? WholeNumber(IWebActions a, JsonNode v)
    {
        var kind = v.GetValueKind();
        if ((kind == JsonValueKind.String || (kind == JsonValueKind.Number && v.AsValue().TryGetValue(out long _)))
            && int.TryParse(Text(v).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
            return n;
        throw new ActionError($"{Text(v)} is not a whole number");
    }

    /// <summary>True when the parameter is there, whatever its value (?no-mains), but false.</summary>
    static object? Flag(IWebActions a, JsonNode v) => v.GetValueKind() != JsonValueKind.False;

    static object? Bool(IWebActions a, JsonNode v) => v.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => !Text(v).Equals("false", StringComparison.OrdinalIgnoreCase),
    };

    static object? HexColor(IWebActions a, JsonNode v) => "#" + Text(v);
    static object? Tag(IWebActions a, JsonNode v) => WebUtility.HtmlDecode(Text(v));

    // =====================================================
    // PARAMETERS
    // =====================================================
    static Param InPath(string name, Parser? parse = null, bool required = false) =>
        new(name, PathKey: name, BodyKeys: [name], Parse: parse, Required: required);

    static Param InQuery(string name, string[]? aliases = null, Parser? parse = null, JsonNode? fallback = null) =>
        new(name, QueryKeys: [name, .. aliases ?? []], BodyKeys: [name, .. aliases ?? []], Parse: parse, Default: fallback);

    static Param InBody(string name, Parser? parse = null, JsonNode? fallback = null) =>
        new(name, BodyKeys: [name], Parse: parse, Default: fallback);

    static readonly Param Body = new("body", Whole: true);
    // /scoreboard<N>-..., or "scoreboardNumber" in a socket message (1 without)
    static readonly Param SB = new("scoreboard", PathKey: "scoreboardNumber", BodyKeys: ["scoreboardNumber"], Parse: Scoreboard, Default: 1);
    static readonly Param TeamP = InPath("team", Team, required: true);
    static readonly Param PlayerP = InPath("player", WholeNumber, required: true);
    // Stage striking: ?scoreboard=<n> or "scoreboardNumber", 1 without
    static readonly Param StrikeSB = new("scoreboard", QueryKeys: ["scoreboard"], BodyKeys: ["scoreboardNumber"], Parse: Scoreboard, Default: 1);
    // Pages for one team (?team=<1|2>) may only strike on their turn
    static readonly Param StrikeTeam = InQuery("team");
    static readonly Param Commentator = new("commentator", PathKey: "caster", BodyKeys: ["commentator"], Parse: WholeNumber, Required: true);
    static readonly Param NoMains = InQuery("no-mains", parse: Flag, fallback: false);

    // =====================================================
    // ACTIONS
    // =====================================================
    static Route GET(string path) => new(path, "GET");
    static Route POST(string path) => new(path, "POST");
    /// <summary>Works as a plain link (e.g. a Stream Deck's "open a website" button), and takes POST.</summary>
    static Route LINK(string path) => new(path, "GET", "POST");

    static int I(object? o) => (int)o!;
    static JsonNode? N(object? o) => (JsonNode?)o;
    static JsonObject B(object? o) => (JsonObject)o!;

    const string Sb = "/scoreboard{scoreboardNumber:seg}";

    public static readonly WebAction[] Actions =
    [
        // Stage striking
        new("ruleset", [new("scoreboard", QueryKeys: ["scoreboard"], BodyKeys: ["scoreboardNumber"], Default: 1)],
            (a, p) => a.Ruleset(N(p[0])), Gui: true, Http: [GET("/ruleset")], Socket: "ruleset",
            Doc: "The stage strike page's data: ruleset, teams, score and strikes"),
        new("stage_clicked", [Body, StrikeSB, StrikeTeam], (a, p) => a.StageClicked(B(p[0]), I(p[1]), N(p[2])),
            Gui: true, Http: [POST("/stage_strike_stage_clicked")], Socket: "stage_strike_stage_clicked"),
        new("confirm_clicked", [StrikeSB, StrikeTeam], (a, p) => a.ConfirmClicked(I(p[0]), N(p[1])),
            Gui: true, Http: [POST("/stage_strike_confirm_clicked")], Socket: "stage_strike_confirm_clicked"),
        new("report_characters", [Body, StrikeSB, StrikeTeam], (a, p) => a.ReportCharacters(B(p[0]), I(p[1]), N(p[2])),
            Gui: true, Http: [POST("/stage_strike_report_characters")], Socket: "stage_strike_report_characters",
            Doc: "Characters picked for the next game: {\"characters\": {team: {player: [[character, skin], ...]}}}"),
        new("character_select_report", [Body, StrikeSB, StrikeTeam], (a, p) => a.CharacterSelectReport(B(p[0]), I(p[1]), N(p[2])),
            Gui: true, Http: [POST("/character_select_report")],
            Doc: "The character select page's picks: like stage_strike_report_characters, but each team picks "
                + "once per score (409 ALREADY_PICKED until the score changes)"),
        new("rps_win", [InBody("winner"), StrikeSB, StrikeTeam], (a, p) => a.RpsWin(N(p[0]), I(p[1]), N(p[2])),
            Gui: true, Http: [POST("/stage_strike_rps_win")], Socket: "stage_strike_rps_win"),
        new("match_win", [InBody("winner"), StrikeSB, StrikeTeam], (a, p) => a.MatchWin(N(p[0]), I(p[1]), N(p[2])),
            Gui: true, Http: [POST("/stage_strike_match_win")], Socket: "stage_strike_match_win"),
        new("set_gentlemans", [InBody("value"), StrikeSB, StrikeTeam], (a, p) => a.SetGentlemans(N(p[0]), I(p[1]), N(p[2])),
            Gui: true, Http: [POST("/stage_strike_set_gentlemans")], Socket: "stage_strike_set_gentlemans"),
        new("stage_strike_undo", [StrikeSB, StrikeTeam], (a, p) => a.StageStrikeUndo(I(p[0]), N(p[1])),
            Gui: true, Http: [POST("/stage_strike_undo")], Socket: "stage_strike_undo"),
        new("stage_strike_redo", [StrikeSB, StrikeTeam], (a, p) => a.StageStrikeRedo(I(p[0]), N(p[1])),
            Gui: true, Http: [POST("/stage_strike_redo")], Socket: "stage_strike_redo"),
        new("reset", [StrikeSB, StrikeTeam], (a, p) => a.Reset(I(p[0]), N(p[1])),
            Gui: true, Http: [POST("/stage_strike_reset")], Socket: "stage_strike_reset"),

        // Scoreboard score and teams
        new("post_score", [InBody("scoreboard", Scoreboard, 1), Body], (a, p) => a.PostScore(I(p[0]), B(p[1])),
            Gui: true, Http: [POST("/score")], Socket: "score",
            Doc: "Sets the score, e.g. {\"scoreboard\": 1, \"team1score\": 2, \"team2score\": 0}"),
        new("team_scoreup", [SB, TeamP], (a, p) => a.TeamScoreup(I(p[0]), I(p[1])), Gui: true,
            Http: [LINK(Sb + "-team{team:seg}-scoreup")], Socket: "team_scoreup", Doc: "Ticks score of Team specified up by 1 point"),
        new("team_scoredown", [SB, TeamP], (a, p) => a.TeamScoredown(I(p[0]), I(p[1])), Gui: true,
            Http: [LINK(Sb + "-team{team:seg}-scoredown")], Socket: "team_scoredown", Doc: "Ticks score of Team specified down by 1 point"),
        new("team_color", [SB, TeamP, InPath("color", HexColor, required: true)], (a, p) => a.TeamColor(I(p[0]), I(p[1]), (string)p[2]!),
            Http: [LINK(Sb + "-team{team:seg}-color-{color:seg}")], Socket: "team_color", Doc: "Set color of team, as hex without the #"),
        new("team_info", [SB, TeamP, Body], (a, p) => a.TeamInfo(I(p[0]), I(p[1]), B(p[2])), Gui: true,
            Http: [POST(Sb + "-team{team:seg}-info")], Socket: "team_info",
            Doc: "Sets a team's name, losers state and/or color. "
                + "Ex. POST /scoreboard1-team2-info {\"name\": \"Team B\", \"losers\": true, \"color\": \"#2e89ff\"}"),

        // Crew/team battle
        new("team_battle_scoreup", [InPath("team")], (a, p) => a.TeamBattleScoreup(N(p[0])), Gui: true,
            Http: [LINK("/team-battle-team{team:seg}-scoreup")], Socket: "team_battle_scoreup",
            Doc: "A team scores: in Stock Pool the other team's active player loses a stock, "
                + "in First To the team's active player wins a game"),
        new("team_battle_scoredown", [InPath("team")], (a, p) => a.TeamBattleScoredown(N(p[0])), Gui: true,
            Http: [LINK("/team-battle-team{team:seg}-scoredown")], Socket: "team_battle_scoredown", Doc: "Undoes a team's last point"),
        new("team_battle_next_player", [InPath("team")], (a, p) => a.TeamBattleNextPlayer(N(p[0])), Gui: true,
            Http: [LINK("/team-battle-team{team:seg}-next-player")], Socket: "team_battle_next_player",
            Doc: "Makes the team's next player in line who isn't eliminated active"),
        new("team_battle_set_active", [InPath("team"), InPath("player")], (a, p) => a.TeamBattleSetActive(N(p[0]), N(p[1])), Gui: true,
            Http: [LINK("/team-battle-team{team:seg}-player{player:seg}-active")], Socket: "team_battle_set_active",
            Doc: "Makes a player active, by their number in the team (from 1)"),
        new("team_battle_reset_stocks", [], (a, p) => a.TeamBattleResetStocks(), Gui: true,
            Http: [LINK("/team-battle-reset-stocks")], Socket: "team_battle_reset_stocks", Doc: "Resets every player's stocks/games"),
        new("team_battle_reset", [], (a, p) => a.TeamBattleReset(), Gui: true,
            Http: [LINK("/team-battle-reset")], Socket: "team_battle_reset", Doc: "Clears the players and starts the battle over"),
        new("get_team_battle", [], (a, p) => a.GetTeamBattle(), Http: [GET("/team-battle-get")]),

        // Scoreboard data
        new("get_scoreboard", [SB], (a, p) => a.GetScoreboard(I(p[0])), Http: [GET(Sb + "-get")]),
        new("set_route",
            [SB, InQuery("best-of", ["best_of"], WholeNumber), InQuery("phase"), InQuery("match"),
             InQuery("players", parse: WholeNumber), InQuery("characters", parse: WholeNumber), InQuery("losers", parse: Bool), InQuery("team")],
            (a, p) => a.SetRoute(I(p[0]), (int?)p[1], N(p[2]), N(p[3]), (int?)p[4], (int?)p[5], (bool?)p[6], N(p[7])), Gui: true,
            Http: [LINK(Sb + "-set")], Socket: "set",
            Doc: "Sets any of the set's information. Ex. /scoreboard1-set?best-of=5&phase=Top 32&match=Winners Finals, "
                + "or losers=<true/false>&team=<team>"),
        new("set_team_data", [SB, TeamP, PlayerP, Body], (a, p) => a.SetTeamData(I(p[0]), I(p[1]), I(p[2]), B(p[3])),
            Http: [POST(Sb + "-update-team-{team:seg}-{player:seg}")], Socket: "update_team", Doc: "Set player data"),
        new("set_commentary_data", [Commentator, Body], (a, p) => a.SetCommentaryData(I(p[0]), B(p[1])),
            Http: [POST("/update-commentary-{caster}")], Socket: "update_commentary"),
        new("set_game", [Body], (a, p) => a.SetGame(B(p[0])), Http: [POST("/update-game")], Socket: "update_game",
            Doc: "Set game: {\"codename\": <game>, \"mods_active\": <bool>}"),

        // Games and characters
        new("get_games", [], (a, p) => a.GetGames(), Http: [GET("/games")], Socket: "games", Doc: "Get games"),
        // It used to be answered with get_current_game only
        new("get_current_game", [], (a, p) => a.GetCurrentGame(), Http: [GET("/current-game")], Socket: "current_game",
            Replies: ["current_game", "get_current_game"], Doc: "Get current game"),
        new("get_match_names", [], (a, p) => a.GetMatchNames(), Http: [GET("/match-names")], Socket: "match_names",
            Doc: "Get match and phase names"),
        new("get_characters", [], (a, p) => a.GetCharacters(), Gui: true, Http: [GET("/characters")], Socket: "characters",
            Doc: "Get characters"),
        new("get_variants", [], (a, p) => a.GetVariants(), Gui: true, Http: [GET("/variants")], Socket: "variants",
            Doc: "Get variants"),

        // Swapping and loading sets
        new("swap_teams", [SB], (a, p) => a.SwapTeams(I(p[0])), Http: [LINK(Sb + "-swap-teams")], Socket: "swap_teams", Doc: "Swaps teams"),
        new("get_swap", [SB], (a, p) => a.GetSwap(I(p[0])), Http: [GET(Sb + "-get-swap")], Socket: "get_swap",
            Doc: "Are the teams currently swapped?"),
        new("open_sets", [SB], (a, p) => a.OpenSets(I(p[0])), Http: [LINK(Sb + "-open-set")], Socket: "open_set",
            Doc: "Opens Set Selector Window"),
        new("pull_stream_set", [SB], (a, p) => a.PullStreamSet(I(p[0])), Http: [LINK(Sb + "-pull-stream")], Socket: "pull_stream",
            Doc: "Pulls Current Stream Set"),

        // Player stats
        new("stats_recent_sets", [SB], (a, p) => a.StatsRecentSets(I(p[0])), Http: [LINK(Sb + "-stats-recent-sets")],
            Socket: "stats_recent_sets", Doc: "Resubmits Call for Recent Sets"),
        new("stats_upset_factor", [SB], (a, p) => a.StatsUpsetFactor(I(p[0])), Http: [LINK(Sb + "-stats-upset-factor")],
            Socket: "stats_upset_factor", Doc: "Resubmits Call for Upset Factor"),
        new("stats_last_sets", [SB, InPath("player")], (a, p) => a.StatsLastSets(I(p[0]), N(p[1])),
            Http: [LINK(Sb + "-stats-last-sets-{player}")], Socket: "stats_last_sets",
            Doc: "Resubmits Call for Last Sets (player: 1, 2 or both)"),
        new("stats_history_sets", [SB, InPath("player")], (a, p) => a.StatsHistorySets(I(p[0]), N(p[1])), Gui: true,
            Http: [LINK(Sb + "-stats-history-sets-{player}")], Socket: "stats_history_sets",
            Doc: "Resubmits Call for History Sets (player: 1, 2 or both)"),
        new("stats_refresh", [SB], (a, p) => a.StatsRefresh(I(p[0])), Gui: true, Http: [LINK(Sb + "-stats-refresh")],
            Doc: "Gets all of the scoreboard's player stats again"),
        new("commentary_preview", [Body], (a, p) => a.CommentaryPreview(B(p[0])), Http: [POST("/commentary-preview")],
            Doc: "The players of a set that isn't on a scoreboard, for the commentary dashboard: "
                + "{\"teams\": [[player...], [player...]]}"),

        // Resetting
        new("reset_scores", [SB], (a, p) => a.ResetScores(I(p[0])), Gui: true, Http: [LINK(Sb + "-reset-scores")],
            Socket: "reset_scores", Doc: "Resets scores"),
        new("reset_match", [SB], (a, p) => a.ResetMatch(I(p[0])), Gui: true, Http: [LINK(Sb + "-reset-match")],
            Socket: "reset_match", Doc: "Resets scores, match, phase, and losers status"),
        new("reset_players", [SB], (a, p) => a.ResetPlayers(I(p[0])), Gui: true, Http: [LINK(Sb + "-reset-players")],
            Socket: "reset_players", Doc: "Resets the players"),
        new("clear_all", [SB], (a, p) => a.ClearAll(I(p[0])), Gui: true, Http: [LINK(Sb + "-clear-all")],
            Socket: "clear_all", Doc: "Resets all values"),

        // Sets and commentators
        new("get_sets", [InQuery("getFinished", parse: Flag, fallback: false)], (a, p) => a.GetSets((bool)p[0]!),
            Http: [GET("/get-sets")], Socket: "get_sets", Doc: "Get the sets to be played, or the finished ones with getFinished"),
        new("get_match", [InPath("setId", WholeNumber, required: true)], (a, p) => a.GetMatch(I(p[0])),
            Http: [GET("/get-match-{setId}")], Socket: "get_match", Doc: "Loads info on a match"),
        new("get_comms", [], (a, p) => a.GetComms(), Http: [GET("/get-comms")], Socket: "get_comms", Doc: "Get the commentators"),
        new("load_set", [SB, InQuery("set"), NoMains], (a, p) => a.LoadSet(I(p[0]), N(p[1]), (bool)p[2]!), Gui: true,
            Http: [LINK(Sb + "-load-set")], Socket: "load_set",
            Doc: "Loads a set remotely by providing a set ID to pull from the data provider"),
        new("get_set", [SB], (a, p) => a.GetSet(I(p[0])), Http: [GET(Sb + "-get-set")], Socket: "get_set",
            Doc: "The ID of the set loaded in the scoreboard"),

        // Player database
        new("get_playerdb", [], (a, p) => a.GetPlayerDb(), Http: [GET("/playerdb")], Socket: "playerdb"),

        // Bracket
        new("update_bracket", [], (a, p) => a.UpdateBracket(), Http: [LINK("/update-bracket")], Socket: "update_bracket",
            Doc: "Update bracket"),
        new("update_bracket_sets", [], (a, p) => a.UpdateBracketSets(), Gui: true, Http: [LINK("/update-bracket-sets")],
            Socket: "update_bracket_sets", Doc: "Update only the set results of the loaded bracket, keeping its players"),

        // Stream queue
        new("stream_queue", [], (a, p) => a.StreamQueue(), Gui: true, Http: [GET("/stream-queue")],
            Doc: "The stream queues, as sent to the layouts"),
        new("stream_queue_refresh", [], (a, p) => a.StreamQueueRefresh(), Gui: true, Http: [LINK("/stream-queue/refresh")]),
        new("stream_queue_load_next", [InQuery("stream"), InQuery("scoreboard")], (a, p) => a.StreamQueueLoadNext(N(p[0]), N(p[1])),
            Gui: true, Http: [LINK("/stream-queue/load-next")],
            Doc: "Loads a stream's next set into its scoreboard: /stream-queue/load-next?stream=<name> or ?scoreboard=<number>"),

        // Bracket focus, for a focus channel with ?channel=<name> ("main" without)
        new("bracket_focus", [InQuery("channel")], (a, p) => a.BracketFocus(N(p[0])), Gui: true,
            Http: [GET("/bracket-focus")], Socket: "bracket_focus", Doc: "What's in focus and what can be picked"),
        // A socket message has its channel in the request itself
        new("bracket_focus_set", [Body, new("channel", QueryKeys: ["channel"])], (a, p) => a.BracketFocusSet(B(p[0]), N(p[1])),
            Gui: true, Http: [POST("/bracket-focus")], Socket: "bracket_focus_set", Replies: ["bracket_focus"],
            Doc: "A focus request, e.g. {\"mode\": \"sets\", \"sets\": [\"m1\"]}, or {\"move\": 1} for the next round"),

        // Display controls, as links for a Stream Deck
        new("display_state", [], (a, p) => a.DisplayState(), Gui: true, Http: [GET("/display/state")], Socket: "display_state",
            Doc: "Everything that's shown or hidden"),
        new("display_all", [InPath("action")], (a, p) => a.DisplayAll(N(p[0])), Gui: true, Http: [LINK("/display/all/{action}")]),
        new("display", [InPath("kind"), InPath("name"), InPath("action")], (a, p) => a.Display(N(p[0]), N(p[1]), N(p[2])), Gui: true,
            Http: [GET("/display/{kind}/{name}"), LINK("/display/{kind}/{name}/{action}")],
            Doc: "A folder's or a group's layouts: /display/folder/<folder>/<action> and /display/group/<group>/<action>"),
        new("display_register", [InBody("groups")], (a, p) => a.DisplayRegister(N(p[0])), Gui: true,
            Socket: "display_register", Replies: [], Doc: "Layouts send the groups in their ?display= so they're listed"),

        // Loading players from tags
        new("load_player_from_tag", [SB, InQuery("tag", parse: Tag), TeamP, PlayerP, NoMains],
            (a, p) => a.LoadPlayerFromTag(I(p[0]), (string?)p[1], I(p[2]), I(p[3]), (bool)p[4]!), Gui: true,
            Http: [LINK(Sb + "-load-player-from-tag-{team:seg}-{player:seg}")], Socket: "load_player_from_tag",
            Doc: "Load player from tag"),
        new("load_commentator_from_tag", [Commentator, InQuery("tag", parse: Tag), NoMains],
            (a, p) => a.LoadCommentatorFromTag(I(p[0]), (string?)p[1], (bool)p[2]!),
            Http: [LINK("/load-commentator-from-tag-{caster}")], Socket: "load_commentator_from_tag"),

        // Tournament
        new("load_tournament", [InQuery("url")], (a, p) => a.LoadTournament(N(p[0])), Http: [LINK("/set-tournament")],
            Socket: "set_tournament", Doc: "Loads an event by its URL, or unloads the tournament without one"),
        new("get_tournament_events", [InQuery("url")], (a, p) => a.GetTournamentEvents(N(p[0])),
            Http: [GET("/tournament-events")], Socket: "get_tournament_events",
            Doc: "List a tournament's events, to pick one for set-tournament"),

        // States and stages (states is answered through the event's acknowledgement)
        new("get_states", [InQuery("countryCode")], (a, p) => a.GetStates(N(p[0])), Gui: true,
            Http: [GET("/states")], Socket: "states", Replies: []),
        new("set_current_stage", [SB, InBody("codename")], (a, p) => a.SetCurrentStage(I(p[0]), N(p[1])), Gui: true,
            Http: [POST(Sb + "-set-current-stage")], Socket: "set_current_stage",
            Doc: "Set the current ingame stage (selectedStage in stage_strike state)"),
    ];

    public static readonly IReadOnlyDictionary<string, WebAction> ByName = Actions.ToDictionary(a => a.Name);
}
