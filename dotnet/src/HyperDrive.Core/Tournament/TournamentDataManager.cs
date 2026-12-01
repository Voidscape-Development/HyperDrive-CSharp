using System.Text.Json.Nodes;
using HyperDrive.Core.Assets;
using HyperDrive.Core.Helpers;
using HyperDrive.Core.Locale;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Tournament;

/// <summary>What LoadStationSets uses of a scoreboard: the stream or station picked, the queue it
/// has, and where the set and its queue go (ScoreboardWidget's NewSetSelected and
/// StationSetsLoaded).</summary>
public interface IStationScoreboard
{
    int ScoreboardNumber { get; }
    /// <summary>The stream or station picked ({"id", "type": "stream"|"station", ...}), or null.</summary>
    JsonObject? LastStationSelected { get; }
    StationQueueCache StationQueueCache { get; }
    void NewSetSelected(JsonObject set);
    void StationSetsLoaded(JsonObject queue);
}

/// <summary>A station's queue as last loaded, to tell when it changed (ScoreboardWidget's
/// QueueSetsCache).</summary>
public sealed class StationQueueCache
{
    public List<JsonObject> Queue { get; private set; } = [];

    public void UpdateQueue(IEnumerable<JsonNode?>? queue) => Queue = [.. (queue ?? []).OfType<JsonObject>().Select(s => s.DeepClone().AsObject())];

    /// <summary>The same sets, in the same states, with the same entrants.</summary>
    public bool CheckQueue(JsonArray? queue)
    {
        if (queue is null || Queue.Count != queue.Count) return false;
        for (var i = 0; i < queue.Count; i++)
        {
            var saved = Queue[i];
            var incoming = queue[i] as JsonObject ?? [];
            if (!Json.SameValue(saved["id"], incoming["id"]) || !Json.SameValue(saved["state"], incoming["state"])) return false;
            for (var slot = 0; slot < 2; slot++)
                if (!Json.SameValue(Entrant(saved, slot), Entrant(incoming, slot))) return false;
        }
        return true;
    }

    static JsonNode? Entrant(JsonObject set, int slot) =>
        set["slots"] is JsonArray slots && slots.Count > slot ? JsonPath.Get(slots[slot], "entrant.id") : null;
}

/// <summary>
/// The loaded tournament event (TournamentDataManager.py, without its dialogs): loading and
/// unloading an event from its link, and every request to its provider. What comes back is
/// passed on through the events below, for the UI and the web actions; the completed sets and
/// the game the event is played in also go to the program state.
/// <para>Requests run off the caller's thread (Run). Their callbacks and the events they raise
/// come on uiContext when one is given (Avalonia's), else on a pool thread, one at a time.</para>
/// </summary>
public sealed class TournamentDataManager
{
    public const string CompletedSetsJob = "completed_sets";

    readonly IProviderContext _context;
    readonly SettingsManager _settings;
    readonly StateManager _state;
    readonly GameAssetManager? _games;
    readonly Translations? _translations;
    readonly SynchronizationContext? _ui;
    readonly Func<string?, IProviderContext, TournamentDataProvider?> _createProvider;
    readonly ILogger _log;
    readonly Lock _lock = new();
    // Callbacks run one at a time, as on Python's GUI thread
    readonly Lock _callbacks = new();
    // Run's bookkeeping: the last request of each key, and how to stop it
    readonly Dictionary<string, int> _sequence = [];
    readonly Dictionary<string, CancellationTokenSource> _keyRuns = [];
    // What was loaded of the provider's event so far ("tournament", "phases"), to tell a refresh
    // that failed (what's shown is kept) from a first load that did (there's nothing to keep)
    readonly HashSet<string> _loaded = [];
    PlayerMains? _mains;
    Scheduler? _scheduler;
    int _running;

    /// <summary>Requests (Run) not finished yet.</summary>
    public int RunningRequests => Volatile.Read(ref _running);

