using System.Globalization;
using System.Text.Json.Nodes;
using HyperDrive.App.Services;
using HyperDrive.Core.Reporting;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>
/// A scoreboard's games (GameReportController.py, without reporting to start.gg yet): the result,
/// stage and characters of each game of the set, which the scoreboard's score follows, exported to
/// score.N.games and score.N.report. The games tracker under the score shows and edits them.
/// </summary>
public sealed class ScoreboardGames(AppServices app, ScoreboardView scoreboard)
{
    public GameReport Report { get; } = new();
    public JsonNode? SetId { get; private set; }
    public List<string?>? EntrantIds { get; private set; }
    public int? SetState { get; private set; }

    /// <summary>Team 1's and team 2's score, from the games (edited here or from start.gg).</summary>
    public event Action<int, int>? ScoreChanged;
    /// <summary>The games changed, or what they're shown with.</summary>
    public event Action? GamesChanged;

    int Number => scoreboard.Number;
    bool Swapped => scoreboard.TeamsSwapped;
    static bool LiveUpdates(AppServices app) => app.Settings.Get("startgg_reporting.live_updates", true);

    // =====================================================
    // SHOWING THE GAMES
    // =====================================================
    public string TeamName(int team)
    {
        var name = Py.Str(app.State.Get($"score.{Number}.team.{team}.mergedTeamName")).Replace("[L]", "").Trim();
        return name != "" ? name : Py.App("Team {0}", team);
    }

    string CharacterName(string enName) => Py.Truthy(app.Games.Characters[enName]?["display_name"])
        ? Py.Str(app.Games.Characters[enName]!["display_name"]) : enName;

    string StageName(string codename)
    {
        var stage = app.State.Get($"game.stages.{codename}") as JsonObject ?? [];
        return Py.Truthy(stage["display_name"]) ? Py.Str(stage["display_name"]) : Py.Truthy(stage["name"]) ? Py.Str(stage["name"]) : codename;
    }

    List<string?> ScoreboardCharacters(int team)
    {
        var result = new List<string?>();
        for (var p = 1; p <= Math.Max(1, scoreboard.PlayersPerTeam); p++)
            for (var c = 1; c <= Math.Max(1, scoreboard.CharactersPerPlayer); c++)
            {
                var name = app.State.Get($"score.{Number}.team.{team}.player.{p}.character.{c}.en_name");
                result.Add(Py.Truthy(name) ? Py.Str(name) : null);
            }
        return result;
    }

    /// <summary>The characters a game without any is shown with: the scoreboard's, else the last
    /// game's with some.</summary>
    List<string?> CarriedCharacters(int index, int team)
    {
        var chars = ScoreboardCharacters(team);
        if (chars.Any(c => !string.IsNullOrEmpty(c))) return chars;
        for (var i = index - 1; i >= 0; i--)
        {
            chars = Report.Games[i].Characters.GetValueOrDefault(team) ?? [];
            if (chars.Any(c => !string.IsNullOrEmpty(c))) return chars;
        }
        return [];
    }

    /// <summary>Takes the characters a game without any is shown with, once it has a result.</summary>
    void FillCharacters(int index)
    {
        foreach (var team in new[] { 1, 2 })
            if (!(Report.Games[index].Characters.GetValueOrDefault(team) ?? []).Any(c => !string.IsNullOrEmpty(c)))
            {
                var chars = CarriedCharacters(index, team);
                if (chars.Any(c => !string.IsNullOrEmpty(c))) Report.SetCharacters(index, team, chars);
            }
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

    public void ClearGames()
    {
        Report.Reset();
        Edited();
    }

    public void Edited(bool fromScoreboard = false)
    {
        Export();
        if (!fromScoreboard)
        {
            var (t1, t2) = Report.Score();
            ScoreChanged?.Invoke(t1, t2);
        }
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
        if (scoreboard.ApplyingProviderData) Export();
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
        SetId = setId?.DeepClone();
        EntrantIds = null;
        SetState = null;
        Report.Reset();
        Export();
    }

    /// <summary>The scoreboard got the set's data from the provider: its games, unless changes
    /// here are waiting to be sent.</summary>
    public void ApplySetData(JsonObject data)
    {
        if (data["id"] is null || !Py.SameText(data["id"], SetId)) return;
        if (data["entrant_ids"] is JsonArray { Count: > 0 } ids && ids.All(Py.Truthy)) EntrantIds = [.. ids.Select(i => (string?)Py.Str(i))];
        if (Py.Int(data["state"]) is { } state) SetState = state;
        if (data["games"] is JsonArray { Count: > 0 } games && !HoldProviderResults())
        {
            var before = Report.ToJson().ToJsonString();
            Report.SetFromProvider(games, Swapped);
            if (Report.ToJson().ToJsonString() != before)
            {
                Export();
                var (t1, t2) = Report.Score();
                ScoreChanged?.Invoke(t1, t2);
            }
        }
    }

    /// <summary>The provider's score and games for the set are behind what's here. Sets are only
    /// reported from here once reporting is ported: until then they never are.</summary>
    public static bool HoldProviderResults() => false;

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
                ["stageData"] = string.IsNullOrEmpty(g.Stage) ? null : app.State.Get($"game.stages.{g.Stage}"),
                ["characters"] = ByTeam(c => c),
                // The same characters with their names and images
                ["characterData"] = ByTeam(c => CharacterData(app, c)),
                // The set's score once this game was played, null before
                ["scoreAfter"] = after is { } a ? new JsonObject { ["1"] = a.Team1, ["2"] = a.Team2 } : null,
                ["current"] = i == current,
            };
        }
        using (app.State.SaveBlock())
        {
            app.State.Set($"score.{Number}.games", games);
            app.State.Set($"score.{Number}.report", new JsonObject
            {
                ["setId"] = SetId?.DeepClone(), ["status"] = null, ["message"] = null, ["liveUpdates"] = LiveUpdates(app),
            });
        }
        GamesChanged?.Invoke();
    }
}
