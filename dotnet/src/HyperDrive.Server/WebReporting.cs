using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Assets;
using HyperDrive.Core.Reporting;
using HyperDrive.Core.Tournament;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static HyperDrive.Core.Reporting.Reporting;

namespace HyperDrive.Server;

/// <summary>Reads sets, stations and streams from start.gg's site API. Each returns null when
/// start.gg couldn't be reached.</summary>
public interface IReportingFetcher
{
    /// <summary>The event's set nodes (updated after a time, when given).</summary>
    List<JsonObject>? Sets(string eventSlug, double? updatedAfter = null);
    /// <summary>The set node with its games, {} if there's no such set.</summary>
    JsonObject? Set(string setId);
    /// <summary>{"stations": [{"id", "number", "stream"}], "streams": [{"id", "name"}]}.</summary>
    JsonObject? StationsAndStreams(string eventSlug);
}

/// <summary>WebReporting.py's Fetcher, through <see cref="StartGGClient"/>.</summary>
public sealed class ReportingFetcher(string root, StartGGClient? client = null) : IReportingFetcher
{
    /// <summary>Sets per page: each costs about 9 of the 1000 start.gg allows a request.</summary>
    public const int SetsPerPage = 80;

    readonly StartGGClient _client = client ?? new StartGGClient();

    JsonObject? Query(string operation, string name, JsonObject variables) =>
        _client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, new JsonObject
        {
            ["operationName"] = operation, ["variables"] = variables, ["query"] = StartGGHttp.ReadQuery(root, name),
        })["data"] as JsonObject;

    public List<JsonObject>? Sets(string eventSlug, double? updatedAfter = null)
    {
        var filters = new JsonObject { ["hideEmpty"] = true };
        if (updatedAfter is > 0) filters["updatedAfter"] = (long)updatedAfter.Value;
        var pages = StartGGClient.FetchAllPages(page => Query("ReportingSetsQuery", "ReportingSets", new JsonObject
        {
            ["eventSlug"] = eventSlug, ["page"] = page, ["perPage"] = SetsPerPage, ["filters"] = filters.DeepClone(),
        }) ?? [], "event.sets.pageInfo.totalPages");
        var nodes = new List<JsonObject>();
        foreach (var data in pages)
        {
            if ((data["event"] as JsonObject)?["sets"] is not JsonObject sets) return null;
            nodes.AddRange((sets["nodes"] as JsonArray ?? []).OfType<JsonObject>().Select(n => (JsonObject)n.DeepClone()));
        }
        return nodes;
    }

    public JsonObject? Set(string setId) =>
        Query("ReportingSetQuery", "ReportingSet", new JsonObject { ["id"] = setId }) is { } data
            ? (data["set"] as JsonObject)?.DeepClone().AsObject() ?? [] : null;

    public JsonObject? StationsAndStreams(string eventSlug)
    {
        if (Query("StreamsStationsQuery", "StreamsStations", new JsonObject { ["eventSlug"] = eventSlug }) is not { } data) return null;
        var @event = data["event"] as JsonObject ?? [];
        static bool Enabled(JsonObject s) => s["id"] is not null && s["enabled"]?.GetValueKind() != System.Text.Json.JsonValueKind.False;
        var streams = ((@event["tournament"] as JsonObject)?["streams"] as JsonArray ?? []).OfType<JsonObject>().Where(Enabled)
            .Select(s => new JsonObject { ["id"] = Json.PyText(s["id"]), ["name"] = (string?)(s["streamName"] as JsonValue) ?? "" }).ToList();
        var names = streams.ToDictionary(s => (string)s["id"]!, s => (string?)s["name"]);
        var stations = ((@event["stations"] as JsonObject)?["nodes"] as JsonArray ?? []).OfType<JsonObject>().Where(Enabled)
            .Select(s => new JsonObject
            {
                ["id"] = Json.PyText(s["id"]),
                ["number"] = s["number"]?.DeepClone(),
                ["stream"] = names.GetValueOrDefault(s["streamId"] is { } id ? Json.PyText(id) : "") ?? "",
            })
            .OrderBy(s => Json.Number(s["number"]) ?? 0).ToList();
        return new JsonObject { ["stations"] = new JsonArray([.. stations]), ["streams"] = new JsonArray([.. streams]) };
    }
}

