using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Help;
using HyperDrive.Core.Players;
using HyperDrive.Core.Reporting;
using HyperDrive.Core.Tournament;
using HyperDrive.Server;
using static HyperDrive.Core.Reporting.Reporting;

namespace HyperDrive.Tests;

/// <summary>test_web_reporting.py, its Reporting parts: the sets read from start.gg and their
/// cache, the results players submit from a reporting station and their approval, the Admin page's
/// actions. start.gg is replaced by fakes (and by a fake HTTP handler for the fetcher).</summary>
public sealed class WebReportingTests : IDisposable
{
    const string Slug = "tournament/test/event/singles";

    sealed class FakeFetcher(IEnumerable<JsonObject> nodes) : IReportingFetcher
    {
        public readonly Dictionary<string, JsonObject> Nodes = nodes.ToDictionary(n => Json.PyText(n["id"]));
        public readonly List<double?> Calls = [];
        public bool Down;

        public List<JsonObject>? Sets(string eventSlug, double? updatedAfter = null)
        {
            Calls.Add(updatedAfter);
            if (Down) return null;
            return [.. Nodes.Values.Where(n => updatedAfter is not > 0 || Json.Number(n["updatedAt"]) > updatedAfter).Select(n => (JsonObject)n.DeepClone())];
        }

        public JsonObject? Set(string setId) => Down ? null : (JsonObject?)Nodes.GetValueOrDefault(setId)?.DeepClone() ?? [];

        public JsonObject? StationsAndStreams(string eventSlug) => JsonNode.Parse("""
            {"stations": [{"id": "s5", "number": 5, "stream": ""}], "streams": [{"id": "t1", "name": "main"}]}
            """)!.AsObject();
    }

    readonly TempDir _dir = new();
    readonly SettingsManager _settings;
    readonly List<(string Query, JsonObject Variables)> _sent = [];
    Exception? _sendError;
    double _now = 1000;
    FakeFetcher _fetcher = new([]);

    public WebReportingTests()
    {
        _settings = new SettingsManager(Path.Combine(_dir.Path, "settings.json"));
        _settings.Load();
    }

    public void Dispose() => _dir.Dispose();

    WebReporting Setup(params JsonObject[] nodes)
    {
        _fetcher = new FakeFetcher(nodes);
        var characters = new Dictionary<string, long> { ["Mario"] = 1302, ["Fox"] = 1279 };
        return new WebReporting(_settings, new ReportingStore(Path.Combine(_dir.Path, "web_reporting.json"), () => _now), _fetcher,
            (query, variables) =>
            {
                if (_sendError is not null) throw _sendError;
                _sent.Add((query, (JsonObject)variables.DeepClone()));
                return [];
            }, () => _now)
        {
            EventSlug = () => Slug,
            HasToken = () => true,
            CharacterId = c => characters.TryGetValue(c, out var id) ? id : null,
            StageId = s => s == "bf" ? 311 : null,
        };
    }

    static JsonObject Node(int id, int state = 1, string?[]? entrants = null, double updatedAt = 100) => new()
    {
        ["id"] = id,
        ["identifier"] = "A",
        ["round"] = 1,
        ["fullRoundText"] = "Winners Round 1",
        ["state"] = state,
        ["totalGames"] = 3,
        ["updatedAt"] = updatedAt,
        ["slots"] = new JsonArray([.. (entrants ?? ["e1", "e2"]).Select(e => (JsonNode?)new JsonObject
        {
            ["entrant"] = e is null ? null : new JsonObject { ["id"] = e, ["name"] = $"Player {e}" },
        })]),
        ["phaseGroup"] = JsonNode.Parse("""{"id": 7, "displayIdentifier": "A1", "phase": {"id": 8, "name": "Pools"}}"""),
        ["event"] = new JsonObject { ["slug"] = Slug },
    };

    static JsonArray Games(params int?[] winners) => GamesWith(false, winners);

    static JsonArray GamesWith(bool characters, params int?[] winners) => new([.. winners.Select(w => (JsonNode?)new JsonObject
    {
        ["winner"] = w,
        ["stage"] = characters ? "bf" : null,
        ["characters"] = characters ? JsonNode.Parse("""{"1": ["Mario"], "2": ["Fox"]}""") : new JsonObject(),
    })]);

    static JsonObject Data(string json) => JsonNode.Parse(json)!.AsObject();
    static JsonObject Data(JsonArray games, string? extra = null)
    {
        var data = extra is null ? new JsonObject() : Data(extra);
        data["games"] = games;
        return data;
    }

