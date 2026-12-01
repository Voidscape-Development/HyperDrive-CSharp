using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.Core.Reporting;
using HyperDrive.Core.Tournament;
using HyperDrive.Core;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>
/// A scoreboard's games (GameReportController.py): the result, stage and characters of each game of
/// the set, which the scoreboard's score follows, and reporting the set to start.gg (see
/// <see cref="StartGGReporter"/>). Games can be sent to start.gg as they're played, so the set
/// shows live there, or only when the set is reported (Settings > start.gg Reporting). Exported to
/// score.N.games and score.N.report. The games tracker under the score and the games pop-ups show
/// and edit them.
/// </summary>
public sealed class ScoreboardGames : IDisposable
{
    /// <summary>Seconds after sending games during which start.gg's may not have them yet.</summary>
    public const double SendGraceSecs = 15;

    // Kinds of status, for its color
    public const string StatusKindNone = "none", StatusKindMuted = "muted", StatusKindOk = "ok", StatusKindError = "error";

    readonly AppServices _app;
    readonly ScoreboardView _scoreboard;
    readonly DispatcherTimer? _liveTimer;
    readonly HashSet<string> _markedInProgress = [];
    // The request carrying the games, and the revision it has
    ReportRequest? _sentRequest;
    int? _sentRevision;
    List<string>? _builtNames;

    public GameReport Report { get; } = new();
    public JsonNode? SetId { get; private set; }
    public List<string?>? EntrantIds { get; private set; }
    public int? SetState { get; private set; }
    /// <summary>Changed here since start.gg's games were last taken, and not on start.gg yet:
    /// cleared when start.gg takes the request that sent them, not when it's queued, so a request
    /// given up on doesn't let start.gg's older games replace the ones here.</summary>
    public bool Dirty { get; private set; }
    /// <summary>Counts the changes made here, to tell whether the games start.gg took are still the
    /// ones here.</summary>
    public int Revision { get; private set; }
    /// <summary>What was sent last, to send again.</summary>
    public ReportRequest? LastRequest { get; private set; }
    /// <summary>When games were last sent (Unix seconds).</summary>
    public double LastSent { get; set; }

    /// <summary>Team 1's and team 2's score, from the games (edited here or from start.gg).</summary>
    public event Action<int, int>? ScoreChanged;
    /// <summary>The games changed, or what they're shown with.</summary>
    public event Action? GamesChanged;
    /// <summary>What's being sent to start.gg, or why the set can't be reported.</summary>
    public event Action? StatusChanged;
    /// <summary>The set was reported to start.gg (set id).</summary>
    public event Action<string>? SetReported;

    /// <summary>Asks a yes/no question (title, text); yes without a view to ask in.</summary>
    public Func<string, string, Task<bool>>? Confirm { get; set; }
    /// <summary>Tells something (title, text).</summary>
    public Func<string, string, Task>? Tell { get; set; }

    public ScoreboardGames(AppServices app, ScoreboardView scoreboard)
    {
        (_app, _scoreboard) = (app, scoreboard);
        if (app is null) return;
        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _liveTimer.Tick += (_, _) =>
        {
            _liveTimer.Stop();
            SendLiveUpdate();
        };
        app.Reporter.StatusChanged += ReporterStatusChanged;
        app.Reporter.SetReported += ReporterSetReported;
        app.Reporter.RequestFinished += ReporterRequestFinished;
        app.Games.GameLoaded += GameLoaded;
    }

    public void Dispose()
    {
        _liveTimer?.Stop();
        if (_app is null) return;
        _app.Reporter.StatusChanged -= ReporterStatusChanged;
        _app.Reporter.SetReported -= ReporterSetReported;
        _app.Reporter.RequestFinished -= ReporterRequestFinished;
        _app.Games.GameLoaded -= GameLoaded;
    }

    void GameLoaded() => Post(() => GamesChanged?.Invoke());