/// <summary>The event's sets, fetched again when they're older than asked (WebReporting.py's
/// SetCache): all of them now and then, only the ones updated since in between.</summary>
public sealed class ReportingSetCache(IReportingFetcher fetcher, Func<double> clock)
{
    /// <summary>Every set is fetched again this often, the ones updated in between otherwise.</summary>
    public const double FullRefreshSecs = 600;
    /// <summary>Sets updated this long before the last one seen are fetched again, in case
    /// start.gg's clock or cache lags.</summary>
    public const double UpdatedMarginSecs = 120;
    /// <summary>A set changed from here keeps its change while start.gg's site API, which caches for
    /// up to a minute, may still answer the old one.</summary>
    public const double LocalChangeSecs = 90;

    readonly Lock _lock = new();
    // One fetch at a time: pages asking meanwhile wait for it
    readonly Lock _fetchLock = new();
    string? _eventSlug;
    Dictionary<string, JsonObject> _sets = [];
    JsonArray _stations = [], _streams = [];
    double _fetchedAt, _fullAt, _lastUpdated;
    string _error = "";
    // set id -> when it was changed from here
    Dictionary<string, double> _localChanges = [];

    void Clear(string? eventSlug)
    {
        _eventSlug = eventSlug;
        _sets = [];
        _stations = [];
        _streams = [];
        _fetchedAt = _fullAt = _lastUpdated = 0;
        _error = "";
        _localChanges = [];
    }

    /// <summary>{"sets": [set], "stations", "streams", "updatedAt", "error"}, copies.</summary>
    public JsonObject Get(string eventSlug, double maxAge, bool force = false)
    {
        bool fresh;
        lock (_lock)
        {
            if (eventSlug != _eventSlug) Clear(eventSlug);
            fresh = clock() - _fetchedAt < maxAge;
        }
        if (force || !fresh)
            lock (_fetchLock)
                // Someone else may have fetched them while this waited
                if (force || clock() - _fetchedAt >= maxAge) Fetch(eventSlug, force);
        lock (_lock)
            return new JsonObject
            {
                ["sets"] = new JsonArray([.. _sets.Values.Select(s => s.DeepClone())]),
                ["stations"] = _stations.DeepClone(),
                ["streams"] = _streams.DeepClone(),
                ["updatedAt"] = _fetchedAt != 0 ? _fetchedAt : null,
                ["error"] = _error,
            };
    }

    public JsonArray Stations
    {
        get { lock (_lock) return (JsonArray)_stations.DeepClone(); }
    }

    public JsonArray Streams
    {
        get { lock (_lock) return (JsonArray)_streams.DeepClone(); }
    }

    void Fetch(string eventSlug, bool full)
    {
        var now = clock();
        double updatedAfter;
        lock (_lock)
        {
            full = full || _fullAt == 0 || now - _fullAt > FullRefreshSecs;
            updatedAfter = full ? 0 : Math.Max(0, _lastUpdated - UpdatedMarginSecs);
        }
        var nodes = fetcher.Sets(eventSlug, full ? null : updatedAfter);
        var places = full ? fetcher.StationsAndStreams(eventSlug) : null;
        lock (_lock)
        {
            if (eventSlug != _eventSlug) return;
            if (nodes is null)
            {
                _error = "start.gg couldn't be reached";
                // Not again right away
                _fetchedAt = now;
                return;
            }
            _error = "";
            if (full) _sets = _sets.Where(p => Local(p.Key, now)).ToDictionary();
            foreach (var node in nodes) Merge(ParseSet(node), now);
            if (places is not null)
            {
                _stations = places["stations"] as JsonArray ?? [];
                _streams = places["streams"] as JsonArray ?? [];
                places.Clear();
            }
            _fetchedAt = now;
            if (full) _fullAt = now;
        }
    }

    bool Local(string setId, double now) => _localChanges.TryGetValue(setId, out var changed) && now - changed < LocalChangeSecs;