    static int Status(object? result) => result is Reply r ? r.Status : 200;
    static string? Error(object? result) => result is Reply r ? (string?)((JsonObject)r.Body!)["error"] : null;
    static JsonObject Ok(object? result) => Assert.IsType<JsonObject>(result, exactMatch: false);

    /// <summary>The answer the routes give: a ReportingError is answered as its error.</summary>
    static object? Run(Func<object?> fn)
    {
        try { return fn(); }
        catch (ReportingError e) { return new Reply(new JsonObject { ["error"] = e.Code, ["message"] = e.Message }, e.Status); }
    }

    Dictionary<string, int> States(WebReporting reporting) =>
        reporting.SetsData()["sets"]!.AsArray().ToDictionary(s => (string)s!["id"]!, s => (int)s!["state"]!);

    // =====================================================
    // THE SETS' CACHE
    // =====================================================
    [Fact]
    public void SetCache()
    {
        var reporting = Setup(Node(1), Node(2, updatedAt: 200));
        var data = reporting.SetsData();
        Assert.Equal(["1", "2"], data["sets"]!.AsArray().Select(s => (string)s!["id"]!).Order());
        Assert.Equal(5, (int)data["stations"]![0]!["number"]!);
        Assert.True((bool)data["hasToken"]!);
        Assert.Equal([null], _fetcher.Calls);

        // Fresh enough: not fetched again
        reporting.SetsData();
        Assert.Single(_fetcher.Calls);

        // Then only the sets updated since the newest one seen
        _now += 60;
        _fetcher.Nodes["1"] = Node(1, state: InProgress, updatedAt: 300);
        Assert.Equal(new Dictionary<string, int> { ["1"] = InProgress, ["2"] = 1 }, States(reporting));
        Assert.Equal(200 - ReportingSetCache.UpdatedMarginSecs, _fetcher.Calls[^1]);

        // start.gg down: the sets are kept, with the error
        _now += 60;
        _fetcher.Down = true;
        data = reporting.SetsData();
        Assert.Equal(2, data["sets"]!.AsArray().Count);
        Assert.NotEqual("", (string?)data["error"]);
        _fetcher.Down = false;

        // Changed from here: start.gg's older answer doesn't undo it
        var set = reporting.Cache.Find("2")!;
        set["state"] = Called;
        reporting.Cache.Put(set);
        _now += 60;
        reporting.SetsData(force: true);
        Assert.Equal(Called, (int)reporting.Cache.Find("2")!["state"]!);
        _now += ReportingSetCache.LocalChangeSecs + 60;
        reporting.SetsData(force: true);
        Assert.Equal(1, (int)reporting.Cache.Find("2")!["state"]!);
    }

    // =====================================================
    // STATIONS AND APPROVAL
    // =====================================================
    [Fact]
    public void StationSubmitAndApprove()
    {
        var reporting = Setup(Node(1, state: InProgress), Node(2, state: Completed), Node(3, entrants: ["e1", null]));
        var sets = Ok(reporting.StationSets())["sets"]!.AsArray();
        Assert.Equal(["1"], sets.Select(s => (string)s!["id"]!));
        Assert.False(sets[0]!.AsObject().ContainsKey("updatedAt"));

        Assert.Equal("TIED", Error(reporting.Submit(Data(Games(1, 2), """{"setId": "1"}"""))));
        Assert.Equal("SET_COMPLETED", Error(reporting.Submit(Data(Games(1, 1), """{"setId": "2"}"""))));
        Assert.Equal("NOT_READY", Error(reporting.Submit(Data(Games(1, 1), """{"setId": "3"}"""))));
        Assert.Equal("NO_GAMES", Error(reporting.Submit(Data("""{"setId": "1", "games": "2-0"}"""))));

        var result = Ok(reporting.Submit(Data(GamesWith(true, 1, 2, 1), """{"setId": "1", "station": "Setup 5"}"""), "10.0.0.9"));
        Assert.True((bool)result["ok"]!);
        Assert.Equal("[2,1]", result["score"]!.ToJsonString());
        Assert.Equal(1, reporting.Store.PendingCount());
        Assert.Equal(1, (int)Ok(reporting.StationSets())["sets"]![0]!["pending"]!);
        // Nothing sent to start.gg yet
        Assert.Empty(_sent);

        var pending = reporting.Submissions()!.AsArray();
        Assert.Single(pending);
        Assert.Empty(pending[0]!["conflicts"]!.AsArray());
        Assert.Equal("Setup 5", (string?)pending[0]!["station"]);
        Assert.Equal("10.0.0.9", (string?)pending[0]!["address"]);

        var id = (string)result["id"]!;
        Assert.True((bool)Ok(reporting.Approve(id, [], "Admin"))["ok"]!);
        var (query, variables) = _sent[^1];
        Assert.Equal(GameReport.ReportSet, query);
        Assert.Equal("1", (string?)variables["setId"]);
        Assert.Equal("e1", (string?)variables["winnerId"]);
        Assert.Equal(3, variables["gameData"]!.AsArray().Count);
        Assert.Equal(0, reporting.Store.PendingCount());
        Assert.Equal(Completed, (int)reporting.Cache.Find("1")!["state"]!);
        Assert.Equal("[2,1]", reporting.Cache.Find("1")!["scores"]!.ToJsonString());
        // Can't be approved twice
        Assert.Equal("RESOLVED", Error(reporting.Approve(id, [])));
        Assert.Equal(["approved", "submitted"], reporting.Store.Log().Select(e => (string?)e["action"]));
    }