    static void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    int Number => _scoreboard.Number;
    bool Swapped => _scoreboard.TeamsSwapped;
    string? SetIdText => SetId is null ? null : Py.Str(SetId);
    StartGGReporter Reporter => _app.Reporter;
    static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    public bool LiveUpdates => _app.Settings.Get("startgg_reporting.live_updates", true);
    bool MarkInProgress => _app.Settings.Get("startgg_reporting.mark_in_progress", true);
    bool ConfirmReport => _app.Settings.Get("startgg_reporting.confirm_report", true);
    bool HasToken => Reporter.HasToken();
    /// <summary>A live update is waiting to be sent.</summary>
    public bool LiveUpdateWaiting => _liveTimer?.IsEnabled == true;
    public void StopLiveUpdate() => _liveTimer?.Stop();

    // =====================================================
    // SHOWING THE GAMES
    // =====================================================
    public int PlayersPerTeam => Math.Max(1, _scoreboard.PlayersPerTeam);
    public int CharactersPerPlayer => Math.Max(1, _scoreboard.CharactersPerPlayer);
    /// <summary>A game's characters for a team: each player's, in order (player 1's characters,
    /// then player 2's...).</summary>
    public int CharactersPerTeam => PlayersPerTeam * CharactersPerPlayer;
    public bool HasStages => Json.Truthy(_app.State.Get("game.has_stages"));
    public bool HasCharacters => _app.Games.CharacterItems.Count > 0;

    public string TeamName(int team)
    {
        var name = Py.Str(_app.State.Get($"score.{Number}.team.{team}.mergedTeamName")).Replace("[L]", "").Trim();
        return name != "" ? name : Py.App("Team {0}", team);
    }

    public string TeamColor(int team) => _scoreboard.TeamColor(team);

    public string CharacterName(string enName) => Json.Truthy(_app.Games.Characters[enName]?["display_name"])
        ? Py.Str(_app.Games.Characters[enName]!["display_name"]) : enName;

    public string StageName(string codename)
    {
        var stage = _app.State.Get($"game.stages.{codename}") as JsonObject ?? [];
        return Json.Truthy(stage["display_name"]) ? Py.Str(stage["display_name"]) : Json.Truthy(stage["name"]) ? Py.Str(stage["name"]) : codename;
    }

    /// <summary>Wins that take the set (3 in a best of 5), or null without a best of.</summary>
    public int? SetWinsNeeded => Report.BestOf <= 0 ? null : Report.BestOf / 2 + 1;

    /// <summary>The team that won the set by reaching the wins it needs, or null.</summary>
    public int? SetDecided()
    {
        if (SetWinsNeeded is not { } needed) return null;
        var (t1, t2) = Report.Score();
        return t1 >= needed && t1 > t2 ? 1 : t2 >= needed && t2 > t1 ? 2 : null;
    }

    /// <summary>False for a game after the set was won that wasn't played.</summary>
    public bool GameNeeded(int index)
    {
        if (SetDecided() is null || Report.Games[index].Winner is not null) return true;
        var last = Report.Games.FindLastIndex(g => g.Winner is not null);
        return index < last;
    }

    List<string?> ScoreboardCharacters(int team)
    {
        var result = new List<string?>();
        for (var p = 1; p <= PlayersPerTeam; p++)
            for (var c = 1; c <= CharactersPerPlayer; c++)
            {
                var name = _app.State.Get($"score.{Number}.team.{team}.player.{p}.character.{c}.en_name");
                result.Add(Json.Truthy(name) ? Py.Str(name) : null);
            }
        return result;
    }

    static bool Any(IEnumerable<string?>? characters) => (characters ?? []).Any(c => !string.IsNullOrEmpty(c));

    /// <summary>The characters a game without any is shown with: the scoreboard's, else the last
    /// game's with some. Source: the game's index they're from, or null for the scoreboard.</summary>
    public (List<string?> Characters, int? Source) CarriedCharacters(int index, int team)
    {
        var chars = ScoreboardCharacters(team);
        if (Any(chars)) return (chars, null);
        for (var i = index - 1; i >= 0; i--)
        {
            chars = Report.Games[i].Characters.GetValueOrDefault(team) ?? [];
            if (Any(chars)) return (chars, i);
        }
        return ([], null);
    }

    /// <summary>Takes the characters a game without any is shown with, once it has a result.</summary>
    void FillCharacters(int index)
    {
        foreach (var team in new[] { 1, 2 })
            if (!Any(Report.Games[index].Characters.GetValueOrDefault(team)) && CarriedCharacters(index, team).Characters is var chars && Any(chars))
                Report.SetCharacters(index, team, chars);
    }

