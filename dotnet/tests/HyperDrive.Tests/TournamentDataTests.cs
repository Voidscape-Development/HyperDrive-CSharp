using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Helpers;
using HyperDrive.Core.Locale;
using HyperDrive.Core.Tournament;
using SkiaSharp;

namespace HyperDrive.Tests;

// =====================================================
// STAND-INS: the program and a provider
// =====================================================

/// <summary>A loaded game that can be switched (only SelectedGame is used).</summary>
sealed class SwitchableGame : IGameAssets
{
    public JsonObject SelectedGame { get; set; } = new() { ["codename"] = "ssbu", ["smashgg_game_id"] = 1386 };
    public JsonObject Characters { get; } = [];
    public JsonObject Stages { get; } = [];
    public (string Key, JsonObject Character)? GetCharacterFromStartGGId(long id) => null;
    public (string Key, JsonObject Stage)? GetStageFromStartGGId(long id) => null;
    public long? GetStartGGCharacterId(string key) => null;
    public long? GetStartGGStageId(string codename) => null;
    public JsonObject GetCharacterAssets(string codename, int skin, string? assetPack = null) => [];
}

/// <summary>The program as the manager and the providers see it: the player database is what
/// Saved has, and what's saved goes in Added (one list per save, with the thread it was on).</summary>
sealed class ProgramStandIn : IProviderContext, IDisposable
{
    readonly TempDir _dir = new();
    public SwitchableGame Game { get; } = new();
    public IGameAssets Games => Game;
    public Countries Countries { get; }
    public LocaleService Locale { get; }
    public string Root => Repo.Root;
    public ConcurrentDictionary<string, JsonObject> Saved { get; } = new();
    public List<List<JsonObject>> Added { get; } = [];
    public List<int> AddedThreads { get; } = [];

    public ProgramStandIn() => (Locale, Countries) = Repo.Load(_dir);

    public void SetGame(string codename, long id = 1386) => Game.SelectedGame = new() { ["codename"] = codename, ["smashgg_game_id"] = id };
    public bool UseLocalPlayerData() => false;
    public JsonObject? GetSavedPlayer(string tag) => Saved.TryGetValue(tag, out var p) ? p.DeepClone().AsObject() : null;

    public void SavePlayers(IEnumerable<JsonObject> players)
    {
        lock (Added)
        {
            Added.Add([.. players.Select(p => p.DeepClone().AsObject())]);
            AddedThreads.Add(Environment.CurrentManagedThreadId);
        }
    }

    public void Dispose() => _dir.Dispose();
}

/// <summary>Answers what it's told to, when it's told to (test_data_manager.py's Provider, with
/// the other tests' stand-ins).</summary>
sealed class FakeProvider : TournamentDataProvider
{
    public FakeProvider(string url, IProviderContext context) : base(url, context) { }

    public override string Name => "Fake";
    public override string Host => "fake.gg";
    public override string GameIdKind => "startgg";
    public bool Stats, CompletedSetsOn, Prefetch = true;
    public override bool SupportsStats => Stats;
    public override bool SupportsCompletedSets => CompletedSetsOn;
    public override bool SupportsMainsPrefetch => Prefetch;
    public override bool PacesBackgroundRequests => true;

    public readonly int MadeOn = Environment.CurrentManagedThreadId;
    public int? ConnectedOn;
    /// <summary>What Connect and the others throw.</summary>
    public Exception? ConnectError, DataError;
    public readonly List<(string What, int Thread, bool Raising)> Calls = [];
    readonly ConcurrentDictionary<string, ManualResetEventSlim> _holds = new();

    /// <summary>The next answer for what waits until it's released.</summary>
    public ManualResetEventSlim Hold(string what) => _holds[what] = new ManualResetEventSlim();

    JsonNode Answer(string what, Func<JsonNode> value)
    {
        lock (Calls) Calls.Add((what, Environment.CurrentManagedThreadId, ProviderErrors.Raising));
        if (_holds.TryRemove(what, out var hold)) hold.Wait(5000);
        if (DataError is not null) throw DataError;
        return value();
    }

    public override string Connect(CancellationToken cancel = default)
    {
        ConnectedOn = Environment.CurrentManagedThreadId;
        if (ConnectError is not null) throw ConnectError;
        return Url = Url.Replace("/short/", "/event/");
    }

    public override string? GetIconURL() => null;
    public override JsonObject GetTournamentData(CancellationToken cancel = default) =>
        Answer("tournament", () => new JsonObject { ["tournamentName"] = Url }).AsObject();
    public override JsonArray GetTournamentPhases(CancellationToken cancel = default) =>
        Answer("phases", () => new JsonArray(new JsonObject { ["id"] = 1, ["name"] = "Bracket" })).AsArray();
    public override JsonObject GetTournamentPhaseGroup(JsonNode id, CancellationToken cancel = default) => [];
    public override JsonObject? GetMatch(JsonNode? setId, CancellationToken cancel = default) =>
        Answer($"set {setId}", () => new JsonObject { ["id"] = setId?.DeepClone() }).AsObject();

    public override JsonArray GetMatches(bool getFinished = false, Action<int, int>? progress = null, CancellationToken cancel = default)
    {
        progress?.Invoke(1, 2);
        return Answer("sets", () => new JsonArray(new JsonObject { ["id"] = 1 })).AsArray();
    }

    // Stream and station queues
    public List<JsonObject> Sets = [];
    public readonly List<List<int>> Asked = [];
    public readonly ConcurrentBag<int> Threads = [];
    public TimeSpan StationDelay;
    public Exception? FutureListError;
    public JsonObject? Queues = [];
    public Exception? QueuesError;
    public Action? OnStreamQueue;

    public override JsonObject GetFutureMatch(JsonNode? matchId, CancellationToken cancel = default) => [];

    public override JsonObject GetFutureMatchesList(IReadOnlyList<JsonObject> sets, CancellationToken cancel = default)
    {
        Threads.Add(Environment.CurrentManagedThreadId);
        if (FutureListError is not null) throw FutureListError;
        lock (Asked) Asked.Add([.. sets.Select(s => (int)s["id"]!)]);
        return new JsonObject(sets.Select((s, i) => KeyValuePair.Create((i + 1).ToString(), (JsonNode?)new JsonObject { ["id"] = s["id"]!.DeepClone() })));
    }

    public override JsonArray GetStations(CancellationToken cancel = default) => [];

    public override JsonObject GetStreamQueue(CancellationToken cancel = default)
    {
        OnStreamQueue?.Invoke();
        // Like the real providers: thrown when asked to, else {}
        if (QueuesError is ProviderException e) return ProviderErrors.Failed(e, new JsonObject());
        return Queues?.DeepClone().AsObject() ?? [];
    }

    public override JsonNode? GetStreamMatchId(JsonNode? station)
    {
        Threads.Add(Environment.CurrentManagedThreadId);
        return null;
    }

    public override JsonArray? GetStationMatchsId(JsonNode? stationId)
    {
        Threads.Add(Environment.CurrentManagedThreadId);
        Thread.Sleep(StationDelay);
        return [.. Sets.Select(s => (JsonNode?)s.DeepClone())];
    }

    // Stats
    public JsonArray CompletedSetsAnswer = [];
    public override JsonObject? GetRecentSets(JsonNode id1, JsonNode id2, JsonNode? videogame, JsonNode? requestTime, CancellationToken cancel = default) =>
        Answer("recent sets", () => new JsonObject { ["sets"] = new JsonArray(new JsonObject { ["winner"] = 1 }), ["request_time"] = requestTime?.DeepClone() }).AsObject();
    public JsonArray LastSetsAnswer = [1];
    public override JsonObject GetLastSets(JsonNode? playerID, JsonNode? playerNumber, CancellationToken cancel = default) =>
        Answer("last sets", () => new JsonObject { ["playerNumber"] = playerNumber?.DeepClone(), ["last_sets"] = LastSetsAnswer.DeepClone() }).AsObject();
    public override JsonArray GetCompletedSets(CancellationToken cancel = default) => Answer("completed sets", () => CompletedSetsAnswer.DeepClone()).AsArray();
    public JsonArray HistorySetsAnswer = [];
    public override JsonObject GetPlayerHistoryStandings(JsonNode? playerID, JsonNode? playerNumber, JsonNode? gameType, CancellationToken cancel = default) =>
        Answer("history sets", () => new JsonObject { ["playerNumber"] = playerNumber?.DeepClone(), ["history_sets"] = HistorySetsAnswer.DeepClone() }).AsObject();
    public override JsonArray GetStandings(int playerNumber, Action<int, int>? progress = null, CancellationToken cancel = default) => [];