    void Merge(JsonObject set, double now)
    {
        // Sets of a bracket that hasn't started only have preview ids, which can't be reported
        var id = (string?)set["id"] ?? "";
        if (!StartGGReporter.IsReportableSetId(id)) return;
        var updated = Json.Number(set["updatedAt"]) ?? 0;
        _lastUpdated = Math.Max(_lastUpdated, updated);
        if (Local(id, now) && _sets.ContainsKey(id) && updated < _localChanges[id] - 5) return;
        _sets[id] = set;
    }

    /// <summary>A copy of the set, or null.</summary>
    public JsonObject? Find(string? setId)
    {
        lock (_lock) return setId is not null && _sets.TryGetValue(setId, out var set) ? (JsonObject)set.DeepClone() : null;
    }

    /// <summary>A set changed from here, as start.gg will have it.</summary>
    public void Put(JsonObject set)
    {
        lock (_lock)
        {
            if ((string?)set["id"] is not { } id) return;
            var now = clock();
            _localChanges[id] = now;
            var copy = (JsonObject)set.DeepClone();
            copy["updatedAt"] = Math.Max(Json.Number(set["updatedAt"]) ?? 0, Math.Floor(now));
            _sets[id] = copy;
        }
    }
}

/// <summary>
/// Reporting sets to start.gg from the web pages (WebReporting.py's Reporting, see
/// <see cref="ReportingStore"/>): the Admin page changes sets on start.gg right away, the Approval
/// page approves (edited first, or not) or rejects the results players submitted from a reporting
/// station. Reports use the start.gg API token of Settings > API Keys. Failures are answered as a
/// <see cref="Reply"/> {"error", "message"} with their status, or thrown as a
/// <see cref="ReportingError"/> when reporting can't be done at all.
/// </summary>
public sealed class WebReporting : IReporting
{
    public const string StationsEnabledSetting = "web_reporting.stations_enabled";
    public const string RefreshSetting = "web_reporting.refresh_interval";
    public const int DefaultRefreshSecs = 30, MinRefreshSecs = 10;
    /// <summary>Retries when start.gg can't be reached, while the page waits for the answer.</summary>
    public static readonly double[] SendDelays = [2, 5];
    /// <summary>Pending results a set can have at once.</summary>
    public const int MaxPendingPerSet = 5;

    static readonly Dictionary<string, string> ActionQueries = new()
    {
        ["call"] = GameReport.MarkSetCalled,
        ["start"] = GameReport.MarkInProgress,
        ["reset"] = GameReport.ResetSet,
        ["report"] = GameReport.ReportSet,
        ["update"] = GameReport.UpdateSet,
        ["dq"] = GameReport.ReportDQ,
        ["assign_station"] = GameReport.AssignStation,
        ["assign_stream"] = GameReport.AssignStream,
    };

    /// <summary>What stations get of a set.</summary>
    static readonly string[] StationFields = ["id", "identifier", "roundText", "phase", "phaseGroup", "state", "bestOf", "entrants", "station", "stream", "pending"];

    readonly SettingsManager _settings;
    readonly Func<double> _clock;
    readonly ILogger _log;
    // Each set changed by one request at a time
    readonly ConcurrentDictionary<string, Lock> _setLocks = new();

    public ReportingStore Store { get; }
    public IReportingFetcher Fetcher { get; }
    public ReportingSetCache Cache { get; }
    /// <summary>send(query, variables): start.gg's data, or throws ReportException or
    /// RetryableReportException.</summary>
    public Func<string, JsonObject, JsonObject> Send { get; set; }

    // What the program (and the tests) give
    /// <summary>The loaded start.gg event's slug, or throws a ReportingError.</summary>
    public Func<string> EventSlug { get; set; } = () => throw new ReportingError("NO_TOURNAMENT", "No tournament is loaded in HyperDrive");
    public Func<bool> HasToken { get; set; } = () => false;
    public Func<string, long?> CharacterId { get; set; } = _ => null;
    public Func<string, long?> StageId { get; set; } = _ => null;
    /// <summary>A start.gg stage id's codename, a start.gg character id's en_name.</summary>
    public Func<JsonNode, string?> StageCodename { get; set; } = _ => null;
    public Func<JsonNode, string?> CharacterName { get; set; } = _ => null;

