// Generated from the server's interface: every member answers 501 NOT_MIGRATED until a panel
// overrides it in its own part of the partial class that derives from this one.
using System.Text.Json.Nodes;
using HyperDrive.Server;

namespace HyperDrive.App.Web;

/// <summary>IWebActions, with each action overridable.</summary>
public abstract class WebActionsBase : IWebActions
{
    protected static ActionError NotMigrated(string name) =>
        new($"NOT_MIGRATED: {name} isn't available in the C# app yet", 501);

    public virtual int ScoreboardCount => throw NotMigrated(nameof(ScoreboardCount));
    public virtual object? Ruleset(JsonNode? scoreboard) => throw NotMigrated(nameof(Ruleset));
    public virtual object? StageClicked(JsonObject body, int scoreboard, JsonNode? team) => throw NotMigrated(nameof(StageClicked));
    public virtual object? ConfirmClicked(int scoreboard, JsonNode? team) => throw NotMigrated(nameof(ConfirmClicked));
    public virtual object? ReportCharacters(JsonObject body, int scoreboard, JsonNode? team) => throw NotMigrated(nameof(ReportCharacters));
    public virtual object? CharacterSelectReport(JsonObject body, int scoreboard, JsonNode? team) => throw NotMigrated(nameof(CharacterSelectReport));
    public virtual object? RpsWin(JsonNode? winner, int scoreboard, JsonNode? team) => throw NotMigrated(nameof(RpsWin));
    public virtual object? MatchWin(JsonNode? winner, int scoreboard, JsonNode? team) => throw NotMigrated(nameof(MatchWin));
    public virtual object? SetGentlemans(JsonNode? value, int scoreboard, JsonNode? team) => throw NotMigrated(nameof(SetGentlemans));
    public virtual object? StageStrikeUndo(int scoreboard, JsonNode? team) => throw NotMigrated(nameof(StageStrikeUndo));
    public virtual object? StageStrikeRedo(int scoreboard, JsonNode? team) => throw NotMigrated(nameof(StageStrikeRedo));
    public virtual object? Reset(int scoreboard, JsonNode? team) => throw NotMigrated(nameof(Reset));
    public virtual object? PostScore(int scoreboard, JsonObject body) => throw NotMigrated(nameof(PostScore));
    public virtual object? TeamScoreup(int scoreboard, int team) => throw NotMigrated(nameof(TeamScoreup));
    public virtual object? TeamScoredown(int scoreboard, int team) => throw NotMigrated(nameof(TeamScoredown));
    public virtual object? TeamColor(int scoreboard, int team, string color) => throw NotMigrated(nameof(TeamColor));
    public virtual object? TeamInfo(int scoreboard, int team, JsonObject body) => throw NotMigrated(nameof(TeamInfo));
    public virtual object? TeamBattleScoreup(JsonNode? team) => throw NotMigrated(nameof(TeamBattleScoreup));
    public virtual object? TeamBattleScoredown(JsonNode? team) => throw NotMigrated(nameof(TeamBattleScoredown));
    public virtual object? TeamBattleNextPlayer(JsonNode? team) => throw NotMigrated(nameof(TeamBattleNextPlayer));
    public virtual object? TeamBattleSetActive(JsonNode? team, JsonNode? player) => throw NotMigrated(nameof(TeamBattleSetActive));
    public virtual object? TeamBattleResetStocks() => throw NotMigrated(nameof(TeamBattleResetStocks));
    public virtual object? TeamBattleReset() => throw NotMigrated(nameof(TeamBattleReset));
    public virtual object? GetTeamBattle() => throw NotMigrated(nameof(GetTeamBattle));
    public virtual object? GetScoreboard(int scoreboard) => throw NotMigrated(nameof(GetScoreboard));
    public virtual object? SetRoute(int scoreboard, int? bestOf, JsonNode? phase, JsonNode? match, int? players, int? characters, bool? losers, JsonNode? team) => throw NotMigrated(nameof(SetRoute));
    public virtual object? SetTeamData(int scoreboard, int team, int player, JsonObject body) => throw NotMigrated(nameof(SetTeamData));
    public virtual object? SetCommentaryData(int commentator, JsonObject body) => throw NotMigrated(nameof(SetCommentaryData));
    public virtual object? SetGame(JsonObject body) => throw NotMigrated(nameof(SetGame));
    public virtual object? GetGames() => throw NotMigrated(nameof(GetGames));
    public virtual object? GetCurrentGame() => throw NotMigrated(nameof(GetCurrentGame));
    public virtual object? GetMatchNames() => throw NotMigrated(nameof(GetMatchNames));
    public virtual object? GetCharacters() => throw NotMigrated(nameof(GetCharacters));
    public virtual object? GetVariants() => throw NotMigrated(nameof(GetVariants));
    public virtual object? SwapTeams(int scoreboard) => throw NotMigrated(nameof(SwapTeams));
    public virtual object? GetSwap(int scoreboard) => throw NotMigrated(nameof(GetSwap));
    public virtual object? OpenSets(int scoreboard) => throw NotMigrated(nameof(OpenSets));
    public virtual object? PullStreamSet(int scoreboard) => throw NotMigrated(nameof(PullStreamSet));
    public virtual object? StatsRecentSets(int scoreboard) => throw NotMigrated(nameof(StatsRecentSets));
    public virtual object? StatsUpsetFactor(int scoreboard) => throw NotMigrated(nameof(StatsUpsetFactor));
    public virtual object? StatsLastSets(int scoreboard, JsonNode? player) => throw NotMigrated(nameof(StatsLastSets));
    public virtual object? StatsHistorySets(int scoreboard, JsonNode? player) => throw NotMigrated(nameof(StatsHistorySets));
    public virtual object? StatsRefresh(int scoreboard) => throw NotMigrated(nameof(StatsRefresh));
    public virtual object? CommentaryPreview(JsonObject body) => throw NotMigrated(nameof(CommentaryPreview));
    public virtual object? ResetScores(int scoreboard) => throw NotMigrated(nameof(ResetScores));
    public virtual object? ResetMatch(int scoreboard) => throw NotMigrated(nameof(ResetMatch));
    public virtual object? ResetPlayers(int scoreboard) => throw NotMigrated(nameof(ResetPlayers));
    public virtual object? ClearAll(int scoreboard) => throw NotMigrated(nameof(ClearAll));
    public virtual object? GetSets(bool getFinished) => throw NotMigrated(nameof(GetSets));
    public virtual object? GetMatch(int setId) => throw NotMigrated(nameof(GetMatch));
    public virtual object? GetComms() => throw NotMigrated(nameof(GetComms));
    public virtual object? LoadSet(int scoreboard, JsonNode? set, bool noMains) => throw NotMigrated(nameof(LoadSet));
    public virtual object? GetSet(int scoreboard) => throw NotMigrated(nameof(GetSet));
    public virtual object? GetPlayerDb() => throw NotMigrated(nameof(GetPlayerDb));
    public virtual object? UpdateBracket() => throw NotMigrated(nameof(UpdateBracket));
    public virtual object? UpdateBracketSets() => throw NotMigrated(nameof(UpdateBracketSets));
    public virtual object? StreamQueue() => throw NotMigrated(nameof(StreamQueue));
    public virtual object? StreamQueueRefresh() => throw NotMigrated(nameof(StreamQueueRefresh));
    public virtual object? StreamQueueLoadNext(JsonNode? stream, JsonNode? scoreboard) => throw NotMigrated(nameof(StreamQueueLoadNext));
    public virtual object? BracketFocus(JsonNode? channel) => throw NotMigrated(nameof(BracketFocus));
    public virtual object? BracketFocusSet(JsonObject body, JsonNode? channel) => throw NotMigrated(nameof(BracketFocusSet));
    public virtual object? DisplayState() => throw NotMigrated(nameof(DisplayState));
    public virtual object? DisplayAll(JsonNode? action) => throw NotMigrated(nameof(DisplayAll));
    public virtual object? Display(JsonNode? kind, JsonNode? name, JsonNode? action) => throw NotMigrated(nameof(Display));
    public virtual object? DisplayRegister(JsonNode? groups) => throw NotMigrated(nameof(DisplayRegister));
    public virtual object? LoadPlayerFromTag(int scoreboard, string? tag, int team, int player, bool noMains) => throw NotMigrated(nameof(LoadPlayerFromTag));
    public virtual object? LoadCommentatorFromTag(int commentator, string? tag, bool noMains) => throw NotMigrated(nameof(LoadCommentatorFromTag));
    public virtual object? LoadTournament(JsonNode? url) => throw NotMigrated(nameof(LoadTournament));
    public virtual object? GetTournamentEvents(JsonNode? url) => throw NotMigrated(nameof(GetTournamentEvents));
    public virtual object? GetStates(JsonNode? countryCode) => throw NotMigrated(nameof(GetStates));
    public virtual object? SetCurrentStage(int scoreboard, JsonNode? codename) => throw NotMigrated(nameof(SetCurrentStage));
}