    // Entrants and mains: mains by player slug, null for a failed request
    public Dictionary<string, JsonObject?> Mains = [];
    public readonly ConcurrentDictionary<string, JsonObject> Cache = new();
    public readonly List<string> Fetched = [];
    public List<JsonObject> Entrants = [];
    public readonly List<(string? Tag, bool Blocking)> Enriched = [];
    public Func<string, JsonObject?>? OnFetch;

    public override object? MainsKey(JsonObject? playerData) => (string?)(playerData?["startgg_user_slug"] as JsonValue);
    public override bool IsMainsCached(object key) => Cache.ContainsKey((string)key);

    public override JsonObject? FetchMains(object key) => OnFetch is { } f ? f((string)key) : FetchMainsNow(key);

    public JsonObject? FetchMainsNow(object key)
    {
        var slug = (string)key;
        lock (Fetched) Fetched.Add(slug);
        var mains = Mains.GetValueOrDefault(slug)?.DeepClone().AsObject();
        if (mains is not null) Cache[slug] = mains;
        return mains;
    }

    public override JsonArray FetchEntrants(Action<int, int>? progress = null, CancellationToken cancel = default) =>
        [.. Entrants.Select(e => (JsonNode?)e.DeepClone())];

    public override JsonObject EnrichPlayerData(JsonObject playerData, bool blocking = true)
    {
        lock (Enriched) Enriched.Add(((string?)playerData["gamerTag"], blocking));
        return playerData;
    }
}

/// <summary>A scoreboard as LoadStationSets uses it.</summary>
sealed class StationScoreboard(int number = 1) : IStationScoreboard
{
    public int ScoreboardNumber => number;
    public JsonObject? LastStationSelected { get; set; } = new() { ["id"] = 7, ["type"] = "station", ["identifier"] = "7" };
    public StationQueueCache StationQueueCache { get; } = new();
    public readonly List<JsonObject> Selected = [];
    public readonly List<JsonObject> Queues = [];
    public void NewSetSelected(JsonObject set) => Selected.Add(set);
    public void StationSetsLoaded(JsonObject queue) => Queues.Add(queue);
}

/// <summary>A UI thread's context: what's posted runs when Pump is called.</summary>
sealed class QueueContext : SynchronizationContext
{
    readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    public void Pump(Func<bool> until)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!until() && DateTime.UtcNow < deadline)
            if (_queue.TryTake(out var item, 10)) item.Callback(item.State);
    }
}

/// <summary>A manager with fake.gg providers, and what its events said.</summary>
sealed class ManagerHarness : IDisposable
{
    public readonly TempDir Dir = new();
    public readonly ProgramStandIn Program = new();
    public readonly SettingsManager Settings;
    public readonly StateManager State;
    public readonly TournamentDataManager Manager;
    public readonly List<FakeProvider> Made = [];
    /// <summary>What the next providers get.</summary>
    public Exception? ConnectError, DataError;
    public readonly List<(string Name, object?[] Args)> Events = [];

    public ManagerHarness(SynchronizationContext? ui = null)
    {
        Settings = new SettingsManager(Path.Combine(Dir.Path, "settings.json"));
        Settings.Load();
        State = new StateManager(Dir.Path, Settings) { SaveDebounce = TimeSpan.FromHours(1) };
        Manager = new TournamentDataManager(Program, Settings, State, uiContext: ui, createProvider: (url, context) =>
        {
            if (url?.Contains("fake.gg") != true) return null;
            var provider = new FakeProvider(url, context) { ConnectError = ConnectError, DataError = DataError };
            Made.Add(provider);
            return provider;
        });
        Manager.TournamentDataUpdated += d => Add("tournament_data_updated", d.DeepClone());
        Manager.TournamentPhasesUpdated += p => Add("tournament_phases_updated", p.DeepClone());
        Manager.TournamentChanged += () => Add("tournament_changed");
        Manager.SetsDataUpdated += d => Add("sets_data_updated", d.DeepClone());
        Manager.ProviderError += (w, k, m) => Add("provider_error", w, k, m);
        Manager.TournamentError += (u, k, m) => Add("tournament_error", u, k, m);
        Manager.ShowTournamentError += (u, m, r) => Add("show_error", u, m, r);
    }

    void Add(string name, params object?[] args)
    {
        lock (Events) Events.Add((name, args));
    }

    public List<object?[]> Of(string name)
    {
        lock (Events) return [.. Events.Where(e => e.Name == name).Select(e => e.Args)];
    }

    public void Clear()
    {
        lock (Events) Events.Clear();
    }

    /// <summary>Lets what's running finish.</summary>
    public void Settle()
    {
        Assert.True(TournamentDataTests.Wait(() => Manager.RunningRequests == 0), "requests never finished");
    }

    public void Load(string url = "https://fake.gg/event/e", bool initialLoading = false)
    {
        Manager.SetTournament(url, initialLoading).Wait(5000);
        Settle();
    }

    public FakeProvider Use(FakeProvider? provider = null)
    {
        provider ??= new FakeProvider("https://fake.gg/event/e", Program);
        Manager.Provider = provider;
        return provider;
    }

    public void Dispose()
    {
        Manager.Provider = null;
        Program.Dispose();
        Dir.Dispose();
    }
}

public class TournamentDataTests
{
    static JsonNode? P(string json) => JsonNode.Parse(json);
    static void Same(string expected, JsonNode? actual) => Assert.Equal(Json.Serialize(P(expected)), Json.Serialize(actual));

    public static bool Wait(Func<bool> condition, double secs = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(secs);
        while (!condition() && DateTime.UtcNow < deadline) Thread.Sleep(2);
        return condition();
    }


    // =====================================================
    // RUN
    // =====================================================
    [Fact]
    public async Task Run()
    {
        using var h = new ManagerHarness();
        var provider = h.Use();
        int? thread = null;
        var raising = false;
        var results = new List<int>();
        var progress = new List<(int, int)>();
        var finished = 0;
        await h.Manager.Run((report, _) =>
        {
            thread = Environment.CurrentManagedThreadId;
            raising = ProviderErrors.Raising;
            report(1, 3);
            return 42;
        }, results.Add, onProgress: (n, t) => progress.Add((n, t)), onFinished: () => finished++);
        Assert.NotNull(thread);
        Assert.True(raising);
        Assert.Equal([42], results);
        Assert.Equal([(1, 3)], progress);
        Assert.Equal(1, finished);

        // What it throws goes to onError
        var errors = new List<string>();
        await h.Manager.Run<int>((_, _) => throw new ProviderException("no network"), results.Add,
            e => errors.Add(((ProviderException)e).Kind), onFinished: () => finished++);
        Assert.Equal([ProviderErrorKind.Transient], errors);
        Assert.Single(results);
        Assert.Equal(2, finished);
        Assert.Same(provider, h.Manager.Provider);
    }

    [Fact]
    public void CallbacksComeOnTheUiContext()
    {
        var ui = new QueueContext();
        using var h = new ManagerHarness(ui);
        h.Use();
        int? fnThread = null, resultThread = null, progressThread = null;
        var finished = false;
        h.Manager.Run((report, _) =>
        {
            fnThread = Environment.CurrentManagedThreadId;
            report(1, 2);
            return 1;
        }, _ => resultThread = Environment.CurrentManagedThreadId, onProgress: (_, _) => progressThread = Environment.CurrentManagedThreadId,
            onFinished: () => finished = true);
        ui.Pump(() => finished);
        Assert.True(finished);
        var here = Environment.CurrentManagedThreadId;
        Assert.NotEqual(here, fnThread);
        Assert.Equal(here, resultThread);
        Assert.Equal(here, progressThread);
    }