    /// <param name="createProvider">Makes the provider for an event link (Providers.For).</param>
    /// <param name="games">Switched to the event's game; null leaves the game as it is.</param>
    public TournamentDataManager(IProviderContext context, SettingsManager settings, StateManager state, GameAssetManager? games = null,
        Translations? translations = null, SynchronizationContext? uiContext = null,
        Func<string?, IProviderContext, TournamentDataProvider?>? createProvider = null, ILogger? logger = null)
    {
        (_context, _settings, _state, _games, _translations, _ui) = (context, settings, state, games, translations, uiContext);
        _createProvider = createProvider ?? Providers.For;
        _log = logger ?? NullLogger.Instance;
        if (_games is not null) _games.GamesLoaded += SetGameFromProvider;
        CompletedSetsUpdated += sets => _state.Set("completed_sets",
            new JsonObject(sets.Select((s, i) => KeyValuePair.Create((i + 1).ToString(), s?.DeepClone()))));
    }

    /// <summary>The loaded event's provider, null without one.</summary>
    public TournamentDataProvider? Provider { get; set; }
    /// <summary>The event couldn't be loaded: loading its link again tries again.</summary>
    public bool LoadFailed { get; set; }

    // =====================================================
    // EVENTS
    // =====================================================
    /// <summary>Another event was loaded, or none.</summary>
    public event Action? TournamentChanged;
    public event Action? EntrantsUpdated;
    /// <summary>The event's data (TournamentData, with "initial_load"); {} once unloaded.</summary>
    public event Action<JsonObject>? TournamentDataUpdated;
    public event Action<JsonArray>? CompletedSetsUpdated;
    public event Action<JsonArray>? GetSetsFinished;
    public event Action<JsonArray>? GetStationsFinished;
    public event Action<JsonArray>? TournamentPhasesUpdated;
    /// <summary>A phase group loaded for the bracket, with its "phaseGroupId".</summary>
    public event Action<JsonObject>? TournamentPhaseGroupUpdated;
    /// <summary>{"phaseGroupId", "data": the phase group's sets}.</summary>
    public event Action<JsonObject>? TournamentPhaseGroupSetsUpdated;
    /// <summary>The set list's progress {"progress", "totalPages", "sets": []}, then its sets
    /// (with "error" when they couldn't be loaded).</summary>
    public event Action<JsonObject>? SetsDataUpdated;
    /// <summary>Mains requested by a non-blocking EnrichPlayer arrived (from a background thread).</summary>
    public event Action? PlayerMainsUpdated;
    /// <summary>Background loading started and finished, for the command bar's activity strip.</summary>
    public event Action<string>? ActivityStarted;
    public event Action<string>? ActivityFinished;
    /// <summary>A request to the provider failed: what was asked for ("connect", "tournament",
    /// "sets"...), the kind of error (ProviderErrorKind) and its message. What was shown before is kept.</summary>
    public event Action<string, string, string>? ProviderError;
    /// <summary>The event couldn't be loaded: its link, the kind of error, and a message for the user.</summary>
    public event Action<string, string, string>? TournamentError;
    /// <summary>The same, to show the user unless the program is starting: link, message, and
    /// whether trying again might work.</summary>
    public event Action<string, string, bool>? ShowTournamentError;
    /// <summary>The provider needs an API key that isn't set: its name, the text to show and
    /// where keys are made.</summary>
    public event Action<string, string?, string?>? ApiKeyMissing;

    string Tr(string text) => _translations?.Translate("app", text) ?? text;

    // =====================================================
    // SETUP
    // =====================================================
    /// <summary>Loads the event of last time.</summary>
    public void UiMounted()
    {
        if (Json.Truthy(_settings.Get("TOURNAMENT_URL")))
            SetTournament((string?)_settings.Get("TOURNAMENT_URL"), initialLoading: true);
    }

    /// <summary>Runs work, shown on the command bar's activity strip until it's done.</summary>
    public async Task StartWithActivity(Func<Task> work, string activity)
    {
        ActivityStarted?.Invoke(activity);
        try { await Task.Run(work); }
        catch (Exception e) { _log.LogError(e, "{Activity} failed", activity); }
        finally { ActivityFinished?.Invoke(activity); }
    }