    [Fact]
    public void ApproveEditedAndConflicts()
    {
        var reporting = Setup(Node(1, state: InProgress));
        var first = (string)Ok(reporting.Submit(Data(Games(1, 1), """{"setId": "1"}""")))["id"]!;
        var second = (string)Ok(reporting.Submit(Data(Games(2, 2), """{"setId": "1"}""")))["id"]!;
        var conflicts = reporting.Submissions()!.AsArray().ToDictionary(s => (string)s!["id"]!, s => s!["conflicts"]!.ToJsonString());
        Assert.Equal(new Dictionary<string, string> { [first] = """["duplicate"]""", [second] = """["duplicate"]""" }, conflicts);

        // Reported on start.gg meanwhile
        _now += 60;
        _fetcher.Nodes["1"] = Node(1, state: Completed, updatedAt: _now);
        reporting.SetsData(force: true);
        Assert.Contains(ConflictCompleted, reporting.Submissions()![0]!["conflicts"]!.AsArray().Select(c => (string?)c));
        Assert.Equal("SET_COMPLETED", Error(reporting.Approve(second, [])));
        Assert.Empty(_sent);

        // Approved anyway, edited: reset then reported
        var result = Ok(reporting.Approve(second, Data(Games(2, 1, 2), """{"force": true}""")));
        Assert.True((bool)result["ok"]!);
        Assert.Equal([GameReport.ResetSet, GameReport.ReportSet], _sent.Select(s => s.Query));
        Assert.Equal("e2", (string?)_sent[1].Variables["winnerId"]);
        var approved = reporting.Store.Get(second)!;
        Assert.Equal(Approved, (string?)approved["status"]);
        Assert.Equal("[1,2]", approved["score"]!.ToJsonString());
        Assert.True(JsonNode.DeepEquals(NormalizeGames(Games(2, 2)), approved["originalGames"]));
        // The other result for the set
        Assert.Equal(Superseded, (string?)reporting.Store.Get(first)!["status"]);

        // Players changed on start.gg: can't be approved
        var third = (string)reporting.Store.Add(ParseSet(Node(1)), Games(1, 1))["id"]!;
        _fetcher.Nodes["1"] = Node(1, entrants: ["e1", "e9"]);
        Assert.Equal("ENTRANTS_CHANGED", Error(reporting.Approve(third, [])));
        Assert.True((bool)Ok(reporting.Reject(third, "wrong players"))["ok"]!);
        Assert.Equal("wrong players", (string?)reporting.Store.Get(third)!["message"]);
        Assert.Equal("RESOLVED", Error(reporting.Reject(third, null)));
    }

    [Fact]
    public void StationsDisabled()
    {
        var reporting = Setup(Node(1));
        _settings.Set("web_reporting.stations_enabled", false);
        Assert.Equal(403, Status(reporting.StationSets()));
        Assert.Equal("STATIONS_DISABLED", Error(reporting.Submit(Data(Games(1, 1), """{"setId": "1"}"""))));
    }

    [Fact]
    public void Persistence()
    {
        var reporting = Setup(Node(1));
        var id = (string)Ok(reporting.Submit(Data(Games(1, 1), """{"setId": "1", "submitter": "Tweek"}""")))["id"]!;
        var store = new ReportingStore(reporting.Store.Path);
        Assert.Equal("Tweek", (string?)store.Get(id)!["submitter"]);
        Assert.Equal(new Dictionary<string, int> { ["1"] = 1 }, store.PendingBySet());
        Assert.Equal("submitted", (string?)store.Log()[0]["action"]);
    }