    [Fact]
    public async Task AnotherEventLoadedMeanwhile()
    {
        using var h = new ManagerHarness();
        var first = h.Use();
        var release = first.Hold("tournament");
        var results = new List<JsonObject>();
        var errors = new List<Exception>();
        var finished = 0;
        var task = h.Manager.Run((_, _) => first.GetTournamentData(), results.Add, errors.Add, onFinished: () => finished++);
        // Another event is loaded before the first one's data arrives
        h.Use(new FakeProvider("https://fake.gg/event/b", h.Program));
        release.Set();
        await task;
        Assert.Equal(1, finished);
        Assert.Empty(results);
        Assert.Empty(errors);

        // The same for an error
        first = (FakeProvider)h.Manager.Provider!;
        release = first.Hold("tournament");
        first.DataError = new ProviderException("no network");
        task = h.Manager.Run((_, _) => first.GetTournamentData(), results.Add, errors.Add, onFinished: () => finished++);
        h.Use(new FakeProvider("https://fake.gg/event/c", h.Program));
        release.Set();
        await task;
        Assert.Equal(2, finished);
        Assert.Empty(results);
        Assert.Empty(errors);

        // What a provider method gives the callback too (players' stats)
        var current = (FakeProvider)h.Manager.Provider!;
        var emitted = new List<JsonObject>();
        await h.Manager.GetLastSets(emitted.Add, P("[5, 6]"), 1);
        Same("""[{"playerNumber":1,"last_sets":[1]}]""", new JsonArray([.. emitted.Select(e => (JsonNode)e.DeepClone())]));
        release = current.Hold("last sets");
        task = h.Manager.GetLastSets(emitted.Add, P("[5, 6]"), 2);
        h.Use(new FakeProvider("https://fake.gg/event/d", h.Program));
        release.Set();
        await task;
        Assert.Single(emitted);
    }

    [Fact]
    public async Task LatestWins()
    {
        using var h = new ManagerHarness();
        var provider = h.Use();
        var results = new List<string>();
        var cancelled = new ConcurrentDictionary<string, bool>();
        Func<Action<int, int>, CancellationToken, string> Fetch(string name, ManualResetEventSlim hold) => (_, cancel) =>
        {
            hold.Wait(5000);
            cancelled[name] = cancel.IsCancellationRequested;
            return name;
        };
        var slow = new ManualResetEventSlim();
        var fast = new ManualResetEventSlim();
        var first = h.Manager.Run(Fetch("first", slow), results.Add, key: "k");
        var second = h.Manager.Run(Fetch("second", fast), results.Add, key: "k");
        // Another key isn't concerned
        var other = h.Manager.Run(Fetch("other", fast), results.Add, key: "o");
        // The second answers first, the first one after it
        fast.Set();
        await Task.WhenAll(second, other);
        slow.Set();
        await first;
        Assert.Equal(["other", "second"], results.Order());
        Assert.Equal(new Dictionary<string, bool> { ["first"] = true, ["second"] = false, ["other"] = false }, cancelled.ToDictionary());

        // Two sets loaded on a scoreboard, the first one slower than the second
        var loaded = new ConcurrentDictionary<int, List<JsonObject>>();
        Action<JsonObject> On(int scoreboard) => data => loaded.GetOrAdd(scoreboard, _ => []).Add(data);
        var release = provider.Hold("set 100");
        var a = h.Manager.GetMatch(1, 100, On(1));
        var b = h.Manager.GetMatch(1, 200, On(1));
        var c = h.Manager.GetMatch(2, 300, On(2));
        await Task.WhenAll(b, c);
        release.Set();
        await a;
        Assert.Equal([200], loaded[1].Select(d => (int)d["id"]!));
        Assert.True((bool)loaded[1][0]["overwrite"]!);
        Assert.False((bool)loaded[1][0]["no_mains"]!);
        Assert.Equal([300], loaded[2].Select(d => (int)d["id"]!));
    }

    // =====================================================
    // LOADING AN EVENT
    // =====================================================
    [Fact]
    public void Connect()
    {
        using var h = new ManagerHarness();
        h.Load("https://fake.gg/short/e");
        var provider = Assert.Single(h.Made);
        Assert.Same(provider, h.Manager.Provider);
        // Made on the calling thread, connected off it
        Assert.Equal(Environment.CurrentManagedThreadId, provider.MadeOn);
        Assert.NotNull(provider.ConnectedOn);
        Assert.NotEqual(Environment.CurrentManagedThreadId, provider.ConnectedOn);
        // The link the provider resolves is the one kept
        Assert.Equal("https://fake.gg/event/e", provider.Url);
        Assert.Equal(provider.Url, (string?)h.Settings.Get("TOURNAMENT_URL"));
        Same("""{"tournamentName":"https://fake.gg/event/e","initial_load":false}""", (JsonNode?)h.Of("tournament_data_updated")[0][0]);
        Same("""[{"id":1,"name":"Bracket"}]""", (JsonNode?)Assert.Single(h.Of("tournament_phases_updated"))[0]);
        Assert.Single(h.Of("tournament_changed"));
        Assert.Empty(h.Of("tournament_error"));
        // Everything was asked off the calling thread, throwing its errors
        Assert.All(provider.Calls, c => Assert.True(c.Thread != Environment.CurrentManagedThreadId && c.Raising));

        // The same link again: nothing to do
        h.Clear();
        h.Load("https://fake.gg/event/e");
        Assert.Single(h.Made);
        Assert.Empty(h.Events);

        // Unloading
        h.Load(null!);
        Assert.Null(h.Manager.Provider);
        Same("{}", (JsonNode?)h.Of("tournament_data_updated")[0][0]);
        Same("[]", (JsonNode?)h.Of("tournament_phases_updated")[0][0]);
        Assert.Single(h.Of("tournament_changed"));
        Assert.Null(h.Settings.Get("TOURNAMENT_URL"));
    }

    public static TheoryData<string, string, bool, string> ConnectFailures => new()
    {
        { "auth", ProviderErrorKind.Auth, false, "refused" },
        { "not_found", ProviderErrorKind.NotFound, false, "wasn't found on fake.gg" },
        { "transient", ProviderErrorKind.Transient, true, "couldn't be reached" },
        // Anything else counts as worth trying again
        { "bug", ProviderErrorKind.Transient, true, "couldn't be reached" },
    };

    [Theory]
    [MemberData(nameof(ConnectFailures))]
    public void ConnectErrors(string error, string kind, bool retry, string text)
    {
        using var h = new ManagerHarness();
        h.ConnectError = error == "bug" ? new InvalidOperationException("bug") : new ProviderException("failed", error);
        h.Load();
        const string url = "https://fake.gg/event/e";
        // No provider, nothing of the previous event left, and why
        Assert.Null(h.Manager.Provider);
        Same("{}", (JsonNode?)Assert.Single(h.Of("tournament_data_updated"))[0]);
        Same("[]", (JsonNode?)Assert.Single(h.Of("tournament_phases_updated"))[0]);
        Assert.Single(h.Of("tournament_changed"));
        var failed = Assert.Single(h.Of("tournament_error"));
        Assert.Equal([url, kind], failed[..2]);
        Assert.Contains(text, (string)failed[2]!);
        Assert.Equal([url, failed[2], retry], Assert.Single(h.Of("show_error")));
        Assert.Equal(["connect", kind], h.Of("provider_error")[0][..2]);
        // The link is kept, to be tried at the next start too
        Assert.Equal(url, (string?)h.Settings.Get("TOURNAMENT_URL"));

        // Loading the same link again tries again
        h.ConnectError = null;
        h.Clear();
        h.Load();
        Assert.Equal(2, h.Made.Count);
        Assert.Same(h.Made[^1], h.Manager.Provider);
        Assert.Empty(h.Of("tournament_error"));
        Assert.Equal(url, (string?)((JsonObject)h.Of("tournament_data_updated")[0][0]!)["tournamentName"]);
    }

