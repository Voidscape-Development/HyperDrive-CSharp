using System.Text.Json;
using System.Text.Json.Nodes;
using HyperDrive.Core.Tournament;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Reporting;

/// <summary>
/// What the web reporting pages work with (ReportingStore.py): the event's sets as start.gg has
/// them, the results players submit from a reporting station until an admin approves or rejects
/// them, and a log of everything reported from the web pages. A set's teams are its start.gg slots:
/// team 1 is the first slot, team 2 the second, in the games' format of GameReport.ToJson().
/// </summary>
public static class Reporting
{
    // start.gg's set states
    public const int NotStarted = 1;
    public const int InProgress = 2;
    public const int Completed = 3;
    public const int Called = 6;
    public static readonly int[] OpenStates = [NotStarted, InProgress, Called];

    // Submission statuses
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    /// <summary>Another submission of the same set was approved.</summary>
    public const string Superseded = "superseded";

    // What may be wrong with a pending submission, see Conflicts()
    public const string ConflictCompleted = "completed";
    public const string ConflictEntrants = "entrants_changed";
    public const string ConflictDuplicate = "duplicate";
    public const string ConflictUpdated = "updated";
    public const string ConflictMissing = "missing";

    public const int MaxGames = 15;
    public const int MaxCharacters = 8;
    public const int MaxText = 64;

    static JsonObject Obj(JsonNode? node) => node as JsonObject ?? [];
    static string? Id(JsonNode? value) => value is null ? null : Json.PyText(value);
    static JsonNode? Copy(JsonNode? node) => node?.DeepClone();

    // =====================================================
    // SETS
    // =====================================================
    /// <summary>A start.gg set (StartGGReportingSet(s)Query) as the pages use it.</summary>
    public static JsonObject ParseSet(JsonNode? node)
    {
        var n = Obj(node);
        var entrants = new JsonArray();
        foreach (var slot in (n["slots"] as JsonArray ?? []).Take(2))
        {
            var entrant = Obj(Obj(slot)["entrant"]);
            entrants.Add(new JsonObject { ["id"] = Id(entrant["id"]), ["name"] = Text(entrant["name"]) ?? "" });
        }
        while (entrants.Count < 2) entrants.Add(new JsonObject { ["id"] = null, ["name"] = "" });
        var station = Obj(n["station"]);
        var stream = Obj(n["stream"]);
        var group = Obj(n["phaseGroup"]);
        var phase = Obj(group["phase"]);
        return new()
        {
            ["id"] = Id(n["id"]),
            ["identifier"] = Text(n["identifier"]) ?? "",
            ["round"] = Copy(n["round"]),
            ["roundText"] = Text(n["fullRoundText"]) ?? "",
            ["phase"] = Text(phase["name"]) ?? "",
            ["phaseId"] = Id(phase["id"]),
            ["phaseGroup"] = Text(group["displayIdentifier"]) ?? "",
            ["phaseGroupId"] = Id(group["id"]),
            ["state"] = SeedPerformance.ToInt(n["state"]) is { } state and not 0 ? state : NotStarted,
            ["bestOf"] = Copy(n["totalGames"]),
            ["entrants"] = entrants,
            ["scores"] = new JsonArray(Copy(n["entrant1Score"]), Copy(n["entrant2Score"])),
            ["winnerId"] = Id(n["winnerId"]),
            ["station"] = station["id"] is not null ? new JsonObject { ["id"] = Id(station["id"]), ["number"] = Copy(station["number"]) } : null,
            ["stream"] = stream["id"] is not null ? new JsonObject { ["id"] = Id(stream["id"]), ["name"] = Text(stream["streamName"]) ?? "" } : null,
            ["startedAt"] = Copy(n["startedAt"]),
            ["completedAt"] = Copy(n["completedAt"]),
            ["updatedAt"] = Copy(n["updatedAt"]),
        };
    }