    // =====================================================
    // ADMIN ACTIONS
    // =====================================================
    [Fact]
    public void AdminActions()
    {
        var reporting = Setup(Node(1), Node(2, state: Completed));
        reporting.SetsData();
        // A pending result is dropped once the set is reported from here
        reporting.Submit(Data(Games(2, 2), """{"setId": "1"}"""));
        Assert.Equal(Called, (int)Ok(reporting.Action("1", "call", []))["set"]!["state"]!);
        Assert.Equal(GameReport.MarkSetCalled, _sent[^1].Query);
        Assert.Equal("""{"setId":"1"}""", _sent[^1].Variables.ToJsonString());

        var result = Ok(reporting.Action("1", "update", Data(Games(1))));
        Assert.Equal(GameReport.UpdateSet, _sent[^1].Query);
        Assert.False(_sent[^1].Variables.ContainsKey("winnerId"));
        Assert.Equal(InProgress, (int)result["set"]!["state"]!);
        Assert.Equal("[1,0]", result["set"]!["scores"]!.ToJsonString());
        Assert.Equal("NO_GAMES", Error(reporting.Action("1", "update", Data(Games()))));

        Assert.Equal(400, Status(reporting.Action("1", "report", Data(Games(1, 2)))));
        Assert.Equal(1, reporting.Store.PendingCount());
        Assert.True((bool)Ok(reporting.Action("1", "report", Data(Games(1))))["ok"]!);

        Assert.Equal(0, reporting.Store.PendingCount());
        Assert.True((bool)Ok(reporting.Action("1", "dq", Data("""{"winner": 2}""")))["ok"]!);
        Assert.Equal(GameReport.ReportDQ, _sent[^1].Query);
        Assert.Equal("""{"winnerId":"e2","setId":"1"}""", _sent[^1].Variables.ToJsonString());
        Assert.Equal("NO_WINNER", Error(reporting.Action("1", "dq", [])));

        // Completed: reported again only when forced, after a reset
        Assert.Equal("SET_COMPLETED", Error(reporting.Action("2", "report", Data(Games(2, 2)))));
        var sent = _sent.Count;
        Assert.True((bool)Ok(reporting.Action("2", "report", Data(Games(2, 2), """{"force": true}""")))["ok"]!);
        Assert.Equal([GameReport.ResetSet, GameReport.ReportSet], _sent.Skip(sent).Select(s => s.Query));

        var reset = Ok(reporting.Action("2", "reset", []))["set"]!;
        Assert.Equal(NotStarted, (int)reset["state"]!);
        Assert.Null(reset["winnerId"]);

        Assert.Equal("""{"id":"s5","number":5}""", Ok(reporting.Action("1", "assign_station", Data("""{"stationId": "s5"}""")))["set"]!["station"]!.ToJsonString());
        Assert.Equal("""{"id":"t1","name":"main"}""", Ok(reporting.Action("1", "assign_stream", Data("""{"streamId": "t1"}""")))["set"]!["stream"]!.ToJsonString());

        // start.gg refusing or unreachable
        _sendError = new ReportException("Set is not editable");
        var refused = reporting.Action("1", "start", []);
        Assert.Equal(502, Status(refused));
        Assert.Equal("Set is not editable", (string?)((JsonObject)((Reply)refused!).Body!)["message"]);
        _sendError = new RetryableReportException("timeout");
        Assert.Equal(504, Status(reporting.Action("1", "start", [])));
        Assert.False((bool)reporting.Store.Log()[0]["ok"]!);

        Assert.Equal("UNKNOWN_ACTION", Error(reporting.Action("1", "explode", [])));
        reporting.HasToken = () => false;
        Assert.Equal("NO_TOKEN", Error(reporting.Action("1", "call", [])));
    }

    [Fact]
    public void MissingSet()
    {
        var reporting = Setup(Node(1));
        var result = Run(() => reporting.Action("404", "call", []));
        Assert.Equal("NO_SET", Error(result));
        Assert.Equal(404, Status(result));
        _fetcher.Down = true;
        Assert.Equal(504, Status(Run(() => reporting.Action("1", "call", []))));
        Assert.Equal("NO_SUBMISSION", Error(Run(() => reporting.Approve("nope", Data("""{"games": "x"}""")))));
        // Without a start.gg event
        reporting.EventSlug = () => WebReporting.ProviderSlug(null);
        Assert.Equal("NO_TOURNAMENT", Error(Run(() => reporting.Sets(false))));
    }