    public WebReporting(SettingsManager settings, ReportingStore store, IReportingFetcher fetcher,
        Func<string, JsonObject, JsonObject> send, Func<double>? clock = null, ILogger? logger = null)
    {
        _settings = settings;
        Store = store;
        Fetcher = fetcher;
        Send = send;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        _log = logger ?? NullLogger.Instance;
        Cache = new ReportingSetCache(fetcher, _clock);
    }

    /// <summary>The program's: the store in user_data, start.gg through reporter (its token), the
    /// loaded tournament and the game's assets.</summary>
    public static WebReporting Create(string root, SettingsManager settings, TournamentDataManager tournament,
        GameAssetManager games, StartGGReporter reporter, ILogger? logger = null) =>
        new(settings, ReportingStore.ForRoot(root, logger: logger), new ReportingFetcher(root, new StartGGClient(logger: logger)),
            (query, variables) => reporter.SendRetrying(query, variables, delays: SendDelays).GetAwaiter().GetResult(), logger: logger)
        {
            EventSlug = () => ProviderSlug(tournament.Provider),
            HasToken = reporter.HasToken,
            CharacterId = games.GetStartGGCharacterId,
            StageId = games.GetStartGGStageId,
            StageCodename = id => Json.Number(id) is { } n && games.GetStageFromStartGGId((long)n) is { } stage ? (string?)(stage.Stage["codename"] as JsonValue) : null,
            CharacterName = id => Json.Number(id) is { } n ? games.GetCharacterFromStartGGId((long)n)?.Key : null,
        };

    /// <summary>A start.gg event's slug, from its provider.</summary>
    public static string ProviderSlug(TournamentDataProvider? provider)
    {
        if (provider is null) throw new ReportingError("NO_TOURNAMENT", "No tournament is loaded in HyperDrive");
        if (provider.Name != "StartGG") throw new ReportingError("NOT_STARTGG", "Reporting from the web pages only works with start.gg events");
        var parts = provider.Url.Split("start.gg/");
        return parts.Length > 1 ? parts[1] : throw new ReportingError("NOT_STARTGG", "The loaded event isn't a start.gg event");
    }

