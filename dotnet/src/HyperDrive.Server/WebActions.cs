using System.Reflection;
using System.Text.Json.Nodes;

namespace HyperDrive.Server;

/// <summary>An action can't be done as asked; Status is the HTTP status that tells why.</summary>
public class ActionError(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>An answer with its HTTP status. Over socket.io it's sent as two arguments.</summary>
public sealed record Reply(object? Body, int Status = 200);

/// <summary>
/// What the web server asks of the program, one method per action of <see cref="ActionRegistry"/>
/// (WebServerActions.py). An action returns a string (HTML), a JsonNode or other object (JSON), a
/// <see cref="Reply"/> or null, and throws <see cref="ActionError"/> when it can't be done as asked.
/// Untyped parameters are what the client sent, as JSON.
/// </summary>
public interface IWebActions
{
    /// <summary>How many scoreboards there are (scoreboard numbers are 1 to this).</summary>
    int ScoreboardCount { get; }

    // Stage striking (team: "1", "2" or null for pages that strike for both)
    object? Ruleset(JsonNode? scoreboard);
    object? StageClicked(JsonObject body, int scoreboard, JsonNode? team);
    object? ConfirmClicked(int scoreboard, JsonNode? team);
    object? ReportCharacters(JsonObject body, int scoreboard, JsonNode? team);
    object? CharacterSelectReport(JsonObject body, int scoreboard, JsonNode? team);
    object? RpsWin(JsonNode? winner, int scoreboard, JsonNode? team);
    object? MatchWin(JsonNode? winner, int scoreboard, JsonNode? team);
    object? SetGentlemans(JsonNode? value, int scoreboard, JsonNode? team);
    object? StageStrikeUndo(int scoreboard, JsonNode? team);
    object? StageStrikeRedo(int scoreboard, JsonNode? team);
    object? Reset(int scoreboard, JsonNode? team);

    // Score and teams
    object? PostScore(int scoreboard, JsonObject body);
    object? TeamScoreup(int scoreboard, int team);
    object? TeamScoredown(int scoreboard, int team);
    object? TeamColor(int scoreboard, int team, string color);
    object? TeamInfo(int scoreboard, int team, JsonObject body);

    // Crew/team battle
    object? TeamBattleScoreup(JsonNode? team);
    object? TeamBattleScoredown(JsonNode? team);
    object? TeamBattleNextPlayer(JsonNode? team);
    object? TeamBattleSetActive(JsonNode? team, JsonNode? player);
    object? TeamBattleResetStocks();
    object? TeamBattleReset();
    object? GetTeamBattle();

    // Scoreboard data
    object? GetScoreboard(int scoreboard);
    object? SetRoute(int scoreboard, int? bestOf, JsonNode? phase, JsonNode? match, int? players,
        int? characters, bool? losers, JsonNode? team);
    object? SetTeamData(int scoreboard, int team, int player, JsonObject body);
    object? SetCommentaryData(int commentator, JsonObject body);
    object? SetGame(JsonObject body);

    // Games and characters
    object? GetGames();
    object? GetCurrentGame();
    object? GetMatchNames();
    object? GetCharacters();
    object? GetVariants();

    // Swapping and loading sets
    object? SwapTeams(int scoreboard);
    object? GetSwap(int scoreboard);
    object? OpenSets(int scoreboard);
    object? PullStreamSet(int scoreboard);

    // Player stats (player: "1", "2" or "both")
    object? StatsRecentSets(int scoreboard);
    object? StatsUpsetFactor(int scoreboard);
    object? StatsLastSets(int scoreboard, JsonNode? player);
    object? StatsHistorySets(int scoreboard, JsonNode? player);
    object? StatsRefresh(int scoreboard);
    object? CommentaryPreview(JsonObject body);

    // Resetting
    object? ResetScores(int scoreboard);
    object? ResetMatch(int scoreboard);
    object? ResetPlayers(int scoreboard);
    object? ClearAll(int scoreboard);

    // Sets and commentators
    object? GetSets(bool getFinished);
    object? GetMatch(int setId);
    object? GetComms();
    object? LoadSet(int scoreboard, JsonNode? set, bool noMains);
    object? GetSet(int scoreboard);

    // Player database, bracket, stream queue
    object? GetPlayerDb();
    object? UpdateBracket();
    object? UpdateBracketSets();
    object? StreamQueue();
    object? StreamQueueRefresh();
    object? StreamQueueLoadNext(JsonNode? stream, JsonNode? scoreboard);

    // Bracket focus
    object? BracketFocus(JsonNode? channel);
    object? BracketFocusSet(JsonObject body, JsonNode? channel);

    // Display controls (action: show, hide, toggle, or null to ask whether it's shown)
    object? DisplayState();
    object? DisplayAll(JsonNode? action);
    object? Display(JsonNode? kind, JsonNode? name, JsonNode? action);
    object? DisplayRegister(JsonNode? groups);

    // Loading players from tags
    object? LoadPlayerFromTag(int scoreboard, string? tag, int team, int player, bool noMains);
    object? LoadCommentatorFromTag(int commentator, string? tag, bool noMains);

    // Tournament, states and stages
    object? LoadTournament(JsonNode? url);
    object? GetTournamentEvents(JsonNode? url);
    object? GetStates(JsonNode? countryCode);
    object? SetCurrentStage(int scoreboard, JsonNode? codename);
}

/// <summary>Runs the actions that use the GUI on its thread (WebActionRegistry's gui=True).</summary>
public interface IUiDispatcher
{
    /// <summary>Runs fn on the UI thread and returns its result; throws TimeoutException when
    /// the UI thread doesn't get to it within timeout.</summary>
    object? Invoke(Func<object?> fn, TimeSpan timeout);
}

/// <summary>Runs on the caller's thread: for a program without a UI thread.</summary>
public sealed class InlineDispatcher : IUiDispatcher
{
    public object? Invoke(Func<object?> fn, TimeSpan timeout) => fn();
}

/// <summary>
/// Implements any of the server's interfaces until the program behind it is migrated: every member
/// throws ActionError NOT_MIGRATED (501).
/// </summary>
public class NotMigrated : DispatchProxy
{
    public static T Create<T>() where T : class => Create<T, NotMigrated>();

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        throw new ActionError($"NOT_MIGRATED: {method?.Name.Replace("get_", "")} isn't available in the C# server yet", 501);
}
