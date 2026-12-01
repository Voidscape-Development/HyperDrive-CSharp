using System.Text.Json.Nodes;
using HyperDrive.Core.Reporting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static HyperDrive.Core.Tournament.J;

namespace HyperDrive.Core.Helpers;

/// <summary>A stage strike ruleset (the Ruleset of ScoreboardStageWidget.py). Stages are the
/// game's stage objects, with their "codename".</summary>
public sealed class StageRuleset
{
    public string Name { get; set; } = "";
    public List<JsonObject> NeutralStages { get; set; } = [];
    public List<JsonObject> CounterpickStages { get; set; } = [];
    /// <summary>Best of ("3", "5"...) -> bans after game 1, when BanCount is 0.</summary>
    public Dictionary<string, int> BanByMaxGames { get; set; } = [];
    public bool UseDSR { get; set; }
    public bool UseMDSR { get; set; }
    public int BanCount { get; set; }
    public List<int> StrikeOrder { get; set; } = [];
    public string Videogame { get; set; } = "";
}

/// <summary>A step of the stage strike, kept in the history.</summary>
public sealed class StageStrikeState
{
    public int CurrGame;
    public int CurrPlayer = -1;
    public int CurrStep;
    public List<List<string?>> StrikedStages = [[]];
    public List<List<string?>> StrikedBy = [[], []];
    public List<List<string?>> StagesWon = [[], []];
    public List<string?> StagesPicked = [];
    public string? SelectedStage;
    public int LastWinner = -1;
    public JsonNode? BestOf;
    public bool Gentlemans;
    /// <summary>HyperDrive team number (1 or 2) of the page whose action made this state, null for
    /// HyperDrive itself or a page for both teams.</summary>
    public int? Actor;

    public StageStrikeState Clone()
    {
        var clone = (StageStrikeState)MemberwiseClone();
        clone.StrikedStages = [.. StrikedStages.Select(s => s.ToList())];
        clone.StrikedBy = [.. StrikedBy.Select(s => s.ToList())];
        clone.StagesWon = [.. StagesWon.Select(s => s.ToList())];
        clone.StagesPicked = [.. StagesPicked];
        clone.BestOf = BestOf?.DeepClone();
        return clone;
    }
}