    /// <summary>Who won a game, its stage and characters, for the games tracker.</summary>
    public string GameTooltip(int index)
    {
        if (index < 0 || index >= Report.Games.Count) return "";
        var game = Report.Games[index];
        var result = game.Winner switch
        {
            1 or 2 => Py.App("Won by {0}", TeamName(game.Winner.Value)),
            GameReport.Draw => Tr.App("Draw"),
            _ => Tr.App("Not played"),
        };
        var lines = new List<string> { $"{Py.App("Game {0}", index + 1)}: {result}" };
        if (!string.IsNullOrEmpty(game.Stage)) lines.Add(Py.App("Stage: {0}", StageName(game.Stage)));
        foreach (var team in new[] { 1, 2 })
        {
            var names = (game.Characters.GetValueOrDefault(team) ?? []).Where(c => !string.IsNullOrEmpty(c)).Select(c => CharacterName(c!)).ToList();
            if (names.Count > 0) lines.Add($"{TeamName(team)}: {string.Join(", ", names)}");
        }
        lines.Add(Tr.App("Click to edit, right-click to set the winner"));
        return string.Join("\n", lines);
    }

    // =====================================================
    // EDITING GAMES
    // =====================================================
    /// <summary>1 or 2 for the team that won, Draw, or null to clear it.</summary>
    public void SetWinner(int index, int? winner)
    {
        Report.SetWinner(index, winner);
        if (winner is not null) FillCharacters(index);
        Edited();
    }

    public void SetCharacters(int index, int team, IEnumerable<string?> characters)
    {
        Report.SetCharacters(index, team, characters);
        Edited();
    }

    public void SetStage(int index, string? codename)
    {
        index = Math.Max(0, index);
        if (index < Report.Games.Count && Report.Games[index].Stage == (string.IsNullOrEmpty(codename) ? null : codename)) return;
        Report.SetStage(index, codename);
        Edited();
    }

    public void ResetAllStages()
    {
        for (var i = 0; i < Report.Games.Count; i++) Report.SetStage(i, null);
        Edited();
    }

    /// <summary>Clears every game, once asked when some have results.</summary>
    public async Task ClearGames()
    {
        if (Report.HasResults() && !await Ask(Tr.App("Clear games"), Tr.App("Clear the results, stages and characters of every game?"))) return;
        Report.Reset();
        Edited();
    }

    /// <summary>The games were changed here.</summary>
    public void Edited(bool fromScoreboard = false)
    {
        Dirty = true;
        Revision++;
        Export();
        if (!fromScoreboard)
        {
            var (t1, t2) = Report.Score();
            ScoreChanged?.Invoke(t1, t2);
        }
        if (LiveUpdates && CanSend().Ok) _liveTimer?.Start();
        StatusChanged?.Invoke();
    }

    // =====================================================
    // SCOREBOARD SYNC
    // =====================================================
    public void SetBestOf(int bestOf)
    {
        Report.SetBestOf(bestOf);
        Export();
    }

    /// <summary>The scoreboard's score was changed (team 0 or 1).</summary>
    public void ScoreboardScoreChanged(int team, int value)
    {
        var before = Report.Games.Select(g => g.Winner).ToList();
        if (!Report.SetScore(team + 1, value)) return;
        for (var i = 0; i < Report.Games.Count; i++)
            if (Report.Games[i].Winner is not null && (i >= before.Count || before[i] is null)) FillCharacters(i);
        if (_scoreboard.ApplyingProviderData) Export();
        else Edited(fromScoreboard: true);
    }

    public void Swap()
    {
        Report.Swap();
        Export();
    }

    /// <summary>Another set was loaded on the scoreboard (or none).</summary>
    public void NewSet(JsonNode? setId)
    {
        _liveTimer?.Stop();
        SetId = setId?.DeepClone();
        EntrantIds = null;
        SetState = null;
        Dirty = false;
        _sentRequest = null;
        _sentRevision = null;
        LastRequest = null;
        LastSent = 0;
        Report.Reset();
        _app?.Reporter.Clear(Number);
        Export();
        StatusChanged?.Invoke();
    }