    static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) && s != "" ? s : null;

    /// <summary>Both players are known: the set can be played and reported.</summary>
    public static bool IsReady(JsonObject set) => (set["entrants"] as JsonArray ?? []).All(e => Brackets.BracketMatch.Truthy(Obj(e)["id"]));

    /// <summary>A set players can report: both players known, not finished.</summary>
    public static bool IsOpen(JsonObject set) => IsReady(set) && Json.Number(set["state"]) is { } s && OpenStates.Contains((int)s) && s == (int)s;

    public static string SetName(JsonObject set)
    {
        var names = (set["entrants"] as JsonArray ?? []).Select(e => Text(Obj(e)["name"]) ?? "?").ToList();
        return names.Count > 0 ? string.Join(" vs ", names) : Id(set["id"]) ?? "";
    }

    // =====================================================
    // GAMES
    // =====================================================
    /// <summary>A text from a page, cut to MaxText, or null when empty.</summary>
    public static string? CutText(JsonNode? value)
    {
        if (value is null || (value is JsonValue v && v.TryGetValue(out string? s) && s == "")) return null;
        var text = Json.PyText(value);
        return text.Length > MaxText ? text[..MaxText] : text;
    }

    /// <summary>Games sent by a page, checked: [{"winner": 1, 2 or null, "stage": codename or null,
    /// "characters": {"1": [en_name], "2": [en_name]}}]. Throws ArgumentException if it isn't a list.</summary>
    public static JsonArray NormalizeGames(JsonNode? games)
    {
        if (games is not JsonArray list) throw new ArgumentException("games must be a list");
        var result = new List<JsonObject>();
        foreach (var item in list.Take(MaxGames))
        {
            var game = Obj(item);
            var winner = SeedPerformance.ToInt(game["winner"]);
            var characters = Obj(game["characters"]);
            var teams = new JsonObject();
            foreach (var team in new[] { "1", "2" })
                teams[team] = new JsonArray([.. (characters[team] as JsonArray ?? []).Take(MaxCharacters)
                    .Select(CutText).Where(c => c is not null).Select(c => (JsonNode?)c)]);
            result.Add(new JsonObject
            {
                ["winner"] = winner is 1 or 2 ? winner : null,
                ["stage"] = CutText(game["stage"]),
                ["characters"] = teams,
            });
        }
        // Games after the last one played aren't needed
        while (result.Count > 0 && result[^1]["winner"] is null) result.RemoveAt(result.Count - 1);
        return new JsonArray([.. result]);
    }

    static string? Lookup(Func<JsonNode, string?>? lookup, JsonNode? value)
    {
        if (value is null || lookup is null) return null;
        // The game's assets aren't loaded, or don't know it
        try { return lookup(value); }
        catch (Exception) { return null; }
    }

    /// <summary>A start.gg set's games (its "games" field), in the pages' format. Stages and
    /// characters the game's assets don't know are left out.</summary>
    public static JsonArray ProviderGames(JsonNode? node, IEnumerable<JsonNode?> entrantIds,
        Func<JsonNode, string?>? stageCodename = null, Func<JsonNode, string?>? characterName = null)
    {
        var ids = entrantIds.Select(Json.PyText).ToList();
        var games = new JsonArray();
        foreach (var game in (Obj(node)["games"] as JsonArray ?? []).Select(Obj).OrderBy(g => Json.Number(g["orderNum"]) ?? 0))
        {
            var winner = game["winnerId"] is { } w ? Json.PyText(w) : null;
            var characters = new JsonObject { ["1"] = new JsonArray(), ["2"] = new JsonArray() };
            foreach (var selection in (game["selections"] as JsonArray ?? []).Select(Obj))
            {
                var entrant = Json.PyText(Obj(selection["entrant"])["id"]);
                if (ids.IndexOf(entrant) is var index and >= 0 && Lookup(characterName, selection["selectionValue"]) is { Length: > 0 } name)
                    ((JsonArray)characters[(index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)]!).Add(name);
            }
            games.Add(new JsonObject
            {
                ["winner"] = winner is not null && ids.IndexOf(winner) is var i and >= 0 ? i + 1 : null,
                ["stage"] = Lookup(stageCodename, Obj(game["stage"])["id"]),
                ["characters"] = characters,
            });
        }
        return games;
    }

    public static GameReport Report(JsonNode? games) =>
        GameReport.FromJson(new JsonObject { ["bestOf"] = 0, ["games"] = games?.DeepClone() });

    public static JsonArray Score(JsonNode? games)
    {
        var (t1, t2) = Report(games).Score();
        return [t1, t2];
    }

    /// <summary>1 or 2, or null while the score is tied.</summary>
    public static int? WinnerTeam(JsonNode? games) => Report(games).SetWinnerTeam();

    public static List<string?> EntrantIds(JsonObject set) => [.. (set["entrants"] as JsonArray ?? []).Select(e => Id(Obj(e)["id"]))];

    /// <summary>start.gg's variables to report (final) or update the set's games.</summary>
    public static JsonObject Variables(JsonObject set, JsonNode? games, bool final,
        Func<string, long?>? characterId = null, Func<string, long?>? stageId = null)
    {
        var report = Report(games);
        var entrantIds = EntrantIds(set);
        var variables = new JsonObject { ["gameData"] = GameReport.BuildGameData(report, entrantIds, false, characterId, stageId) };
        if (final) variables["winnerId"] = GameReport.SetWinnerEntrant(report, entrantIds, false);
        return variables;
    }

    /// <summary>start.gg's variables to report a DQ won by team 1 or 2.</summary>
    public static JsonObject DQVariables(JsonObject set, int winnerTeam) => new() { ["winnerId"] = EntrantIds(set)[winnerTeam - 1] };

    // =====================================================
    // SUBMISSIONS
    // =====================================================
    /// <summary>Why a pending submission may not be right anymore, from the set as start.gg has
    /// it now (null if it's not found).</summary>
    public static List<string> Conflicts(JsonObject submission, JsonObject? current, int pendingCount = 1)
    {
        if (current is null) return [ConflictMissing];
        var conflicts = new List<string>();
        var set = Obj(submission["set"]);
        if (Json.Number(current["state"]) == Completed) conflicts.Add(ConflictCompleted);
        if (!EntrantIds(current).SequenceEqual(EntrantIds(set))) conflicts.Add(ConflictEntrants);
        if (pendingCount > 1) conflicts.Add(ConflictDuplicate);
        var updated = Json.Number(current["updatedAt"]) ?? 0;
        if (!conflicts.Contains(ConflictCompleted) && updated != 0 && updated > (Json.Number(submission["createdAt"]) ?? 0)
            && !Json.SameValue(current["state"], set["state"]))
            conflicts.Add(ConflictUpdated);
        return conflicts;
    }
}

