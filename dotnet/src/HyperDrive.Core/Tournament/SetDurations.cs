using System.Text.Json.Nodes;

namespace HyperDrive.Core.Tournament;

/// <summary>
/// How long the event's sets take, and when the sets of a stream queue should start from that
/// (SetDurations.py). The sets come from a provider's GetSetDurations: {startedAt, completedAt,
/// totalGames, dq}. Durations are {best of: [seconds]}, with every set's under <see cref="All"/>.
/// </summary>
public static class SetDurations
{
    /// <summary>Sets shorter or longer than this are left out of the durations: a set reported
    /// long after it was played, or one started by mistake.</summary>
    public const int MinSetSecs = 60;
    public const int MaxSetSecs = 3 * 60 * 60;
    /// <summary>Durations of sets of the same length (best of 3, best of 5...) are only used once
    /// there are this many.</summary>
    public const int MinSamples = 3;
    /// <summary>The key of every set's durations (Python's None).</summary>
    public const int All = 0;

    /// <summary>Seconds the set took, or null if it can't be told or doesn't look like a real set.</summary>
    public static long? SetDuration(JsonNode? startedAt, JsonNode? completedAt)
    {
        if (SeedPerformance.ToInt(completedAt) is not { } end || SeedPerformance.ToInt(startedAt) is not { } start) return null;
        long seconds = end - start;
        return seconds is >= MinSetSecs and <= MaxSetSecs ? seconds : null;
    }

    /// <summary>The durations of completed sets.</summary>
    public static Dictionary<int, List<long>> Durations(IEnumerable<JsonNode?>? sets)
    {
        var result = new Dictionary<int, List<long>> { [All] = [] };
        foreach (var s in (sets ?? []).OfType<JsonObject>())
        {
            if (s.Count == 0 || Brackets.BracketMatch.Truthy(s["dq"])) continue;
            if (SetDuration(s["startedAt"], s["completedAt"]) is not { } seconds) continue;
            result[All].Add(seconds);
            if (SeedPerformance.ToInt(s["totalGames"]) is { } bestOf and not 0)
            {
                if (!result.TryGetValue(bestOf, out var list)) result[bestOf] = list = [];
                list.Add(seconds);
            }
        }
        return result;
    }

    /// <summary>How long a set (of that length, when there's enough data on those) takes, or null
    /// without data.</summary>
    public static long? SetSeconds(IReadOnlyDictionary<int, List<long>>? durations, JsonNode? bestOf = null)
    {
        durations ??= new Dictionary<int, List<long>>();
        var key = SeedPerformance.ToInt(bestOf) ?? All;
        var samples = durations.GetValueOrDefault(key) ?? [];
        if (key == All || samples.Count < MinSamples) samples = durations.GetValueOrDefault(All) ?? [];
        if (samples.Count == 0) return null;
        var sorted = samples.Order().ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (long)((sorted[mid - 1] + sorted[mid]) / 2.0);
    }

    /// <summary>
    /// When each set of a stream's queue (next set first) should start, with each set taking as
    /// long as sets usually do. Sets in progress count for what's left of them. (eta, minutes from
    /// now) in the same order, (null, null) for sets it can't tell (no data yet, or finished).
    /// </summary>
    public static List<(long? Eta, long? Minutes)> EstimateStarts(IEnumerable<JsonNode?>? sets,
        IReadOnlyDictionary<int, List<long>>? durations, double? now = null)
    {
        var current = now ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var result = new List<(long?, long?)>();
        var t = current;
        var known = true;
        foreach (var node in sets ?? [])
        {
            var s = node as JsonObject ?? [];
            var seconds = SetSeconds(durations, s["best_of"]);
            var state = Json.Number(s["state"]);
            if (state == 3)
            {
                result.Add((null, null));
                continue;
            }
            if (seconds is null) known = false;
            if (state == 2)
            {
                // Already started: it ends when a set usually would
                var started = Json.Number(s["started_at"]) is { } st and not 0 ? st : (double?)null;
                if (seconds is { } secs)
                {
                    var elapsed = started is { } begun ? Math.Max(0, current - begun) : 0;
                    t = Math.Max(t, current + Math.Max(0, secs - elapsed));
                }
                result.Add(((long)(started ?? current), 0));
                continue;
            }
            if (!known)
            {
                result.Add((null, null));
                continue;
            }
            result.Add(((long)t, (long)Math.Max(0, Math.Round((t - current) / 60))));
            t += seconds!.Value;
        }
        return result;
    }
}
