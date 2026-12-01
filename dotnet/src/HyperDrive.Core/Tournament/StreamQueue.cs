using System.Text.Json.Nodes;

namespace HyperDrive.Core.Tournament;

/// <summary>A set of a stream's queue: its key ("set:&lt;id&gt;" or "custom:..."), where it comes
/// from (StreamQueueModel.SourceStartgg, SourceAdded, SourceCustom) and its data.</summary>
public sealed record QueueEntry(string Key, string? Source, JsonObject Set);

public sealed class StreamConfig(string name, bool manual = false)
{
    public string Name { get; set; } = name;
    /// <summary>Added by hand rather than coming from start.gg.</summary>
    public bool Manual { get; set; } = manual;
    /// <summary>Keys in the order they were put in by hand. Empty: start.gg's order.</summary>
    public List<string> Order { get; set; } = [];
    /// <summary>start.gg sets taken out of this queue.</summary>
    public List<string> Hidden { get; set; } = [];
    /// <summary>Sets added by hand: {"key", "source", "setId", "set"}.</summary>
    public List<JsonObject> Added { get; set; } = [];
    /// <summary>Scoreboard showing this stream's sets.</summary>
    public JsonNode? Scoreboard { get; set; }

    static JsonArray Strings(IEnumerable<string> items) => new([.. items.Select(s => (JsonNode?)s)]);

    public JsonObject ToJson() => new()
    {
        ["name"] = Name,
        ["manual"] = Manual,
        ["order"] = Strings(Order),
        ["hidden"] = Strings(Hidden),
        ["added"] = new JsonArray([.. Added.Select(a => a.DeepClone())]),
        ["scoreboard"] = Scoreboard?.DeepClone(),
    };

    public static StreamConfig FromJson(JsonObject data) => new((string?)data["name"] ?? "", Brackets.BracketMatch.Truthy(data["manual"]))
    {
        Order = [.. (data["order"] as JsonArray ?? []).Select(Json.PyText)],
        Hidden = [.. (data["hidden"] as JsonArray ?? []).Select(Json.PyText)],
        Added = [.. (data["added"] as JsonArray ?? []).OfType<JsonObject>().Where(a => Brackets.BracketMatch.Truthy(a["key"])).Select(a => (JsonObject)a.DeepClone())],
        Scoreboard = data["scoreboard"]?.DeepClone(),
    };
}

/// <summary>
/// The stream queue: the sets each stream will show next (StreamQueue.py). start.gg's stream queue
/// is the base, and every stream's queue can be edited here on top of it: sets moved, hidden, or
/// added (any start.gg set, or a set typed in by hand). Streams can also be added by hand, e.g.
/// for a stream start.gg doesn't know about.
/// </summary>
public sealed class StreamQueueModel
{
    // What to do when the set on a stream's scoreboard is over
    public const string AfterSetNothing = "nothing";
    public const string AfterSetLoadNext = "load_next";
    public const string AfterSetAsk = "ask";

    public const string SourceStartgg = "startgg";
    /// <summary>A start.gg set added by hand.</summary>
    public const string SourceAdded = "added";
    /// <summary>A set typed in by hand.</summary>
    public const string SourceCustom = "custom";

    /// <summary>start.gg's set state of a finished set.</summary>
    public const int StateCompleted = 3;