/// <summary>The submissions and the log, kept in user_data/web_reporting.json so they survive a
/// restart (ReportingStore.py).</summary>
public sealed class ReportingStore(string path, Func<double>? clock = null, ILogger? logger = null)
{
    /// <summary>Resolved submissions and log entries kept.</summary>
    public const int MaxResolved = 500;
    public const int MaxLog = 1000;

    readonly ILogger _logger = logger ?? NullLogger.Instance;
    readonly Func<double> _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
    readonly Lock _lock = new();
    List<JsonObject> _submissions = [];
    List<JsonObject> _log = [];
    bool _loaded;

    public string Path { get; } = path;

    /// <summary>The store of the program in root, at user_data/web_reporting.json.</summary>
    public static ReportingStore ForRoot(string root, Func<double>? clock = null, ILogger? logger = null) =>
        new(System.IO.Path.Combine(root, "user_data", "web_reporting.json"), clock, logger);

    // =====================================================
    // SAVING
    // =====================================================
    public void Load()
    {
        lock (_lock)
        {
            _loaded = true;
            JsonObject data;
            try { data = JsonNode.Parse(File.ReadAllBytes(Path)) as JsonObject ?? throw new JsonException("Not an object"); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return; }
            catch (Exception e)
            {
                // A broken file is kept aside rather than overwritten
                _logger.LogWarning(e, "{Path} can't be read, kept as .broken", Path);
                try { File.Move(Path, Path + ".broken", overwrite: true); }
                catch (IOException) { }
                return;
            }
            _submissions = [.. (data["submissions"] as JsonArray ?? []).OfType<JsonObject>().Select(s => (JsonObject)s.DeepClone())];
            _log = [.. (data["log"] as JsonArray ?? []).OfType<JsonObject>().Select(s => (JsonObject)s.DeepClone())];
        }
    }

    void Ensure()
    {
        if (!_loaded) Load();
    }

    public void Save()
    {
        lock (_lock)
        {
            if (System.IO.Path.GetDirectoryName(Path) is { Length: > 0 } folder) Directory.CreateDirectory(folder);
            var temp = Path + ".tmp";
            var data = new JsonObject
            {
                ["submissions"] = new JsonArray([.. _submissions.Select(s => s.DeepClone())]),
                ["log"] = new JsonArray([.. _log.Select(s => s.DeepClone())]),
            };
            File.WriteAllText(temp, data.ToJsonString(Json.Indented));
            File.Move(temp, Path, overwrite: true);
        }
    }

    void Prune()
    {
        var resolved = _submissions.Where(s => (string?)s["status"] != Reporting.Pending).ToList();
        if (resolved.Count > MaxResolved)
        {
            var drop = resolved.Take(resolved.Count - MaxResolved).ToHashSet(ReferenceEqualityComparer.Instance);
            _submissions = [.. _submissions.Where(s => !drop.Contains(s))];
        }
        if (_log.Count > MaxLog) _log.RemoveRange(0, _log.Count - MaxLog);
    }