    [Fact]
    public void NoMessageWhenStarting()
    {
        using var h = new ManagerHarness();
        h.ConnectError = new ProviderException("no network");
        h.Settings.Set("TOURNAMENT_URL", "https://fake.gg/event/e");
        h.Manager.UiMounted();
        h.Settle();
        Assert.Single(h.Of("tournament_error"));
        Assert.Empty(h.Of("show_error"));
        Assert.Single(h.Made);
    }

    [Fact]
    public async Task DataErrors()
    {
        // The event's data can't be loaded: the event isn't there
        using var h = new ManagerHarness();
        h.DataError = new ProviderException("no event", ProviderErrorKind.NotFound);
        h.Load();
        Assert.NotNull(h.Manager.Provider);
        Same("""{"initial_load":false}""", (JsonNode?)Assert.Single(h.Of("tournament_data_updated"))[0]);
        // Another event's phases don't stay
        Same("[]", (JsonNode?)Assert.Single(h.Of("tournament_phases_updated"))[0]);
        Assert.Equal(["https://fake.gg/event/e", ProviderErrorKind.NotFound], Assert.Single(h.Of("tournament_error"))[..2]);
        Assert.True(h.Manager.LoadFailed);

        // Loading it again tries again
        h.DataError = null;
        h.Clear();
        h.Load();
        Assert.Equal(2, h.Made.Count);
        Assert.Empty(h.Of("tournament_error"));
        Assert.NotNull(((JsonObject)h.Of("tournament_data_updated")[0][0]!)["tournamentName"]);

        // Loaded, then a refresh fails: what's shown is kept
        h.Made[^1].DataError = new ProviderException("no network");
        h.Clear();
        _ = h.Manager.GetTournamentData();
        _ = h.Manager.GetTournamentPhases();
        h.Settle();
        Assert.Empty(h.Of("tournament_data_updated"));
        Assert.Empty(h.Of("tournament_phases_updated"));
        Assert.Empty(h.Of("tournament_error"));
        Assert.Empty(h.Of("show_error"));
        Assert.Equal(["phases transient", "tournament transient"], h.Of("provider_error").Select(e => $"{e[0]} {e[1]}").Order());

        // The set list says it couldn't load, instead of showing no sets
        await h.Manager.LoadSets(false);
        Assert.Equal("no network", (string?)((JsonObject)h.Of("sets_data_updated")[^1][0]!)["error"]);
        h.Made[^1].DataError = null;
        h.Clear();
        await h.Manager.LoadSets(false);
        var updates = h.Of("sets_data_updated").Select(e => (JsonNode?)e[0]).ToList();
        Same("""{"progress":1,"totalPages":2,"sets":[]}""", updates[0]);
        Same("""{"progress":0,"totalPages":0,"sets":[{"id":1}]}""", updates[^1]);
    }

    [Fact]
    public void GameOfTheEvent()
    {
        using var h = new ManagerHarness();
        h.Manager.GameChanged(1386);
        Same("""{"id":1386}""", h.State.Get("provider_videogame"));
    }

    [Fact]
    public void ErrorMessages()
    {
        using var h = new ManagerHarness();
        var provider = new FakeProvider("https://fake.gg/event/e", h.Program);
        Assert.Equal("fake.gg is getting too many requests. Try again in a moment.",
            h.Manager.ErrorMessage(provider, new ProviderException("slow", ProviderErrorKind.RateLimited)));
        Assert.Equal("fake.gg refused the request.", h.Manager.ErrorMessage(provider, new ProviderException("no", ProviderErrorKind.Auth)));
    }

    [Fact]
    public async Task RecordedEvent()
    {
        // A start.gg event loaded through the manager, from start.gg's recorded answers
        var (http, eventUrl, _, responses) = StartGGTests.Recorded();
        using var context = new FakeContext(FakeGames.StagesIn(responses.Values), loadCountries: false);
        using var dir = new TempDir();
        var settings = new SettingsManager(Path.Combine(dir.Path, "settings.json"));
        var state = new StateManager(dir.Path, settings) { SaveDebounce = TimeSpan.FromHours(1) };
        var manager = new TournamentDataManager(context, settings, state,
            createProvider: (url, c) => new StartGGDataProvider(url!, c, StartGGTests.NewClient(http)));
        var data = new List<JsonObject>();
        var phases = new List<JsonArray>();
        var entrants = 0;
        manager.TournamentDataUpdated += data.Add;
        manager.TournamentPhasesUpdated += phases.Add;
        manager.EntrantsUpdated += () => entrants++;
        var info = new TournamentInfo(dir.Path, state, settings, context.Locale, manager);
        try
        {
            await manager.SetTournament(eventUrl);
            Assert.True(Wait(() => manager.RunningRequests == 0, 20));
            Assert.Equal(25, (int)Assert.Single(data)["numEntrants"]!);
            Assert.NotEmpty(Assert.Single(phases));
            Assert.Equal(1, entrants);
            // The manager saves the entrants
            Assert.Equal(25, context.SavedPlayers.Take(25).Select(p => (string?)p["gamerTag"]).Distinct().Count());
            Assert.Equal(manager.Provider!.Url, (string?)settings.Get("TOURNAMENT_URL"));
            Assert.Equal((string?)data[0]["tournamentName"], (string?)state.Get("tournamentInfo.tournamentName"));
            Assert.Equal(25, (int)state.Get("tournamentInfo.numEntrants")!);
            Assert.True(Json.SameValue(manager.Provider.Videogame, state.Get("provider_videogame.id")));
        }
        finally
        {
            // Stops the mains pre-warm
            manager.Provider = null;
        }
    }

    // =====================================================
    // COMPLETED SETS
    // =====================================================
    [Fact]
    public async Task CompletedSets()
    {
        using var h = new ManagerHarness();
        var provider = h.Use();
        provider.CompletedSetsOn = true;
        provider.CompletedSetsAnswer = [new JsonObject { ["a"] = 1 }, new JsonObject { ["b"] = 2 }];
        await h.Manager.GetCompletedSets();
        Same("""{"1":{"a":1},"2":{"b":2}}""", h.State.Get("completed_sets"));

        // When it fails, the ones shown are kept
        provider.DataError = new ProviderException("no network");
        var finished = false;
        await h.Manager.GetCompletedSets(() => finished = true);
        Assert.True(finished);
        Same("""{"1":{"a":1},"2":{"b":2}}""", h.State.Get("completed_sets"));
        Assert.Equal("completed_sets", h.Of("provider_error")[0][0]);

        // Pulled on the scheduler, and as soon as an event is loaded
        using var scheduler = new Scheduler();
        h.Settings.Set("general.completed_sets_auto_pull", true);
        h.Manager.Provider = null;
        h.State.Set("completed_sets", new JsonObject());
        h.Manager.RegisterCompletedSetsJob(scheduler);
        Assert.True(scheduler.IsEnabled(TournamentDataManager.CompletedSetsJob));
        Assert.Equal(Scheduler.CompletedSetsDefaultIntervalSecs * 1000, scheduler.IntervalMs(TournamentDataManager.CompletedSetsJob));
        h.Load("https://fake.gg/event/x");
        h.Made[^1].CompletedSetsOn = true;
        h.Made[^1].CompletedSetsAnswer = [new JsonObject { ["c"] = 3 }];
        scheduler.TriggerNow(TournamentDataManager.CompletedSetsJob);
        Assert.True(Wait(() => Json.SameValue(h.State.Get("completed_sets"), P("""{"1":{"c":3}}"""))));
        h.Manager.SetCompletedSetsAutoPull(false);
        Assert.False(scheduler.IsEnabled(TournamentDataManager.CompletedSetsJob));
        Assert.False((bool)h.Settings.Get("general.completed_sets_auto_pull")!);
    }

    // =====================================================
    // STATION QUEUE
    // =====================================================
    static JsonObject QueueSet(int id, int state = 1) => new()
    {
        ["id"] = id, ["state"] = state,
        ["slots"] = new JsonArray(new JsonObject { ["entrant"] = new JsonObject { ["id"] = 1 } }, new JsonObject { ["entrant"] = new JsonObject { ["id"] = 2 } }),
    };