    /// <summary>The scoreboard got the set's data from start.gg: its games (reported on start.gg by
    /// someone else, or by us earlier), unless there are changes here that weren't sent yet.</summary>
    public void ApplySetData(JsonObject data)
    {
        if (data["id"] is null || !Py.SameText(data["id"], SetId)) return;
        if (data["entrant_ids"] is JsonArray { Count: > 0 } ids && ids.All(Json.Truthy)) EntrantIds = [.. ids.Select(i => (string?)Py.Str(i))];
        if (Py.Int(data["state"]) is { } state) SetState = state;

        var exported = false;
        if (data["games"] is JsonArray { Count: > 0 } games && !HoldProviderResults())
        {
            var before = Report.ToJson().ToJsonString();
            Report.SetFromProvider(games, Swapped);
            if (Report.ToJson().ToJsonString() != before)
            {
                Export();
                exported = true;
                var (t1, t2) = Report.Score();
                ScoreChanged?.Invoke(t1, t2);
            }
        }

        // The players' names are on the winner buttons
        List<string> names = [TeamName(1), TeamName(2)];
        if (_builtNames is null || !_builtNames.SequenceEqual(names))
        {
            _builtNames = names;
            if (!exported) GamesChanged?.Invoke();
        }

        if (SetState is 1 or 6 && MarkInProgress && HasToken && StartGGReporter.IsReportableSetId(SetIdText) && _markedInProgress.Add(SetIdText!))
            Reporter.Submit(Number, StartGGReporter.KindStart, SetIdText);
        StatusChanged?.Invoke();
    }

    /// <summary>start.gg's score and games for the set are behind what's here: changes made here are
    /// waiting to be sent, being sent, or were just sent. Only when reporting from here.</summary>
    public bool HoldProviderResults() =>
        _app is not null && HasToken && (Dirty || Reporter.Busy(Number) || Now() - LastSent < SendGraceSecs);

    // =====================================================
    // REPORTING TO START.GG
    // =====================================================
    /// <summary>(true, "") or (false, why not).</summary>
    public (bool Ok, string Why) CanSend()
    {
        if (!HasToken) return (false, Tr.App("Set a start.gg API token in Settings > API Keys to report sets"));
        if (SetId is null) return (false, Tr.App("Load a set from start.gg to report it"));
        if (!StartGGReporter.IsReportableSetId(SetIdText)) return (false, Tr.App("This set's bracket hasn't started on start.gg yet"));
        if (EntrantIds is not { Count: > 0 }) return (false, Tr.App("Waiting for the set's players from start.gg"));
        return (true, "");
    }

    /// <summary>Whether the set can be reported from here at all: a token, and a set from start.gg
    /// loaded. Without them, there's nothing about start.gg to show.</summary>
    public bool Reporting => _app is not null && HasToken && SetId is not null;

    /// <summary>The reporter's status for the set loaded here. A request for the set that was here
    /// before may still finish after another one was loaded: its status says nothing about this
    /// one (its state is then "").</summary>
    public ReportStatus ReporterStatus()
    {
        var status = Reporter.Status(Number);
        return status.SetId is not null && status.SetId != SetIdText ? new ReportStatus("", "", SetIdText) : status;
    }

    public bool Sending() => ReporterStatus().State is StartGGReporter.StatusPending or StartGGReporter.StatusSending or StartGGReporter.StatusRetrying;
    public bool Reported() => ReporterStatus().State == StartGGReporter.StatusReported || SetState == 3;
    public bool CanRetry() => ReporterStatus().State == StartGGReporter.StatusError && LastRequest is not null;

    public JsonObject Variables(bool final)
    {
        var ids = EntrantIds ?? [null, null];
        var variables = new JsonObject
        {
            ["gameData"] = GameReport.BuildGameData(Report, ids, Swapped, _app.Games.GetStartGGCharacterId, _app.Games.GetStartGGStageId),
        };
        if (final) variables["winnerId"] = GameReport.SetWinnerEntrant(Report, ids, Swapped);
        return variables;
    }

    public void SendLiveUpdate()
    {
        if (!CanSend().Ok || SetState == 3 || ReporterStatus().State == StartGGReporter.StatusReported) return;
        var variables = Variables(final: false);
        if (variables["gameData"] is not JsonArray { Count: > 0 }) return;
        LastRequest = new ReportRequest(StartGGReporter.KindUpdate, SetIdText!, variables);
        Sent(Reporter.Submit(Number, StartGGReporter.KindUpdate, SetIdText, variables));
    }