    // =====================================================
    // SUBMISSIONS
    // =====================================================
    /// <summary>A result submitted from a reporting station, waiting for approval. The set is
    /// ParseSet's.</summary>
    public JsonObject Add(JsonObject set, JsonNode? games, string? station = "", JsonNode? stationNumber = null,
        string? submitter = "", string? address = "")
    {
        var normalized = Reporting.NormalizeGames(games);
        lock (_lock)
        {
            Ensure();
            var submission = new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString("N")[..12],
                ["setId"] = set["id"]?.DeepClone(),
                ["set"] = set.DeepClone(),
                ["games"] = normalized,
                ["score"] = Reporting.Score(normalized),
                ["winner"] = Reporting.WinnerTeam(normalized),
                ["station"] = Reporting.CutText(station) ?? "",
                ["stationNumber"] = stationNumber?.DeepClone(),
                ["submitter"] = Reporting.CutText(submitter) ?? "",
                ["address"] = address ?? "",
                ["createdAt"] = _clock(),
                ["status"] = Reporting.Pending,
                ["resolvedAt"] = null,
                ["resolvedBy"] = "",
                ["message"] = "",
            };
            _submissions.Add(submission);
            AddLog("submitted", set, by: StationName(submission), score: submission["score"]);
            return submission;
        }
    }

    static string StationName(JsonObject submission) => (string?)submission["station"] is { Length: > 0 } s ? s : "Reporting station";

    /// <summary>The submission (the store's own object: change it under no other lock than the
    /// store's, through its methods).</summary>
    public JsonObject? Get(string? id)
    {
        lock (_lock)
        {
            Ensure();
            return _submissions.FirstOrDefault(s => (string?)s["id"] == id);
        }
    }

    /// <summary>Newest last.</summary>
    public List<JsonObject> Submissions(string? status = null)
    {
        lock (_lock)
        {
            Ensure();
            return [.. _submissions.Where(s => status is null || (string?)s["status"] == status)];
        }
    }

    public int PendingCount() => Submissions(Reporting.Pending).Count;

    /// <summary>How many pending submissions each set has, by set id.</summary>
    public Dictionary<string, int> PendingBySet() =>
        Submissions(Reporting.Pending).GroupBy(s => Json.PyText(s["setId"])).ToDictionary(g => g.Key, g => g.Count());

    static void Update(JsonObject submission, string status, double now, string by, string message)
    {
        submission["status"] = status;
        submission["resolvedAt"] = now;
        submission["resolvedBy"] = by;
        submission["message"] = message;
    }

    /// <summary>Approves or rejects a pending submission. Approving one supersedes the set's
    /// other pending submissions. games: the games as edited by the admin.</summary>
    public JsonObject? Resolve(string id, string status, string by = "Admin", string? message = "", JsonNode? games = null)
    {
        lock (_lock)
        {
            if (Get(id) is not { } submission || (string?)submission["status"] != Reporting.Pending) return null;
            var now = _clock();
            if (games is not null)
            {
                var normalized = Reporting.NormalizeGames(games);
                if (!Json.SameValue(normalized, submission["games"]))
                {
                    submission["originalGames"] = submission["games"]!.DeepClone();
                    submission["games"] = normalized;
                    submission["score"] = Reporting.Score(normalized);
                    submission["winner"] = Reporting.WinnerTeam(normalized);
                }
            }
            Update(submission, status, now, by, message ?? "");
            if (status == Reporting.Approved)
                foreach (var other in _submissions)
                    if (other != submission && Json.SameValue(other["setId"], submission["setId"]) && (string?)other["status"] == Reporting.Pending)
                        Update(other, Reporting.Superseded, now, by, "Another result was approved");
            AddLog(status == Reporting.Approved ? "approved" : "rejected", submission["set"] as JsonObject ?? [],
                by: by, score: submission["score"], message: message, submitter: StationName(submission));
            return submission;
        }
    }

    /// <summary>The set was reported another way: its pending submissions are dropped. Returns how many.</summary>
    public int SupersedePending(JsonNode? setId, string by = "Admin")
    {
        lock (_lock)
        {
            var count = 0;
            foreach (var s in Submissions(Reporting.Pending).Where(s => Json.SameValue(s["setId"], setId)))
            {
                Update(s, Reporting.Superseded, _clock(), by, "The set was reported from the Admin page");
                count++;
            }
            if (count > 0) Save();
            return count;
        }
    }

    // =====================================================
    // LOG
    // =====================================================
    /// <summary>Saves the store, with what happened.</summary>
    public void AddLog(string action, JsonObject? set, string? by = "", bool ok = true, string? message = "", JsonNode? score = null,
        string? submitter = "")
    {
        lock (_lock)
        {
            Ensure();
            set ??= [];
            _log.Add(new JsonObject
            {
                ["time"] = _clock(),
                ["action"] = action,
                ["setId"] = set["id"]?.DeepClone(),
                ["setName"] = Reporting.SetName(set),
                ["round"] = (string?)set["roundText"] ?? "",
                ["by"] = by ?? "",
                ["submitter"] = submitter ?? "",
                ["ok"] = ok,
                ["message"] = message ?? "",
                ["score"] = score?.DeepClone(),
            });
            Prune();
            Save();
        }
    }

    /// <summary>Newest first.</summary>
    public List<JsonObject> Log(int limit = 200)
    {
        lock (_lock)
        {
            Ensure();
            return [.. Enumerable.Reverse(_log.TakeLast(limit).ToList())];
        }
    }
}