    [Fact]
    public void StationTokensArentTheDashboards()
    {
        _settings.Set("web_reporting.station_pin", "4321");
        var station = new PinGuard(_settings, "web_reporting.station_pin", "hyperdrive-reporting-station", "X-Station-Token", "STATION_PIN_REQUIRED");
        var dashboard = new PinGuard(_settings, "general.dashboard_pin", "hyperdrive-dashboard", "X-Dashboard-Token", "PIN_REQUIRED");
        Assert.True(station.Valid(station.TokenFor("4321")));
        Assert.False(station.Valid((string?)null));
        Assert.False(station.Valid(station.TokenFor("1234")));
        Assert.False(station.Valid(dashboard.TokenFor("4321")));
    }

    // =====================================================
    // START.GG AND THE ROUTES
    // =====================================================
    [Fact]
    public void FetcherReadsTheSiteApi()
    {
        var http = new FakeHttp((request, body) =>
        {
            var json = Json.ParseObject(body);
            return FakeHttp.Response(200, (string?)json["operationName"] switch
            {
                "ReportingSetsQuery" when (int)json["variables"]!["page"]! == 1 => """{"data": {"event": {"sets": {"pageInfo": {"totalPages": 2}, "nodes": [{"id": 1}]}}}}""",
                "ReportingSetsQuery" => """{"data": {"event": {"sets": {"pageInfo": {"totalPages": 2}, "nodes": [{"id": 2}, null]}}}}""",
                "ReportingSetQuery" => """{"data": {"set": null}}""",
                "StreamsStationsQuery" => """
                    {"data": {"event": {"tournament": {"streams": [{"id": 9, "streamName": "main"}, {"id": 10, "enabled": false}]},
                     "stations": {"nodes": [{"id": 4, "number": 2, "streamId": 9}, {"id": 3, "number": 1}]}}}}
                    """,
                _ => "{}",
            });
        });
        var fetcher = new ReportingFetcher(Repo.Root, new StartGGClient(http: new HttpClient(http), sleep: _ => { }));
        Assert.Equal([1, 2], fetcher.Sets(Slug, 150)!.Select(n => (int)n["id"]!));
        var variables = Json.ParseObject(http.Requests[0].Body)["variables"]!;
        Assert.Equal("""{"hideEmpty":true,"updatedAfter":150}""", variables["filters"]!.ToJsonString());
        Assert.Equal(ReportingFetcher.SetsPerPage, (int)variables["perPage"]!);
        Assert.Empty(fetcher.Set("5")!);
        Assert.Equal("""{"stations":[{"id":"3","number":1,"stream":""},{"id":"4","number":2,"stream":"main"}],"streams":[{"id":"9","name":"main"}]}""",
            fetcher.StationsAndStreams(Slug)!.ToJsonString());

        // start.gg down
        var down = new ReportingFetcher(Repo.Root, new StartGGClient(http: new HttpClient(new FakeHttp((_, _) => FakeHttp.Response(404, "{}"))), sleep: _ => { }));
        Assert.Null(down.Sets(Slug));
        Assert.Null(down.Set("5"));
    }

    [Fact]
    public async Task TheRoutesAnswerWithIt()
    {
        var reporting = Setup(Node(1, state: InProgress));
        var players = new PlayerDb(_dir.Path, _settings);
        var state = new StateManager(_dir.Path, _settings);
        await using var server = new HyperDriveServer(new ServerServices(_dir.Path, state, _settings, NotMigrated.Create<IWebActions>(),
            NotMigrated.Create<IDashboardActions>(), reporting, NotMigrated.Create<IWiki>(), new InlineDispatcher(), players), "http://127.0.0.1:0");
        await server.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(server.Addresses.First()) };

        var sets = JsonNode.Parse(await http.GetStringAsync("/reporting-api/sets"))!;
        Assert.Equal("1", (string?)sets["sets"]![0]!["id"]);
        var submitted = await http.PostAsync("/reporting-api/submissions", new StringContent("""{"setId": "1", "games": [{"winner": 1}]}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var pending = JsonNode.Parse(await http.GetStringAsync("/dashboard-api/reporting/submissions"))!["submissions"]!.AsArray();
        Assert.Single(pending);
        Assert.Equal("127.0.0.1", (string?)pending[0]!["address"]);
        var tied = await http.PostAsync("/reporting-api/submissions", new StringContent("""{"setId": "1", "games": []}"""));
        Assert.Equal(HttpStatusCode.BadRequest, tied.StatusCode);
        Assert.Equal("TIED", (string?)JsonNode.Parse(await tied.Content.ReadAsStringAsync())!["error"]);
        var missing = await http.GetAsync("/dashboard-api/reporting/sets/404");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("submitted", (string?)JsonNode.Parse(await http.GetStringAsync("/dashboard-api/reporting/log"))!["log"]![0]!["action"]);
        await server.StopAsync();
    }
}
