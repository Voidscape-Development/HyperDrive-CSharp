using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperDrive.Core;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>Python's ways with values, for the JSON-shaped data the scoreboard handles.</summary>
public static class Py
{
    /// <summary>null, false, 0, "" and empty lists and objects are false.</summary>
    public static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.String => v.GetValue<string>() != "",
            JsonValueKind.Number => Json.Number(v) != 0,
            _ => true,
        },
        _ => true,
    };

    /// <summary>A string value, "" for anything else.</summary>
    public static string Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : "";

    /// <summary>str() of a value, "" for null.</summary>
    public static string Str(JsonNode? node) => node is null ? "" : Json.PyText(node);

    /// <summary>A whole number, from a number or a numeric string.</summary>
    public static int? Int(JsonNode? node) => Json.Number(node) is { } n ? (int)n
        : int.TryParse(Text(node), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;

    public static bool? Bool(JsonNode? node) => node is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False
        ? v.GetValue<bool>() : node is null ? null : Truthy(node);

    /// <summary>Python's ==: 5 and 5.0 are the same, 5 and "5" aren't.</summary>
    public static bool Same(JsonNode? a, JsonNode? b) =>
        Json.Number(a) is { } x && Json.Number(b) is { } y ? x == y : Json.SameValue(a, b);

    /// <summary>str(a) == str(b), None for null.</summary>
    public static bool SameText(JsonNode? a, JsonNode? b) => Json.PyText(a) == Json.PyText(b);

    /// <summary>"{0}" in a translated text.</summary>
    public static string Format(string text, params object?[] values)
    {
        for (var i = 0; i < values.Length; i++)
            text = text.Replace("{" + i.ToString(CultureInfo.InvariantCulture) + "}", Convert.ToString(values[i], CultureInfo.InvariantCulture));
        return text;
    }

    public static string App(string text, params object?[] values) => Format(Tr.App(text), values);
}

/// <summary>
/// What the set list, the tracking bar and the stream/station picker show of a set
/// (SelectSetWindow.py's, SelectStationWindow.py's and TrackingBar.py's functions). Sets are the
/// provider's: from the set list ({p1_name, round_name, tournament_phase, stream, station, state...})
/// or from a queue ({team: {"1": {teamName, player}}, match, phase}).
/// </summary>
public static class SetInfo
{
    public const string InProgress = "in_progress", Called = "called", Upcoming = "upcoming", Completed = "completed";
    /// <summary>The order of the groups in the set list.</summary>
    public static readonly string[] StatusOrder = [InProgress, Called, Upcoming, Completed];

    // The status buttons of the set list, and the sets each one shows
    public const string ShowNotFinished = "not_finished", ShowInProgress = "in_progress", ShowCompleted = "completed", ShowAll = "all";
    public static readonly Dictionary<string, string[]> ShownStatuses = new()
    {
        [ShowNotFinished] = [InProgress, Called, Upcoming],
        [ShowInProgress] = [InProgress],
        [ShowCompleted] = [Completed],
        [ShowAll] = StatusOrder,
    };

    public const string ModeSet = "set", ModeStream = "stream", ModeStation = "station";
    // start.gg's state of a finished set
    const int StateCompleted = 3;

    // =====================================================
    // SETS
    // =====================================================
    /// <summary>start.gg's set states: 2 in progress, 3 finished, 6 called; the others (1 created,
    /// 4 ready, 7 queued) haven't started.</summary>
    public static string SetStatus(JsonObject s) => Py.Int(s["state"]) switch
    {
        2 => InProgress,
        3 => Completed,
        6 => Called,
        _ => Upcoming,
    };

    public static string StatusName(string status) => status switch
    {
        InProgress => Tr.App("In progress"),
        Called => Tr.App("Called"),
        Completed => Tr.App("Completed"),
        _ => Tr.App("Upcoming"),
    };