    [Fact]
    public async Task StationQueueLoads()
    {
        using var h = new ManagerHarness();
        var provider = h.Use();
        provider.Sets = [QueueSet(1), QueueSet(2), QueueSet(3)];
        var scoreboard = new StationScoreboard();

        // The test thread waits meanwhile, so it can't be the one asking
        _ = h.Manager.LoadStationSets(scoreboard);
        h.Settle();
        // The first set is loaded, the others are its queue
        Assert.Equal([1], scoreboard.Selected.Select(s => (int)s["id"]!));
        Assert.Equal("station", (string?)scoreboard.Selected[0]["auto_update"]);
        Same("""[{"1":{"id":2},"2":{"id":3}}]""", new JsonArray([.. scoreboard.Queues.Select(q => (JsonNode)q.DeepClone())]));
        Assert.Equal([[2, 3]], provider.Asked);
        Assert.Equal([1, 2, 3], scoreboard.StationQueueCache.Queue.Select(s => (int)s["id"]!));
        Assert.DoesNotContain(Environment.CurrentManagedThreadId, provider.Threads);

        // The same queue again: the set is loaded, its queue isn't fetched again
        await h.Manager.LoadStationSets(scoreboard);
        Assert.Equal(2, scoreboard.Selected.Count);
        Assert.Single(scoreboard.Queues);
        Assert.Single(provider.Asked);

        // The queue changed: fetched again
        provider.Sets = [QueueSet(2), QueueSet(3)];
        await h.Manager.LoadStationSets(scoreboard);
        Same("""{"1":{"id":3}}""", scoreboard.Queues[^1]);
        Assert.Equal([1, 1, 2], scoreboard.Selected.Select(s => (int)s["id"]!));

        // A set changing state changes the queue
        Assert.False(scoreboard.StationQueueCache.CheckQueue([QueueSet(2, 2), QueueSet(3)]));
        Assert.True(scoreboard.StationQueueCache.CheckQueue([QueueSet(2), QueueSet(3)]));
        Assert.False(scoreboard.StationQueueCache.CheckQueue(null));
    }

    [Fact]
    public async Task FailedStationQueueIsTriedAgain()
    {
        using var h = new ManagerHarness();
        var provider = h.Use();
        provider.Sets = [QueueSet(1), QueueSet(2)];
        var scoreboard = new StationScoreboard();
        provider.FutureListError = new InvalidOperationException("no network");
        await h.Manager.LoadStationSets(scoreboard);
        // The set still loads; the queue isn't taken as known
        Assert.Equal([1], scoreboard.Selected.Select(s => (int)s["id"]!));
        Assert.Empty(scoreboard.Queues);
        Assert.Empty(scoreboard.StationQueueCache.Queue);

        provider.FutureListError = null;
        await h.Manager.LoadStationSets(scoreboard);
        Same("""{"1":{"id":2}}""", Assert.Single(scoreboard.Queues));
    }

    [Fact]
    public async Task StaleStationSetsAreDropped()
    {
        using var h = new ManagerHarness();
        var provider = h.Use();
        provider.Sets = [QueueSet(1), QueueSet(2)];
        provider.StationDelay = TimeSpan.FromMilliseconds(200);
        var scoreboard = new StationScoreboard();

        // Another station is picked while the first one's sets are fetched
        var task = h.Manager.LoadStationSets(scoreboard);
        scoreboard.LastStationSelected = new JsonObject { ["id"] = 8, ["type"] = "station", ["identifier"] = "8" };
        await task;
        Assert.Empty(scoreboard.Selected);
        Assert.Empty(scoreboard.Queues);
        Assert.Empty(scoreboard.StationQueueCache.Queue);

        // Another event is loaded meanwhile
        scoreboard = new StationScoreboard();
        task = h.Manager.LoadStationSets(scoreboard);
        h.Use(new FakeProvider("https://fake.gg/event/b", h.Program));
        await task;
        Assert.Empty(scoreboard.Selected);
        Assert.Empty(scoreboard.Queues);

        // No station, or no event: done right away
        scoreboard.LastStationSelected = null;
        var finished = false;
        Assert.True(h.Manager.LoadStationSets(scoreboard, () => finished = true).IsCompleted);
        Assert.True(finished);
    }

    // =====================================================
    // STREAM QUEUE
    // =====================================================
    static JsonObject StreamSet(int id) => new() { ["id"] = id, ["state"] = 1, ["match"] = $"Set {id}", ["team"] = new JsonObject() };

    static JsonObject MainQueue(params int[] ids) =>
        new() { ["main"] = new JsonObject(ids.Select((id, i) => KeyValuePair.Create((i + 1).ToString(), (JsonNode?)StreamSet(id)))) };

    [Fact]
    public async Task StreamQueueRefresh()
    {
        using var h = new ManagerHarness();
        var provider = h.Use();
        provider.Queues = MainQueue(1, 2);
        var clock = 1000.0;
        var model = new StreamQueueModel { Clock = () => clock };
        var refresh = new StreamQueueRefresh(model, h.Manager);
        var failed = 0;
        refresh.Failed += () => failed++;
        async Task Refresh()
        {
            var done = false;
            await refresh.Run(() => done = true);
            Assert.True(done, "the update never finished");
        }
        List<string> Keys() => [.. model.Queue("main").Select(e => e.Key)];

        await Refresh();
        Assert.Equal(["set:1", "set:2"], Keys());
        Assert.Null(refresh.LastError);
        var updated = model.LastUpdated;
        Assert.NotNull(updated);

        // The update fails: the queues stay, and so does when they were updated
        provider.QueuesError = new ProviderException("no network");
        clock += 1;
        await Refresh();
        Assert.Equal(["set:1", "set:2"], Keys());
        Assert.Equal(updated, model.LastUpdated);
        Assert.Equal("no network", refresh.LastError);
        Assert.Equal(1, failed);

        // It works again
        provider.QueuesError = null;
        provider.Queues = MainQueue(2, 3);
        await Refresh();
        Assert.Equal(["set:2", "set:3"], Keys());
        Assert.Null(refresh.LastError);
        Assert.True(model.LastUpdated > updated);

        // Nothing queued anymore is an answer: the queue empties
        provider.Queues = [];
        await Refresh();
        Assert.Empty(Keys());

        // No event: done right away
        h.Manager.Provider = null;
        await Refresh();
    }

    [Fact]
    public async Task StreamQueueOfAnotherEvent()
    {
        using var h = new ManagerHarness();
        var provider = h.Use();
        provider.Queues = MainQueue(1, 2);
        var model = new StreamQueueModel();
        var refresh = new StreamQueueRefresh(model, h.Manager);
        await refresh.Run(() => { });

        // Another event is loaded while this one's queue is fetched
        var loading = h.Use(new FakeProvider("https://fake.gg/event/b", h.Program) { Queues = MainQueue(9) });
        loading.OnStreamQueue = () => h.Use(new FakeProvider("https://fake.gg/event/c", h.Program));
        await refresh.Run(() => { });
        Assert.Equal(["set:1", "set:2"], model.Queue("main").Select(e => e.Key));
    }

    // =====================================================
    // PLAYER MAINS
    // =====================================================
    static JsonObject Player(string tag, string? slug = null, string? prefix = null) =>
        new() { ["gamerTag"] = tag, ["prefix"] = prefix, ["startgg_user_slug"] = slug };

    static JsonObject Mains(string character) => new() { ["ssbu"] = new JsonArray(new JsonArray(character)) };

    static string Added(ProgramStandIn program) =>
        Json.Serialize(new JsonArray([.. program.Added.Select(b => (JsonNode)new JsonArray([.. b.Select(p => (JsonNode)p.DeepClone())]))]));