    /// <summary>Python's bool().</summary>
    static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonArray a => a.Count > 0,
        JsonObject o => o.Count > 0,
        JsonValue v when v.TryGetValue(out bool b) => b,
        JsonValue v when v.TryGetValue(out string? text) => text != "",
        _ => Json.Number(node) is not 0,
    };

    bool StationsEnabled => _settings.Get(StationsEnabledSetting) is not { } v || Truthy(v);

    public int RefreshSecs => Math.Max(MinRefreshSecs,
        Json.Number(_settings.Get(RefreshSetting)) is { } n ? (int)n
        : int.TryParse(Json.PyText(_settings.Get(RefreshSetting)), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : DefaultRefreshSecs);

    static Reply Fail(string code, string message, int status = 409) => new(new JsonObject { ["error"] = code, ["message"] = message }, status);

    Lock SetLock(string setId) => _setLocks.GetOrAdd(setId, _ => new Lock());

    // =====================================================
    // SETS
    // =====================================================
    public JsonObject SetsData(bool force = false)
    {
        var slug = EventSlug();
        var data = Cache.Get(slug, RefreshSecs, force);
        var pending = Store.PendingBySet();
        foreach (var s in (data["sets"] as JsonArray ?? []).OfType<JsonObject>())
            s["pending"] = pending.GetValueOrDefault((string?)s["id"] ?? "");
        data["eventSlug"] = slug;
        data["hasToken"] = HasToken();
        data["refreshSecs"] = RefreshSecs;
        return data;
    }

    public object? Sets(bool refresh) => SetsData(refresh);

    /// <summary>The set as start.gg has it now, with its node (for its games).</summary>
    (JsonObject Set, JsonObject Node) FreshSet(string setId)
    {
        var node = Fetcher.Set(setId) ?? throw new ReportingError("STARTGG_UNREACHABLE", "start.gg couldn't be reached", 504);
        if (node.Count == 0) throw new ReportingError("NO_SET", "start.gg doesn't have this set", 404);
        var set = ParseSet(node);
        var slug = EventSlug();
        if ((node["event"] as JsonObject)?["slug"] is JsonValue eventSlug && Json.PyText(eventSlug) is { Length: > 0 } s && !slug.StartsWith(s, StringComparison.Ordinal))
            throw new ReportingError("OTHER_EVENT", "This set isn't in the loaded event", 404);
        return (set, node);
    }

    public object? SetDetail(string setId)
    {
        var (set, node) = FreshSet(setId);
        Cache.Put(set);
        set["pending"] = Store.PendingBySet().GetValueOrDefault((string?)set["id"] ?? "");
        set["games"] = ProviderGames(node, EntrantIds(set).Select(e => (JsonNode?)e), StageCodename, CharacterName);
        return set;
    }

    // =====================================================
    // ACTIONS
    // =====================================================
    Reply? TrySend(string query, JsonObject variables)
    {
        try
        {
            Send(query, variables);
            return null;
        }
        catch (RetryableReportException e) { return Fail("STARTGG_UNREACHABLE", $"start.gg couldn't be reached: {e.Message}", 504); }
        catch (ReportException e) { return Fail("STARTGG_REFUSED", e.Message, 502); }
        catch (Exception e)
        {
            _log.LogError(e, "Web reporting");
            return Fail("STARTGG_ERROR", e.Message, 502);
        }
    }

    static string Message(Reply error) => (string?)((JsonObject)error.Body!)["message"] ?? "";
    static string Code(Reply error) => (string?)((JsonObject)error.Body!)["error"] ?? "";

    /// <summary>Reports the set (with its games, or as a DQ). A set already completed on start.gg is
    /// reset first when forced. Returns the set as start.gg will have it, or the error.</summary>
    (JsonObject? Changed, Reply? Error) Report(JsonObject set, JsonArray? games, int? dqWinner = null, bool force = false)
    {
        var id = (string?)set["id"];
        if (Json.Number(set["state"]) == Completed)
        {
            if (!force) return (null, Fail("SET_COMPLETED", "The set is already completed on start.gg. Reset it to report it again."));
            if (TrySend(GameReport.ResetSet, new JsonObject { ["setId"] = id }) is { } resetError) return (null, resetError);
        }
        JsonObject variables;
        string query;
        int winnerTeam;
        JsonArray scores;
        if (dqWinner is { } dq)
        {
            variables = DQVariables(set, dq);
            query = GameReport.ReportDQ;
            winnerTeam = dq;
            scores = [null, null];
        }
        else
        {
            variables = Variables(set, games, true, CharacterId, StageId);
            if (variables["winnerId"] is null) return (null, Fail("TIED", "The score is tied: the set has no winner yet", 400));
            (query, winnerTeam, scores) = (GameReport.ReportSet, WinnerTeam(games)!.Value, Score(games));
        }
        variables["setId"] = id;
        if (TrySend(query, variables) is { } error) return (null, error);
        var changed = (JsonObject)set.DeepClone();
        changed["state"] = Completed;
        changed["winnerId"] = EntrantIds(set)[winnerTeam - 1];
        changed["scores"] = scores;
        changed["completedAt"] = (long)_clock();
        return (changed, null);
    }

    static bool Force(JsonObject data) => Truthy(data["force"]);

    /// <summary>Changes a set on start.gg from the Admin page, right away.</summary>
    public object? Action(string setId, string action, JsonObject data, string by = "Admin")
    {
        if (!ActionQueries.ContainsKey(action)) return Fail("UNKNOWN_ACTION", $"Unknown action {action}", 400);
        if (!HasToken()) return Fail("NO_TOKEN", "Set a start.gg API token in Settings > API Keys");
        lock (SetLock(setId))
        {
            var (set, _) = FreshSet(setId);
            var id = (string?)set["id"];
            if (action is "report" or "update" or "dq" or "start" or "call" && !EntrantIds(set).All(e => !string.IsNullOrEmpty(e)))
                return Fail("NOT_READY", "The set's players aren't known yet");
            JsonObject? changed = null;
            Reply? error = null;
            JsonNode? score = null;

            if (action is "report" or "dq")
            {
                var games = NormalizeGames(Truthy(data["games"]) ? data["games"] : new JsonArray());
                int? dqWinner = null;
                if (action == "dq")
                {
                    dqWinner = SeedPerformance.ToInt(data["winner"]);
                    if (dqWinner is not (1 or 2))
                        return Fail("NO_WINNER", "Pick who wins by DQ", 400);
                }
                (changed, error) = Report(set, games, dqWinner, Force(data));
                score = changed?["scores"]?.DeepClone() ?? Score(games);
            }
            else if (action == "update")
            {
                var games = NormalizeGames(Truthy(data["games"]) ? data["games"] : new JsonArray());
                if (games.Count == 0) return Fail("NO_GAMES", "Set at least one game's winner", 400);
                if (Json.Number(set["state"]) == Completed)
                    return Fail("SET_COMPLETED", "The set is completed on start.gg: report it instead, which resets it first");
                var variables = Variables(set, games, false, CharacterId, StageId);
                variables["setId"] = id;
                error = TrySend(GameReport.UpdateSet, variables);
                score = Score(games);
                changed = (JsonObject)set.DeepClone();
                changed["state"] = InProgress;
                changed["scores"] = score.DeepClone();
            }
            else if (action is "assign_station" or "assign_stream")
            {
                var station = action == "assign_station";
                var key = station ? "stationId" : "streamId";
                if (!Truthy(data[key]))
                    return station ? Fail("NO_STATION", "Pick a station", 400) : Fail("NO_STREAM", "Pick a stream", 400);
                var placeId = Json.PyText(data[key]);
                error = TrySend(ActionQueries[action], new JsonObject { ["setId"] = id, [key] = placeId });
                var places = station ? Cache.Stations : Cache.Streams;
                var place = places.OfType<JsonObject>().FirstOrDefault(s => (string?)s["id"] == placeId);
                changed = (JsonObject)set.DeepClone();
                changed[station ? "station" : "stream"] = station
                    ? new JsonObject { ["id"] = placeId, ["number"] = place?["number"]?.DeepClone() }
                    : new JsonObject { ["id"] = placeId, ["name"] = (string?)place?["name"] ?? "" };
            }
            else
            {
                error = TrySend(ActionQueries[action], new JsonObject { ["setId"] = id });
                changed = (JsonObject)set.DeepClone();
                changed["state"] = action switch { "call" => Called, "start" => InProgress, _ => NotStarted };
                if (action == "reset")
                {
                    changed["scores"] = new JsonArray(null, null);
                    changed["winnerId"] = null;
                    changed["completedAt"] = null;
                }
            }

            Store.AddLog(action, set, by: by, ok: error is null, message: error is null ? "" : Message(error), score: score);
            if (error is not null) return error;
            Cache.Put(changed!);
            if (action is "report" or "dq") Store.SupersedePending(id, by);
            return new JsonObject { ["ok"] = true, ["set"] = changed };
        }
    }

    // =====================================================
    // APPROVAL
    // =====================================================
    /// <summary>Submissions, newest first for the resolved ones and oldest first for the pending
    /// ones, with what may be wrong with the pending ones.</summary>
    public JsonNode? Submissions(string? status = Pending)
    {
        var submissions = Store.Submissions(status);
        if (status != Pending) return new JsonArray([.. Enumerable.Reverse(submissions).Take(200).Select(s => s.DeepClone())]);
        var counts = Store.PendingBySet();
        bool available;
        try
        {
            Cache.Get(EventSlug(), RefreshSecs);
            available = true;
        }
        catch (ReportingError) { available = false; }
        var result = new JsonArray();
        foreach (var s in submissions)
        {
            var setId = Json.PyText(s["setId"]);
            var current = available ? Cache.Find(setId) : (s["set"] as JsonObject)?.DeepClone().AsObject();
            var item = (JsonObject)s.DeepClone();
            item["current"] = current?.DeepClone();
            item["conflicts"] = new JsonArray([.. (available ? Conflicts(s, current, counts.GetValueOrDefault(setId)) : []).Select(c => (JsonNode?)c)]);
            result.Add(item);
        }
        return result;
    }

    public object? Approve(string id, JsonObject data, string by = "Admin")
    {
        if (!HasToken()) return Fail("NO_TOKEN", "Set a start.gg API token in Settings > API Keys");
        if (Store.Get(id) is not { } submission) return Fail("NO_SUBMISSION", "There's no such result", 404);
        var setId = Json.PyText(submission["setId"]);
        lock (SetLock(setId))
        {
            if ((string?)submission["status"] != Pending) return Fail("RESOLVED", $"This result was already {Json.PyText(submission["status"])}");
            var (set, _) = FreshSet(setId);
            if (!EntrantIds(set).SequenceEqual(EntrantIds(submission["set"] as JsonObject ?? [])))
                return Fail("ENTRANTS_CHANGED", "The set's players changed on start.gg since this result was sent. Reject it.");
            var games = data["games"] is { } edited ? NormalizeGames(edited) : (JsonArray)submission["games"]!.DeepClone();
            var (changed, error) = Report(set, games, force: Force(data));
            if (error is not null)
            {
                if (Code(error) != "SET_COMPLETED")
                    Store.AddLog("approved", set, by: by, ok: false, message: Message(error), score: Score(games),
                        submitter: (string?)submission["station"] ?? "");
                return error;
            }
            Store.Resolve(id, Approved, by, games: games);
            Cache.Put(changed!);
            return new JsonObject { ["ok"] = true, ["set"] = changed };
        }
    }

    public object? Reject(string id, JsonNode? reason, string by = "Admin")
    {
        var message = reason is null ? "" : Json.PyText(reason);
        if (Store.Resolve(id, Rejected, by, message: message.Length > 200 ? message[..200] : message) is null)
            return Fail("RESOLVED", "This result was already approved or rejected");
        return new JsonObject { ["ok"] = true };
    }

    public JsonNode? Log() => new JsonArray([.. Store.Log().Select(e => e.DeepClone())]);

    // =====================================================
    // STATIONS
    // =====================================================
    /// <summary>The sets players can report: both players known, not finished.</summary>
    public object? StationSets()
    {
        if (!StationsEnabled) return Fail("STATIONS_DISABLED", "Reporting stations are turned off", 403);
        var data = SetsData();
        var sets = (data["sets"] as JsonArray ?? []).OfType<JsonObject>().Where(IsOpen)
            .Select(s => (JsonNode?)new JsonObject(StationFields.Select(k => KeyValuePair.Create(k, s[k]?.DeepClone()))));
        return new JsonObject
        {
            ["sets"] = new JsonArray([.. sets]),
            ["stations"] = data["stations"]?.DeepClone(),
            ["updatedAt"] = data["updatedAt"]?.DeepClone(),
            ["error"] = data["error"]?.DeepClone(),
            ["refreshSecs"] = data["refreshSecs"]?.DeepClone(),
        };
    }

    public object? Submit(JsonObject data, string address = "")
    {
        if (!StationsEnabled) return Fail("STATIONS_DISABLED", "Reporting stations are turned off", 403);
        var setId = Truthy(data["setId"]) ? Json.PyText(data["setId"]) : "";
        if (setId == "") return Fail("NO_SET", "Pick a set", 400);
        JsonArray games;
        try { games = NormalizeGames(data["games"]); }
        catch (ArgumentException) { return Fail("NO_GAMES", "Set who won each game", 400); }
        if (WinnerTeam(games) is null) return Fail("TIED", "The score is tied: who won the set?", 400);
        EventSlug();
        var set = Cache.Find(setId) ?? FreshSet(setId).Set;
        if (Json.Number(set["state"]) == Completed) return Fail("SET_COMPLETED", "This set is already reported");
        if (!IsOpen(set)) return Fail("NOT_READY", "This set's players aren't known yet");
        if (Store.PendingBySet().GetValueOrDefault(setId) >= MaxPendingPerSet)
            return Fail("TOO_MANY", "This set already has results waiting for approval", 429);
        set.Remove("pending");
        static string? Text(JsonNode? n) => Truthy(n) ? Json.PyText(n) : "";
        var submission = Store.Add(set, games, station: Text(data["station"]), stationNumber: data["stationNumber"],
            submitter: Text(data["submitter"]), address: address);
        _log.LogInformation("Web reporting: result for set {SetId} submitted from {Address}", setId, address);
        return new JsonObject { ["ok"] = true, ["id"] = submission["id"]?.DeepClone(), ["score"] = submission["score"]?.DeepClone() };
    }

    /// <summary>Pending results, for the dashboard's badge.</summary>
    public int PendingCount()
    {
        try { return Store.PendingCount(); }
        catch (Exception) { return 0; }
    }
}
