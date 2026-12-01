using System.Text.Json.Nodes;
using HyperDrive.Core.Players;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Tournament;

/// <summary>
/// Players' mains from the event's provider, fetched in the background (PlayerMains.py): ahead of
/// time for the event's entrants, and for players a bulk load (e.g. the bracket) shows without
/// them. They're saved to the player database (the provider's context) in batches, so later loads
/// find them there.
/// <para>Only for providers with SupportsMainsPrefetch. The provider fetches and caches each
/// player's mains (MainsKey, IsMainsCached, FetchMains); this decides when and saves what they
/// find. The requests are background ones (provider.BackgroundRequests()): start.gg's go through
/// the client's rate limiter, which keeps part of the budget for what the user is waiting for.</para>
/// </summary>
/// <param name="isCurrent">Whether provider is still the event's.</param>
/// <param name="onUpdated">Called (from a background thread) when queued mains were saved.</param>
public sealed class PlayerMains(TournamentDataProvider provider, Func<bool> isCurrent, Action onUpdated, ILogger? logger = null)
{
    readonly ILogger _log = logger ?? NullLogger.Instance;
    readonly Lock _lock = new();
    readonly Queue<(object Key, JsonObject Player)> _queue = new();
    readonly HashSet<object> _queued = [];

    /// <summary>Spacing between requests, for a provider that doesn't pace its background
    /// requests itself, and how often the pre-warm checks whether queued players are done.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(1.5);
    /// <summary>Players saved to the player database at once.</summary>
    public int PrewarmBatch { get; set; } = 25;
    public int QueueBatch { get; set; } = 8;

    public TournamentDataProvider Provider { get; } = provider;
    /// <summary>The queue's worker, null when it's not running.</summary>
    public Task? QueueTask { get; private set; }
    /// <summary>The keys waiting in the queue.</summary>
    public List<object> QueuedKeys()
    {
        lock (_lock) return [.. _queue.Select(q => q.Key)];
    }
    public bool Idle
    {
        get { lock (_lock) return QueueTask is null && _queue.Count == 0 && _queued.Count == 0; }
    }

    // =====================================================
    // WHAT NEEDS FETCHING
    // =====================================================
    string? GameCodename() => (string?)(Provider.Context.Games.SelectedGame["codename"] as JsonValue);

    /// <summary>The player database already has their mains for the game.</summary>
    bool Saved(JsonObject player, string? gameCodename)
    {
        try
        {
            var saved = Provider.Context.GetSavedPlayer(PlayerDb.GetTag(player))?["mains"];
            if (saved is JsonValue v && v.TryGetValue(out string? text)) saved = JsonNode.Parse(text);
            return gameCodename is { Length: > 0 } && Json.Truthy((saved as JsonObject)?[gameCodename]);
        }
        catch (Exception) { return false; }
    }

    static JsonObject Entry(JsonObject player, JsonObject mains) => new()
    {
        ["prefix"] = player["prefix"]?.DeepClone(),
        ["gamerTag"] = player["gamerTag"]?.DeepClone(),
        ["mains"] = mains.DeepClone(),
    };

    JsonObject? Fetch(object key)
    {
        using (Provider.BackgroundRequests()) return Provider.FetchMains(key);
    }

    void Pace()
    {
        if (!Provider.PacesBackgroundRequests) Thread.Sleep(Interval);
    }

    // =====================================================
    // AHEAD OF TIME
    // =====================================================
    /// <summary>Fetches the mains of the event's entrants, in the background.</summary>
    public Task Prewarm(IEnumerable<JsonObject> players)
    {
        var list = players.ToList();
        return Task.Run(() => PrewarmNow(list));
    }

    /// <summary>Prewarm, on this thread.</summary>
    public void PrewarmNow(IEnumerable<JsonObject> players)
    {
        try
        {
            var gameCodename = GameCodename();
            if (string.IsNullOrEmpty(gameCodename)) return;

            var todo = new List<(object Key, JsonObject Player)>();
            foreach (var player in players)
            {
                var key = Provider.MainsKey(player);
                if (key is null || Provider.IsMainsCached(key) || Saved(player, gameCodename)) continue;
                todo.Add((key, player));
            }
            _log.LogInformation("Pre-warming mains for {Count} players", todo.Count);

            var found = new List<JsonObject>();
            foreach (var (key, player) in todo)
            {
                // Players a bulk load is waiting on go first; both loops share the same request budget
                while (true)
                {
                    lock (_lock) if (_queue.Count == 0) break;
                    Thread.Sleep(Interval);
                }
                // Stop if the user switched tournament or game meanwhile
                if (!isCurrent() || GameCodename() != gameCodename) break;
                if (Provider.IsMainsCached(key)) continue;

                if (Fetch(key) is { Count: > 0 } mains) found.Add(Entry(player, mains));
                // Save in batches so progress survives a closed program
                if (found.Count >= PrewarmBatch)
                {
                    Provider.Context.SavePlayers(found);
                    found = [];
                }
                Pace();
            }
            if (found.Count > 0) Provider.Context.SavePlayers(found);
            _log.LogInformation("Mains pre-warm finished");
        }
        catch (Exception e) { _log.LogError(e, "Mains pre-warm failed"); }
    }

