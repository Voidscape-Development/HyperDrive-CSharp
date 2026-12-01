using System.Text.Json.Nodes;
using HyperDrive.Core.Tournament;

namespace HyperDrive.Core.Reporting;

/// <summary>A game of a set: who won it (team 1 or 2, Draw, or null while undecided), its stage
/// and each team's characters.</summary>
public sealed class Game
{
    public int? Winner { get; set; }
    public string? Stage { get; set; }
    public Dictionary<int, List<string?>> Characters { get; set; } = new() { [1] = [], [2] = [] };
}

/// <summary>
/// The games of the set on a scoreboard (GameReport.py): who won each game, on which stage, with
/// which characters. The set's score is worked out from them, and they're what gets reported to
/// start.gg. Teams are the scoreboard's: 1 is the left side, 2 the right side. start.gg slots can
/// be the other way around when the teams were swapped on the scoreboard.
/// </summary>
public sealed class GameReport
{
    /// <summary>A game's winner when it's a draw.</summary>
    public const int Draw = 0;

    public List<Game> Games { get; set; } = [];
    public int BestOf { get; set; }

    // =====================================================
    // SETTING UP
    // =====================================================
    public void Reset() => Games = [.. Enumerable.Range(0, BestOf).Select(_ => new Game())];

    /// <summary>Shows bestOf games, keeping the results of games already played.</summary>
    public void SetBestOf(int bestOf)
    {
        BestOf = Math.Max(0, bestOf);
        var played = Games.Select((g, i) => g.Winner is not null ? i + 1 : 0).Append(0).Max();
        var size = Math.Max(BestOf, played);
        while (Games.Count < size) Games.Add(new Game());
        if (Games.Count > size) Games.RemoveRange(size, Games.Count - size);
    }

    Game Ensure(int index)
    {
        while (Games.Count <= index) Games.Add(new Game());
        return Games[index];
    }

    // =====================================================
    // RESULTS
    // =====================================================
    /// <summary>1 or 2 for the team that won, Draw, or null to clear it.</summary>
    public void SetWinner(int index, int? winner) => Ensure(index).Winner = winner;

    public void SetStage(int index, string? codename) => Ensure(index).Stage = string.IsNullOrEmpty(codename) ? null : codename;

    public void SetCharacters(int index, int team, IEnumerable<string?>? characters) => Ensure(index).Characters[team] = [.. characters ?? []];

    /// <summary>The score was changed outside of the games (e.g. the scoreboard's score): adds the
    /// team's wins to the next games, or removes its last ones. True if the games changed.</summary>
    public bool SetScore(int team, int value)
    {
        value = Math.Max(0, value);
        var changed = false;
        while (Wins(team).Count < value)
        {
            SetWinner(CurrentGameIndex(), team);
            changed = true;
        }
        while (Wins(team).Count > value)
        {
            SetWinner(Wins(team)[^1], null);
            changed = true;
        }
        if (changed) SetBestOf(BestOf);
        return changed;
    }

    /// <summary>The teams were swapped on the scoreboard.</summary>
    public void Swap()
    {
        foreach (var g in Games)
        {
            if (g.Winner is 1 or 2) g.Winner = 3 - g.Winner;
            g.Characters = new() { [1] = g.Characters.GetValueOrDefault(2) ?? [], [2] = g.Characters.GetValueOrDefault(1) ?? [] };
        }
    }

    /// <summary>Games already reported on start.gg, in slot order: [{"winner": slot (0 or 1) or
    /// null, "stage": codename, "characters": [[slot 0's], [slot 1's]]}].</summary>
    public void SetFromProvider(JsonArray? games, bool swapped = false)
    {
        Games = [];
        foreach (var g in (games ?? []).Select(g => g as JsonObject ?? []))
        {
            var game = new Game();
            if (Json.Number(g["winner"]) is 0 or 1) game.Winner = TeamOfSlot((int)Json.Number(g["winner"])!, swapped);
            game.Stage = g["stage"] is JsonValue v && v.TryGetValue(out string? stage) ? stage : null;
            var characters = g["characters"] as JsonArray ?? [new JsonArray(), new JsonArray()];
            for (var s = 0; s < characters.Count; s++)
                game.Characters[TeamOfSlot(s, swapped)] = Strings(characters[s]);
            Games.Add(game);
        }
        SetBestOf(BestOf);
    }

    static List<string?> Strings(JsonNode? node) => [.. (node as JsonArray ?? []).Select(c => c is null ? null : Json.PyText(c))];

    // =====================================================
    // SCORE
    // =====================================================
    public (int Team1, int Team2) Score() => (Games.Count(g => g.Winner == 1), Games.Count(g => g.Winner == 2));

    /// <summary>The set's score (team 1, team 2) once game index was played, or null if it wasn't
    /// played yet.</summary>
    public (int Team1, int Team2)? ScoreAfter(int index)
    {
        if (index < 0 || index >= Games.Count || Games[index].Winner is null) return null;
        var played = Games.Take(index + 1).ToList();
        return (played.Count(g => g.Winner == 1), played.Count(g => g.Winner == 2));
    }

    public List<int> Wins(int team) => [.. Games.Select((g, i) => (g, i)).Where(x => x.g.Winner == team).Select(x => x.i)];

    /// <summary>The game being played: the first one without a result.</summary>
    public int CurrentGameIndex()
    {
        var index = Games.FindIndex(g => g.Winner is null);
        return index >= 0 ? index : Games.Count;
    }