    // =====================================================
    // REQUESTS
    // =====================================================
    /// <summary>
    /// The one way to ask the provider something off the caller's thread. fn(progress, cancel)
    /// runs in the thread pool, inside ProviderErrors.Raise(): provider methods throw a
    /// ProviderException there instead of returning something empty. onResult, onError and
    /// onProgress are called only while the answer is still wanted:
    /// - the provider is still the one it was asked of (another event wasn't loaded meanwhile)
    /// - with a key ("sets", "set:1"...), no later request was made with the same key: the
    ///   latest wins, whichever answers first. The earlier one is cancelled.
    /// onFinished is always called, once, after them. activity shows on the activity strip
    /// meanwhile. The task completes after onFinished.
    /// </summary>
    public Task Run<T>(Func<Action<int, int>, CancellationToken, T> fn, Action<T>? onResult = null, Action<Exception>? onError = null,
        string? key = null, Action? onFinished = null, Action<int, int>? onProgress = null, string? activity = null)
    {
        var provider = Provider;
        var cancel = new CancellationTokenSource();
        int sequence = 0;
        if (key is not null)
            lock (_lock)
            {
                sequence = _sequence[key] = _sequence.GetValueOrDefault(key) + 1;
                if (_keyRuns.Remove(key, out var previous)) previous.Cancel();
                _keyRuns[key] = cancel;
            }

        bool Wanted()
        {
            lock (_lock) return ReferenceEquals(Provider, provider) && (key is null || _sequence.GetValueOrDefault(key) == sequence);
        }

        // Asynchronously: what awaits it mustn't run inside the delivery
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Increment(ref _running);
        if (activity is not null) ActivityStarted?.Invoke(activity);
        Task.Run(() =>
        {
            T? result = default;
            Exception? error = null;
            try
            {
                using (ProviderErrors.Raise())
                    result = fn((n, total) => Deliver(() =>
                    {
                        if (onProgress is not null && Wanted()) onProgress(n, total);
                    }), cancel.Token);
            }
            catch (Exception e)
            {
                error = e;
                _log.LogError("{Request} failed: {Error}", key ?? "Request", e.ToString());
            }
            Deliver(() =>
            {
                try
                {
                    if (!Wanted()) _log.LogDebug("Dropped the answer to an outdated request ({Key})", key);
                    else if (error is null) onResult?.Invoke(result!);
                    else onError?.Invoke(error);
                }
                catch (Exception e) { _log.LogError(e, "Handling the answer to {Key} failed", key); }
                finally
                {
                    if (key is not null)
                        lock (_lock)
                            if (_keyRuns.TryGetValue(key, out var current) && current == cancel) _keyRuns.Remove(key);
                    try
                    {
                        if (activity is not null) ActivityFinished?.Invoke(activity);
                        onFinished?.Invoke();
                    }
                    catch (Exception e) { _log.LogError(e, "Finishing {Key} failed", key); }
                    Interlocked.Decrement(ref _running);
                    done.TrySetResult();
                }
            });
        });
        return done.Task;
    }

    /// <summary>Calls action on the UI context, or here, one at a time.</summary>
    void Deliver(Action action)
    {
        if (_ui is not null) _ui.Post(_ => action(), null);
        else
            lock (_callbacks) action();
    }

    /// <summary>A request failed: says so (ProviderError). What was shown before it stays.</summary>
    public void ReportError(string what, Exception error)
    {
        var kind = Kind(error);
        _log.LogError("{What}: {Kind} error: {Error}", what, kind, error.Message);
        ProviderError?.Invoke(what, kind, error.Message);
    }

    static string Kind(Exception error) => error is ProviderException p ? p.Kind : ProviderErrorKind.Transient;

    public TournamentDataProvider? GetProvider() => Provider;

    /// <summary>The event's game: kept in the state, and loaded.</summary>
    public void GameChanged(JsonNode videogame)
    {
        _state.Set("provider_videogame", new JsonObject { ["id"] = videogame.DeepClone() });
        SetGameFromProvider();
    }

    public void SetGameFromProvider()
    {
        var provider = Provider;
        if (provider is null || !Json.Truthy(provider.Videogame) || _games is null) return;
        // The provider's videogame ids are start.gg's or IGDB's
        long? number = Json.Number(provider.Videogame) is { } n ? (long)n
            : long.TryParse(Json.PyText(provider.Videogame), out var parsed) ? parsed : null;
        if (number is not { } id) return;
        _ = provider.GameIdKind switch
        {
            "startgg" => _games.SetGameFromStartGGId(id),
            "igdb" => _games.SetGameFromIGDBId(id),
            _ => Unsupported(),
        };
    }

    Task Unsupported()
    {
        _log.LogError("Unsupported provider...");
        return Task.CompletedTask;
    }