    [Fact]
    public void Prewarm()
    {
        using var program = new ProgramStandIn();
        program.Saved["Saved"] = new JsonObject { ["mains"] = Mains("Mario") };
        var provider = new FakeProvider("https://fake.gg/e", program)
        {
            Mains = new() { ["a"] = Mains("Fox"), ["b"] = [], ["c"] = null, ["d"] = Mains("Ness") },
        };
        provider.Cache["cached"] = Mains("Kirby");
        new PlayerMains(provider, () => true, () => { }) { Interval = TimeSpan.Zero }.PrewarmNow(
        [
            Player("A", "a"), Player("NoSlug"), Player("Cached", "cached"), Player("Saved", "saved"),
            Player("B", "b"), Player("C", "c"), Player("D", "d", prefix: "T"),
        ]);
        // Asked only for who isn't known: no key, cached or saved are skipped
        Assert.Equal(["a", "b", "c", "d"], provider.Fetched);
        // Found mains are saved; no mains ({}) and failures (null) aren't
        Assert.Equal(Json.Serialize(P("""
            [[{"prefix":null,"gamerTag":"A","mains":{"ssbu":[["Fox"]]}},{"prefix":"T","gamerTag":"D","mains":{"ssbu":[["Ness"]]}}]]
            """)), Added(program));
        // A failure isn't cached, so it's asked again later
        Assert.False(provider.Cache.ContainsKey("c"));
        Assert.True(provider.Cache.ContainsKey("b"));
    }

    [Fact]
    public void PrewarmSavesInBatches()
    {
        using var program = new ProgramStandIn();
        var provider = new FakeProvider("https://fake.gg/e", program)
        {
            Mains = Enumerable.Range(0, 5).ToDictionary(i => i.ToString(), i => (JsonObject?)Mains("Fox")),
        };
        new PlayerMains(provider, () => true, () => { }) { PrewarmBatch = 2 }.PrewarmNow(Enumerable.Range(0, 5).Select(i => Player($"P{i}", i.ToString())));
        Assert.Equal([2, 2, 1], program.Added.Select(b => b.Count));
    }

    [Fact]
    public void PrewarmStops()
    {
        // When another event is loaded
        using var program = new ProgramStandIn();
        var provider = new FakeProvider("https://fake.gg/e", program) { Mains = new() { ["a"] = [], ["b"] = [], ["c"] = [] } };
        var current = true;
        provider.OnFetch = key =>
        {
            current = false;
            return provider.FetchMainsNow(key);
        };
        new PlayerMains(provider, () => current, () => { }).PrewarmNow([Player("A", "a"), Player("B", "b"), Player("C", "c")]);
        Assert.Equal(["a"], provider.Fetched);

        // When another game is picked
        provider = new FakeProvider("https://fake.gg/e", program) { Mains = new() { ["a"] = [], ["b"] = [] } };
        provider.OnFetch = key =>
        {
            program.SetGame("ssbm", 1);
            return provider.FetchMainsNow(key);
        };
        new PlayerMains(provider, () => true, () => { }).PrewarmNow([Player("A", "a"), Player("B", "b")]);
        Assert.Equal(["a"], provider.Fetched);

        // Without a game, nothing is fetched
        program.Game.SelectedGame = [];
        new PlayerMains(provider, () => true, () => { }).PrewarmNow([Player("B", "b")]);
        Assert.Equal(["a"], provider.Fetched);
    }