/// <summary>
/// The stage strike rules and state of a scoreboard, exported to score.&lt;n&gt;.stage_strike
/// (StageStrikeLogic.py). Python reached the scoreboard's game report through ScoreboardManager;
/// here it's gameReport, which gives the game report of scoreboard n, or null when there's no such
/// scoreboard.
/// </summary>
public sealed class StageStrikeLogic(StateManager state, int scoreboardNumber = 1,
    Func<int, GameReport?>? gameReport = null, ILogger? logger = null)
{
    /// <summary>Characters picked for the next game, applied to the scoreboard once both teams sent
    /// theirs, so neither sees the other's first. Kept out of the history, as undoing can't take
    /// back a pick.</summary>
    public sealed class CharacterSelection
    {
        /// <summary>The CurrGame it's for.</summary>
        public int Game;
        /// <summary>Team (1, 2) -> its picks, or null until sent.</summary>
        public Dictionary<int, JsonNode?> Teams = new() { [1] = null, [2] = null };
        /// <summary>The score it was picked at, on the character select page.</summary>
        public List<int>? Score;
    }

    /// <summary>A game result reported by one team's page, waiting for the other team.</summary>
    public sealed record Pending(int Winner, int Team);

    /// <summary>Characters picked on the character select page, where each team picks once per score.</summary>
    public sealed class CharacterLocks
    {
        public List<int> Score = [];
        public Dictionary<int, bool> Teams = new() { [1] = false, [2] = false };
    }

    readonly ILogger _log = logger ?? NullLogger.Instance;

    /// <summary>Each scoreboard strikes on its own.</summary>
    public int ScoreboardNumber { get; } = scoreboardNumber;
    public StageRuleset? Ruleset { get; private set; }
    public List<StageStrikeState> History { get; private set; } = [new()];
    public int HistoryIndex { get; private set; }
    public CharacterSelection? CharacterSelect { get; private set; }
    /// <summary>Team acting right now, stamped on the states it makes so a team's page can only
    /// undo its own actions. Set by the web server.</summary>
    public int? Actor { get; set; }
    public Pending? PendingWinner { get; private set; }
    public CharacterLocks? CharacterLock { get; private set; }

    public event Action? StateUpdated;

    StageRuleset Rules => Ruleset ?? new();

    // =====================================================
    // HISTORY
    // =====================================================
    public void AddHistory(StageStrikeState newState, bool justOverwrite = false)
    {
        History = History.GetRange(0, HistoryIndex + 1);
        newState.Actor = Actor;
        // Anything happening drops an unconfirmed result
        PendingWinner = null;

        if (justOverwrite) History[HistoryIndex] = newState;
        else
        {
            History.Add(newState);
            HistoryIndex++;
        }
        if (History.Count > 10)
        {
            History.RemoveAt(0);
            HistoryIndex--;
        }
        ExportState();
    }

    /// <summary>A team's page can only undo what that team did.</summary>
    public bool CanUndo(int? team = null) => HistoryIndex > 0 && (team is null || CurrentState().Actor == team);

    public bool CanRedo(int? team = null) => HistoryIndex < History.Count - 1 && (team is null || History[HistoryIndex + 1].Actor == team);

    public void Undo()
    {
        PendingWinner = null;
        HistoryIndex = Math.Max(HistoryIndex - 1, 0);
        ExportState();
    }

    public void Redo()
    {
        PendingWinner = null;
        HistoryIndex = Math.Min(HistoryIndex + 1, History.Count - 1);
        ExportState();
    }

    // =====================================================
    // STATE
    // =====================================================
    public void Initialize()
    {
        _log.LogInformation("Stage Strike Logic Initialize (scoreboard {Number})", ScoreboardNumber);
        CharacterSelect = null;
        AddHistory(new());
        ExportState();
    }

    public void SetRuleset(StageRuleset? ruleset)
    {
        Ruleset = ruleset;
        Initialize();
    }

    public StageStrikeState CurrentState() => History[HistoryIndex];

    static void InitNewState(StageStrikeState s)
    {
        s.StrikedStages = [[]];
        s.SelectedStage = null;
        s.StrikedBy = [[], []];
        s.Gentlemans = false;
    }

    static JsonArray Array(IEnumerable<string?> items) => [.. items.Select(i => (JsonNode?)i)];
    static JsonArray Arrays(IEnumerable<List<string?>> lists) => [.. lists.Select(l => (JsonNode)Array(l))];

    public void ExportState()
    {
        var s = CurrentState();
        // Undoing the game result also undoes asking for characters
        if (CharacterSelect is not null && CharacterSelect.Game > s.CurrGame) CharacterSelect = null;
        if (string.IsNullOrEmpty(s.SelectedStage)) PendingWinner = null;
        var canRedo = HistoryIndex < History.Count - 1;
        var next = canRedo ? History[HistoryIndex + 1] : null;
        var codename = s.SelectedStage;

        state.Set($"score.{ScoreboardNumber}.stage_strike", new JsonObject
        {
            ["currGame"] = s.CurrGame,
            ["currPlayer"] = s.CurrPlayer,
            ["currStep"] = s.CurrStep,
            ["strikedStages"] = Arrays(s.StrikedStages),
            ["strikedBy"] = Arrays(s.StrikedBy),
            ["stagesWon"] = Arrays(s.StagesWon),
            ["stagesPicked"] = Array(s.StagesPicked),
            ["selectedStage"] = codename,
            ["selectedStageData"] = !string.IsNullOrEmpty(codename) ? state.Get($"game.stages.{codename}") : null,
            ["lastWinner"] = s.LastWinner,
            ["gentlemans"] = s.Gentlemans,
            ["characterSelect"] = GetCharacterSelectState(),
            ["characterLock"] = CharacterLockState(CurrentScore()),
            ["pendingWinner"] = PendingWinner is { } p ? new JsonObject { ["winner"] = p.Winner, ["team"] = p.Team } : null,
            // Teams whose pages may undo / redo, null for HyperDrive or both teams
            ["lastActor"] = s.Actor,
            ["nextActor"] = next?.Actor,
            ["canUndo"] = HistoryIndex > 0,
            ["canRedo"] = canRedo,
        });
        StateUpdated?.Invoke();

        if (History.Count > 1)
        {
            var last = History[^1];
            if (gameReport?.Invoke(ScoreboardNumber) is not { } report)
            {
                _log.LogWarning("Could not find scoreboard {Number} when piloting the stage history!", ScoreboardNumber);
                return;
            }
            // StagesPicked holds the stage of each game played so far
            for (var i = 0; i < last.StagesPicked.Count; i++) report.SetStage(i, last.StagesPicked[i]);
            // Also update the current game's slot with the selected stage
            if (!string.IsNullOrEmpty(last.SelectedStage)) report.SetStage(last.CurrGame, last.SelectedStage);
        }
    }

    // =====================================================
    // STAGE STRIKING
    // =====================================================
    public void RpsResult(int player)
    {
        // Only decides who starts. Once someone's striking, a late or second report (e.g. both
        // teams' pages tapping at once) would switch the player in the middle of their strikes.
        if (CurrentState().CurrPlayer != -1)
        {
            _log.LogInformation("RPS already decided, ignoring");
            return;
        }
        _log.LogInformation("RPS won by {Player}", player + 1);
        var newState = CurrentState().Clone();
        newState.LastWinner = player;
        newState.CurrPlayer = player;
        AddHistory(newState);
    }

    /// <summary>previously: only in the steps before the current one.</summary>
    public bool IsStageStriked(string? stage, bool previously = false)
    {
        var rounds = CurrentState().StrikedStages;
        return (previously ? rounds.Take(rounds.Count - 1) : rounds).Any(r => r.Contains(stage));
    }

    public List<string?> GetBannedStages()
    {
        var s = CurrentState();
        if (Rules.UseDSR) return s.StagesPicked;
        if (Rules.UseMDSR && s.LastWinner != -1) return s.StagesWon[(s.LastWinner + 1) % 2];
        return [];
    }

    public bool IsStageBanned(string? stage) => GetBannedStages().Contains(stage);

    public int GetStrikeNumber()
    {
        var s = CurrentState();
        // For game 1, follow strike order (1, 2, 1...), 0 once its strikes are done
        if (s.CurrGame == 0) return s.CurrStep < Rules.StrikeOrder.Count ? Rules.StrikeOrder[s.CurrStep] : 0;
        // Other games: a fixed ban count, or bans by max games
        if (Rules.BanCount != 0) return Rules.BanCount;
        return Rules.BanByMaxGames.GetValueOrDefault(Json.PyText(GetBestOf()), 0);
    }

    /// <summary>The set's best of comes from its scoreboard.</summary>
    public JsonNode? GetBestOf() => state.Get($"score.{ScoreboardNumber}.best_of") is var b && Truthy(b) ? b : CurrentState().BestOf;

    /// <summary>Whether the current player picks a stage instead of striking.</summary>
    public bool IsPicking()
    {
        var s = CurrentState();
        if (s.Gentlemans) return true;
        if (s.CurrGame > 0) return s.CurrStep > 0;
        // Game 1's stage is the one left once the strikes are done. A ruleset striking too few
        // leaves more than one, then the next player picks.
        return s.CurrStep >= Rules.StrikeOrder.Count;
    }

    public void StageClicked(string? codename)
    {
        _log.LogInformation("Clicked on stage {Codename}", codename);
        var s = CurrentState();

        // Nobody strikes or picks before RPS (a gentleman's pick needs no RPS)
        if (s.CurrPlayer == -1 && !s.Gentlemans) return;

        if (IsPicking())
        {
            if (!s.Gentlemans)
            {
                if (IsStageBanned(codename) || IsStageStriked(codename)) return;
                // Game 1 is played on a starter
                if (s.CurrGame == 0 && !Rules.NeutralStages.Any(n => (string?)n["codename"] == codename)) return;
            }
            var picked = s.Clone();
            picked.SelectedStage = codename;
            _log.LogInformation("Stage picked");
            AddHistory(picked);
        }
        else if (!IsStageStriked(codename, true) && !IsStageBanned(codename))
        {
            // We're banning
            var striked = s.StrikedStages[s.CurrStep];
            if (!striked.Contains(codename))
            {
                if (striked.Count < GetStrikeNumber())
                {
                    _log.LogInformation("Stage banned");
                    var newState = s.Clone();
                    newState.StrikedStages[newState.CurrStep].Add(codename);
                    newState.StrikedBy[newState.CurrPlayer].Add(codename);
                    AddHistory(newState);
                }
            }
            else
            {
                _log.LogInformation("Stage unbanned");
                var newState = s.Clone();
                newState.StrikedStages[newState.CurrStep].Remove(codename);
                // Whoever struck it, so an unban always takes effect
                newState.StrikedBy.FirstOrDefault(strikes => strikes.Contains(codename))?.Remove(codename);
                AddHistory(newState);
            }
        }
    }

    public void ConfirmClicked(bool justOverwrite = false)
    {
        var s = CurrentState();
        // Nothing to confirm before RPS, once the stage is decided, or while picking
        if (s.CurrPlayer == -1 || !string.IsNullOrEmpty(s.SelectedStage) || IsPicking()) return;
        // The player should have struck the right number of stages
        if (s.StrikedStages[s.CurrStep].Count != GetStrikeNumber()) return;

        var newState = s.Clone();
        newState.CurrStep++;
        newState.CurrPlayer = (newState.CurrPlayer + 1) % 2;
        newState.StrikedStages.Add([]);

        // For game 1, once every strike is done the stage left is the one played
        if (newState.CurrGame == 0 && newState.CurrStep >= Rules.StrikeOrder.Count)
        {
            var remaining = Rules.NeutralStages.Select(n => (string?)n["codename"])
                .Where(c => !newState.StrikedStages.Any(strikes => strikes.Contains(c))).ToList();
            if (remaining.Count == 1) newState.SelectedStage = remaining[0];
        }
        AddHistory(newState, justOverwrite);
    }

    public void SetGentlemans(bool value)
    {
        _log.LogInformation("Setting gentlemans to {Value}", value);
        var newState = CurrentState().Clone();
        InitNewState(newState);
        newState.Gentlemans = value;
        newState.CurrPlayer = newState.LastWinner;
        newState.CurrStep = 0;
        AddHistory(newState);

        // Back to striking, skip the bans like MatchWinner does if there are none
        if (!value && newState.CurrGame > 0 && GetStrikeNumber() == 0) ConfirmClicked(justOverwrite: true);
    }

    // =====================================================
    // GAME RESULTS
    // =====================================================
    public void MatchWinner(int id)
    {
        var newState = CurrentState().Clone();
        newState.CurrGame++;
        newState.CurrStep = 0;
        newState.StagesWon[id].Add(newState.SelectedStage);
        newState.StagesPicked.Add(newState.SelectedStage);
        newState.CurrPlayer = id;
        InitNewState(newState);
        newState.LastWinner = id;

        // Players may change characters for the next game
        CharacterSelect = new() { Game = newState.CurrGame };
        AddHistory(newState);

        // If next step has no bans, skip it
        if (GetStrikeNumber() == 0) ConfirmClicked(justOverwrite: true);
    }

    /// <summary>A game's winner (0 or 1) reported by a team's page, or by HyperDrive or a page for
    /// both teams with team null. A team's report waits for the other team to report the same
    /// winner. winner -1 takes back the team's own report. Returns whether the result was applied.</summary>
    public bool ReportWinner(int winner, int? team = null)
    {
        if (winner is not (0 or 1) && !(winner == -1 && team is not null)) return false;
        if (team is null)
        {
            MatchWinner(winner);
            return true;
        }

        var pending = PendingWinner;
        if (winner == -1)
        {
            if (pending is not null && pending.Team == team)
            {
                PendingWinner = null;
                ExportState();
            }
            return false;
        }

        if (string.IsNullOrEmpty(CurrentState().SelectedStage)) return false;

        if (pending is not null && pending.Team != team && pending.Winner == winner)
        {
            // Both teams agree; the result belongs to neither team alone
            Actor = null;
            MatchWinner(winner);
            return true;
        }

        // A first report, or one disagreeing with the other team's
        PendingWinner = new(winner, team.Value);
        ExportState();
        return false;
    }

    /// <summary>The scoreboard's score, [team 1, team 2].</summary>
    public List<int> CurrentScore() => [.. new[] { 1, 2 }.Select(t => Int(state.Get($"score.{ScoreboardNumber}.team.{t}.score")))];

    // Python's int(value or 0), 0 when it isn't a number
    static int Int(JsonNode? value) => Tournament.SeedPerformance.ToInt(value) ?? 0;

    // =====================================================
    // CHARACTER SELECT
    // =====================================================
    /// <summary>Only who sent their characters, not what they picked.</summary>
    public JsonObject GetCharacterSelectState() => CharacterSelect is null
        ? new() { ["active"] = false, ["game"] = null, ["submitted"] = new JsonObject { ["1"] = false, ["2"] = false } }
        : new()
        {
            ["active"] = true,
            ["game"] = CharacterSelect.Game,
            ["submitted"] = new JsonObject(CharacterSelect.Teams.Select(p => KeyValuePair.Create(p.Key.ToString(), (JsonNode?)(p.Value is not null)))),
        };

    /// <summary>Which teams already picked their characters for this score on the character select
    /// page: {"score": [...], "locked": {"1": bool, "2": bool}}.</summary>
    public JsonObject CharacterLockState(IEnumerable<int> score)
    {
        var list = score.ToList();
        var locks = CharacterLock is not null && CharacterLock.Score.SequenceEqual(list) ? CharacterLock.Teams : new() { [1] = false, [2] = false };
        return new()
        {
            ["score"] = new JsonArray([.. list.Select(s => (JsonNode)s)]),
            ["locked"] = new JsonObject(locks.Select(p => KeyValuePair.Create(p.Key.ToString(), (JsonNode?)p.Value))),
        };
    }

    public bool CharactersLocked(IEnumerable<int> score, int team) =>
        CharacterLockState(score)["locked"]?[team.ToString()]?.GetValue<bool>() ?? false;

    /// <summary>Marks teams as having picked for this score.</summary>
    public void LockCharacters(IEnumerable<int> score, IEnumerable<int> teams)
    {
        var list = score.ToList();
        if (CharacterLock is null || !CharacterLock.Score.SequenceEqual(list)) CharacterLock = new() { Score = list };
        foreach (var t in teams)
            if (t is 1 or 2) CharacterLock.Teams[t] = true;
    }

    /// <summary>Characters picked on the character select page: like ReportCharacters, but each
    /// team picks once per score. Accepted is false if the team(s) already picked for this score,
    /// Ready as ReportCharacters'.</summary>
    public (bool Accepted, Dictionary<int, JsonNode?>? Ready) SelectCharacters(JsonObject picks, int? team = null)
    {
        var score = CurrentScore();
        int[] teams = team is { } t ? [t] : [1, 2];
        if (teams.Any(x => CharactersLocked(score, x))) return (false, null);

        // Picks still waiting from an earlier score were for a game that's over
        if (CharacterSelect?.Score is { } earlier && !earlier.SequenceEqual(score)) CharacterSelect = null;

        LockCharacters(score, teams);
        var ready = ReportCharacters(picks, team);
        if (CharacterSelect is not null) CharacterSelect.Score = score;
        ExportState();
        return (true, ready);
    }

    /// <summary>Takes the characters picked by a team, or by both with team null. picks is
    /// {team: {player: [[character, skin], ...]}}. With a team, only its picks are taken and they
    /// wait for the other team's. Returns the picks to apply to the scoreboard, once every team
    /// sent theirs.</summary>
    public Dictionary<int, JsonNode?>? ReportCharacters(JsonObject picks, int? team = null)
    {
        // One device for both teams, outside of a character select
        if (team is null && CharacterSelect is null)
            return picks.ToDictionary(p => int.Parse(p.Key), p => p.Value?.DeepClone());

        // A team picking first (e.g. a blind pick for game 1) starts one
        CharacterSelect ??= new() { Game = CurrentState().CurrGame };

        var teams = team is { } t ? [t] : picks.Select(p => int.Parse(p.Key));
        foreach (var x in teams)
            if (x is 1 or 2)
                CharacterSelect.Teams[x] = Truthy(picks[x.ToString()]) ? picks[x.ToString()]!.DeepClone() : new JsonObject();

        Dictionary<int, JsonNode?>? ready = null;
        if (CharacterSelect.Teams.Values.All(p => p is not null))
        {
            ready = CharacterSelect.Teams;
            CharacterSelect = null;
        }
        ExportState();
        return ready;
    }
}