/// <summary>IDashboardActions, with each action overridable.</summary>
public abstract class DashboardActionsBase : IDashboardActions
{
    protected static ActionError NotMigrated(string name) =>
        new($"NOT_MIGRATED: {name} isn't available in the C# app yet", 501);

    public virtual object? Theme() => throw NotMigrated(nameof(Theme));
    public virtual object? Status() => throw NotMigrated(nameof(Status));
    public virtual object? TournamentEvents(string? url) => throw NotMigrated(nameof(TournamentEvents));
    public virtual object? UnloadTournament() => throw NotMigrated(nameof(UnloadTournament));
    public virtual object? RepullEntrants() => throw NotMigrated(nameof(RepullEntrants));
    public virtual object? CompletedSetsAuto(JsonNode? enabled) => throw NotMigrated(nameof(CompletedSetsAuto));
    public virtual object? CompletedSetsPull() => throw NotMigrated(nameof(CompletedSetsPull));
    public virtual object? ScoreboardAmount(int change) => throw NotMigrated(nameof(ScoreboardAmount));
    public virtual object? ScoreboardName(string number, JsonNode? name) => throw NotMigrated(nameof(ScoreboardName));
    public virtual object? ScoreboardStopTracking(string number) => throw NotMigrated(nameof(ScoreboardStopTracking));
    public virtual object? DisplayAddGroup(JsonNode? name) => throw NotMigrated(nameof(DisplayAddGroup));
    public virtual object? DisplayRemoveGroup(string name) => throw NotMigrated(nameof(DisplayRemoveGroup));
    public virtual object? DisplayRefreshFolders() => throw NotMigrated(nameof(DisplayRefreshFolders));
    public virtual object? StreamQueueOptions() => throw NotMigrated(nameof(StreamQueueOptions));
    public virtual object? StreamQueueSetOptions(JsonObject body) => throw NotMigrated(nameof(StreamQueueSetOptions));
    public virtual object? StreamQueueRefresh() => throw NotMigrated(nameof(StreamQueueRefresh));
    public virtual object? StreamQueueAddStream(JsonNode? name) => throw NotMigrated(nameof(StreamQueueAddStream));
    public virtual object? StreamQueueRemoveStream(string name) => throw NotMigrated(nameof(StreamQueueRemoveStream));
    public virtual object? StreamQueueSetScoreboard(string name, JsonNode? scoreboard) => throw NotMigrated(nameof(StreamQueueSetScoreboard));
    public virtual object? StreamQueueEdit(string name, string action, JsonObject body) => throw NotMigrated(nameof(StreamQueueEdit));
    public virtual object? TournamentInfoSet(JsonObject body) => throw NotMigrated(nameof(TournamentInfoSet));
    public virtual object? TournamentInfoAction(string action) => throw NotMigrated(nameof(TournamentInfoAction));
    public virtual object? CommentaryOptions() => throw NotMigrated(nameof(CommentaryOptions));
    public virtual object? CommentarySetOptions(JsonObject body) => throw NotMigrated(nameof(CommentarySetOptions));
    public virtual object? PlayerListOptions() => throw NotMigrated(nameof(PlayerListOptions));
    public virtual object? PlayerListSetOptions(JsonObject body) => throw NotMigrated(nameof(PlayerListSetOptions));
    public virtual object? PlayerListLoadStandings() => throw NotMigrated(nameof(PlayerListLoadStandings));
    public virtual object? PlayerListSetSlot(string number, JsonObject body) => throw NotMigrated(nameof(PlayerListSetSlot));
    public virtual object? PlayerListSetPlayer(string number, string player, JsonObject body) => throw NotMigrated(nameof(PlayerListSetPlayer));
    public virtual object? PlayerListResults(string? mode) => throw NotMigrated(nameof(PlayerListResults));
    public virtual object? PlayerListSetResultsOptions(JsonObject body) => throw NotMigrated(nameof(PlayerListSetResultsOptions));
    public virtual object? TeamBattleOptions() => throw NotMigrated(nameof(TeamBattleOptions));
    public virtual object? TeamBattleSetOptions(JsonObject body) => throw NotMigrated(nameof(TeamBattleSetOptions));
    public virtual object? TeamBattleSetTeam(string team, JsonObject body) => throw NotMigrated(nameof(TeamBattleSetTeam));
    public virtual object? TeamBattleSetPlayer(string team, string player, JsonObject body) => throw NotMigrated(nameof(TeamBattleSetPlayer));
    public virtual object? BracketOptions() => throw NotMigrated(nameof(BracketOptions));
    public virtual object? BracketSetChannel(string name, JsonObject body) => throw NotMigrated(nameof(BracketSetChannel));
    public virtual object? BracketUpdateSets() => throw NotMigrated(nameof(BracketUpdateSets));
    public virtual object? BracketAutoUpdate(JsonNode? enabled) => throw NotMigrated(nameof(BracketAutoUpdate));
    public virtual object? BracketLoad(JsonNode? phase, JsonNode? group) => throw NotMigrated(nameof(BracketLoad));
}