    /// <summary>The games here were queued for start.gg, as request. They stay dirty until start.gg
    /// takes it (ReporterRequestFinished).</summary>
    void Sent(ReportRequest? request)
    {
        _sentRequest = request;
        _sentRevision = Revision;
        LastSent = Now();
    }

    Task<bool> Ask(string title, string text) => Confirm?.Invoke(title, text) ?? Task.FromResult(true);
    Task Say(string title, string text) => Tell?.Invoke(title, text) ?? Task.CompletedTask;

    /// <summary>Reports the set, once confirmed (Settings > start.gg Reporting).</summary>
    public async Task ReportSet()
    {
        var (ok, why) = CanSend();
        if (!ok)
        {
            await Say(Tr.App("Report set"), why);
            return;
        }
        var variables = Variables(final: true);
        if (variables["winnerId"] is null)
        {
            await Say(Tr.App("Report set"), Tr.App("The set has no winner yet: the score is tied."));
            return;
        }
        var (t1, t2) = Report.Score();
        if (ConfirmReport && !await Ask(Tr.App("Report set"),
                Py.App("Report {0} {1} - {2} {3} to start.gg?", TeamName(1), t1, t2, TeamName(2)) + "\n"
                + Py.App("{0} game(s) with their characters and stages will be sent.", ((JsonArray)variables["gameData"]!).Count)))
            return;
        _liveTimer?.Stop();
        LastRequest = new ReportRequest(StartGGReporter.KindReport, SetIdText!, variables);
        Sent(Reporter.Submit(Number, StartGGReporter.KindReport, SetIdText, variables));
    }

    /// <summary>Resets the set on start.gg, once confirmed. The games here are kept.</summary>
    public async Task ResetSet()
    {
        var (ok, why) = CanSend();
        if (!ok)
        {
            await Say(Tr.App("Reset set"), why);
            return;
        }
        if (!await Ask(Tr.App("Reset set"), Tr.App("Reset this set on start.gg? Its result and games there are cleared (sets that depend on it too). The games here are kept.")))
            return;
        LastRequest = new ReportRequest(StartGGReporter.KindReset, SetIdText!, []);
        SetState = 1;
        _markedInProgress.Remove(SetIdText!);
        Reporter.Submit(Number, StartGGReporter.KindReset, SetIdText);
    }

    public void RetryLast()
    {
        if (LastRequest is not { } last) return;
        if (last.Kind is StartGGReporter.KindUpdate or StartGGReporter.KindReport)
            // The games may have changed since
            Sent(Reporter.Retry(Number, new ReportRequest(last.Kind, last.SetId, Variables(final: last.Kind == StartGGReporter.KindReport))));
        else Reporter.Retry(Number, last);
    }

    public async Task CheckToken()
    {
        var title = Tr.App("start.gg API token");
        if (!HasToken)
        {
            await Say(title, Tr.App("Set a start.gg API token in Settings > API Keys to report sets"));
            return;
        }
        var (ok, message) = await Reporter.TestToken();
        await Say(title, ok
            ? Py.App("The token works. It belongs to {0}.", message) + "\n" + Tr.App("Sets can only be reported if this account is an admin of the tournament.")
            : Py.App("The token doesn't work: {0}", message));
    }

    void ReporterStatusChanged(int number)
    {
        if (number == Number) Post(() =>
        {
            Export();
            StatusChanged?.Invoke();
        });
    }

    /// <summary>start.gg took a request, or it was given up on.</summary>
    void ReporterRequestFinished(int number, ReportRequest request, bool ok)
    {
        if (number == Number) Post(() =>
        {
            if (request != _sentRequest) return;
            _sentRequest = null;
            // Still dirty if it failed, or if the games changed since it was sent
            if (ok && _sentRevision == Revision)
            {
                Dirty = false;
                // start.gg may take a moment to show them
                LastSent = Now();
            }
            StatusChanged?.Invoke();
        });
    }

    void ReporterSetReported(int number, string setId)
    {
        if (number == Number) Post(() =>
        {
            if (setId != SetIdText) return;
            SetState = 3;
            SetReported?.Invoke(setId);
            StatusChanged?.Invoke();
        });
    }