    public List<StreamConfig> Streams { get; set; } = [];
    /// <summary>start.gg's queue for each stream: name -> [set data].</summary>
    public OrderedDictionary<string, List<JsonObject>> ProviderQueues { get; private set; } = [];
    /// <summary>start.gg streams removed by hand, so they don't come back.</summary>
    public List<string> RemovedStreams { get; set; } = [];
    /// <summary>Streams start.gg has get a tab on their own.</summary>
    public bool AutoAddStreams { get; set; } = true;
    public string AfterSet { get; set; } = AfterSetAsk;
    public double? LastUpdated { get; set; }
    /// <summary>Unix time in seconds.</summary>
    public Func<double> Clock { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public static string SetKey(JsonNode? setId) => $"set:{Json.PyText(setId)}";

    // =====================================================
    // STREAMS
    // =====================================================
    public StreamConfig? GetStream(string? name)
    {
        var lname = (name ?? "").ToLowerInvariant();
        return Streams.FirstOrDefault(s => s.Name.ToLowerInvariant() == lname);
    }

    public StreamConfig? AddStream(string? name, bool manual = true)
    {
        name = (name ?? "").Trim();
        if (name == "") return null;
        if (GetStream(name) is { } existing) return existing;
        RemovedStreams = [.. RemovedStreams.Where(s => !s.Equals(name, StringComparison.OrdinalIgnoreCase))];
        var config = new StreamConfig(name, manual);
        Streams.Add(config);
        return config;
    }

    public void RemoveStream(string name)
    {
        if (GetStream(name) is not { } config) return;
        Streams.Remove(config);
        if (ProviderStreamName(name) is not null) RemovedStreams.Add(config.Name);
    }

    public void MoveStream(string name, int offset)
    {
        if (GetStream(name) is not { } config) return;
        var i = Streams.IndexOf(config);
        var j = Math.Clamp(i + offset, 0, Streams.Count - 1);
        Streams.RemoveAt(i);
        Streams.Insert(j, config);
    }

    public StreamConfig? StreamOfScoreboard(JsonNode? scoreboard) =>
        Streams.FirstOrDefault(s => s.Scoreboard is not null && Json.PyText(s.Scoreboard) == Json.PyText(scoreboard));

    // =====================================================
    // START.GG QUEUES
    // =====================================================
    string? ProviderStreamName(string? name)
    {
        var lname = (name ?? "").ToLowerInvariant();
        return ProviderQueues.Keys.FirstOrDefault(n => n.ToLowerInvariant() == lname);
    }

    /// <summary>start.gg's stream queue: {stream name: [set data] or {"1": set}}.</summary>
    public void SetProviderQueues(JsonObject? queues)
    {
        var result = new OrderedDictionary<string, List<JsonObject>>();
        foreach (var (name, sets) in queues ?? [])
        {
            if (name == "") continue;
            IEnumerable<JsonNode?> list = sets switch
            {
                JsonObject o => o.OrderBy(p => int.TryParse(p.Key, out var k) && p.Key.All(char.IsAsciiDigit) ? k : 0).Select(p => p.Value),
                JsonArray a => a,
                _ => [],
            };
            result[name] = [.. list.OfType<JsonObject>().Where(s => s.Count > 0).Select(s => (JsonObject)s.DeepClone())];
        }
        ProviderQueues = result;
        LastUpdated = Clock();

        if (AutoAddStreams)
        {
            var removed = RemovedStreams.Select(s => s.ToLowerInvariant()).ToHashSet();
            foreach (var name in result.Keys)
                if (!removed.Contains(name.ToLowerInvariant()) && GetStream(name) is null) AddStream(name, manual: false);
        }
    }

    /// <summary>start.gg sets added by hand, whose data has to be fetched.</summary>
    public List<string> AddedSetIds() => [.. Streams.SelectMany(c => c.Added)
        .Where(e => (string?)e["source"] == SourceAdded && e["setId"] is not null).Select(e => Json.PyText(e["setId"])).Distinct()];

    /// <summary>Fresh data of the start.gg sets added by hand: {set id: set data}. Finished sets
    /// leave the queues.</summary>
    public void SetAddedSetData(JsonObject? data)
    {
        foreach (var config in Streams)
            foreach (var entry in config.Added.ToList())
            {
                if ((string?)entry["source"] != SourceAdded || entry["setId"] is not { } setId) continue;
                if ((data ?? [])[Json.PyText(setId)] is not JsonObject { Count: > 0 } fresh) continue;
                if (Json.Number(fresh["state"]) == StateCompleted) Drop(config, Json.PyText(entry["key"]));
                else entry["set"] = fresh.DeepClone();
            }
    }

    // =====================================================
    // QUEUE
    // =====================================================
    /// <summary>The stream's queue, next set first.</summary>
    public List<QueueEntry> Queue(string? name)
    {
        if (GetStream(name) is not { } config) return [];
        var entries = new Dictionary<string, QueueEntry>();
        var providerOrder = new List<string>();
        if (ProviderStreamName(name) is { } providerName)
            foreach (var s in ProviderQueues[providerName])
            {
                var key = SetKey(s["id"]);
                if (config.Hidden.Contains(key) || entries.ContainsKey(key)) continue;
                entries[key] = new QueueEntry(key, SourceStartgg, s);
                providerOrder.Add(key);
            }

        var addedOrder = new List<string>();
        foreach (var entry in config.Added)
        {
            var key = Json.PyText(entry["key"]);
            // Also in start.gg's queue now
            if (entries.ContainsKey(key)) continue;
            entries[key] = new QueueEntry(key, (string?)entry["source"], entry["set"] as JsonObject ?? []);
            addedOrder.Add(key);
        }

        var order = config.Order.Where(entries.ContainsKey).ToList();
        var placed = order.ToHashSet();
        order.AddRange(providerOrder.Concat(addedOrder).Where(k => !placed.Contains(k)));
        return [.. order.Select(k => entries[k])];
    }

    /// <summary>The set to show after currentSetId on this stream.</summary>
    public QueueEntry? NextEntry(string? name, JsonNode? currentSetId = null)
    {
        var currentKey = currentSetId is not null ? SetKey(currentSetId) : null;
        return Queue(name).FirstOrDefault(e => e.Key != currentKey && Json.Number(e.Set["state"]) != StateCompleted);
    }

    /// <summary>(eta, minutes from now) of each set of the stream's queue, in order, see
    /// SetDurations.EstimateStarts. The set on the stream's scoreboard (currentSetId) is being
    /// played, even if start.gg doesn't know yet.</summary>
    public List<(long? Eta, long? Minutes)> Estimates(string? name, JsonNode? currentSetId = null,
        IReadOnlyDictionary<int, List<long>>? durations = null, double? now = null)
    {
        var currentKey = currentSetId is not null ? SetKey(currentSetId) : null;
        var sets = Queue(name).Select(entry =>
        {
            var data = (JsonObject)entry.Set.DeepClone();
            if (entry.Key == currentKey && Json.Number(data["state"]) != StateCompleted) data["state"] = 2;
            return (JsonNode?)data;
        });
        return SetDurations.EstimateStarts(sets, durations, now ?? Clock());
    }

    /// <summary>A set is over: it leaves every queue it was added to by hand.</summary>
    public void SetFinished(JsonNode? setId)
    {
        var key = SetKey(setId);
        foreach (var config in Streams) Drop(config, key);
    }

    // =====================================================
    // EDITING THE QUEUE
    // =====================================================
    public void Move(string name, string key, int offset)
    {
        if (GetStream(name) is not { } config) return;
        var keys = Queue(name).Select(e => e.Key).ToList();
        var i = keys.IndexOf(key);
        if (i < 0) return;
        var j = Math.Clamp(i + offset, 0, keys.Count - 1);
        keys.RemoveAt(i);
        keys.Insert(j, key);
        config.Order = keys;
    }

    public void MoveTo(string name, string key, int index)
    {
        if (GetStream(name) is not { } config) return;
        var keys = Queue(name).Select(e => e.Key).ToList();
        if (!keys.Remove(key)) return;
        keys.Insert(Math.Clamp(index, 0, keys.Count), key);
        config.Order = keys;
    }

    /// <summary>Takes a set out of the stream's queue: start.gg's are hidden, added ones are removed.</summary>
    public void Remove(string name, string key)
    {
        if (GetStream(name) is not { } config) return;
        if (config.Added.Any(e => Json.PyText(e["key"]) == key)) config.Added = [.. config.Added.Where(e => Json.PyText(e["key"]) != key)];
        else if (!config.Hidden.Contains(key)) config.Hidden.Add(key);
        config.Order = [.. config.Order.Where(k => k != key)];
    }

    static void Drop(StreamConfig config, string key)
    {
        config.Added = [.. config.Added.Where(e => Json.PyText(e["key"]) != key)];
        config.Order = [.. config.Order.Where(k => k != key)];
    }

    public string? AddStartggSet(string name, JsonNode? setId, JsonObject? data = null, int? index = null)
    {
        if (GetStream(name) is not { } config || setId is null) return null;
        var key = SetKey(setId);
        // Shown again if it was hidden
        config.Hidden = [.. config.Hidden.Where(k => k != key)];
        if (!config.Added.Any(e => Json.PyText(e["key"]) == key) && !Queue(name).Any(e => e.Key == key))
        {
            config.Added.Add(new JsonObject
            {
                ["key"] = key,
                ["source"] = SourceAdded,
                ["setId"] = Json.PyText(setId),
                ["set"] = data is { Count: > 0 } ? data.DeepClone() : new JsonObject { ["id"] = setId.DeepClone() },
            });
            KeepPlace(config, key);
        }
        if (index is { } i) MoveTo(name, key, i);
        return key;
    }

    public string? AddCustomSet(string name, string team1, string team2, string match = "", string phase = "")
    {
        if (GetStream(name) is not { } config) return null;
        var key = $"custom:{Guid.NewGuid():N}"[..19];
        static JsonObject Team(string teamName) => new()
        {
            ["teamName"] = teamName,
            ["losers"] = false,
            ["player"] = new JsonObject { ["1"] = new JsonObject { ["name"] = teamName, ["team"] = "", ["mergedName"] = teamName } },
        };
        config.Added.Add(new JsonObject
        {
            ["key"] = key,
            ["source"] = SourceCustom,
            ["setId"] = null,
            ["set"] = new JsonObject
            {
                ["id"] = null,
                ["match"] = match,
                ["phase"] = phase,
                ["state"] = 1,
                ["team"] = new JsonObject { ["1"] = Team(team1), ["2"] = Team(team2) },
            },
        });
        KeepPlace(config, key);
        return key;
    }

    // Once the queue was reordered by hand, sets added to it stay where they were put, ahead of
    // sets start.gg adds later
    void KeepPlace(StreamConfig config, string key)
    {
        if (config.Order.Count > 0 && !config.Order.Contains(key))
            config.Order = [.. Queue(config.Name).Select(e => e.Key).Where(k => k != key), key];
    }

    /// <summary>Back to start.gg's queue: order, hidden sets and added sets.</summary>
    public void ResetOrder(string name)
    {
        if (GetStream(name) is not { } config) return;
        config.Order = [];
        config.Hidden = [];
        config.Added = [];
    }

    // =====================================================
    // SAVING AND EXPORT
    // =====================================================
    public JsonObject ToJson() => new()
    {
        ["streams"] = new JsonArray([.. Streams.Select(s => s.ToJson())]),
        ["removedStreams"] = new JsonArray([.. RemovedStreams.Select(s => (JsonNode?)s)]),
        ["autoAddStreams"] = AutoAddStreams,
        ["afterSet"] = AfterSet,
    };

    public static StreamQueueModel FromJson(JsonObject? data)
    {
        data ??= [];
        var model = new StreamQueueModel
        {
            Streams = [.. (data["streams"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(s => Brackets.BracketMatch.Truthy(s["name"])).Select(StreamConfig.FromJson)],
            RemovedStreams = [.. (data["removedStreams"] as JsonArray ?? []).Select(Json.PyText)],
            AutoAddStreams = !data.ContainsKey("autoAddStreams") || Brackets.BracketMatch.Truthy(data["autoAddStreams"]),
        };
        if (data["afterSet"] is JsonValue v && v.TryGetValue(out string? afterSet) && afterSet is AfterSetNothing or AfterSetLoadNext or AfterSetAsk)
            model.AfterSet = afterSet;
        return model;
    }

    /// <summary>For the layouts. onStream: {stream name: set id on its scoreboard}. durations:
    /// SetDurations.Durations of the event's last sets, for when each set should start.</summary>
    public JsonObject Export(IReadOnlyDictionary<string, JsonNode?>? onStream = null,
        IReadOnlyDictionary<int, List<long>>? durations = null, double? now = null)
    {
        var time = now ?? Clock();
        var streams = new JsonArray();
        var byName = new JsonObject();
        foreach (var config in Streams)
        {
            var current = onStream?.GetValueOrDefault(config.Name);
            var sets = new JsonArray();
            var queue = Queue(config.Name);
            var estimates = Estimates(config.Name, current, durations, time);
            for (var i = 0; i < queue.Count; i++)
            {
                var data = (JsonObject)queue[i].Set.DeepClone();
                data["queueKey"] = queue[i].Key;
                data["source"] = queue[i].Source;
                data["position"] = i + 1;
                data["onStream"] = current is not null && queue[i].Key == SetKey(current);
                data["eta"] = estimates[i].Eta;
                data["eta_minutes"] = estimates[i].Minutes;
                sets.Add(data);
            }
            byName[config.Name] = sets.DeepClone();
            streams.Add(new JsonObject
            {
                ["name"] = config.Name,
                ["manual"] = config.Manual,
                ["scoreboard"] = config.Scoreboard?.DeepClone(),
                ["sets"] = sets,
            });
        }
        var setSeconds = SetDurations.SetSeconds(durations);
        return new()
        {
            ["streams"] = streams,
            ["byName"] = byName,
            ["lastUpdated"] = LastUpdated,
            ["average_set_minutes"] = setSeconds is > 0 ? (long)Math.Round(setSeconds.Value / 60.0) : null,
        };
    }
}
