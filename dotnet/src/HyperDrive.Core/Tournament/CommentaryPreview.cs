using System.Text.Json.Nodes;
using HyperDrive.Core.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Tournament;

/// <summary>
/// What the commentary dashboard (/commentary-dashboard) shows about the players of a set that
/// isn't on a scoreboard, e.g. the stream queue's next one (CommentaryPreview.py): their avatar and
/// custom data, and the stats the scoreboard gets for its players (last sets in the event, past
/// events, head-to-head) from the tournament's provider. Stats take a few seconds to come and every
/// commentator's page asks for them, so they're kept for a few minutes.
/// </summary>
public sealed class CommentaryPreview(Func<TournamentDataProvider?> provider, StateManager state, MediaHelper media,
    DynamicExport export, ILogger? logger = null)
{
    public static readonly TimeSpan CacheTime = TimeSpan.FromMinutes(5);

    readonly ILogger _log = logger ?? NullLogger.Instance;
    readonly Dictionary<string, (DateTime At, JsonNode? Value)> _cache = [];

    /// <summary>teams: the set's two teams, each a list of players as in the stream queue
    /// ({name, team, id...}). Stats are only looked up for 1v1 sets, like on the scoreboard.</summary>
    public JsonObject Preview(JsonNode? teams)
    {
        var sides = (teams as JsonArray ?? []).Take(2)
            .Select(t => (t as JsonArray ?? []).OfType<JsonObject>().ToList()).ToList();
        var source = provider();
        var stats = source is { SupportsStats: true } && sides.Count == 2 && sides.All(t => t.Count == 1);
        var result = new JsonObject
        {
            ["stats"] = stats,
            ["teams"] = new JsonArray([.. sides.Select(t => (JsonNode)new JsonArray([.. t.Select(p => (JsonNode)Media(p))]))]),
            ["recent_sets"] = null,
        };
        if (!stats) return result;

        var ids = sides.Select(t => Id(t[0])).ToList();
        var videogame = state.Get("provider_videogame.id");
        var jobs = new List<(JsonObject Target, string Key, Task<JsonNode?> Job)>();
        void Add(JsonObject target, string key, Func<JsonNode?> fetch) => jobs.Add((target, key, Task.Run(fetch)));
        for (var t = 0; t < 2; t++)
        {
            if (ids[t] is not { } id) continue;
            var player = (JsonObject)result["teams"]![t]![0]!;
            Add(player, "last_sets", () => Cached(["last_sets", source!.Url, id], () =>
                Entries(source.GetLastSets(id[0], "1")["last_sets"], StatsUtil.LastSetEntry)));
            if (videogame is not null)
                Add(player, "history_sets", () => Cached(["history_sets", id, videogame], () =>
                    Entries(source!.GetPlayerHistoryStandings(id[0], "1", videogame)["history_sets"], StatsUtil.HistorySetEntry)));
        }
        if (ids[0] is { } a && ids[1] is { } b && !Json.SameValue(a, b) && videogame is not null)
            Add(result, "recent_sets", () => Cached(["recent_sets", a, b, videogame], () =>
                source!.GetRecentSets(a, b, videogame, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000)?["sets"]?.DeepClone() ?? new JsonArray()));

        foreach (var (target, key, job) in jobs)
            try { target[key] = job.GetAwaiter().GetResult()?.DeepClone(); }
            catch (Exception e)
            {
                _log.LogError(e, "Commentary preview: couldn't get {Key}", key);
                target[key] = null;
            }
        return result;
    }

    JsonObject Media(JsonObject player)
    {
        // The stream queue's players have their tag as name and sponsor as team
        string Text(params string[] keys) => keys.Select(k => player[k] is { } v ? Json.PyText(v) : "").FirstOrDefault(s => s != "") ?? "";
        var name = Text("gamerTag", "name");
        var team = Text("prefix", "team");
        return new JsonObject { ["avatar"] = media.FindAvatar(team, name), ["custom"] = export.CustomData(name, team) };
    }

    /// <summary>The player's ids (a list whose first is start.gg's player id), or null.</summary>
    static JsonArray? Id(JsonObject player) =>
        player["id"] is JsonArray { Count: > 0 } id && id[0] is { } first && Json.PyText(first) is not ("" or "0" or "False") ? id : null;

    static JsonArray Entries(JsonNode? sets, Func<JsonObject, JsonObject> entry) =>
        [.. (sets as JsonArray ?? []).OfType<JsonObject>().Select(s => (JsonNode)entry(s))];

    JsonNode? Cached(JsonNode?[] parts, Func<JsonNode?> fetch)
    {
        var key = new JsonArray([.. parts.Select(p => p?.DeepClone())]).ToJsonString();
        var now = DateTime.UtcNow;
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var hit) && now - hit.At < CacheTime) return hit.Value;
            // Expired entries go, so the cache doesn't grow all day
            foreach (var old in _cache.Where(p => now - p.Value.At >= CacheTime).Select(p => p.Key).ToList()) _cache.Remove(old);
        }
        var value = fetch();
        lock (_cache) _cache[key] = (DateTime.UtcNow, value);
        return value;
    }
}