    /// <summary>What's being sent to start.gg, or why the set can't be reported: (text, StatusKind*).</summary>
    public (string Text, string Kind) Status()
    {
        var (ok, why) = CanSend();
        if (!ok) return (why, StatusKindMuted);
        var status = ReporterStatus();
        var text = status.State switch
        {
            StartGGReporter.StatusPending => Tr.App("Waiting to send..."),
            StartGGReporter.StatusSending => Tr.App("Sending to start.gg..."),
            StartGGReporter.StatusSynced => Tr.App("Games sent to start.gg"),
            StartGGReporter.StatusReported => Tr.App("Reported to start.gg"),
            StartGGReporter.StatusRetrying => Tr.App("Couldn't reach start.gg."),
            StartGGReporter.StatusError => Tr.App("start.gg error:"),
            _ => null,
        };
        if (text is not null)
        {
            if (status.Message != "") text += " " + status.Message;
            return (text, status.State switch
            {
                StartGGReporter.StatusError or StartGGReporter.StatusRetrying => StatusKindError,
                StartGGReporter.StatusSynced or StartGGReporter.StatusReported => StatusKindOk,
                _ => StatusKindNone,
            });
        }
        if (SetState == 3) return (Tr.App("This set is finished on start.gg"), StatusKindOk);
        if (Dirty && !LiveUpdates) return (Tr.App("Games are sent when the set is reported"), StatusKindMuted);
        if (LiveUpdates) return (Tr.App("Live on start.gg"), StatusKindOk);
        return (status.Message, StatusKindNone);
    }

    // =====================================================
    // EXPORTS
    // =====================================================
    /// <summary>A character's data for the layouts, like a player's character: names, codename
    /// and the default skin's assets. Null if not found.</summary>
    public static JsonObject? CharacterData(AppServices app, string? enName)
    {
        if (string.IsNullOrEmpty(enName) || app.Games.Characters[enName] is not JsonObject character) return null;
        var skins = app.Games.SkinItems.GetValueOrDefault(enName);
        return new JsonObject
        {
            ["name"] = character["export_name"]?.DeepClone(),
            ["en_name"] = enName,
            ["display_name"] = character["display_name"]?.DeepClone(),
            ["codename"] = character["codename"]?.DeepClone(),
            ["assets"] = skins is { Count: > 0 } ? skins[0].Data["assets"]?.DeepClone() ?? new JsonObject() : new JsonObject(),
        };
    }

    public void Export()
    {
        if (_app is null) return;
        var games = new JsonObject();
        var current = Report.CurrentGameIndex();
        for (var i = 0; i < Report.Games.Count; i++)
        {
            var g = Report.Games[i];
            var after = Report.ScoreAfter(i);
            JsonObject ByTeam(Func<string?, JsonNode?> map) => new()
            {
                ["1"] = new JsonArray([.. (g.Characters.GetValueOrDefault(1) ?? []).Select(map)]),
                ["2"] = new JsonArray([.. (g.Characters.GetValueOrDefault(2) ?? []).Select(map)]),
            };
            games[(i + 1).ToString(CultureInfo.InvariantCulture)] = new JsonObject
            {
                ["game"] = i + 1,
                // 1 or 2 for the team that won, 0 for a draw, null if not played
                ["winner"] = g.Winner,
                ["stage"] = g.Stage,
                ["stageData"] = string.IsNullOrEmpty(g.Stage) ? null : _app.State.Get($"game.stages.{g.Stage}"),
                ["characters"] = ByTeam(c => c),
                // The same characters with their names and images
                ["characterData"] = ByTeam(c => CharacterData(_app, c)),
                // The set's score once this game was played, null before
                ["scoreAfter"] = after is { } a ? new JsonObject { ["1"] = a.Team1, ["2"] = a.Team2 } : null,
                ["current"] = i == current,
            };
        }
        var status = Reporter.Status(Number);
        using (_app.State.SaveBlock())
        {
            _app.State.Set($"score.{Number}.games", games);
            _app.State.Set($"score.{Number}.report", new JsonObject
            {
                ["setId"] = SetId?.DeepClone(), ["status"] = status.State, ["message"] = status.Message, ["liveUpdates"] = LiveUpdates,
            });
        }
        GamesChanged?.Invoke();
    }
}