    // =====================================================
    // TOURNAMENT
    // =====================================================
    /// <summary>A provider for the event link, null if there's none for it or it can't be made
    /// (its API key isn't set).</summary>
    public TournamentDataProvider? CreateProvider(string? url)
    {
        TournamentDataProvider? provider;
        try { provider = _createProvider(url, _context); }
        catch (Exception e)
        {
            _log.LogError("Failed to initialize the provider: {Error}", e.Message);
            return null;
        }
        if (provider is null)
        {
            _log.LogError("Unsupported provider...");
            return null;
        }
        if (provider.ApiKeySetting is { } setting && !Json.Truthy(_settings.Get(setting)))
        {
            _log.LogError("{Name} API key not set", provider.Name);
            ApiKeyMissing?.Invoke(provider.Name, provider.ApiKeyMissing is null ? null : Tr(provider.ApiKeyMissing), provider.ApiKeyUrl);
            return null;
        }
        return provider;
    }

    /// <summary>Loads the event at url (null unloads it). Loading the same link again does
    /// nothing, unless it failed to load: then it's tried again. The task is the connection.</summary>
    public Task SetTournament(string? url, bool initialLoading = false)
    {
        if (Provider is not null && Provider.Url == url && !LoadFailed) return Task.CompletedTask;

        // Making a provider asks nothing of the network. Connect does, off this thread.
        var provider = CreateProvider(url);
        lock (_lock)
        {
            Provider = provider;
            _loaded.Clear();
            _sequence.Clear();
        }
        LoadFailed = false;
        _settings.Set("TOURNAMENT_URL", url);

        if (provider is null)
        {
            NoTournament();
            return Task.CompletedTask;
        }

        return Run((_, cancel) => provider.Connect(cancel), _ =>
        {
            // A short or admin link became its event's link
            _settings.Set("TOURNAMENT_URL", provider.Url);
            GetTournamentData(initialLoading);
            GetTournamentPhases();
            LoadEntrants();
            TournamentChanged?.Invoke();
        }, error =>
        {
            // Like a link without a provider, and loading it again tries again
            Provider = null;
            NoTournament();
            TournamentFailed(provider, url ?? "", error, initialLoading);
        }, activity: "connect");
    }

    /// <summary>No event is loaded: nothing of the last one is left showing.</summary>
    public void NoTournament()
    {
        TournamentDataUpdated?.Invoke([]);
        TournamentPhasesUpdated?.Invoke([]);
        TournamentChanged?.Invoke();
        _games?.LoadGameAssetsAsync("");
    }

    /// <summary>What to tell the user about an event that couldn't be loaded.</summary>
    public string ErrorMessage(TournamentDataProvider provider, Exception error)
    {
        var site = provider.Host is { Length: > 0 } host ? host : provider.Name;
        var text = Kind(error) switch
        {
            ProviderErrorKind.Auth when provider.ApiKeySetting is not null => Tr("The {0} API key was refused. Check it in Settings > API Keys."),
            ProviderErrorKind.Auth => Tr("{0} refused the request."),
            ProviderErrorKind.NotFound => Tr("This event wasn't found on {0}. Check its link."),
            ProviderErrorKind.RateLimited => Tr("{0} is getting too many requests. Try again in a moment."),
            _ => Tr("{0} couldn't be reached. Check your connection and try again."),
        };
        return text.Replace("{0}", site);
    }

    /// <summary>The event couldn't be loaded: says why (TournamentError, and ShowTournamentError
    /// unless the program is starting), and lets it be tried again.</summary>
    void TournamentFailed(TournamentDataProvider provider, string url, Exception error, bool initialLoading)
    {
        LoadFailed = true;
        var kind = Kind(error);
        var message = ErrorMessage(provider, error);
        _log.LogError("Couldn't load {Url}: {Kind} error: {Error}", url, kind, error.Message);
        ProviderError?.Invoke("connect", kind, error.Message);
        TournamentError?.Invoke(url, kind, message);
        if (!initialLoading)
            ShowTournamentError?.Invoke(url, message, kind is ProviderErrorKind.Transient or ProviderErrorKind.RateLimited);
    }

    /// <summary>The tournament to pick another event of (SelectEvent): the loaded event's (the
    /// provider's link, as TOURNAMENT_URL is cleared when an event fails to load), or null.</summary>
    public TournamentInput? EventPickerLink() =>
        TournamentEventLookup.ParseLink(Provider?.Url ?? (string?)(_settings.Get("TOURNAMENT_URL") as JsonValue));