    [Fact]
    public void MainsQueue()
    {
        using var program = new ProgramStandIn();
        program.Saved["Saved"] = new JsonObject { ["mains"] = Mains("Mario") };
        var provider = new FakeProvider("https://fake.gg/e", program) { Mains = new() { ["a"] = Mains("Fox"), ["b"] = [] } };
        provider.Cache["cached"] = [];
        var updates = 0;
        var mains = new PlayerMains(provider, () => true, () => Interlocked.Increment(ref updates));
        var gate = new ManualResetEventSlim();
        provider.OnFetch = key =>
        {
            gate.Wait(5000);
            return provider.FetchMainsNow(key);
        };
        foreach (var player in new[]
        {
            Player("A", "a"), Player("A", "a") /* already queued */, Player("NoSlug"), Player("Cached", "cached"),
            Player("Saved", "saved"), Player("B", "b"),
        })
            mains.Queue(player);
        var queued = mains.QueuedKeys().Cast<string>().ToList();
        gate.Set();
        Assert.True(Wait(() => mains.Idle));

        // The worker may have taken A already; nothing else was queued, and A once
        Assert.True(queued.SequenceEqual(["a", "b"]) || queued.SequenceEqual(["b"]), string.Join(",", queued));
        Assert.Equal(["a", "b"], provider.Fetched);
        Assert.Equal(Json.Serialize(P("""[[{"prefix":null,"gamerTag":"A","mains":{"ssbu":[["Fox"]]}}]]""")), Added(program));
        Assert.True(updates > 0, "no update");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LoadEntrants(bool prefetch)
    {
        using var h = new ManagerHarness();
        JsonObject[] players = [Player("A", "a"), Player("B", "b")];
        var provider = h.Use(new FakeProvider("https://fake.gg/e", h.Program)
        {
            Prefetch = prefetch, Entrants = [.. players], Mains = new() { ["a"] = Mains("Fox") },
        });
        var updated = 0;
        h.Manager.EntrantsUpdated += () => updated++;
        _ = h.Manager.LoadEntrants();
        h.Settle();
        // The manager saves them, off the calling thread
        Assert.Equal(Json.Serialize(new JsonArray([.. players.Select(p => (JsonNode)p.DeepClone())])),
            Json.Serialize(new JsonArray([.. h.Program.Added[0].Select(p => (JsonNode)p)])));
        Assert.NotEqual(Environment.CurrentManagedThreadId, h.Program.AddedThreads[0]);
        Assert.Equal(1, updated);
        // Then their mains are fetched ahead of time, with SupportsMainsPrefetch only
        if (prefetch) Assert.True(Wait(() => provider.Fetched.Count == 2));
        else Assert.Null(h.Manager.MainsFor(provider));
        Assert.Equal(prefetch ? new[] { "a", "b" } : [], provider.Fetched.Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnrichPlayer(bool prefetch)
    {
        using var h = new ManagerHarness();
        var provider = h.Use(new FakeProvider("https://fake.gg/e", h.Program) { Prefetch = prefetch, Mains = new() { ["a"] = [] } });
        h.Manager.EnrichPlayer(Player("A", "a"), blocking: true);
        h.Manager.EnrichPlayer(Player("B", "b"), blocking: false);
        var c = Player("C", "c");
        c["mains"] = new JsonObject { ["ssbu"] = new JsonArray() };
        h.Manager.EnrichPlayer(c, blocking: false);
        Assert.Equal([("A", true), ("B", false), ("C", false)], provider.Enriched);
        // Only a non-blocking load still without mains is fetched in the background, and only
        // with SupportsMainsPrefetch
        if (prefetch) Assert.True(Wait(() => h.Manager.MainsFor(provider)!.Idle && provider.Fetched.Count > 0));
        Assert.Equal(prefetch ? new[] { "b" } : [], provider.Fetched);
        // Without an event, the player is left as is
        h.Manager.Provider = null;
        var d = Player("D");
        Assert.Same(d, h.Manager.EnrichPlayer(d));
    }

    // =====================================================
    // MAINS IN THE CHARACTER SLOTS
    // =====================================================
    /// <summary>A player's character slots (test_apply_mains.py's FakePlayer): what ApplyMains
    /// puts in them.</summary>
    sealed class Slots(int count)
    {
        static readonly JsonObject Game = new() { ["codename"] = "ssbm", ["base_game_dir"] = "ssbm" };
        static readonly string[] Characters = ["Mario", "Fox", "Falco", "Sheik", "Peach"];
        List<(string? Character, int Skin, string? Variant)> _slots = [.. Enumerable.Repeat<(string?, int, string?)>((null, 0, null), count)];

        public void Apply(string mains)
        {
            var current = _slots.Where(s => s.Character is not null).Select(s => new JsonArray(s.Character, s.Skin, s.Variant));
            // A character the game doesn't have leaves its slot empty
            _slots = [.. PlayerMains.ArrangeMains(P(mains), Game, current, count)
                .Select(s => Characters.Contains(s.Character) ? s : ((string?)null, s.Skin, s.Variant))];
        }

        public List<string?> Names => [.. _slots.Select(s => s.Character)];
        public List<int> Skins => [.. _slots.Select(s => s.Skin)];
    }

    [Fact]
    public void ApplyMains()
    {
        var p = new Slots(3);
        p.Apply("""{"ssbm":[["Fox",2],["Falco"]]}""");
        Assert.Equal(["Fox", "Falco", null], p.Names);
        Assert.Equal([2, 0, 0], p.Skins);

        // Repeated mains, e.g. two start.gg characters that are the same character here
        p = new Slots(3);
        p.Apply("""{"ssbm":[["Fox"],["Fox",1],["Sheik"]]}""");
        Assert.Equal(["Fox", "Sheik", null], p.Names);

        // A set's selected character goes in the first slot only
        p = new Slots(3);
        p.Apply("""["Sheik",3]""");
        Assert.Equal(["Sheik", null, null], p.Names);
        Assert.Equal([3, 0, 0], p.Skins);

        // Saved mains first, then the set's selected character: it goes first and the others
        // move down, keeping their skins
        p = new Slots(3);
        p.Apply("""{"ssbm":[["Fox",1],["Sheik",2],["Falco",3]]}""");
        p.Apply("""["Sheik",0]""");
        Assert.Equal(["Sheik", "Fox", "Falco"], p.Names);
        Assert.Equal([0, 1, 3], p.Skins);
        p = new Slots(3);
        p.Apply("""{"ssbm":[["Fox"],["Sheik"],["Falco"]]}""");
        p.Apply("""["Mario",0]""");
        Assert.Equal(["Mario", "Fox", "Sheik"], p.Names);

        // Fewer mains from the provider on top of more saved ones
        p = new Slots(2);
        p.Apply("""{"ssbm":[["Fox"],["Falco"]]}""");
        p.Apply("""{"ssbm":[["Falco"]]}""");
        Assert.Equal(["Falco", "Fox"], p.Names);

        // Four characters per player
        p = new Slots(4);
        p.Apply("""{"ssbm":[["Mario"],["Fox"],["Falco"],["Sheik"]]}""");
        Assert.Equal(["Mario", "Fox", "Falco", "Sheik"], p.Names);
        p.Apply("""{"ssbm":[["Falco"]]}""");
        Assert.Equal(["Falco", "Mario", "Fox", "Sheik"], p.Names);
        p.Apply("""{"ssbm":[["Sheik"],["Fox"]]}""");
        Assert.Equal(["Sheik", "Fox", "Falco", "Mario"], p.Names);

        // Another game's mains
        p = new Slots(2);
        p.Apply("""{"ssbu":[["Fox"]]}""");
        Assert.Equal([null, null], p.Names);
    }

    // =====================================================
    // TOURNAMENT INFO
    // =====================================================
    static long Local(int year, int month, int day) => new DateTimeOffset(new DateTime(year, month, day, 12, 0, 0, DateTimeKind.Local)).ToUnixTimeSeconds();

    [Fact]
    public void TournamentInfoTab()
    {
        using var h = new ManagerHarness();
        var tab = new TournamentInfo(h.Dir.Path, h.State, h.Settings, h.Program.Locale, h.Manager);
        JsonNode? Info(string key) => h.State.Get($"tournamentInfo.{key}");
        string? Text(string key) => (string?)Info(key);

        // Before any event, the text fields are sent empty
        Assert.Equal("", Text("tournamentName"));
        Assert.Equal("", Text("locationType"));

        // The tagline is the user's own: sent, and kept in the settings
        tab.SetText(TournamentInfo.Tagline, "Top 8 · Sunday 6 PM");
        Assert.Equal("Top 8 · Sunday 6 PM", Text("tagline"));
        Assert.Equal("Top 8 · Sunday 6 PM", (string?)h.Settings.Get(TournamentInfo.TaglineSetting));

        long start = Local(2026, 10, 24), end = Local(2026, 10, 25);
        const string banner = "https://images.example/banner.png";
        var data = new JsonObject
        {
            ["tournamentName"] = "HyperDrive Invitational #42", ["eventName"] = "Ultimate Singles", ["numEntrants"] = 128,
            ["address"] = "1 Example Street, Springfield", ["city"] = "Springfield", ["state"] = "IL", ["cityState"] = "Springfield, IL",
            ["locationType"] = "offline", ["numAttendees"] = 300, ["timezone"] = "America/Chicago", ["hashtag"] = "HDI42",
            ["discord"] = "https://discord.gg/example", ["shortLink"] = "hd-invitational-42", ["startAt"] = start, ["endAt"] = end,
            ["eventStartAt"] = start, ["eventEndAt"] = "", ["logo"] = "https://images.example/logo.png", ["banner"] = banner,
            ["initial_load"] = false,
        };
        // Loaded as the manager's TournamentDataUpdated does
        tab.Load(data);
        Assert.Equal("HyperDrive Invitational #42", Text("tournamentName"));
        Assert.Equal(128, (int)Info("numEntrants")!);
        Assert.Equal("Springfield, IL", Text("cityState"));
        Assert.Equal(("Springfield", "IL"), (Text("city"), Text("state")));
        Assert.Equal("offline", Text("locationType"));
        Assert.Equal(300, (int)Info("numAttendees")!);
        Assert.Equal("America/Chicago", Text("timezone"));
        Assert.Equal(("HDI42", "https://discord.gg/example"), (Text("hashtag"), Text("discord")));
        Assert.Equal("Top 8 · Sunday 6 PM", Text("tagline"));
        Assert.Equal(new DateOnly(2026, 10, 24), tab.FieldValue("startAt"));
        Assert.Equal(new DateOnly(2026, 10, 25), tab.FieldValue("endAt"));
        Assert.Equal(tab.DateText(new DateOnly(2026, 10, 25)), Text("endAt"));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(start).LocalDateTime.ToString("MM/dd/yy", CultureInfo.InvariantCulture), Text("eventStartAt"));
        Assert.Equal("", Text("eventEndAt"));
        Assert.Equal(banner, Text("banner"));
        Assert.Equal(0, tab.EditedCount);
        Assert.False(tab.BannerRemoved);

        // Changing a field marks it
        tab.SetText("eventName", "Ultimate Singles — Top 8");
        Assert.Equal("Ultimate Singles — Top 8", Text("eventName"));
        Assert.True(tab.IsEdited("eventName"));
        Assert.Equal(1, tab.EditedCount);

        // The city and state can be changed on their own, and reverted
        tab.SetText("cityState", "Springfield");
        Assert.True(tab.IsEdited("cityState"));
        tab.Revert(["cityState"]);
        Assert.Equal("Springfield, IL", Text("cityState"));

        // The location type too
        tab.SetChoice("locationType", "hybrid");
        Assert.Equal("hybrid", Text("locationType"));
        Assert.True(tab.IsEdited("locationType"));
        tab.Revert(["locationType"]);
        Assert.Equal("offline", Text("locationType"));

        // A typed hashtag loses its "#"
        tab.SetText("hashtag", "#HDI42");
        Assert.Equal("HDI42", Text("hashtag"));

        // Going back to the event's value
        tab.Revert(["eventName"]);
        Assert.Equal("Ultimate Singles", Text("eventName"));
        Assert.False(tab.IsEdited("eventName"));

        tab.SetDate("endAt", new DateOnly(2026, 10, 26));
        Assert.True(tab.IsEdited("endAt"));
        tab.Revert(["startAt", "endAt"]);
        Assert.Equal(new DateOnly(2026, 10, 25), tab.FieldValue("endAt"));

        // Removing and restoring the banner
        tab.SetBanner("");
        Assert.Equal("", Text("banner"));
        Assert.True(tab.BannerRemoved);
        Assert.Equal(1, tab.EditedCount);
        tab.RestoreBanner();
        Assert.Equal(banner, Text("banner"));

        // An event without dates doesn't fail
        var noDates = data.DeepClone().AsObject();
        noDates["startAt"] = "";
        noDates["endAt"] = "";
        tab.Load(noDates);
        Assert.Equal("HyperDrive Invitational #42", Text("tournamentName"));

        // A later load keeps the fields filled in at startup
        tab.Load(new JsonObject { ["eventName"] = "Doubles", ["initial_load"] = true });
        Assert.Equal("HyperDrive Invitational #42", Text("tournamentName"));
        Assert.Equal("Doubles", Text("eventName"));

        // The web dashboard's changes
        tab.SetFromDashboard(new JsonObject
        {
            ["numAttendees"] = "42", ["startAt"] = "2026-01-02", ["endAt"] = "not a date", ["locationType"] = "bogus", ["discord"] = null,
        });
        Assert.Equal(42, (int)Info("numAttendees")!);
        Assert.Equal(new DateOnly(2026, 1, 2), tab.FieldValue("startAt"));
        Assert.Equal(new DateOnly(2026, 10, 25), tab.FieldValue("endAt"));
        Assert.Equal("offline", Text("locationType"));
        Assert.Equal("", Text("discord"));

        // Clearing it all
        tab.ClearAll();
        Assert.Equal(("", 0), (Text("tournamentName"), (int)Info("numEntrants")!));
        Assert.Equal("", Text("cityState"));
        Assert.Equal(("", 0), (Text("locationType"), (int)Info("numAttendees")!));
        Assert.Equal("", Text("tagline"));
        Assert.Equal("", (string?)h.Settings.Get(TournamentInfo.TaglineSetting));
        Assert.Equal(("", ""), (Text("banner"), Text("logo")));
        Assert.Equal(0, tab.EditedCount);

        // A number that isn't one: the event's link is cleared
        var errors = new List<string>();
        tab.LoadError += errors.Add;
        h.Settings.Set("TOURNAMENT_URL", "https://fake.gg/event/e");
        tab.Load(new JsonObject { ["numEntrants"] = "many" });
        Assert.Single(errors);
        Assert.Equal("", (string?)h.Settings.Get("TOURNAMENT_URL"));

        // A logo saved as the layouts' logo
        using (var bitmap = new SKBitmap(64, 64))
        {
            bitmap.Erase(SKColors.Red);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            Assert.True(tab.SetLogo(png.ToArray()));
        }
        Assert.True(File.Exists(Path.Combine(h.Dir.Path, "layout", "logo.png")));
        Assert.False(tab.SetLogo([1, 2, 3]));
    }

    // =====================================================
    // PLAYER STATS
    // =====================================================
    [Fact]
    public void RecentSets()
    {
        using var h = new ManagerHarness();
        var provider = h.Use();
        provider.Stats = true;
        var singles = true;
        var stats = new StatsUtil(1, h.State, h.Manager, () => singles);
        h.State.Set("score.1.team.1.player.1.id", P("[1, 2]"));
        h.State.Set("score.1.team.2.player.1.id", P("[3, 4]"));
        h.State.Set("provider_videogame.id", 1386);

        var release = provider.Hold("recent sets");
        stats.GetRecentSets();
        Assert.Equal("loading", (string?)h.State.Get("score.1.recent_sets.state"));
        release.Set();
        h.Settle();
        Assert.Equal("done", (string?)h.State.Get("score.1.recent_sets.state"));
        Same("""[{"winner":1}]""", h.State.Get("score.1.recent_sets.sets"));
        var time = Json.Number(h.State.Get("score.1.recent_sets.request_time"));
        Assert.True(time > 0);

        // An older answer is dropped
        stats.UpdateRecentSets(new JsonObject { ["sets"] = new JsonArray(), ["request_time"] = 1 });
        Same("""[{"winner":1}]""", h.State.Get("score.1.recent_sets.sets"));

        // The same player on both sides, or not singles: nothing to load
        h.State.Set("score.1.team.2.player.1.id", P("[1, 2]"));
        stats.GetRecentSets();
        Same("""{"state":"done","sets":[]}""", h.State.Get("score.1.recent_sets"));
        h.State.Set("score.1.team.2.player.1.id", P("[3, 4]"));
        singles = false;
        stats.GetRecentSets();
        Same("""{"state":"done","sets":[]}""", h.State.Get("score.1.recent_sets"));
    }

    [Fact]
    public void LastSetsAndHistory()
    {
        using var h = new ManagerHarness();
        var provider = h.Use();
        provider.Stats = true;
        var stats = new StatsUtil(2, h.State, h.Manager, () => true);
        provider.LastSetsAnswer = [new JsonObject
        {
            ["phase_id"] = 5, ["phase_name"] = "Pools", ["round_name"] = "Winners Final", ["player1_score"] = 3, ["player1_seed"] = 1,
            ["player1_team"] = "HD", ["player1_name"] = "Azure", ["player2_score"] = 1, ["player2_seed"] = 4, ["player2_team"] = "",
            ["player2_name"] = "Crimson", ["oponent_char"] = null,
        }];
        // Entries past the new ones stay
        h.State.Set("score.2.last_sets.1", P("""{"1":{"old":1},"2":{"old":2}}"""));
        h.State.Set("score.2.team.1.player.1.id", P("[5, 6]"));
        stats.GetLastSets(1);
        h.Settle();
        Same("""
            {"1":{"phase_id":5,"phase_name":"Pools","round_name":"Winners Final","player_score":3,"player_seed":1,"player_team":"HD",
            "player_name":"Azure","player_char":{},"oponent_score":1,"oponent_seed":4,"oponent_team":"","oponent_name":"Crimson",
            "oponent_char":null},"2":{"old":2}}
            """, h.State.Get("score.2.last_sets.1"));
        // No player: emptied
        stats.GetLastSets(2);
        Same("{}", h.State.Get("score.2.last_sets.2"));
        stats.GetPlayerHistoryStandings(2);
        Same("{}", h.State.Get("score.2.history_sets.2"));

        var date = Local(2025, 3, 7);
        var entry = StatsUtil.HistorySetEntry(new JsonObject
        {
            ["placement"] = 5, ["event_name"] = "Singles", ["tournament_name"] = "HDI", ["tournament_picture"] = "pic", ["entrants"] = 64,
            ["seed"] = 9, ["bracket_type"] = "DOUBLE_ELIMINATION", ["event_date"] = date,
        });
        Same("""
            {"placement":5,"event_name":"Singles","tournament_name":"HDI","tournament_picture":"pic","entrants":64,"seed":9,
            "bracket_type":"DOUBLE_ELIMINATION","spr":2,"event_date_month":"March","event_date_day":"07","event_date_year":"2025"}
            """, entry);
        stats.UpdateHistorySets(new JsonObject { ["playerNumber"] = "1", ["history_sets"] = new JsonArray(new JsonObject { ["seed"] = 1, ["placement"] = 1, ["event_date"] = date }) });
        Assert.Equal(0, (int)h.State.Get("score.2.history_sets.1.1.spr")!);
        // Nothing new leaves them
        stats.UpdateHistorySets(new JsonObject { ["playerNumber"] = "1", ["history_sets"] = new JsonArray() });
        Assert.NotNull(h.State.Get("score.2.history_sets.1.1"));
    }

    [Fact]
    public void UpsetFactor()
    {
        using var h = new ManagerHarness();
        var singles = true;
        var stats = new StatsUtil(1, h.State, h.Manager, () => singles);
        h.State.Set("score.1.team.1.player.1.seed", 9);
        h.State.Set("score.1.team.2.player.1.seed", "2");
        stats.GetSetUpsetFactor();
        // 9th seed: 6 placement rounds, 2nd: 1
        Assert.Equal(5, (int)h.State.Get("score.1.upset_factor")!);
        h.State.Set("score.bracket_type", "SINGLE_ELIMINATION");
        stats.GetSetUpsetFactor();
        Assert.Equal(3, (int)h.State.Get("score.1.upset_factor")!);
        singles = false;
        stats.GetSetUpsetFactor();
        Assert.Equal(0, (int)h.State.Get("score.upset_factor")!);
        Assert.Equal(4, StatsUtil.CalculatePlacementMath(SeedPerformance.DoubleElimination, 5));
    }
}