    // =====================================================
    // WHEN A BULK LOAD NEEDS THEM
    // =====================================================
    /// <summary>Fetches a player's mains in the background, unless they're already known.
    /// onUpdated() says when they arrive.</summary>
    public void Queue(JsonObject player)
    {
        var key = Provider.MainsKey(player);
        if (key is null || Provider.IsMainsCached(key)) return;
        // Players that already have mains saved for this game don't need them
        if (Saved(player, GameCodename())) return;

        lock (_lock)
        {
            if (!_queued.Add(key)) return;
            _queue.Enqueue((key, new JsonObject { ["prefix"] = player["prefix"]?.DeepClone(), ["gamerTag"] = player["gamerTag"]?.DeepClone() }));
            QueueTask ??= Task.Run(QueueWorker);
        }
    }

    void QueueWorker()
    {
        var found = new List<JsonObject>();
        var fetched = 0;
        while (true)
        {
            object key;
            JsonObject player;
            lock (_lock)
            {
                if (_queue.Count == 0)
                {
                    QueueTask = null;
                    break;
                }
                (key, player) = _queue.Dequeue();
            }

            try
            {
                if (!Provider.IsMainsCached(key))
                {
                    if (Fetch(key) is { Count: > 0 } mains) found.Add(Entry(player, mains));
                    fetched++;
                    Pace();
                }
            }
            catch (Exception e) { _log.LogError(e, "Fetching mains failed"); }
            finally
            {
                lock (_lock) _queued.Remove(key);
            }

            // Let whoever is waiting on these pick them up in batches
            bool empty;
            lock (_lock) empty = _queue.Count == 0;
            if (fetched >= QueueBatch || empty)
            {
                fetched = 0;
                try
                {
                    if (found.Count > 0)
                    {
                        Provider.Context.SavePlayers(found);
                        found = [];
                    }
                    onUpdated();
                }
                catch (Exception e) { _log.LogError(e, "Saving mains failed"); }
            }
        }
    }

    // =====================================================
    // THE CHARACTER SLOTS
    // =====================================================
    /// <summary>
    /// What a player's character slots get from their mains (PlayerWidgetMixin.ApplyMains), in
    /// order: mains is a {game codename: [[name, skin, variant], ...]} object or a single [name,
    /// skin] character (a set's selected character). The characters already in the slots
    /// (current, e.g. the player database's mains, as [name, skin, variant]) move down after
    /// them, so none is lost while there's room, and a character only ever goes in one slot.
    /// Each slot gets (null, 0, null) when it's left empty; Variant is null for the first one.
    /// </summary>
    public static List<(string? Character, int Skin, string? Variant)> ArrangeMains(JsonNode? mains, JsonObject? selectedGame,
        IEnumerable<JsonArray> current, int slots)
    {
        List<JsonArray> entries = [];
        if (mains is JsonObject byGame)
        {
            var codename = (string?)(selectedGame?["codename"] as JsonValue);
            var baseDir = (string?)(selectedGame?["base_game_dir"] as JsonValue) ?? codename;
            var list = Json.Truthy(codename is null ? null : byGame[codename]) ? byGame[codename!]
                : Json.Truthy(baseDir is null ? null : byGame[baseDir]) ? byGame[baseDir!] : null;
            entries = [.. (list as JsonArray ?? []).OfType<JsonArray>()];
        }
        else if (mains is JsonArray { Count: > 0 } one && one[0] is JsonValue first && first.TryGetValue(out string? _))
            entries = [one];

        var unique = new List<JsonArray>();
        foreach (var main in entries.Concat(current))
        {
            var name = main.Count > 0 ? Json.PyText(main[0]) : null;
            if (main.Count > 0 && Json.Truthy(main[0]) && unique.All(m => Json.PyText(m[0]) != name)) unique.Add(main);
        }

        var result = new List<(string?, int, string?)>();
        for (var i = 0; i < slots; i++)
        {
            if (i >= unique.Count)
            {
                result.Add((null, 0, null));
                continue;
            }
            var main = unique[i];
            var skin = main.Count > 1 && main[1] is not null ? SeedPerformance.ToInt(main[1]) ?? 0 : 0;
            result.Add((Json.PyText(main[0]), skin, main.Count >= 3 ? (string?)(main[2] as JsonValue) : null));
        }
        return result;
    }
}