    public Task GetTournamentData(bool initialLoading = false)
    {
        var provider = Provider;
        if (provider is null) return Task.CompletedTask;

        return Run((_, cancel) =>
        {
            provider.VideogameFound = null;
            var data = provider.GetTournamentData(cancel);
            return (Data: data, Videogame: provider.VideogameFound);
        }, result =>
        {
            lock (_lock) _loaded.Add("tournament");
            // The event's game first, as the layouts' game comes with it
            if (Json.Truthy(result.Videogame)) GameChanged(result.Videogame!);
            var data = result.Data?.DeepClone().AsObject() ?? [];
            data["initial_load"] = initialLoading;
            TournamentDataUpdated?.Invoke(data);
        }, error =>
        {
            bool refresh;
            lock (_lock) refresh = _loaded.Contains("tournament");
            if (refresh)
            {
                // A refresh: the tournament's data shown is kept
                ReportError("tournament", error);
                return;
            }
            // Nothing of this event was shown yet
            TournamentDataUpdated?.Invoke(new JsonObject { ["initial_load"] = initialLoading });
            TournamentFailed(provider, provider.Url, error, initialLoading);
        }, key: "tournament", activity: "tournament");
    }

    /// <summary>For entrants who registered after the event was loaded. Players already pulled
    /// are updated, not removed.</summary>
    public Task RepullEntrants() => LoadEntrants();

    // =====================================================
    // ENTRANTS AND PLAYERS
    // =====================================================
    /// <summary>Adds the event's entrants to the player database, in the background, then
    /// fetches their mains ahead of time.</summary>
    public Task LoadEntrants()
    {
        var provider = Provider;
        if (provider is null) return Task.CompletedTask;

        return Run((progress, cancel) =>
        {
            var players = provider.FetchEntrants(progress, cancel).OfType<JsonObject>().ToList();
            // Off the caller's thread: saving many players takes a while
            if (players.Count > 0) _context.SavePlayers(players);
            // The entrants query doesn't carry each player's last set (that blew start.gg's
            // complexity cap), so mains are filled in the background. Not for an event that
            // isn't the one loaded anymore.
            if (players.Count > 0 && ReferenceEquals(Provider, provider)) MainsFor(provider)?.Prewarm(players);
            return players;
        }, _ => EntrantsUpdated?.Invoke(), error => ReportError("entrants", error), key: "entrants", activity: "entrants");
    }

    /// <summary>The background mains fetching for the provider, null if it has none.</summary>
    public PlayerMains? MainsFor(TournamentDataProvider provider)
    {
        if (!provider.SupportsMainsPrefetch) return null;
        lock (_lock)
        {
            if (_mains is null || !ReferenceEquals(_mains.Provider, provider))
                _mains = new PlayerMains(provider, () => ReferenceEquals(Provider, provider), () => PlayerMainsUpdated?.Invoke(), _log);
            return _mains;
        }
    }

    /// <summary>Fills in what the provider can add to a player loaded on a scoreboard (their
    /// mains). Without blocking, only what it already has: the rest is fetched in the
    /// background, and PlayerMainsUpdated says when it's there.</summary>
    public JsonObject EnrichPlayer(JsonObject playerData, bool blocking = true)
    {
        var provider = Provider;
        if (provider is null) return playerData;
        playerData = provider.EnrichPlayerData(playerData, blocking) ?? playerData;
        if (!blocking && !Json.Truthy(playerData["mains"])) MainsFor(provider)?.Queue(playerData);
        return playerData;
    }

    // =====================================================
    // PHASES AND BRACKETS
    // =====================================================
    public Task GetTournamentPhases()
    {
        var provider = Provider;
        if (provider is null) return Task.CompletedTask;
        return Run((_, cancel) => provider.GetTournamentPhases(cancel), phases =>
        {
            lock (_lock) _loaded.Add("phases");
            TournamentPhasesUpdated?.Invoke(phases ?? []);
        }, error =>
        {
            ReportError("phases", error);
            // The phases shown are kept, unless they're another event's
            bool loaded;
            lock (_lock) loaded = _loaded.Contains("phases");
            if (!loaded) TournamentPhasesUpdated?.Invoke([]);
        }, key: "phases", activity: "phases");
    }

