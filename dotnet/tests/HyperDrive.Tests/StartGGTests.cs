using HyperDrive.Core.Reporting;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HyperDrive.Core;
using HyperDrive.Core.Locale;
using HyperDrive.Core.Tournament;

namespace HyperDrive.Tests;

// =====================================================
// STAND-INS: start.gg over HTTP, the loaded game, the app
// =====================================================

/// <summary>start.gg as an HTTP handler: answer gives the response to each request (or throws).</summary>
sealed class FakeHttp(Func<HttpRequestMessage, string?, HttpResponseMessage> answer) : HttpMessageHandler
{
    public readonly List<(HttpRequestMessage Request, string? Body)> Requests = [];
    /// <summary>How long a request takes to be answered.</summary>
    public Func<HttpRequestMessage, TimeSpan>? Delay;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancel);
        lock (Requests) Requests.Add((request, body));
        if (Delay?.Invoke(request) is { } delay && delay > TimeSpan.Zero) await Task.Delay(delay, cancel);
        return answer(request, body);
    }

    public static HttpResponseMessage Response(int status, string text, string? retryAfter = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(text) };
        if (retryAfter is not null) response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        return response;
    }

    /// <summary>Answers each request with the next of answers: a response, or an exception to throw.</summary>
    public static FakeHttp Queue(params object[] answers)
    {
        var queue = new Queue<object>(answers);
        return new FakeHttp((_, _) =>
        {
            object next;
            lock (queue) next = queue.Dequeue();
            return next is Exception e ? throw e : (HttpResponseMessage)next;
        });
    }

    /// <summary>Answers GraphQL requests by operation: a JSON node (200), a Fail, or an exception.</summary>
    public static FakeHttp ByOperation(Func<string?, JsonObject, object?> answer) => new((request, body) =>
    {
        var json = Json.ParseObject(body);
        var result = answer((string?)json["operationName"], json["variables"] as JsonObject ?? []);
        return result switch
        {
            Fail { Kind: ProviderErrorKind.Transient } => throw new HttpRequestException("no network"),
            Fail { Kind: ProviderErrorKind.RateLimited } => Response(429, """{"message":"slow down"}"""),
            Fail { Kind: ProviderErrorKind.Auth } => Response(401, """{"message":"refused"}"""),
            Fail { Kind: ProviderErrorKind.NotFound } => Response(404, "{}"),
            Exception e => throw e,
            HttpResponseMessage r => r,
            _ => Response(200, Json.Serialize(result as JsonNode)),
        };
    });
}

/// <summary>A request failing that way.</summary>
sealed record Fail(string Kind);

/// <summary>A loaded Ultimate with start.gg's characters and the given stages, and no asset files
/// (startgg_harness.py's FakeGame). The lookups are GameAssetManager's.</summary>
sealed class FakeGames : IGameAssets
{
    public const long UltimateId = 1386;
    readonly Dictionary<string, JsonObject> _startggCharacters = [];

    public JsonObject SelectedGame { get; } = new()
    {
        ["codename"] = "ssbu", ["name"] = "Super Smash Bros. Ultimate", ["smashgg_game_id"] = UltimateId,
        ["assets"] = new JsonObject(), ["path"] = "./user_data/games/ssbu",
    };
    public JsonObject Characters { get; } = [];
    public JsonObject Stages { get; } = [];

    public static string Slug(string name) => Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');

    public FakeGames(IEnumerable<JsonNode> stageIds)
    {
        var all = JsonNode.Parse(File.ReadAllText(Path.Combine(Repo.Root, "assets", "characters.json")))!["entities"]!["character"]!.AsArray();
        foreach (var c in all.OfType<JsonObject>())
        {
            _startggCharacters[Json.PyText(c["id"])] = c;
            var name = (string)c["name"]!;
            if (Json.Number(c["videogameId"]) == UltimateId)
                Characters[name] = new JsonObject
                {
                    ["codename"] = Slug(name), ["smashgg_name"] = name, ["display_name"] = name, ["en_name"] = name,
                };
        }
        foreach (var id in stageIds)
        {
            var name = $"Stage {Json.PyText(id)}";
            Stages[Slug(name)] = new JsonObject
            {
                ["smashgg_id"] = id.DeepClone(), ["name"] = name, ["display_name"] = name, ["en_name"] = name, ["codename"] = Slug(name),
            };
        }
    }

    public (string Key, JsonObject Character)? GetCharacterFromStartGGId(long id) =>
        _startggCharacters.GetValueOrDefault(id.ToString()) is { } c
        && Characters.FirstOrDefault(p => (string?)p.Value!["smashgg_name"] == (string?)c["name"]) is { Key: not null } found
            ? (found.Key, (JsonObject)found.Value!) : null;

    public (string Key, JsonObject Stage)? GetStageFromStartGGId(long id) =>
        Stages.FirstOrDefault(p => Json.PyText(p.Value!["smashgg_id"]) == id.ToString()) is { Key: not null } s ? (s.Key, (JsonObject)s.Value!) : null;

    public long? GetStartGGCharacterId(string key) => null;
    public long? GetStartGGStageId(string codename) => null;
    public JsonObject GetCharacterAssets(string codename, int skin, string? assetPack = null) => [];

    /// <summary>The ids of every stage in start.gg's answers (they only give ids).</summary>
    public static List<JsonNode> StagesIn(IEnumerable<JsonNode?> data)
    {
        var found = new Dictionary<string, JsonNode>();
        void Walk(JsonNode? value)
        {
            if (value is JsonObject o)
            {
                if (o["stage"] is JsonObject stage && stage["id"] is { } id) found.TryAdd(Json.Serialize(id), id);
                if (o["stageId"] is { } stageId) found.TryAdd(Json.Serialize(stageId), stageId);
                foreach (var (_, v) in o) Walk(v);
            }
            else if (value is JsonArray a) foreach (var v in a) Walk(v);
        }
        foreach (var d in data) Walk(d);
        return [.. found.Values];
    }
}

/// <summary>The app as the provider sees it: the made-up game, English round names, no local
/// player data and an empty player database, keeping what the provider saves to it.</summary>
sealed class FakeContext : IProviderContext, IDisposable
{
    readonly TempDir _dir = new();
    public IGameAssets Games { get; }
    public Countries Countries { get; }
    public LocaleService Locale { get; }
    public string Root => Repo.Root;
    public bool LocalPlayerData { get; set; }
    public Dictionary<string, JsonObject> Saved { get; } = [];
    public List<JsonObject> SavedPlayers { get; } = [];

    /// <summary>loadCountries: false like the Python harness, whose countries were never loaded.</summary>
    public FakeContext(IEnumerable<JsonNode>? stages = null, bool loadCountries = true)
    {
        var (locale, countries) = Repo.Load(_dir);
        Locale = locale;
        Countries = loadCountries ? countries : new Countries(Repo.Root, locale);
        Games = new FakeGames(stages ?? []);
    }

    public bool UseLocalPlayerData() => LocalPlayerData;
    public JsonObject? GetSavedPlayer(string tag) => Saved.GetValueOrDefault(tag);
    public void SavePlayers(IEnumerable<JsonObject> players) => SavedPlayers.AddRange(players);
    public void Dispose() => _dir.Dispose();
}

public class StartGGTests
{
    const string Event = "https://www.start.gg/tournament/t/event/e";
    static readonly JsonObject QueryBody = new() { ["operationName"] = "Q", ["variables"] = new JsonObject(), ["query"] = "{ a }" };

    static JsonNode? P(string json) => JsonNode.Parse(json);

    /// <summary>The template with &lt;0&gt;, &lt;1&gt;... replaced by the values.</summary>
    static string F(string template, params object?[] values)
    {
        for (var i = 0; i < values.Length; i++) template = template.Replace($"<{i}>", Convert.ToString(values[i], CultureInfo.InvariantCulture));
        return template;
    }

    internal static StartGGClient NewClient(FakeHttp http, List<double>? slept = null) =>
        new(http: new HttpClient(http), sleep: slept is null ? _ => { } : slept.Add);

    static StartGGDataProvider Provider(FakeContext context, Func<string?, JsonObject, object?> answer, string url = Event) =>
        new(url, context, NewClient(FakeHttp.ByOperation(answer)));

    static ProviderException Raises(Action action, string kind)
    {
        var e = Assert.ThrowsAny<ProviderException>(action);
        Assert.Equal(kind, e.Kind);
        return e;
    }

    static T Strict<T>(Func<T> f)
    {
        using (ProviderErrors.Raise()) return f();
    }

    static readonly object[] Failures =
    [
        new Fail(ProviderErrorKind.Transient), new Fail(ProviderErrorKind.RateLimited), new Fail(ProviderErrorKind.Auth),
        // What a request that failed used to look like
        new JsonObject(),
    ];

    static string KindOf(object failure) => failure is Fail f ? f.Kind : ProviderErrorKind.Transient;

    // =====================================================
    // THE CLIENT
    // =====================================================
    static (StartGGClient Client, FakeHttp Http, List<double> Slept) Client(params object[] answers)
    {
        var slept = new List<double>();
        var http = FakeHttp.Queue(answers);
        return (NewClient(http, slept), http, slept);
    }

    static HttpResponseMessage R(int status, string? body = null, string? retryAfter = null) =>
        FakeHttp.Response(status, body ?? F("""{"data":{"status":<0>}}""", status), retryAfter);