    /// <summary>"https://twitch.tv/name" is "name", "https://youtube.com/@name/live" (parry.gg's) "@name".</summary>
    public static string StreamName(string? url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        var parts = PathOf(url).Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count > 1 && parts[^1].Equals("live", StringComparison.OrdinalIgnoreCase)) parts.RemoveAt(parts.Count - 1);
        return parts.Count > 0 ? parts[^1] : url;
    }

    static Uri? Parse(string url) => Uri.TryCreate(url.Contains("://") ? url : "https://" + url, UriKind.Absolute, out var uri) ? uri : null;
    static string PathOf(string url) => Parse(url)?.AbsolutePath.Trim('/') ?? "";

    /// <summary>The name the provider gives the set's stream, else the one in its address.</summary>
    public static string SetStreamName(JsonObject s) => Py.Truthy(s["stream_name"]) ? Py.Str(s["stream_name"]) : StreamName(Py.Text(s["stream"]));

    static readonly (string Platform, string[] Hosts)[] Platforms =
        [("twitch", ["twitch.tv"]), ("youtube", ["youtube.com", "youtu.be"]), ("kick", ["kick.com"])];

    /// <summary>"twitch", "youtube" or "kick" from the stream's address, null for anything else.</summary>
    public static string? StreamPlatform(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        var host = Parse(url)?.Host ?? "";
        return Platforms.FirstOrDefault(p => p.Hosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal))).Platform;
    }

    public static string StationText(JsonObject s) => s["station"] is null || Py.Str(s["station"]) is "" or "-1" ? "" : Py.Str(s["station"]);

    public static string SeedText(JsonNode? seed) => seed is null || Py.Str(seed) is "" or "-1" ? "" : Py.Str(seed);

    /// <summary>For doubles, each team's players, to show under the team names.</summary>
    public static string[] TeamMembers(JsonObject s)
    {
        string[] members = ["", ""];
        if (s["entrants"] is JsonArray { Count: > 0 } entrants && entrants[0] is JsonArray { Count: > 1 })
            for (var t = 0; t < Math.Min(2, entrants.Count); t++)
                members[t] = string.Join(", ", (entrants[t] as JsonArray ?? []).Select(p => Py.Str(p?["gamerTag"])));
        return members;
    }

    public static bool HasEmptySlot(JsonObject s) => !Py.Truthy(s["p1_name"]) || !Py.Truthy(s["p2_name"]);

    public static string SearchText(JsonObject s) => string.Join(" ",
        [Py.Str(s["p1_name"]), Py.Str(s["p2_name"]), .. TeamMembers(s), Py.Str(s["round_name"]), Py.Str(s["tournament_phase"]),
         SetStreamName(s), StationText(s)]).ToLowerInvariant();

    /// <summary>The streams, stations (by number) and phases (in the sets' order) the sets have.</summary>
    public static (List<string> Streams, List<string> Stations, List<string> Phases) FilterOptions(IEnumerable<JsonObject> sets)
    {
        var list = sets.ToList();
        var streams = list.Select(SetStreamName).Where(s => s != "").Distinct().Order(StringComparer.OrdinalIgnoreCase).ToList();
        var stations = list.Select(StationText).Where(s => s != "").Distinct()
            .OrderBy(s => !s.All(char.IsDigit)).ThenBy(s => s.All(char.IsDigit) && s.Length < 10 ? int.Parse(s, CultureInfo.InvariantCulture) : 0)
            .ThenBy(s => s, StringComparer.Ordinal).ToList();
        var phases = list.Where(s => Py.Truthy(s["tournament_phase"])).Select(s => Py.Str(s["tournament_phase"])).Distinct().ToList();
        return (streams, stations, phases);
    }

    /// <summary>The sets to list, by status in StatusOrder, leaving out empty groups. Every word
    /// of text has to match. stream, station and phase are null for any.</summary>
    public static List<(string Status, List<JsonObject> Sets)> GroupSets(IEnumerable<JsonObject> sets, string show = ShowNotFinished,
        string text = "", bool hideEmptySlots = false, string? stream = null, string? station = null, string? phase = null)
    {
        var words = text.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var statuses = ShownStatuses[show];
        var groups = StatusOrder.ToDictionary(s => s, _ => new List<JsonObject>());
        foreach (var s in sets)
        {
            var status = SetStatus(s);
            if (!statuses.Contains(status) || hideEmptySlots && HasEmptySlot(s)) continue;
            if (stream is not null && SetStreamName(s) != stream || station is not null && StationText(s) != station) continue;
            if (phase is not null && Py.Str(s["tournament_phase"]) != phase) continue;
            if (words.Length > 0 && !words.All(SearchText(s).Contains)) continue;
            groups[status].Add(s);
        }
        return [.. StatusOrder.Where(s => groups[s].Count > 0).Select(s => (s, groups[s]))];
    }

    public static bool ShowsScore(JsonObject s) => SetStatus(s) is InProgress or Completed;

    public static string ScoreText(JsonObject s) =>
        ShowsScore(s) ? $"{Py.Int(s["team1score"]) ?? 0}–{Py.Int(s["team2score"]) ?? 0}" : "";

    // =====================================================
    // QUEUES
    // =====================================================
    /// <summary>A stream's or station's queue ({"1": set, "2": ...}) as a list in its order.</summary>
    public static List<JsonObject> QueueSets(JsonNode? queue) => queue is JsonObject q
        ? [.. q.OrderBy(p => int.TryParse(p.Key, out var n) ? n : 0).Select(p => p.Value).OfType<JsonObject>()]
        : [];

    /// <summary>The queue of a stream. parry.gg names its slots "&lt;stream&gt; (Slot 1/2)", their queue "&lt;stream&gt;".</summary>
    public static JsonNode? QueueFor(string identifier, JsonObject? queues)
    {
        var name = identifier.ToLowerInvariant();
        var byName = (queues ?? []).GroupBy(p => p.Key.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().Value);
        if (byName.TryGetValue(name, out var queue)) return queue;
        return byName.FirstOrDefault(p => p.Key != "" && name.StartsWith(p.Key + " (", StringComparison.Ordinal)).Value;
    }

    /// <summary>"A vs B" for a set from the set list or from a queue.</summary>
    public static string SetTitle(JsonObject s)
    {
        var tbd = Tr.App("TBD");
        string[] names;
        if (s.ContainsKey("team"))
            names = [.. new[] { "1", "2" }.Select(key =>
            {
                var team = s["team"]?[key] as JsonObject ?? [];
                var name = Py.Str(team["teamName"]);
                if (name == "")
                    name = string.Join(" / ", (team["player"] as JsonObject ?? []).Select(p =>
                        Py.Truthy(p.Value?["mergedName"]) ? Py.Str(p.Value?["mergedName"]) : Py.Str(p.Value?["name"])).Where(n => n != ""));
                return name == "" ? tbd : name;
            })];
        else
            names = [Py.Truthy(s["p1_name"]) ? Py.Str(s["p1_name"]) : tbd, Py.Truthy(s["p2_name"]) ? Py.Str(s["p2_name"]) : tbd];
        return $"{names[0]} {Tr.App("vs")} {names[1]}";
    }

    public static string SetRound(JsonObject s) => string.Join(" · ", (s.ContainsKey("team")
        ? new[] { s["match"], s["phase"] } : [s["round_name"], s["tournament_phase"]]).Where(Py.Truthy).Select(Py.Str));

    public static string SetLine(JsonObject s) => string.Join(" · ", new[] { SetTitle(s), SetRound(s) }.Where(p => p != ""));

    // =====================================================
    // TRACKING
    // =====================================================
    public static string TrackingTitle(string mode, string name = "") => mode switch
    {
        ModeStream => Py.App("Tracking stream {0}", name),
        ModeStation => Py.App("Tracking station {0}", name),
        _ => Tr.App("Keeping this set updated"),
    };

    public static string CountdownText(long? remainingMs) =>
        remainingMs is null ? Tr.App("checking now...") : Py.App("checks again in {0}s", (remainingMs.Value + 999) / 1000);

    /// <summary>The first set of a queue that isn't the one on the scoreboard and isn't finished.</summary>
    public static JsonObject? NextQueued(IEnumerable<JsonObject?> sets, JsonNode? currentId) => sets.FirstOrDefault(s =>
        s is { Count: > 0 } && !(currentId is not null && Py.SameText(s["id"], currentId)) && Py.Int(s["state"]) != StateCompleted);

    /// <summary>The sets queued after the one on the scoreboard: a stream's from the stream queue
    /// ({stream name: [sets]}), a station's from its queue ({"1": set, ...}). None for a set.</summary>
    public static List<JsonObject> QueueOf(string mode, string name, JsonObject? streamQueues, JsonNode? stationQueue) => mode switch
    {
        ModeStream => QueueFor(name, streamQueues) switch
        {
            JsonArray a => [.. a.OfType<JsonObject>()],
            JsonObject o => QueueSets(o),
            _ => [],
        },
        ModeStation => QueueSets(stationQueue),
        _ => [],
    };
}