    public Task GetTournamentPhaseGroup(JsonNode id)
    {
        var provider = Provider;
        if (provider is null) return Task.CompletedTask;
        // When it fails, the bracket shown is left as it is
        return Run((_, cancel) => provider.GetTournamentPhaseGroup(id, cancel), data =>
        {
            // Which phase group this is, so its sets can be refreshed later
            if (data is { Count: > 0 }) data["phaseGroupId"] = id.DeepClone();
            PhaseGroupLoaded(data ?? []);
        }, error => ReportError("phase_group", error), key: $"phase_group:{Json.PyText(id)}");
    }

    /// <summary>A phase group to show in the bracket (also from the web actions).</summary>
    public void PhaseGroupLoaded(JsonObject data) => TournamentPhaseGroupUpdated?.Invoke(data);

    public Task GetTournamentPhaseGroupSets(JsonNode id, Action? onFinished = null)
    {
        var provider = Provider;
        if (provider is null)
        {
            onFinished?.Invoke();
            return Task.CompletedTask;
        }
        return Run((_, cancel) => provider.GetTournamentPhaseGroupSets(id, cancel),
            data => TournamentPhaseGroupSetsUpdated?.Invoke(new JsonObject { ["phaseGroupId"] = id.DeepClone(), ["data"] = data ?? [] }),
            error => ReportError("phase_group_sets", error), key: $"phase_group_sets:{Json.PyText(id)}", onFinished: onFinished);
    }

    // =====================================================
    // SETS
    // =====================================================
    static JsonObject SetsData(int progress, int total, JsonArray sets) =>
        new() { ["progress"] = progress, ["totalPages"] = total, ["sets"] = sets };

    /// <summary>The event's sets for the set list (SetsDataUpdated). A list asked for again
    /// replaces the one being loaded.</summary>
    public Task LoadSets(bool showFinished)
    {
        var provider = Provider;
        if (provider is null)
        {
            SetsDataUpdated?.Invoke(SetsData(0, 0, []));
            return Task.CompletedTask;
        }
        return Run((progress, cancel) => provider.GetMatches(showFinished, progress, cancel), data =>
        {
            GetSetsFinished?.Invoke(data);
            SetsDataUpdated?.Invoke(SetsData(0, 0, data.DeepClone().AsArray()));
        }, error =>
        {
            ReportError("sets", error);
            // The list stops loading, and says it has no sets because it couldn't get them
            var data = SetsData(0, 0, []);
            data["error"] = error.Message;
            SetsDataUpdated?.Invoke(data);
        }, key: "sets", onProgress: (n, total) =>
        {
            _log.LogInformation("SetDataUpdated: {N}/{Total}", n, total);
            SetsDataUpdated?.Invoke(SetsData(n, total, []));
        });
    }

    /// <summary>The set list was closed: the sets being loaded are dropped.</summary>
    public void CancelLoadSets()
    {
        lock (_lock)
        {
            _sequence["sets"] = _sequence.GetValueOrDefault("sets") + 1;
            if (_keyRuns.Remove("sets", out var run)) run.Cancel();
        }
    }

    /// <summary>Loads a set for a scoreboard: loaded gets it with "overwrite" and "no_mains"
    /// (ScoreboardWidget's UpdateSetData). One set at a time for each scoreboard: when two are
    /// asked for, the last one asked for is loaded, not the slowest to answer.</summary>
    public Task GetMatch(int scoreboardNumber, JsonNode? setId, Action<JsonObject> loaded, bool overwrite = true, bool noMains = false,
        Action? onFinished = null)
    {
        var provider = Provider;
        if (provider is null)
        {
            onFinished?.Invoke();
            return Task.CompletedTask;
        }
        return Run((_, cancel) => provider.GetMatch(setId, cancel), data =>
        {
            // Nothing came (the set isn't there): the scoreboard is left as is
            if (data is not { Count: > 0 }) return;
            data["overwrite"] = overwrite;
            data["no_mains"] = noMains;
            loaded(data);
        }, error => ReportError("set", error), key: $"set:{scoreboardNumber}", onFinished: onFinished);
    }