    /// <summary>Team that won the set by games, or null.</summary>
    public int? SetWinnerTeam()
    {
        var (t1, t2) = Score();
        return t1 == t2 ? null : t1 > t2 ? 1 : 2;
    }

    public bool HasResults() => Games.Any(g => g.Winner is not null);

    // =====================================================
    // SAVING
    // =====================================================
    public JsonObject ToJson() => new()
    {
        ["bestOf"] = BestOf,
        ["games"] = new JsonArray([.. Games.Select(GameJson)]),
    };

    /// <summary>A game in the saved format, also the web reporting pages' format.</summary>
    public static JsonObject GameJson(Game g)
    {
        var characters = new JsonObject();
        foreach (var (team, list) in g.Characters)
            characters[team.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonArray([.. list.Select(c => (JsonNode?)c)]);
        return new() { ["winner"] = g.Winner, ["stage"] = g.Stage, ["characters"] = characters };
    }

    public static GameReport FromJson(JsonObject? data)
    {
        var report = new GameReport { BestOf = SeedPerformance.ToInt(data?["bestOf"]) ?? 0 };
        foreach (var g in (data?["games"] as JsonArray ?? []).Select(g => g as JsonObject ?? []))
        {
            var game = new Game
            {
                Winner = SeedPerformance.ToInt(g["winner"]),
                Stage = g["stage"] is JsonValue v && v.TryGetValue(out string? stage) ? stage : null,
            };
            foreach (var (k, v2) in g["characters"] as JsonObject ?? [])
                if (int.TryParse(k, out var team)) game.Characters[team] = Strings(v2);
            report.Games.Add(game);
        }
        return report;
    }

    // =====================================================
    // START.GG
    // =====================================================
    /// <summary>start.gg slot (0 or 1) of a scoreboard team (1 or 2).</summary>
    public static int SlotOfTeam(int team, bool swapped) => swapped ? 1 - (team - 1) : team - 1;

    public static int TeamOfSlot(int slot, bool swapped) => (swapped ? 1 - slot : slot) + 1;

    /// <summary>The games in start.gg's BracketSetGameDataInput format. Undecided games and draws
    /// (start.gg can't take them) are left out.</summary>
    public static JsonArray BuildGameData(GameReport report, IReadOnlyList<string?> entrantIds, bool swapped,
        Func<string, long?>? characterId = null, Func<string, long?>? stageId = null)
    {
        var gameData = new JsonArray();
        for (var i = 0; i < report.Games.Count; i++)
        {
            var g = report.Games[i];
            if (g.Winner is not (1 or 2)) continue;
            var game = new JsonObject
            {
                ["gameNum"] = i + 1,
                ["winnerId"] = entrantIds[SlotOfTeam(g.Winner.Value, swapped)] ?? "None",
            };
            if (!string.IsNullOrEmpty(g.Stage) && stageId?.Invoke(g.Stage) is { } stage) game["stageId"] = stage.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var selections = new JsonArray();
            foreach (var team in new[] { 1, 2 })
            {
                var entrant = entrantIds[SlotOfTeam(team, swapped)] ?? "None";
                foreach (var character in g.Characters.GetValueOrDefault(team) ?? [])
                    if (!string.IsNullOrEmpty(character) && characterId?.Invoke(character) is { } id)
                        selections.Add(new JsonObject { ["entrantId"] = entrant, ["characterId"] = id });
            }
            if (selections.Count > 0) game["selections"] = selections;
            gameData.Add(game);
        }
        return gameData;
    }

    public static string? SetWinnerEntrant(GameReport report, IReadOnlyList<string?> entrantIds, bool swapped) =>
        report.SetWinnerTeam() is { } team ? entrantIds[SlotOfTeam(team, swapped)] ?? "None" : null;

    public const string MarkInProgress = """

        mutation MarkSetInProgress($setId: ID!) {
          markSetInProgress(setId: $setId) { id state }
        }
        """;

    public const string UpdateSet = """

        mutation UpdateBracketSet($setId: ID!, $winnerId: ID, $gameData: [BracketSetGameDataInput]) {
          updateBracketSet(setId: $setId, winnerId: $winnerId, gameData: $gameData) { id state }
        }
        """;

    public const string ReportSet = """

        mutation ReportBracketSet($setId: ID!, $winnerId: ID, $gameData: [BracketSetGameDataInput]) {
          reportBracketSet(setId: $setId, winnerId: $winnerId, gameData: $gameData) { id state }
        }
        """;

    /// <summary>A DQ: the set is won by winnerId, without games.</summary>
    public const string ReportDQ = """

        mutation ReportBracketSetDQ($setId: ID!, $winnerId: ID!) {
          reportBracketSet(setId: $setId, winnerId: $winnerId, isDQ: true) { id state }
        }
        """;

    public const string ResetSet = """

        mutation ResetSet($setId: ID!) {
          resetSet(setId: $setId) { id state }
        }
        """;

    // Getting a set to where it'll be played, from the stream queue
    public const string MarkSetCalled = """

        mutation MarkSetCalled($setId: ID!) {
          markSetCalled(setId: $setId) { id state }
        }
        """;

    public const string AssignStream = """

        mutation AssignStream($setId: ID!, $streamId: ID!) {
          assignStream(setId: $setId, streamId: $streamId) { id state }
        }
        """;

    public const string AssignStation = """

        mutation AssignStation($setId: ID!, $stationId: ID!) {
          assignStation(setId: $setId, stationId: $stationId) { id state }
        }
        """;

    public const string CurrentUser = """

        query CurrentUser {
          currentUser { id slug player { gamerTag } }
        }
        """;
}