    [Fact]
    public void ClientAnswers()
    {
        var (client, http, slept) = Client(R(200, """{"data":{"a":1}}"""));
        Assert.Equal("""{"data":{"a":1}}""", client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody).ToJsonString());
        var (request, body) = http.Requests[0];
        Assert.Equal((HttpMethod.Post, StartGGHttp.GqlUrl), (request.Method, request.RequestUri!.ToString()));
        Assert.True(Json.SameValue(QueryBody, P(body!)));
        Assert.Equal("20", request.Headers.GetValues("client-version").Single());
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.ToString());
        Assert.Empty(slept);
        Assert.Contains("{ a }", StartGGHttp.ReadQuery(Repo.Root, "TournamentData") + "{ a }");
        Assert.Contains("query", StartGGHttp.ReadQuery(Repo.Root, "TournamentData"));
    }

    [Fact]
    public void ClientRetries()
    {
        // Rate limiting and server errors: retried with backoff
        var (client, http, slept) = Client(R(429), R(503), R(200, """{"data":1}"""));
        Assert.Equal("""{"data":1}""", client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody).ToJsonString());
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal([0.5, 1.0], slept);

        // Retry-After wins, up to twice the longest backoff
        (client, _, slept) = Client(R(429, retryAfter: "3"), R(429, retryAfter: "60"), R(429, retryAfter: "soon"), R(200));
        client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody);
        Assert.Equal([3.0, 16.0, 2.0], slept);

        // The backoff stops growing
        (client, _, slept) = Client([.. Enumerable.Range(0, 6).Select(_ => R(500))]);
        client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody);
        Assert.Equal([0.5, 1.0, 2.0, 4.0, 8.0], slept);
    }

    [Fact]
    public void ClientDoesNotRetryWhatFailsAgain()
    {
        // What fails the same way every time: one request
        var (client, http, slept) = Client(R(400, """{"errors":["bad"]}"""));
        Assert.Equal("""{"errors":["bad"]}""", client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody).ToJsonString());
        Assert.Single(http.Requests);
        Assert.Empty(slept);

        // Out of retries: the last answer
        (client, http, _) = Client(R(502), R(502, """{"data":"last"}"""));
        Assert.Equal("""{"data":"last"}""", client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody, retries: 1).ToJsonString());
        Assert.Equal(2, http.Requests.Count);

        // GraphQL errors come back as a 200, and aren't retried
        (client, http, _) = Client(R(200, """{"errors":[{"message":"complexity"}]}"""));
        Assert.NotNull(client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody)["errors"]);
        Assert.Single(http.Requests);
    }

    [Fact]
    public void ClientConnections()
    {
        // A dropped connection is tried again
        var (client, http, slept) = Client(new HttpRequestException("reset"), R(200));
        Assert.Equal("""{"data":{"status":200}}""", client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody).ToJsonString());
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal([0.5], slept);

        // A timeout already waited long enough: {}
        (client, http, slept) = Client(R(200), R(200));
        http.Delay = _ => TimeSpan.FromSeconds(5);
        client.TimeoutSecs = 0.2;
        Assert.Empty(client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody));
        Assert.Single(http.Requests);
        Assert.Empty(slept);

        // Dropped every time: {}
        (client, http, _) = Client(new HttpRequestException("reset"), new HttpRequestException("reset"), new HttpRequestException("reset"));
        Assert.Empty(client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody, retries: 2));
        Assert.Equal(3, http.Requests.Count);

        // Not JSON, or not a JSON object: {}
        foreach (var text in new[] { "<html>", "null", "[1, 2]", "\"text\"" })
            Assert.Empty(Client(R(200, text)).Client.Request(StartGGHttp.GqlUrl, HttpMethod.Post));
        Assert.Equal("""{"data":{}}""", Client(R(200, """{"data":{}}""")).Client.Request(StartGGHttp.GqlUrl, HttpMethod.Post).ToJsonString());
    }

    [Fact]
    public void ClientErrors()
    {
        Func<JsonObject> Query(params object[] answers)
        {
            var client = Client(answers).Client;
            return () => client.Query(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody, retries: 0);
        }
        // An answer, even one start.gg refused part of
        Assert.Equal("""{"data":{"a":1}}""", Query(R(200, """{"data":{"a":1}}"""))().ToJsonString());
        Assert.Equal("""{"errors":["complexity"]}""", Query(R(200, """{"errors":["complexity"]}"""))().ToJsonString());
        Assert.Equal("""{"errors":["bad query"]}""", Query(R(400, """{"errors":["bad query"]}"""))().ToJsonString());

        // What failed, and how
        Raises(() => Query(new HttpRequestException("reset"))(), ProviderErrorKind.Transient);
        Raises(() => Query(new TaskCanceledException("slow"))(), ProviderErrorKind.Transient);
        Raises(() => Query(R(503, "<html>down</html>"))(), ProviderErrorKind.Transient);
        foreach (var text in new[] { "<html>", "null", "[]" }) Raises(() => Query(R(200, text))(), ProviderErrorKind.Transient);
        Raises(() => Query(R(401, """{"message":"Invalid authentication token"}"""))(), ProviderErrorKind.Auth);
        Raises(() => Query(R(403, "{}"))(), ProviderErrorKind.Auth);
        Raises(() => Query(R(404, "{}"))(), ProviderErrorKind.NotFound);
        var error = Raises(() => Query(R(429, """{"message":"Rate limit"}""", "7"))(), ProviderErrorKind.RateLimited);
        Assert.Equal(7.0, error.RetryAfter);
        Assert.True(error.Retryable);
        Assert.Equal("""{"message":"Rate limit"}""", error.Response!.ToJsonString());
        Assert.False(new ProviderException("no", ProviderErrorKind.Auth).Retryable);
        Assert.False(new ProviderException("no", ProviderErrorKind.NotFound).Retryable);
        Assert.True(new ProviderException("net").Retryable);

        // Request keeps answering {} (or what start.gg sent) for its callers
        var (client, _, _) = Client(new TaskCanceledException("slow"), R(502, """{"data":"x"}"""));
        Assert.Empty(client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody));
        Assert.Equal("""{"data":"x"}""", client.Request(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody, retries: 0).ToJsonString());
    }

    [Fact]
    public void RaisingOrNot()
    {
        var error = new ProviderException("net");
        Assert.False(ProviderErrors.Raising);
        Assert.Empty(ProviderErrors.Failed(error, new JsonArray()));
        using (ProviderErrors.Raise())
        {
            Assert.True(ProviderErrors.Raising);
            using (ProviderErrors.Raise()) { }
            Assert.True(ProviderErrors.Raising);
            Assert.Same(error, Assert.Throws<ProviderException>(() => ProviderErrors.Failed(error, new JsonArray())));
            // Only on the thread that asked for it
            var seen = true;
            var thread = new Thread(() => seen = ProviderErrors.Raising);
            thread.Start();
            thread.Join();
            Assert.False(seen);
        }
        Assert.False(ProviderErrors.Raising);
    }

    sealed class Clock
    {
        public double Now = 100;
        public readonly List<double> Slept = [];
        public double Get() => Now;
        public void Sleep(double seconds)
        {
            Slept.Add(Math.Round(seconds, 6));
            Now += seconds;
        }
    }

    [Fact]
    public void RateLimiting()
    {
        // 80 a minute, 4 at once: the fifth waits for a token (0.75s each)
        var clock = new Clock();
        var limiter = new RateLimiter(80, 60, 4, clock.Get, clock.Sleep, reserve: 0);
        for (var i = 0; i < 4; i++) limiter.Acquire();
        Assert.Empty(clock.Slept);
        limiter.Acquire();
        limiter.Acquire();
        Assert.Equal([0.75, 0.75], clock.Slept);
        // A quiet while fills the bucket again, and no more than that
        clock.Now += 1000;
        clock.Slept.Clear();
        for (var i = 0; i < 5; i++) limiter.Acquire();
        Assert.Equal([0.75], clock.Slept);

        // A 429 holds everyone back, whoever got it
        clock = new Clock();
        limiter = new RateLimiter(80, 60, 10, clock.Get, clock.Sleep, reserve: 0);
        limiter.Acquire();
        limiter.BackOff(5);
        limiter.Acquire();
        Assert.Equal([5.0], clock.Slept);
        limiter.Acquire();
        Assert.Equal([5.0], clock.Slept);
        // The longest back-off asked for counts
        limiter.BackOff(3);
        limiter.BackOff(1);
        limiter.Acquire();
        Assert.Equal([5.0, 3.0], clock.Slept);

        // Background requests are spaced out and leave the reserve alone
        clock = new Clock();
        limiter = new RateLimiter(80, 60, 10, clock.Get, clock.Sleep, backgroundInterval: 1.5, reserve: 4);
        using (limiter.Background())
            for (var i = 0; i < 3; i++) limiter.Acquire();
        Assert.Equal([1.5, 1.5], clock.Slept);
        limiter.Acquire();
        Assert.Equal([1.5, 1.5], clock.Slept);
        // With the bucket down to the reserve, background waits, the user doesn't
        clock = new Clock();
        limiter = new RateLimiter(80, 60, 10, clock.Get, clock.Sleep, backgroundInterval: 0, reserve: 4);
        for (var i = 0; i < 6; i++) limiter.Acquire();
        Assert.Empty(clock.Slept);
        limiter.Acquire(background: true);
        Assert.Equal([0.75], clock.Slept);
        for (var i = 0; i < 3; i++) limiter.Acquire();
        Assert.Equal([0.75], clock.Slept);
    }

    [Fact]
    public void ClientsShareTheLimiter()
    {
        // Every client of the app waits on the same limiter
        Assert.Same(new StartGGClient().Limiter, StartGGClient.SharedLimiter);
        Assert.Same(new StartGGClient().Limiter, new StartGGClient(5).Limiter);

        // A 429 backs the shared limiter off, for the others too
        var clock = new Clock();
        var limiter = new RateLimiter(clock: clock.Get, sleep: clock.Sleep);
        var first = new StartGGClient(http: new HttpClient(FakeHttp.Queue(R(429, "{}", "4"), R(200, """{"data":1}"""))), sleep: clock.Sleep, limiter: limiter);
        var other = new StartGGClient(http: new HttpClient(FakeHttp.Queue(R(200, """{"data":2}"""))), limiter: limiter);
        Assert.Equal("""{"data":1}""", first.Query(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody).ToJsonString());
        Assert.Equal([4.0], clock.Slept);
        limiter.BackOff(2);
        Assert.Equal("""{"data":2}""", other.Query(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody).ToJsonString());
        Assert.Equal([4.0, 2.0], clock.Slept);

        // Out of retries on a 429: the others still wait
        clock = new Clock();
        limiter = new RateLimiter(clock: clock.Get, sleep: clock.Sleep);
        var client = new StartGGClient(http: new HttpClient(FakeHttp.Queue(R(429, "{}", "6"))), sleep: clock.Sleep, limiter: limiter);
        Raises(() => client.Query(StartGGHttp.GqlUrl, HttpMethod.Post, QueryBody, retries: 0), ProviderErrorKind.RateLimited);
        limiter.Acquire();
        Assert.Equal([6.0], clock.Slept);
    }

    [Fact]
    public void Paging()
    {
        var asked = new List<int>();
        JsonObject Page(int n)
        {
            lock (asked) asked.Add(n);
            return new JsonObject { ["data"] = new JsonObject { ["page"] = n, ["info"] = new JsonObject { ["total"] = 4 } } };
        }
        var pages = StartGGClient.FetchAllPages(Page, "data.info.total");
        Assert.Equal([1, 2, 3, 4], pages.Select(p => (int)p["data"]!["page"]!));
        Assert.Equal([1, 2, 3, 4], asked.Order());

        asked.Clear();
        pages = StartGGClient.FetchAllPages(Page, "data.info.total", new CancellationToken(true));
        Assert.Equal([1], asked);
        Assert.Single(pages);
    }

    // =====================================================
    // THE PROVIDER: FAILED IS NOT EMPTY
    // =====================================================
    [Fact]
    public void StreamQueueFailsOrIsEmpty()
    {
        using var context = new FakeContext();
        JsonNode Queue(string sets) => P(F("""{"data":{"event":{"slug":"tournament/t/event/e","tournament":{"streamQueue":[{"stream":{"streamName":"main"},"sets":<0>}]}}}}""", sets))!;
        var provider = Provider(context, (_, _) => Queue("""[{"id":1,"fullRoundText":"Winners Final","slots":[],"event":{"slug":"x"}}]"""));
        var queue = Strict(() => provider.GetStreamQueue());
        Assert.Equal(["main"], queue.Select(p => p.Key));
        Assert.Equal(1, (int)queue["main"]!["1"]!["id"]!);

        // Nothing queued is an answer: {}
        foreach (var empty in new[] { "null", "[]" })
        {
            provider = Provider(context, (_, _) => P(F("""{"data":{"event":{"slug":"s","tournament":{"streamQueue":<0>}}}}""", empty)));
            Assert.Empty(Strict(() => provider.GetStreamQueue()));
            Assert.Empty(provider.GetStreamQueue());
        }
        // A failed request isn't, unless it's called the old way
        foreach (var failure in Failures)
        {
            provider = Provider(context, (_, _) => failure);
            Raises(() => Strict(() => provider.GetStreamQueue()), KindOf(failure));
            Assert.Empty(provider.GetStreamQueue());
        }
        // start.gg refusing the query, or not knowing the event
        provider = Provider(context, (_, _) => P("""{"data":null,"errors":[{"message":"x"}]}"""));
        Raises(() => Strict(() => provider.GetStreamQueue()), ProviderErrorKind.Transient);
        provider = Provider(context, (_, _) => P("""{"data":{"event":null}}"""));
        Raises(() => Strict(() => provider.GetStreamQueue()), ProviderErrorKind.NotFound);
    }

    static JsonNode Standing(int placement, int total, bool withSets = false) => P(F("""
        {"data":{"event":{"standings":{"pageInfo":{"total":<1>},"nodes":[{
            "setRecordWithoutByes":{"wins":<0>,"losses":1,"winPercentage":50},
            "entrant":{"name":"E<0>","initialSeedNum":<2>,
                "participants":[{"player":{"id":<0>,"gamerTag":"P<0>"}}]<3>}}]}}}}
        """, placement, total, placement + 10, withSets ? ",\"paginatedSets\":{\"nodes\":[]}" : ""))!;

    [Fact]
    public void StandingsInOrder()
    {
        using var context = new FakeContext();
        var asked = new List<int>();
        StartGGDataProvider Standings(int total) => Provider(context, (_, v) =>
        {
            var placement = (int)v["playerNumber"]!;
            lock (asked) asked.Add(placement);
            return placement > total ? P(F("""{"data":{"event":{"standings":{"pageInfo":{"total":<0>},"nodes":[]}}}}""", total)) : Standing(placement, total, true);
        });

        var progress = new List<(int, int)>();
        var teams = Standings(40).GetStandings(16, (n, t) => { lock (progress) progress.Add((n, t)); });
        Assert.Equal(Enumerable.Range(1, 16).Select(i => $"P{i}"), teams.Select(t => (string)t!["players"]![0]!["gamerTag"]!));
        Assert.Equal(Enumerable.Range(1, 16), teams.Select(t => (int)t!["wins"]!));
        Assert.Equal(Enumerable.Range(11, 16), teams.Select(t => (int)t!["players"]![0]!["seed"]!));
        Assert.Equal(Enumerable.Range(1, 16), asked.Order());
        Assert.Equal((16, 16), progress[^1]);
        Assert.Equal(16, progress.Count);

        // Nothing past the last entrant is asked for
        asked.Clear();
        Assert.Equal(5, Standings(5).GetStandings(32).Count);
        Assert.Equal([1, 2, 3, 4, 5], asked.Order());

        Assert.Empty(Standings(40).GetStandings(16, null, new CancellationToken(true)));
        Assert.Empty(Provider(context, (_, v) => Standing(1, 5), "not a start.gg link").GetStandings(8));
    }

    [Fact]
    public void StandingsFailAsAWhole()
    {
        using var context = new FakeContext();
        Func<string?, JsonObject, object?> Answer(int failing = 0, object? failure = null) =>
            (_, v) => (int)v["playerNumber"]! == failing ? failure : Standing((int)v["playerNumber"]!, 8);
        Assert.Equal(Enumerable.Range(1, 8).Select(i => $"P{i}"),
            Strict(() => Provider(context, Answer()).GetStandings(8)).Select(t => (string)t!["players"]![0]!["gamerTag"]!));
        // A placement that fails: no standings, not the others moved up a place
        foreach (var failing in new[] { 1, 3, 8 })
            foreach (var failure in Failures)
            {
                var provider = Provider(context, Answer(failing, failure));
                Raises(() => Strict(() => provider.GetStandings(8)), KindOf(failure));
                Assert.Empty(provider.GetStandings(8));
            }
        // An event without standings yet: empty, not failed
        var none = Provider(context, (_, _) => P("""{"data":{"event":{"standings":{"pageInfo":{"total":0},"nodes":[]}}}}"""));
        Assert.Empty(Strict(() => none.GetStandings(8)));
    }

    static JsonNode SetsPage(int page, int perPage, IReadOnlyList<int> ids, int? total = null) => new JsonObject
    {
        ["data"] = new JsonObject
        {
            ["event"] = new JsonObject
            {
                ["sets"] = new JsonObject
                {
                    ["pageInfo"] = new JsonObject { ["total"] = total ?? ids.Count, ["totalPages"] = Math.Max(1, (ids.Count + perPage - 1) / perPage) },
                    ["nodes"] = J(ids.Skip((page - 1) * perPage).Take(perPage).Select(id => P(F("""{"id":<0>,"slots":[]}""", id)))),
                },
            },
        },
    };

    static JsonArray J(IEnumerable<JsonNode?> items) => [.. items];

    [Fact]
    public void SetListFailsAsAWhole()
    {
        using var context = new FakeContext();
        var ids = Enumerable.Range(1, 100).ToList();
        var provider = Provider(context, (_, v) => SetsPage((int)v["page"]!, 32, ids));
        var progress = new List<(int, int)>();
        var sets = Strict(() => provider.GetMatches(progress: (n, t) => { lock (progress) progress.Add((n, t)); }));
        Assert.Equal(ids, sets.Select(s => (int)s!["id"]!));
        Assert.Equal([(1, 4), (2, 4), (3, 4), (4, 4)], progress.Order());

        // A page that fails: no list, not one missing 32 sets
        foreach (var failing in new[] { 1, 2, 4 })
            foreach (var failure in Failures)
            {
                provider = Provider(context, (_, v) => (int)v["page"]! == failing ? failure : SetsPage((int)v["page"]!, 32, ids));
                Raises(() => Strict(() => provider.GetMatches()), KindOf(failure));
                Assert.Empty(provider.GetMatches());
            }
        // A page without its list (start.gg refused it) fails it too
        provider = Provider(context, (_, v) => (int)v["page"]! == 3 ? P("""{"data":{"event":{"sets":null}},"errors":[{"message":"complexity"}]}""") : SetsPage((int)v["page"]!, 32, ids));
        Raises(() => Strict(() => provider.GetMatches()), ProviderErrorKind.Transient);
        // No sets at all is an answer
        Assert.Empty(Strict(() => Provider(context, (_, _) => SetsPage(1, 32, [])).GetMatches()));

        // Sets that moved between pages while they were fetched: start.gg's count says some are
        // missing, so the pages are fetched again
        var rounds = 0;
        provider = Provider(context, (_, v) =>
        {
            var page = (int)v["page"]!;
            if (page == 1) Interlocked.Increment(ref rounds);
            // The first time, set 33 has slipped from page 2 to page 1's end
            return Volatile.Read(ref rounds) == 1 && page == 2 ? SetsPage(1, 32, Enumerable.Range(34, 32).ToList(), 100) : SetsPage(page, 32, ids);
        });
        sets = Strict(() => provider.GetMatches());
        Assert.Equal(ids, sets.Select(s => (int)s!["id"]!).Order());
        Assert.Equal(2, rounds);
    }

    static JsonNode EntrantsPage(int page, int perPage, int count) => new JsonObject
    {
        ["data"] = new JsonObject
        {
            ["event"] = new JsonObject
            {
                ["entrants"] = new JsonObject
                {
                    ["pageInfo"] = new JsonObject { ["total"] = count, ["totalPages"] = Math.Max(1, (count + perPage - 1) / perPage) },
                    ["nodes"] = J(Enumerable.Range(1, count).Skip((page - 1) * perPage).Take(perPage)
                        .Select(id => P(F("""{"id":<0>,"initialSeedNum":<0>,"participants":[{"player":{"id":<0>,"gamerTag":"P<0>"}}]}""", id)))),
                },
            },
        },
    };

    [Fact]
    public void EntrantsFailAsAWhole()
    {
        using var context = new FakeContext();
        var provider = Provider(context, (_, v) => EntrantsPage((int)v["page"]!, 64, 150));
        var players = Strict(() => provider.FetchEntrants());
        Assert.Equal(Enumerable.Range(1, 150).Select(i => $"P{i}"), players.Select(p => (string)p!["gamerTag"]!));
        Assert.Equal(150, (int)provider.PlayerSeeds["150"]!);
        foreach (var failure in Failures)
        {
            provider = Provider(context, (_, v) => (int)v["page"]! == 2 ? failure : EntrantsPage((int)v["page"]!, 64, 150));
            Raises(() => Strict(() => provider.FetchEntrants()), KindOf(failure));
            Assert.Empty(provider.FetchEntrants());
            // No seeds from a list that wasn't complete
            Assert.Empty(provider.PlayerSeeds);
        }
    }

    [Fact]
    public void OtherMethodsTellFailedFromEmpty()
    {
        using var context = new FakeContext();
        var failing = Provider(context, (_, _) => new Fail(ProviderErrorKind.Transient));
        var methods = new (string Name, Func<object?> Call)[]
        {
            ("GetTournamentData", () => failing.GetTournamentData()),
            ("GetTournamentPhases", () => failing.GetTournamentPhases()),
            ("GetTournamentPhaseGroup", () => failing.GetTournamentPhaseGroup(1)),
            ("GetTournamentPhaseGroupSets", () => failing.GetTournamentPhaseGroupSets(1)),
            ("GetStations", () => failing.GetStations()),
            ("GetStreamMatchId", () => failing.GetStreamMatchId("main")),
            ("GetStationMatchsId", () => failing.GetStationMatchsId(1)),
            ("GetFutureMatch", () => failing.GetFutureMatch(1)),
            ("GetCompletedSets", () => failing.GetCompletedSets()),
            ("GetSetDurations", () => failing.GetSetDurations()),
            ("GetStreamsAndStations", () => failing.GetStreamsAndStations()),
        };
        foreach (var (name, call) in methods)
        {
            Raises(() => Strict(call), ProviderErrorKind.Transient);
            var empty = call();
            Assert.True(empty is null or JsonObject { Count: 0 } or JsonArray { Count: 0 }
                || name == "GetStreamsAndStations" && Json.SameValue((JsonNode)empty, P("""{"streams":[],"stations":[]}""")), name);
        }
        // Each set of a queue is fetched on its own: one that fails is null
        Assert.Equal("""{"1":null,"2":null}""", Strict(() => failing.GetFutureMatchesList([new() { ["id"] = 1 }, new() { ["id"] = 2 }])).ToJsonString());
        // Lookups on the side don't fail what they're a detail of
        Assert.Null(failing.GetUserProfile(5));
        Assert.Null(failing.FetchMains(new StartGGMainsKey("user/x", 1)));
        Assert.Null(failing.GetIconURL());

        // The event doesn't exist
        var missing = Provider(context, (_, _) => P("""{"data":{"event":null}}"""));
        Raises(() => Strict(() => missing.GetTournamentData()), ProviderErrorKind.NotFound);
        Raises(() => Strict(() => missing.GetTournamentPhases()), ProviderErrorKind.NotFound);

        // An admin link that can't be resolved
        const string admin = "https://www.start.gg/admin/tournament/t/brackets/123";
        var provider = Provider(context, (_, v) => (string?)v["id"] == "123" ? P("""{"data":{"event":{"slug":"tournament/t/event/e"}}}""") : null, admin);
        Assert.Equal(Event, provider.Connect());
        Assert.Equal(Event, provider.Url);
        Raises(() => Provider(context, (_, _) => P("""{"data":{"event":null}}"""), admin).Connect(), ProviderErrorKind.NotFound);
        Raises(() => Provider(context, (_, _) => new Fail(ProviderErrorKind.Transient), admin).Connect(), ProviderErrorKind.Transient);
        // An event link needs no request
        var asked = 0;
        provider = Provider(context, (_, _) => { asked++; return new Fail(ProviderErrorKind.Transient); });
        Assert.Equal(Event, provider.Connect());
        Assert.Equal(0, asked);
    }

    [Fact]
    public void GetMatchTellsFailedFromEmpty()
    {
        using var context = new FakeContext();
        var provider = Provider(context, (op, _) => op is null ? new JsonObject() : P("""{"data":{"set":{"id":7,"slots":[],"fullRoundText":"Winners Final"}}}"""));
        Assert.Equal(7, (int)Strict(() => provider.GetMatch(7))!["id"]!);
        // The set couldn't be asked for; the old way, a set with nothing in it
        provider = Provider(context, (op, _) => op is null ? new JsonObject() : new Fail(ProviderErrorKind.Transient));
        Raises(() => Strict(() => provider.GetMatch(7)), ProviderErrorKind.Transient);
        Assert.Null(provider.GetMatch(7)?["id"]);
    }

    [Fact]
    public void GetMatchDoesNotWaitForASlowApi()
    {
        // start.gg's GetMatch asks both its APIs at once; one too slow is left out
        using var context = new FakeContext();
        var http = FakeHttp.ByOperation((op, _) => op is null ? P("""{"entities":{"sets":{"entrant1Score":2}}}""") : P("""{"data":{"set":{"id":"123","slots":[]}}}"""));
        http.Delay = request => request.Method == HttpMethod.Get ? TimeSpan.FromSeconds(2) : TimeSpan.Zero;
        var provider = new StartGGDataProvider(Event, context, NewClient(http)) { RequestTimeoutSecs = 0.3 };
        var watch = Stopwatch.StartNew();
        var result = provider.GetMatch("123")!;
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.5), $"waited {watch.Elapsed} for the slow API");
        Assert.Equal("123", (string?)result["id"]);
        Assert.False(result.ContainsKey("bestOf") && result.ContainsKey("roundDivision"));
        // The old API's request, as Python's requests sent it
        var get = http.Requests.Single(r => r.Request.Method == HttpMethod.Get).Request.RequestUri!;
        Assert.Equal("?extensions=cacheControl&cacheControl=version&cacheControl=noCache&Cache-Control=no-cache&Pragma=no-cache", get.Query);
        Assert.Contains("/api/-/gg_api./set/123;bustCache=true;expand=", get.ToString());
    }

    // =====================================================
    // THE PROVIDER: ANSWERS MISSING PARTS
    // =====================================================
    static StartGGDataProvider ByName(FakeContext context, Dictionary<string, string> answers) =>
        Provider(context, (op, _) => answers.TryGetValue(op ?? "", out var a) ? P(a) : new JsonObject(), "https://www.start.gg/tournament/test/event/singles");

    [Fact]
    public void HistoryWithNulls()
    {
        using var context = new FakeContext();
        var provider = ByName(context, new()
        {
            ["TournamentHistoryDataQuery"] = """
                {"data":{"player":{"recentStandings":[null,
                    {"placement":1,"entrant":{"initialSeedNum":1,"event":null}},
                    {"placement":2,"entrant":null},
                    {"placement":3,"entrant":{"initialSeedNum":5,"event":{"name":"Singles","numEntrants":64,"startAt":1700000000,
                        "phases":[null,{"bracketType":"DOUBLE_ELIMINATION"}],"tournament":{"name":"Weekly","images":null}}}},
                    {"placement":9,"entrant":{"event":{"name":"Side","tournament":null}}}]}}}
                """,
        });
        var history = provider.GetPlayerHistoryStandings(1, 1, 1386)["history_sets"]!.AsArray();
        Assert.Equal([3, 9], history.Select(h => (int)h!["placement"]!));
        Assert.Equal("Weekly", (string?)history[0]!["tournament_name"]);
        Assert.Null(history[0]!["tournament_picture"]);
        Assert.Null(history[1]!["tournament_name"]);
        Assert.Equal("Side", (string?)history[1]!["event_name"]);

        provider = ByName(context, new() { ["TournamentHistoryDataQuery"] = """{"data":{"player":{"recentStandings":null}}}""" });
        Assert.Equal("""{"playerNumber":1,"history_sets":[]}""", provider.GetPlayerHistoryStandings(1, 1, 1386).ToJsonString());
    }

    [Fact]
    public void SetsWithNulls()
    {
        using var context = new FakeContext();
        var provider = ByName(context, []);
        var s = provider.ParseMatchDataNewApi(P("""
            {"id":1,"phaseGroup":{"phase":{"name":null,"groupCount":null}},"stream":{"streamName":null,"streamSource":"TWITCH"},
             "station":null,"slots":[null,{"entrant":{"id":7,"name":"Pell","participants":[null,{"player":null,"user":null}],
             "standing":{"setRecordWithoutByes":null}}}]}
            """));
        Assert.Equal((1, "", "Pell"), ((int)s["id"]!, (string?)s["p1_name"], (string?)s["p2_name"]));
        Assert.Equal(("", "", ""), ((string?)s["station"], (string?)s["stream"], (string?)s["stream_name"]));
        Assert.Empty(s["entrants"]![0]!.AsArray());
        Assert.Single(s["entrants"]![1]!.AsArray());
        Assert.Equal("[null,0]", s["entrants"]![1]![0]!["id"]!.ToJsonString());

        // Pools without a phase name
        s = provider.ParseMatchDataNewApi(P("""{"id":2,"phaseGroup":{"displayIdentifier":"A1","phase":{"groupCount":4}}}"""));
        Assert.True((bool)s["isPools"]!);
        Assert.EndsWith("A1", (string)s["tournament_phase"]!);

        // A set start.gg didn't send isn't a set
        Assert.Null(ByName(context, new() { ["SetQuery"] = """{"data":{"set":null}}""" }).GetMatch(1)?["id"]);
    }

    [Fact]
    public void Streams()
    {
        Assert.Equal(("", ""), StartGGDataProvider.ParseStream(null));
        Assert.Equal(("", ""), StartGGDataProvider.ParseStream(new JsonObject()));
        Assert.Equal(("https://twitch.tv/mainstage", "mainstage"), StartGGDataProvider.ParseStream(P("""{"streamName":"mainstage","streamSource":"TWITCH"}""")));
        // YouTube: the channel's name, with its id in streamId
        const string channel = "UCiHOK00jVASaoM7WPgi-hyg";
        Assert.Equal(("https://youtube.com/channel/" + channel, "Smash Club"),
            StartGGDataProvider.ParseStream(P(F("""{"streamName":"Smash Club","streamSource":"YOUTUBE","streamId":"<0>"}""", channel))));
        // Or the id as its name, with a name in shortName, if any
        Assert.Equal(("https://youtube.com/channel/" + channel, "GQ Youtube"),
            StartGGDataProvider.ParseStream(P(F("""{"streamName":"<0>","streamSource":"YOUTUBE","streamId":"71418924","shortName":"GQ Youtube"}""", channel))));
        Assert.Equal(channel, StartGGDataProvider.ParseStream(P(F("""{"streamName":"<0>","streamSource":"YOUTUBE","streamId":"71418924","shortName":null}""", channel))).Name);
        Assert.Equal(("https://youtube.com/Club", "Club"), StartGGDataProvider.ParseStream(P("""{"streamName":"Club","streamSource":"YOUTUBE"}""")));
        Assert.Equal("https://x.tv/a", StartGGDataProvider.ParseStream(P("""{"streamName":"https://x.tv/a","streamSource":"OTHER"}""")).Url);

        using var context = new FakeContext();
        var s = ByName(context, []).ParseMatchDataNewApi(P(F("""{"id":4,"stream":{"streamName":"<0>","streamSource":"YOUTUBE","streamId":"71418924","shortName":"GQ Youtube"},"slots":[]}""", channel)));
        Assert.Equal("GQ Youtube", (string?)s["stream_name"]);
        Assert.EndsWith(channel, (string)s["stream"]!);
    }

    [Fact]
    public void FutureSetWithNulls()
    {
        using var context = new FakeContext();
        var s = ByName(context, []).ProcessFutureSet(P("""
            {"id":3,"fullRoundText":null,"totalGames":null,"phaseGroup":{"phase":{"name":null,"groupCount":2},"displayIdentifier":"B"},
             "slots":[null,{"entrant":{"name":"Rook","participants":[null,{"player":{"gamerTag":null},
                "user":{"location":{"country":"Japan","state":"XX"}}}]}}]}
            """)!.AsObject(), "tournament/test/event/singles");
        Assert.Equal((0, ""), ((int)s["best_of"]!, (string?)s["match"]));
        Assert.EndsWith("B", (string)s["phase"]!);
        Assert.Equal(["2"], s["team"]!.AsObject().Select(p => p.Key));
        var player = s["team"]!["2"]!["player"]!["1"]!;
        Assert.Equal("", (string?)player["name"]);
        // A state the country doesn't have
        Assert.Empty(player["state"]!.AsObject());
        Assert.Equal("JP", (string?)player["country"]!["code"]);
    }

    [Fact]
    public void ListsWithNulls()
    {
        using var context = new FakeContext();
        const string nodes = """
            [null,
             {"winnerId":1,"slots":[{"entrant":{"id":1,"participants":[]}},null],"games":[null,{"selections":[null]}]},
             {"winnerId":2,"slots":[{"entrant":{"id":1,"participants":[{"id":10,"player":{"id":10,"gamerTag":"Ash","prefix":null},"user":null}]}},
                {"entrant":{"id":2,"participants":null}}],"games":null}]
            """;
        var provider = ByName(context, new()
        {
            ["PlayerLastSetsQuery"] = F("""{"data":{"event":{"sets":{"nodes":<0>}}}}""", nodes),
            ["CompletedSetsQuery"] = F("""{"data":{"event":{"sets":{"nodes":<0>}}}}""", nodes),
        });
        Assert.Equal(2, provider.GetLastSets(10, 1)["last_sets"]!.AsArray().Count);
        Assert.Equal(2, provider.GetCompletedSets().Count);

        // Stream queues with a null stream or set
        const string queue = """
            {"data":{"event":{"slug":"tournament/test/event/singles","id":1,"tournament":{"streamQueue":[null,
                {"stream":null,"sets":[null,{"id":5,"slots":null}]},{"stream":{"streamName":"main"},"sets":null}]}}}}
            """;
        provider = ByName(context, new() { ["StreamQueueQuery"] = queue, ["StreamSetsQuery"] = queue });
        var queues = provider.GetStreamQueue();
        Assert.Equal(["", "main"], queues.Select(p => p.Key));
        Assert.Equal(["1"], queues[""]!.AsObject().Select(p => p.Key));
        Assert.Null(provider.GetStreamMatchId("main"));
        Assert.Null(provider.GetStreamMatchId(null));

        // Stations
        provider = ByName(context, new() { ["StationSetsQuery"] = """{"data":{"event":{"sets":{"nodes":[null,{"id":8,"station":{"id":4}}]}}}}""" });
        Assert.Equal("""{"id":8,"station":{"id":4}}""", provider.GetStationMatchId(4)!.ToJsonString());
        Assert.Null(ByName(context, []).GetStationMatchId(4));

        // Entrants
        provider = ByName(context, new()
        {
            ["EventEntrantsListQuery"] = """
                {"data":{"event":{"entrants":{"pageInfo":{"totalPages":null},"nodes":[null,
                    {"initialSeedNum":1,"participants":[null,{"id":10,"player":{"id":10,"gamerTag":"Ash","prefix":null},"user":null}]}]}}}}
                """,
        });
        Assert.Equal(["Ash"], provider.FetchEntrants().Select(p => (string)p!["gamerTag"]!));
    }

    [Fact]
    public void ConvertWithNulls()
    {
        static JsonNode Set(string? name, int? groups, string? group) => new JsonObject
        {
            ["winnerProgressionSeed"] = new JsonObject
            {
                ["phaseGroup"] = new JsonObject { ["displayIdentifier"] = group, ["phase"] = new JsonObject { ["name"] = name, ["groupCount"] = groups } },
            },
        };
        Assert.Equal("R2 Pools - B2", StartGGConvert.ProgressionName(Set("R2 Pools", 16, "B2")));
        Assert.Equal("Top 64", StartGGConvert.ProgressionName(Set("Top 64", 1, "1")));
        Assert.Equal("Top 64", StartGGConvert.ProgressionName(Set("Top 64", null, null)));
        Assert.Equal("", StartGGConvert.ProgressionName(P("""{"winnerProgressionSeed":null}""")));
        Assert.Equal("", StartGGConvert.ProgressionName(new JsonObject()));

        using var context = new FakeContext();
        JsonObject Entrant(string json) => StartGGConvert.ProcessEntrantData(P(json), null, context.Games, context.Countries);
        Assert.Equal("[null,0]", Entrant("null")["id"]!.ToJsonString());
        var data = Entrant("""{"player":null,"user":{"id":3,"images":null,"location":null}}""");
        Assert.Equal("[null,3]", data["id"]!.ToJsonString());
        Assert.False(data.ContainsKey("avatar"));
        Assert.Equal("[4,0]", Entrant("""{"player":{"id":4,"sets":{"nodes":[null,{"games":[{"selections":[null]}]}]}}}""")["id"]!.ToJsonString());

        // The older API: a character the game's assets don't have
        var result = StartGGConvert.ParseMatchDataOldApi(P("""
            {"entities":{"sets":{"entrant1Id":1,"entrant2Id":2,"isGF":true,"fullRoundText":null},
             "setTask":[null,{"action":"report","metadata":null},{"action":"setup_character","metadata":{"charSelections":{"1":[999999]}}}]}}
            """), context.Games);
        Assert.Equal("[[],[]]", result["entrants"]!.ToJsonString());
        Assert.True((bool)result["team2losers"]!);
        Assert.Equal("[[],[]]", StartGGConvert.ParseMatchDataOldApi(P("""{"entities":null}"""), context.Games)["entrants"]!.ToJsonString());

        // Round names in the terms in use
        Assert.Equal("Winners Round 3", StartGGConvert.TranslateRoundName("Winners Round 3", context.Locale));
        Assert.Equal("Grand Final Reset", StartGGConvert.TranslateRoundName("Grand Final Reset", context.Locale));
        Assert.Equal("", StartGGConvert.TranslateRoundName(null, context.Locale));
        Assert.Equal("Something", StartGGConvert.TranslateRoundName("Something", context.Locale));
        Assert.Equal("tournament/genesis-x2", StartGGConvert.LeagueSlug("https://www.start.gg/league/genesis-x2/schedule?x=1"));
    }

    static JsonNode H2HSet(int id, int startAt, long game = FakeGames.UltimateId, string[]? players = null, int[]? scores = null)
    {
        players ??= ["1", "2"];
        scores ??= [2, 1];
        return new JsonObject
        {
            ["id"] = id,
            ["slots"] = J(players.Select(p => P(F("""{"entrant":{"id":"e<0>","participants":[{"player":{"id":"<0>"}}]}}""", p)))),
            ["games"] = null,
            ["entrant1Score"] = scores[0],
            ["entrant2Score"] = scores[1],
            ["winnerId"] = $"e{players[0]}",
            ["fullRoundText"] = "Winners Final",
            ["phaseGroup"] = null,
            ["event"] = new JsonObject
            {
                ["id"] = startAt, ["name"] = "Singles", ["isOnline"] = false, ["startAt"] = startAt,
                ["videogame"] = new JsonObject { ["id"] = game }, ["tournament"] = new JsonObject { ["name"] = "Weekly" },
            },
        };
    }

    [Fact]
    public void HeadToHead()
    {
        using var context = new FakeContext();
        // Most recent first, the way start.gg sends them
        var sets = Enumerable.Range(0, 30).Select(i => (JsonNode?)H2HSet(i, 1000 - i)).ToList();
        sets[3] = H2HSet(3, 997, game: 1); // Another game
        sets[4] = H2HSet(4, 996, players: ["1", "3"]); // Not between the two
        sets[5] = H2HSet(5, 995, scores: [-1, 0]); // A DQ
        sets[6] = null;
        var asked = new List<(int, int)>();
        var provider = Provider(context, (op, v) =>
        {
            Assert.Equal("HeadToHeadQuery", op);
            Assert.Equal(("1", "2"), ((string?)v["pid1"], (string?)v["pid2"]));
            var (page, perPage) = ((int)v["page"]!, (int)v["perPage"]!);
            lock (asked) asked.Add((page, perPage));
            // Pages of 20 go over the complexity cap
            if (perPage > 10) return P("""{"errors":[{"message":"Your query complexity is too high."}]}""");
            var nodes = J(sets.Skip((page - 1) * perPage).Take(perPage).Select(s => s?.DeepClone()));
            return new JsonObject
            {
                ["data"] = new JsonObject
                {
                    ["player"] = new JsonObject
                    {
                        ["sets"] = new JsonObject { ["pageInfo"] = new JsonObject { ["totalPages"] = (sets.Count + perPage - 1) / perPage }, ["nodes"] = nodes },
                    },
                },
            };
        });
        JsonNode Ids(string p) => new JsonArray(p, "u" + p);
        var result = provider.GetRecentSets(Ids("1"), Ids("2"), FakeGames.UltimateId, 7)!;
        Assert.Equal(7, (int)result["request_time"]!);
        Assert.Equal(Enumerable.Range(0, 30).Where(i => i is not (3 or 4 or 5 or 6)), result["sets"]!.AsArray().Select(s => (int)s!["id"]!));
        // Refused pages of 20 are asked for again as pages of 10
        Assert.Equal([(1, 10), (1, 20), (2, 10), (2, 20), (3, 10), (4, 10)], asked.Order());
        var first = result["sets"]![0]!;
        Assert.Equal((0, "[2,1]", "Weekly"), ((int)first["winner"]!, first["score"]!.ToJsonString(), (string?)first["tournament"]));

        // No more than the most recent 100 sets
        sets = [.. Enumerable.Range(0, 150).Select(i => (JsonNode?)H2HSet(i, 1000 - i))];
        result = provider.GetRecentSets(Ids("1"), Ids("2"), FakeGames.UltimateId, 0)!;
        Assert.Equal(Enumerable.Range(0, 100), result["sets"]!.AsArray().Select(s => (int)s!["id"]!));

        // A failed request: no sets
        Assert.Empty(Provider(context, (_, _) => new JsonObject()).GetRecentSets(Ids("1"), Ids("2"), FakeGames.UltimateId, 0)!["sets"]!.AsArray());
    }

    // =====================================================
    // THE PROVIDER: A RECORDED EVENT
    // =====================================================
    /// <summary>startgg_harness.py's RunScenario: every provider method the app calls, in one fixed
    /// order, with arguments from earlier results.</summary>
    static JsonObject RunScenario(StartGGDataProvider provider)
    {
        var o = new JsonObject
        {
            ["tournament_data"] = provider.GetTournamentData(),
            ["icon_url"] = provider.GetIconURL(),
            ["streams_and_stations"] = provider.GetStreamsAndStations(),
        };
        var phases = provider.GetTournamentPhases();
        o["phases"] = phases;
        foreach (var groupId in phases.SelectMany(p => p!["groups"]!.AsArray()).Select(g => g!["id"]!).Take(1))
        {
            o["phase_group"] = provider.GetTournamentPhaseGroup(groupId);
            o["phase_group_sets"] = provider.GetTournamentPhaseGroupSets(groupId);
        }
        o["matches_open"] = provider.GetMatches(getFinished: false);
        var matches = provider.GetMatches(getFinished: true);
        o["matches_all"] = matches;
        var setIds = matches.Where(m => J_Truthy(m!["id"])).Select(m => Json.PyText(m!["id"])).Order(StringComparer.Ordinal).ToList();
        o["match"] = new JsonObject(setIds.Select(id => KeyValuePair.Create(id, (JsonNode?)provider.GetMatch(id))));
        o["future_match"] = new JsonObject(setIds.Take(3).Select(id => KeyValuePair.Create(id, (JsonNode?)provider.GetFutureMatch(id))));
        o["future_matches_list"] = provider.GetFutureMatchesList([.. setIds.Take(3).Select(id => new JsonObject { ["id"] = id })]);
        var stations = provider.GetStations();
        o["stations"] = stations;
        o["stream_queue"] = provider.GetStreamQueue();
        var streamMatch = new JsonObject();
        var stationMatches = new JsonObject();
        foreach (var s in stations.OfType<JsonObject>())
            if ((string?)s["type"] == "stream") streamMatch[Json.PyText(s["identifier"])] = provider.GetStreamMatchId(s);
            else stationMatches[Json.PyText(s["id"])] = provider.GetStationMatchsId(s["id"]);
        (o["stream_match"], o["station_matches"]) = (streamMatch, stationMatches);
        o["completed_sets"] = provider.GetCompletedSets();
        o["set_durations"] = provider.GetSetDurations();
        var standings = provider.GetStandings(8);
        o["standings"] = standings;

        // The top two players: their sets, past events and their head to head
        var players = standings.Select(t => t!["players"]?[0]).Where(p => p?["id"] is not null).Take(2).ToList();
        for (var n = 1; n <= players.Count; n++)
        {
            o[$"last_sets_{n}"] = provider.GetLastSets(players[n - 1]!["id"]![0], n.ToString());
            o[$"history_sets_{n}"] = provider.GetPlayerHistoryStandings(players[n - 1]!["id"]![0], n.ToString(), FakeGames.UltimateId);
        }
        if (players.Count == 2) o["recent_sets"] = provider.GetRecentSets(players[0]!["id"]!, players[1]!["id"]!, FakeGames.UltimateId, 0);

        // Entrants, for the player database, and the mains of the top two seeds
        var entrants = provider.FetchEntrants();
        o["entrants_added"] = J(entrants.OrderBy(Canonical, StringComparer.Ordinal).Select(e => e!.DeepClone()));
        o["user_mains"] = new JsonObject(entrants.Where(p => J_Truthy(p!["startgg_user_slug"])).OrderBy(p => Json.Number(p!["seed"]) ?? 0).Take(2)
            .Select(p => (string)p!["startgg_user_slug"]!).Select(slug => KeyValuePair.Create(slug, (JsonNode?)provider.GetUserMains(slug, FakeGames.UltimateId))));
        return o;
    }

    static bool J_Truthy(JsonNode? n) => n is not null && n.ToJsonString() is not ("null" or "false" or "0" or "\"\"" or "{}" or "[]");

    /// <summary>JSON with its keys sorted, to compare and sort by.</summary>
    static string Canonical(JsonNode? node) => node switch
    {
        JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Key) + ":" + Canonical(p.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canonical)) + "]",
        _ => Json.Number(node) is { } d ? d.ToString("R", CultureInfo.InvariantCulture) : node?.ToJsonString() ?? "null",
    };

    /// <summary>Every value at the end of a path (test_startgg_provider.py's Flatten): empty
    /// objects and lists have none.</summary>
    static IEnumerable<(string Path, JsonNode? Value)> Flatten(JsonNode? value, string path = "")
    {
        if (value is JsonObject o)
            return o.SelectMany(p => Flatten(p.Value, path == "" ? p.Key : $"{path}.{p.Key}"));
        if (value is JsonArray a)
            return a.SelectMany((v, i) => Flatten(v, $"{path}[{i}]"));
        return [(path, value)];
    }

    /// <summary>Python's ==: 1, 1.0 and True are equal.</summary>
    static bool PyEqual(JsonNode? a, JsonNode? b)
    {
        static double? N(JsonNode? n) => n?.GetValueKind() switch
        {
            JsonValueKind.True => 1, JsonValueKind.False => 0, JsonValueKind.Number => Json.Number(n), _ => null,
        };
        return N(a) is { } x && N(b) is { } y ? x == y : Json.SameValue(a, b);
    }

    /// <summary>What a recorded request is answered by: its operation, query, variables and URL.</summary>
    static string RequestKey(string url, string? operation, string? query, JsonNode? variables) =>
        $"{url} {operation} {Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(query ?? "")))[..12]} {Canonical(variables)}";

    /// <summary>test/fixtures/startgg: start.gg's answers for a test event (recorded and
    /// anonymized), as an HTTP handler; requests it has no answer for go in Misses.</summary>
    internal static (FakeHttp Http, string Event, List<string> Misses, Dictionary<string, JsonNode?> Responses) Recorded()
    {
        var fixtures = Path.Combine(Repo.Root, "test", "fixtures", "startgg");
        using var gzip = new GZipStream(File.OpenRead(Path.Combine(fixtures, "test_event.json.gz")), CompressionMode.Decompress);
        var recording = JsonNode.Parse(gzip)!;
        var responses = new Dictionary<string, JsonNode?>();
        foreach (var r in recording["requests"]!.AsArray())
        {
            var key = JsonNode.Parse((string)r!["key"]!)!;
            responses[$"{key["url"]} {key["operation"]} {key["query"]} {Canonical(key["variables"])}"] = r["response"];
        }
        var misses = new List<string>();
        var http = new FakeHttp((request, body) =>
        {
            var json = Json.ParseObject(body);
            var url = Uri.UnescapeDataString(request.RequestUri!.GetLeftPart(UriPartial.Path));
            var key = RequestKey(url, (string?)json["operationName"], (string?)json["query"], json["variables"]);
            lock (misses)
                if (!responses.TryGetValue(key, out var response)) misses.Add(key);
                else return FakeHttp.Response(200, Json.Serialize(response));
            return FakeHttp.Response(200, "{}");
        });
        return (http, (string)recording["event"]!, misses, responses);
    }

    [Fact]
    public void RecordedEvent()
    {
        // The recorded event, and what Python's provider made of it
        var fixtures = Path.Combine(Repo.Root, "test", "fixtures", "startgg");
        var (http, eventUrl, misses, responses) = Recorded();
        using var context = new FakeContext(FakeGames.StagesIn(responses.Values), loadCountries: false);
        var provider = new StartGGDataProvider(eventUrl, context, NewClient(http));
        var o = RunScenario(provider);

        Assert.Empty(misses);
        // Providers only fetch: the manager saves players
        Assert.Empty(context.SavedPlayers);

        // Behavior
        var sets = o["match"]!.AsObject().Select(p => p.Value!).ToList();
        Assert.Equal(49, o["matches_all"]!.AsArray().Count);
        Assert.Equal(25, (int)o["tournament_data"]!["numEntrants"]!);
        Assert.Equal(25, o["entrants_added"]!.AsArray().Count);
        var rounds = sets.Select(m => (string?)m["round_name"]).ToHashSet();
        Assert.Contains("Grand Final", rounds);
        Assert.Contains("Grand Final Reset", rounds);
        Assert.Equal(17, sets.Count(m => m["games"]!.AsArray().Any(g => g!["stage"] is not null)));
        Assert.All(sets.SelectMany(m => m["games"]!.AsArray()).SelectMany(g => g!["characters"]!.AsArray()), c => Assert.NotEmpty(c!.AsArray()));
        Assert.Contains(o["set_durations"]!.AsArray(), d => (bool)d!["dq"]!);
        Assert.All(o["stations"]!.AsArray(), s => Assert.Equal("station", (string?)s!["type"]));
        Assert.Equal(3, o["streams_and_stations"]!["streams"]!.AsArray().Count);
        var futures = o["future_matches_list"]!.AsObject();
        Assert.True(Json.SameValue(J(futures.Select(p => p.Value?.DeepClone())),
            J(o["future_match"]!.AsObject().OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value?.DeepClone()))));
        Assert.Equal(8, o["standings"]!.AsArray().Select(t => (string?)t!["players"]![0]!["gamerTag"]).Distinct().Count());

        // The contract: every result has the shape ResultTypes says
        var contract = new Dictionary<string, string>
        {
            ["tournament_data"] = "TournamentData", ["icon_url"] = "str", ["streams_and_stations"] = "StreamsAndStations",
            ["phases"] = "[Phase]", ["phase_group"] = "PhaseGroup", ["phase_group_sets"] = "PhaseGroupSets",
            ["matches_open"] = "[SetListItem]", ["matches_all"] = "[SetListItem]", ["match"] = "{Set}", ["future_match"] = "{FutureSet}",
            ["future_matches_list"] = "{FutureSet?}", ["stations"] = "[Station]", ["stream_queue"] = "{{FutureSet}}",
            ["stream_match"] = "{FutureSet?}", ["station_matches"] = "{[dict]}", ["completed_sets"] = "[CompletedSet]",
            ["set_durations"] = "[SetDuration]", ["standings"] = "[Standing]", ["last_sets_1"] = "LastSets", ["last_sets_2"] = "LastSets",
            ["history_sets_1"] = "HistorySets", ["history_sets_2"] = "HistorySets", ["recent_sets"] = "RecentSets",
            ["entrants_added"] = "[Entrant]", ["user_mains"] = "{{list}}",
        };
        Assert.Equal(contract.Keys.Order(), o.Select(p => p.Key).Order());
        Assert.Empty(contract.SelectMany(c => ResultTypes.Check(o[c.Key], c.Value, c.Key)));
        // Results the event has some of: an empty list would pass whatever the items' shape
        foreach (var path in new[] { "phases", "phase_group.sets", "phase_group.entrants", "matches_all", "match", "future_match", "future_matches_list",
            "stations", "streams_and_stations.streams", "completed_sets", "set_durations", "standings", "last_sets_1.last_sets",
            "history_sets_1.history_sets", "recent_sets.sets", "entrants_added", "user_mains" })
            Assert.True(J_Truthy(JsonPath.Get(o, path)), $"{path}: empty");

        // The same results as Python's
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(fixtures, "expected.json")))!.AsObject();
        expected["entrants_added"] = J(expected["entrants_added"]!.AsArray().OrderBy(Canonical, StringComparer.Ordinal).Select(e => e!.DeepClone()));
        var got = Flatten(o).ToDictionary(p => p.Path, p => p.Value);
        var want = Flatten(expected).ToDictionary(p => p.Path, p => p.Value);
        Assert.True(want.Count > 5000, $"{want.Count} values expected");
        var changed = got.Keys.Union(want.Keys).Order(StringComparer.Ordinal)
            .Where(k => !(got.TryGetValue(k, out var g) && want.TryGetValue(k, out var w) && PyEqual(g, w)))
            .Select(k => $"{k}: {(want.TryGetValue(k, out var w) ? Json.Serialize(w) : "<missing>")} -> {(got.TryGetValue(k, out var g) ? Json.Serialize(g) : "<missing>")}")
            .ToList();
        Assert.True(changed.Count == 0, $"{changed.Count} changed:\n" + string.Join("\n", changed.Take(30)));
    }

    [Fact]
    public void ContractChecker()
    {
        // ResultTypes.Check finds what it should, so passing contract checks mean something
        var good = P("""
            {"id":1,"match":"","phase":"","event":"","best_of":3,"best_of_text":"","state":1,"station":null,"isCurrentEvent":true,
             "team":{"1":{"teamName":"A","seed":1,"losers":false,"player":{"1":{"name":"A","team":null,"mergedName":"A","real_name":null,
             "id":[1,2],"twitter":"","pronoun":"","socials":{},"country":{},"state":{},"online_avatar":""}}}}}
            """)!.AsObject();
        Assert.Empty(ResultTypes.Check(good, "FutureSet"));
        var noName = (JsonObject)good.DeepClone();
        noName["team"]!["1"]!["player"]!["1"]!.AsObject().Remove("name");
        Assert.Contains("no name", string.Join(" ", ResultTypes.Check(noName, "FutureSet")));
        var bestOf = (JsonObject)good.DeepClone();
        bestOf["best_of"] = true;
        Assert.Contains("best_of", string.Join(" ", ResultTypes.Check(bestOf, "FutureSet")));
        var station = (JsonObject)good.DeepClone();
        station["station"] = "1";
        Assert.Contains("matches none", string.Join(" ", ResultTypes.Check(station, "FutureSet")));
        Assert.Contains("[1]", string.Join(" ", ResultTypes.Check(new JsonArray(good.DeepClone(), null), "[FutureSet]")));
        Assert.Empty(ResultTypes.Check(P("""{"1":null}"""), "{FutureSet?}"));
        Assert.Empty(ResultTypes.Check(null, "none"));
        Assert.NotEmpty(ResultTypes.Check(0, "none"));
        Assert.NotEmpty(ResultTypes.Check(1.5, "int"));
    }

    // =====================================================
    // PROVIDERS
    // =====================================================
    [Fact]
    public void Providers_()
    {
        using var context = new FakeContext();
        Assert.IsType<StartGGDataProvider>(Providers.For("https://www.start.gg/tournament/t/event/e", context));
        Assert.IsType<StartGGDataProvider>(Providers.For("https://start.gg/admin/tournament/t/brackets/123", context));
        foreach (var url in new[] { "https://parry.gg/t/e", "https://challonge.com/t", "", null }) Assert.Null(Providers.For(url, context));

        var provider = new StartGGDataProvider("https://www.start.gg/t", context);
        Assert.Equal(("StartGG", "start.gg", "startgg"), (provider.Name, provider.Host, provider.GameIdKind));
        Assert.True(File.Exists(Path.Combine(Repo.Root, provider.Icon!)));
        Assert.Contains($"<source>{provider.CompletedSetsButton}</source>", File.ReadAllText(Path.Combine(Repo.Root, "src", "i18n", "HyperDrive_en.ts")));
        Assert.True(provider.SupportsBrackets && provider.SupportsStats && provider.SupportsCompletedSets && provider.SupportsSetActions);
        Assert.Same(context, provider.Context);
        // An event's seeds aren't the next event's
        var other = new StartGGDataProvider("https://www.start.gg/tournament/b/event/e", context);
        provider.PlayerSeeds["123"] = 1;
        Assert.Empty(other.PlayerSeeds);

        Assert.Equal("Springfield, IL", TournamentDataProvider.CityState("Springfield", "IL"));
        Assert.Equal("Springfield", TournamentDataProvider.CityState(" Springfield ", ""));
        Assert.Equal("Ontario", TournamentDataProvider.CityState(null, "Ontario"));
        Assert.Equal("", TournamentDataProvider.CityState("", null));
        Assert.Equal("HDI42", TournamentDataProvider.Hashtag("#HDI42 "));
        Assert.Equal("HDI42", TournamentDataProvider.Hashtag("HDI42"));
        Assert.Equal("", TournamentDataProvider.Hashtag(null));
    }

    [Fact]
    public void LocalPlayerData()
    {
        // Profile fields come from the local player database; a player not in it is looked up once
        using var context = new FakeContext { LocalPlayerData = true };
        context.Saved["T Known"] = new JsonObject { ["twitter"] = "known", ["pronoun"] = "they" };
        var asked = 0;
        var provider = Provider(context, (op, _) =>
        {
            Interlocked.Increment(ref asked);
            return P("""{"data":{"user":{"id":2,"genderPronoun":"she","authorizations":[{"type":"TWITTER","externalUsername":"new"}]}}}""");
        });
        var known = provider.FillFromLocalDB(new JsonObject { ["prefix"] = "T", ["gamerTag"] = "Known", ["id"] = new JsonArray(1, 1) });
        Assert.Equal(("known", "they", 0), ((string?)known["twitter"], (string?)known["pronoun"], asked));
        for (var i = 0; i < 2; i++)
        {
            var player = provider.FillFromLocalDB(new JsonObject { ["gamerTag"] = "New", ["id"] = new JsonArray(2, 2) });
            Assert.Equal(("new", "she"), ((string?)player["twitter"], (string?)player["pronoun"]));
        }
        Assert.Equal(1, asked);
        Assert.Equal(2, context.SavedPlayers.Count);
        Assert.Equal("New", (string?)context.SavedPlayers[0]["gamerTag"]);

        // Mains: cached by user and game, only cached ones without blocking
        var mains = Provider(context, (_, _) => P("""
            {"data":{"user":{"player":{"id":5,"sets":{"nodes":[{"games":[{"selections":[
                {"selectionValue":1526,"entrant":{"participants":[{"player":{"id":5}}]}}]}]}]}}}}}
            """));
        var slugged = new JsonObject { ["startgg_user_slug"] = "user/a" };
        Assert.Equal(new StartGGMainsKey("user/a", FakeGames.UltimateId), mains.MainsKey(slugged));
        Assert.False(mains.EnrichPlayerData(slugged, blocking: false).ContainsKey("mains"));
        var enriched = mains.EnrichPlayerData(slugged);
        Assert.True(mains.IsMainsCached(mains.MainsKey(slugged)!));
        Assert.Single(enriched["mains"]!["ssbu"]!.AsArray());
        Assert.NotNull(mains.GetCachedMains(new JsonObject { ["startgg_user_slug"] = "user/a" }));
        Assert.Null(mains.MainsKey(new JsonObject()));
    }

    // =====================================================
    // TOURNAMENT EVENT LOOKUP
    // =====================================================
    static TournamentInput Ev(string url) => new(TournamentInput.EventKind, url);
    static TournamentInput Tn(string? provider, string slug, bool isShort = false) => new(TournamentInput.TournamentKind, Provider: provider, Slug: slug, Short: isShort);

    [Fact]
    public void ParsingLinks()
    {
        foreach (var (text, url) in new[]
        {
            ("https://www.start.gg/tournament/genesis-x2/event/melee-singles", "https://www.start.gg/tournament/genesis-x2/event/melee-singles"),
            ("https://www.start.gg/tournament/genesis-x2/events/melee-singles/overview", "https://www.start.gg/tournament/genesis-x2/event/melee-singles"),
            ("https://www.start.gg/admin/tournament/genesis-x2/brackets/1229469", "https://www.start.gg/admin/tournament/genesis-x2/brackets/1229469"),
            ("tournament/genesis-x2/event/melee-singles", "https://www.start.gg/tournament/genesis-x2/event/melee-singles"),
        })
            Assert.Equal(Ev(url), TournamentEventLookup.Parse(text));
        foreach (var (text, expected) in new[]
        {
            ("https://www.start.gg/tournament/genesis-x2", Tn("startgg", "genesis-x2")),
            ("https://www.start.gg/tournament/genesis-x2/details", Tn("startgg", "genesis-x2")),
            ("start.gg/tournament/genesis-x2/events?filter=1", Tn("startgg", "genesis-x2")),
            ("https://www.start.gg/admin/tournament/genesis-x2/dashboard", Tn("startgg", "genesis-x2")),
            ("https://start.gg/gx2", Tn("startgg", "gx2", true)),
            ("start.gg/gx2/", Tn("startgg", "gx2", true)),
            ("tournament/genesis-x2", Tn("startgg", "genesis-x2")),
            ("  gx2  ", Tn(null, "gx2")),
        })
            Assert.Equal(expected, TournamentEventLookup.Parse(text));
        foreach (var text in new[] { "", "   ", null, "https://parry.gg/my-tourney", "https://www.start.gg/user/abc123", "not a slug", "https://example.com/x" })
            Assert.Null(TournamentEventLookup.Parse(text));

        // A link always to a tournament: an event link is cut, and kept to select its event
        foreach (var (text, slug, eventUrl) in new[]
        {
            ("https://www.start.gg/tournament/genesis-x2/events/melee-singles/overview", "genesis-x2", "https://www.start.gg/tournament/genesis-x2/event/melee-singles"),
            ("https://www.start.gg/admin/tournament/genesis-x2/brackets/1229469", "genesis-x2", "https://www.start.gg/admin/tournament/genesis-x2/brackets/1229469"),
            ("tournament/genesis-x2/event/melee-singles", "genesis-x2", "https://www.start.gg/tournament/genesis-x2/event/melee-singles"),
        })
            Assert.Equal(Tn("startgg", slug) with { EventUrl = eventUrl }, TournamentEventLookup.ParseLink(text));
        foreach (var text in new[] { "https://www.start.gg/tournament/genesis-x2", "start.gg/gx2", "gx2" })
            Assert.Equal(TournamentEventLookup.Parse(text), TournamentEventLookup.ParseLink(text));
        Assert.Null(TournamentEventLookup.ParseLink("https://example.com/x"));

        Assert.True(TournamentEventLookup.IsSameEvent("https://www.start.gg/tournament/x/event/singles", "https://www.start.gg/tournament/x/event/singles?tab=1"));
        Assert.True(TournamentEventLookup.IsSameEvent("https://www.start.gg/tournament/x/event/Singles/", "https://www.start.gg/tournament/alias/event/singles"));
        Assert.False(TournamentEventLookup.IsSameEvent("https://www.start.gg/tournament/x/event/singles", "https://www.start.gg/tournament/x/event/doubles"));
        Assert.False(TournamentEventLookup.IsSameEvent("https://www.start.gg/tournament/x/event/singles", null));
        const string admin = "https://www.start.gg/admin/tournament/x/brackets/1";
        Assert.Equal(admin, TournamentEventLookup.NormalizeEventURL(admin));
    }

    [Fact]
    public void MappingTournaments()
    {
        var result = TournamentEventLookup.MapStartGGTournament(P("""
            {"name":"Genesis X2","slug":"tournament/genesis-x2","events":[
             {"name":"Melee Singles","slug":"tournament/genesis-x2/event/melee-singles","numEntrants":1000,"startAt":1739561400,
              "state":"ACTIVE","isOnline":false,"videogame":{"id":1,"name":"Super Smash Bros. Melee","displayName":"Melee"}},
             {"name":"Side event","slug":"tournament/genesis-x2/event/side-event","numEntrants":null,"state":"CREATED","isOnline":true,"videogame":null}]}
            """)!.AsObject());
        Assert.Equal("startgg", (string?)result["provider"]);
        Assert.Equal("https://www.start.gg/tournament/genesis-x2", (string?)result["tournamentUrl"]);
        Assert.True(Json.SameValue(P("""
            {"name":"Melee Singles","url":"https://www.start.gg/tournament/genesis-x2/event/melee-singles","numEntrants":1000,
             "game":"Melee","gameId":1,"startAt":1739561400,"state":"active","location":"offline"}
            """), result["events"]![0]));
        var side = result["events"]![1]!;
        Assert.Equal((0, "", null, "upcoming", "online"), ((int)side["numEntrants"]!, (string?)side["game"], side["gameId"], (string?)side["state"], (string?)side["location"]));
    }

    [Fact]
    public void FetchingEvents()
    {
        static JsonNode Tournament(string name, string events = "null") =>
            P(F("""{"name":"<0>","slug":"tournament/<0>","events":<1>}""", name,
                events == "null" ? F("""[{"name":"Singles","slug":"tournament/<0>/event/singles"}]""", name) : events))!;
        (TournamentEventLookup Lookup, List<string> Calls) Lookup(Dictionary<string, JsonNode> tournaments, Dictionary<string, string>? shortLinks = null)
        {
            var calls = new List<string>();
            var http = new FakeHttp((request, body) =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    var slug = request.RequestUri!.AbsolutePath.Trim('/');
                    calls.Add("short " + slug);
                    var response = FakeHttp.Response(shortLinks?.ContainsKey(slug) == true ? 302 : 200, "<html>");
                    if (shortLinks?.TryGetValue(slug, out var to) == true) response.Headers.Location = new Uri($"https://www.start.gg/tournament/{to}/details");
                    return response;
                }
                var variables = Json.ParseObject(body)["variables"]!;
                calls.Add("startgg " + (string?)variables["slug"]);
                return FakeHttp.Response(200, Json.Serialize(new JsonObject
                {
                    ["data"] = new JsonObject { ["tournament"] = tournaments.GetValueOrDefault((string)variables["slug"]!)?.DeepClone() },
                }));
            });
            var client = new HttpClient(http);
            return (new TournamentEventLookup(Repo.Root, new StartGGClient(http: client, sleep: _ => { }), client), calls);
        }

        // "genesis" is the real slug of another tournament, so the redirect wins
        var (lookup, calls) = Lookup(new() { ["genesis"] = Tournament("genesis"), ["genesis-9"] = Tournament("genesis-9") }, new() { ["genesis"] = "genesis-9" });
        Assert.Equal("genesis-9", (string?)lookup.FetchTournamentEvents(Tn("startgg", "genesis", true))["tournamentName"]);
        Assert.Equal(["short genesis", "startgg genesis-9"], calls);

        // A short link that doesn't redirect: the API
        (lookup, calls) = Lookup(new() { ["tbh11"] = Tournament("the-big-house-11") });
        Assert.Equal("the-big-house-11", (string?)lookup.FetchTournamentEvents(Tn("startgg", "tbh11", true))["tournamentName"]);
        Assert.Equal(["short tbh11", "startgg tbh11"], calls);
        Assert.Equal("https://www.start.gg/tournament/the-big-house-11/event/singles", (string?)lookup.FetchTournamentEvents(Tn(null, "tbh11"))["events"]![0]!["url"]);

        (lookup, _) = Lookup(new() { ["empty"] = Tournament("Empty", "[]") });
        Assert.Equal(TournamentEventLookup.ErrorNotFound, Assert.Throws<TournamentLookupException>(() => lookup.FetchTournamentEvents(Tn("startgg", "nope"))).Code);
        Assert.Equal(TournamentEventLookup.ErrorNoEvents, Assert.Throws<TournamentLookupException>(() => lookup.FetchTournamentEvents(Tn("startgg", "empty"))).Code);
    }

    // =====================================================
    // REPORTING
    // =====================================================
    sealed class Reporting : IDisposable
    {
        readonly TempDir _dir = new();
        public readonly SettingsManager Settings;
        public readonly FakeHttp Http;
        public readonly StartGGReporter Reporter;
        public readonly List<JsonObject> Sent = [];
        public readonly Queue<object> Answers = new();
        public readonly ManualResetEventSlim Hold = new(true);
        public readonly List<(int Scoreboard, ReportRequest Request, bool Ok)> Finished = [];
        public readonly SemaphoreSlim FinishedSignal = new(0);

        public Reporting(string token = "token", IReadOnlyList<double>? delays = null)
        {
            Settings = new SettingsManager(Path.Combine(_dir.Path, "settings.json"));
            Settings.Load();
            Settings.Set("api_keys.startgg", token);
            Http = new FakeHttp((request, body) =>
            {
                Hold.Wait();
                Assert.Equal("Bearer " + token, request.Headers.Authorization!.ToString());
                object answer;
                lock (Sent)
                {
                    Sent.Add(Json.ParseObject(body));
                    answer = Answers.Count > 0 ? Answers.Dequeue() : FakeHttp.Response(200, """{"data":{"x":{"id":1}}}""");
                }
                return answer is Exception e ? throw e : (HttpResponseMessage)answer;
            });
            Reporter = new StartGGReporter(Settings, new HttpClient(Http), delays ?? []);
            Reporter.RequestFinished += (s, r, ok) =>
            {
                lock (Finished) Finished.Add((s, r, ok));
                FinishedSignal.Release();
            };
        }

        public void WaitFinished(int count = 1)
        {
            for (var i = 0; i < count; i++) Assert.True(FinishedSignal.Wait(TimeSpan.FromSeconds(10)), "start.gg's answer never came");
        }

        public void Dispose() => _dir.Dispose();
    }

    [Fact]
    public void ReportingASet()
    {
        using var r = new Reporting();
        string? reported = null;
        r.Reporter.SetReported += (_, setId) => reported = setId;
        var request = r.Reporter.Submit(1, StartGGReporter.KindReport, "100", new JsonObject { ["winnerId"] = "11" });
        r.WaitFinished();
        Assert.Equal((1, request!, true), r.Finished.Single());
        Assert.Equal("100", reported);
        Assert.Equal(new ReportStatus(StartGGReporter.StatusReported, "", "100"), r.Reporter.Status(1) with { Time = null });
        Assert.Equal("""{"winnerId":"11","setId":"100"}""", r.Sent[0]["variables"]!.ToJsonString());
        Assert.Contains("reportBracketSet", (string)r.Sent[0]["query"]!);
        Assert.False(r.Reporter.Busy(1));

        // Sets of a bracket that hasn't started can't be
        Assert.Null(r.Reporter.Submit(2, StartGGReporter.KindReport, "preview_1_2"));
        Assert.Equal(StartGGReporter.StatusError, r.Reporter.Status(2).State);
    }

    [Fact]
    public void OnlyTheLatestUpdateIsSent()
    {
        using var r = new Reporting();
        r.Hold.Reset();
        JsonObject Games(int n) => new() { ["gameData"] = new JsonArray(n) };
        r.Reporter.Submit(1, StartGGReporter.KindUpdate, "100", Games(1));
        // While the first is on its way, newer updates replace the ones not sent yet
        r.Reporter.Submit(1, StartGGReporter.KindUpdate, "100", Games(2));
        r.Reporter.Submit(1, StartGGReporter.KindUpdate, "100", Games(3));
        Assert.True(r.Reporter.Busy(1));
        r.Hold.Set();
        r.WaitFinished(2);
        Assert.Equal([1, 3], r.Sent.Select(s => (int)s["variables"]!["gameData"]![0]!));
        Assert.Equal(StartGGReporter.StatusSynced, r.Reporter.Status(1).State);
    }

    [Fact]
    public void ReportingRetriesOrGivesUp()
    {
        // The network failing: tried again
        using (var r = new Reporting(delays: [0.01]))
        {
            r.Answers.Enqueue(FakeHttp.Response(503, "{}"));
            r.Reporter.Submit(1, StartGGReporter.KindStart, "100");
            r.WaitFinished();
            Assert.Equal(2, r.Sent.Count);
            Assert.True(r.Finished.Single().Ok);
        }
        // start.gg refusing it: given up on, and what can't go through without it dropped
        using (var r = new Reporting())
        {
            r.Hold.Reset();
            r.Answers.Enqueue(FakeHttp.Response(200, """{"errors":[{"message":"Not an admin"},{"message":"Really"}]}"""));
            r.Reporter.Submit(1, StartGGReporter.KindUpdate, "100");
            r.Reporter.Submit(1, StartGGReporter.KindReport, "100");
            r.Reporter.Submit(1, StartGGReporter.KindReset, "100");
            r.Hold.Set();
            r.WaitFinished(2);
            Assert.Equal([false, true], r.Finished.Select(f => f.Ok));
            Assert.Equal([StartGGReporter.KindUpdate, StartGGReporter.KindReset], r.Finished.Select(f => f.Request.Kind));
            Assert.Equal(StartGGReporter.StatusIdle, r.Reporter.Status(1).State);
        }
        using (var r = new Reporting())
        {
            r.Answers.Enqueue(new HttpRequestException("no network"));
            r.Reporter.Submit(1, StartGGReporter.KindUpdate, "100");
            r.WaitFinished();
            Assert.Equal(new ReportStatus(StartGGReporter.StatusError, "no network", "100"), r.Reporter.Status(1) with { Time = null });
            // Sent again
            Assert.NotNull(r.Reporter.Retry(1, r.Finished[0].Request));
            r.WaitFinished();
            Assert.True(r.Finished[1].Ok);
        }
        // Without a token, nothing is sent
        using (var r = new Reporting(token: ""))
        {
            r.Reporter.Submit(1, StartGGReporter.KindUpdate, "100");
            r.WaitFinished();
            Assert.StartsWith("No start.gg API token", r.Reporter.Status(1).Message);
            Assert.Empty(r.Sent);
        }
    }

    [Fact]
    public async Task ReporterActions()
    {
        using var r = new Reporting(delays: [0.01]);
        r.Answers.Enqueue(new HttpRequestException("reset"));
        Assert.Equal((true, ""), await r.Reporter.RunAction(StartGGReporter.KindAssignStream, "100", new JsonObject { ["streamId"] = "5" }));
        Assert.Equal("""{"streamId":"5","setId":"100"}""", r.Sent[^1]["variables"]!.ToJsonString());
        Assert.False((await r.Reporter.RunAction(StartGGReporter.KindCall, "preview_1")).Ok);

        r.Answers.Enqueue(FakeHttp.Response(200, """{"data":{"currentUser":{"slug":"user/x","player":{"gamerTag":"Tag"}}}}"""));
        Assert.Equal((true, "Tag"), await r.Reporter.TestToken());
        r.Answers.Enqueue(FakeHttp.Response(401, """{"message":"Invalid token"}"""));
        Assert.Equal((false, "Invalid token"), await r.Reporter.TestToken());
        r.Answers.Enqueue(FakeHttp.Response(200, """{"success":false}"""));
        await Assert.ThrowsAsync<ReportException>(() => r.Reporter.Send(GameReport.ResetSet, new JsonObject { ["setId"] = "1" }));
        r.Answers.Enqueue(FakeHttp.Response(500, "{}"));
        await Assert.ThrowsAsync<RetryableReportException>(() => r.Reporter.Send(GameReport.ResetSet, []));
        Assert.True(StartGGReporter.IsReportableSetId("123"));
        Assert.False(StartGGReporter.IsReportableSetId("preview_1"));
        Assert.StartsWith("\nmutation ResetSet($setId: ID!) {\n  resetSet", GameReport.ResetSet);
    }
}