    // =====================================================
    // STREAMS AND STATIONS
    // =====================================================
    public Task LoadStations()
    {
        var provider = Provider;
        if (provider is null)
        {
            GetStationsFinished?.Invoke([]);
            return Task.CompletedTask;
        }
        return Run((_, cancel) => provider.GetStations(cancel), data => GetStationsFinished?.Invoke(data), error =>
        {
            ReportError("stations", error);
            // Whoever asked stops waiting for them
            GetStationsFinished?.Invoke([]);
        }, key: "stations");
    }

    /// <summary>Loads the set on the scoreboard's stream or station (NewSetSelected) and, when
    /// its queue changed, the sets after it (StationSetsLoaded). When it fails, the set on the
    /// scoreboard and its queue are left as they are.</summary>
    public Task LoadStationSets(IStationScoreboard scoreboard, Action? onFinished = null)
    {
        var provider = Provider;
        if (scoreboard.LastStationSelected is not { } selected || provider is null)
        {
            onFinished?.Invoke();
            return Task.CompletedTask;
        }
        // What the request needs of the scoreboard is read here: the station, and its queue
        var station = selected.DeepClone().AsObject();
        var known = new StationQueueCache();
        known.UpdateQueue(scoreboard.StationQueueCache.Queue);
        return Run((_, _) => FetchStationSets(provider, station, known, _log),
            result => StationSetsFetched(scoreboard, provider, station, result),
            error => ReportError("station_sets", error), key: $"station_sets:{scoreboard.ScoreboardNumber}", onFinished: onFinished);
    }

    /// <summary>The set on the station now, its sets' ids, and the sets after the first one
    /// when they aren't the ones known already (null when they are, or couldn't be fetched).</summary>
    public static JsonObject FetchStationSets(TournamentDataProvider provider, JsonObject station, StationQueueCache known, ILogger? logger = null)
    {
        JsonNode? stationSet = null;
        // The whole station, for providers that need more than its identifier
        if ((string?)(station["type"] as JsonValue) == "stream") stationSet = provider.GetStreamMatchId(station);

        // The upcoming sets, for streams and stations. Providers without a queue for the id
        // return [] (start.gg with a stream id).
        var stationSets = provider.GetStationMatchsId(station["id"]);
        JsonObject? queue = null;
        if (stationSets is { Count: > 0 })
        {
            // Station mode: the queue's head is the set, when no stream set was loaded above
            stationSet ??= stationSets[0]?.DeepClone();
            if (!known.CheckQueue(stationSets))
                try
                {
                    // Omits the first one, loaded through NewSetSelected
                    queue = provider.GetFutureMatchesList([.. stationSets.Skip(1).OfType<JsonObject>()]);
                }
                catch (Exception e)
                {
                    // The set still loads; its queue is tried again next time
                    (logger ?? NullLogger.Instance).LogError("{Type}: {Error}", e.GetType().Name, e.Message);
                }
        }
        return new JsonObject { ["set"] = stationSet, ["ids"] = stationSets?.DeepClone(), ["queue"] = queue };
    }

    void StationSetsFetched(IStationScoreboard scoreboard, TournamentDataProvider provider, JsonObject station, JsonObject result)
    {
        // Another event, or another stream or station, was picked meanwhile
        if (!ReferenceEquals(provider, Provider) || !Json.SameValue(scoreboard.LastStationSelected, station)) return;

        var queue = result["queue"] as JsonObject;
        // Only once its sets were fetched, so a failed fetch is tried again at the next update
        if (queue is not null) scoreboard.StationQueueCache.UpdateQueue(result["ids"] as JsonArray);

        var stationSet = Json.Truthy(result["set"]) && result["set"] is JsonObject set ? set.DeepClone().AsObject() : [];
        stationSet["auto_update"] = station["type"]?.DeepClone();
        scoreboard.NewSetSelected(stationSet);

        if (queue is not null) scoreboard.StationSetsLoaded(queue.DeepClone().AsObject());
    }

    // =====================================================
    // SET HISTORY
    // =====================================================
    /// <summary>Runs a provider method whose answer goes to callback, unless another event was
    /// loaded meanwhile. Null (cancelled) isn't passed on.</summary>
    Task RunEmitting(Func<TournamentDataProvider, CancellationToken, JsonObject?> call, Action<JsonObject> callback)
    {
        var provider = Provider;
        if (provider is null) return Task.CompletedTask;
        return Run((_, cancel) => call(provider, cancel), value =>
        {
            if (value is not null) callback(value);
        });
    }

    /// <summary>The sets two players played against each other: a RecentSets, with the time it
    /// was asked at ("request_time", ns), so an older answer can be told apart.</summary>
    public Task GetRecentSets(Action<JsonObject> callback, JsonNode id1, JsonNode id2, JsonNode? videogame)
    {
        var requestTime = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100;
        return RunEmitting((p, cancel) => p.GetRecentSets(id1, id2, videogame, requestTime, cancel), callback);
    }

    /// <summary>A player's last sets (playerId as in Player.id: [player id, ...]).</summary>
    public Task GetLastSets(Action<JsonObject> callback, JsonNode? playerId, JsonNode? playerNumber) =>
        RunEmitting((p, cancel) => p.GetLastSets(FirstId(playerId), playerNumber, cancel), callback);

    public Task GetPlayerHistoryStandings(Action<JsonObject> callback, JsonNode? playerId, JsonNode? playerNumber, JsonNode? gameType) =>
        RunEmitting((p, cancel) => p.GetPlayerHistoryStandings(FirstId(playerId), playerNumber, gameType, cancel), callback);

    static JsonNode? FirstId(JsonNode? playerId) => playerId is JsonArray { Count: > 0 } a ? a[0] : playerId;

    /// <summary>The event's last completed sets: CompletedSetsUpdated, and the state's
    /// completed_sets. When it fails, the completed sets shown are kept.</summary>
    public Task GetCompletedSets(Action? onFinished = null)
    {
        var provider = Provider;
        if (provider is null)
        {
            onFinished?.Invoke();
            return Task.CompletedTask;
        }
        return Run((_, cancel) => provider.GetCompletedSets(cancel), sets => CompletedSetsUpdated?.Invoke(sets),
            error => ReportError("completed_sets", error), key: "completed_sets", onFinished: onFinished, activity: "completed_sets");
    }

    // =====================================================
    // COMPLETED SETS AUTO PULL
    // =====================================================
    /// <summary>Pulls the completed sets on the scheduler (HyperDrive.py): every
    /// general.completed_sets_pull_interval seconds while general.completed_sets_auto_pull is
    /// on, and as soon as another event is loaded.</summary>
    public void RegisterCompletedSetsJob(Scheduler scheduler)
    {
        _scheduler = scheduler;
        var interval = (int)(Json.Number(_settings.Get("general.completed_sets_pull_interval")) ?? Scheduler.CompletedSetsDefaultIntervalSecs);
        scheduler.Register(CompletedSetsJob, PullCompletedSets, interval * 1000, Scheduler.CompletedSetsMinIntervalSecs * 1000);
        // No event is loaded yet, so the first pull happens when it is
        if (Json.Truthy(_settings.Get("general.completed_sets_auto_pull"))) scheduler.Start(CompletedSetsJob);
        TournamentChanged += () =>
        {
            if (scheduler.IsEnabled(CompletedSetsJob)) scheduler.TriggerNow(CompletedSetsJob);
        };
    }

    /// <summary>The provider can pull completed sets.</summary>
    public bool CompletedSetsSupported => Provider is { SupportsCompletedSets: true };

    void PullCompletedSets(Action done)
    {
        if (!CompletedSetsSupported) done();
        else GetCompletedSets(done);
    }

    public void SetCompletedSetsAutoPull(bool enabled)
    {
        _settings.Set("general.completed_sets_auto_pull", enabled);
        if (_scheduler is null) return;
        if (enabled) _scheduler.Start(CompletedSetsJob, runNow: true);
        else _scheduler.Stop(CompletedSetsJob);
    }

    // =====================================================
    // STANDINGS
    // =====================================================
    /// <summary>The event's top playerNumber. When it fails, nothing is passed on: the standings
    /// out of the placements that did load would be wrong.</summary>
    public Task GetStandings(int playerNumber, Action<JsonArray> callback, Action<int, int>? onProgress = null, Action? onFinished = null)
    {
        var provider = Provider;
        if (provider is null)
        {
            onFinished?.Invoke();
            return Task.CompletedTask;
        }
        return Run((progress, cancel) => provider.GetStandings(playerNumber, progress, cancel), callback,
            error => ReportError("standings", error), onFinished: onFinished, onProgress: onProgress);
    }
}
