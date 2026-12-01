using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Helpers;
using HyperDrive.Core.Reporting;
using HyperDrive.Core.Tournament;
using static HyperDrive.Core.Reporting.Reporting;

namespace HyperDrive.Tests;

// test_stream_queue.py: start.gg's queues with the changes made by hand on top of them, and when
// their sets should start
public class StreamQueueTests
{
    const int Min = 60;

    static JsonObject Set(int id, int state = 1) => new() { ["id"] = id, ["state"] = state, ["match"] = $"Set {id}", ["team"] = new JsonObject() };
    static JsonObject Queues(params (string Name, JsonNode Sets)[] queues)
    {
        var o = new JsonObject();
        foreach (var (name, sets) in queues) o[name] = sets;
        return o;
    }
    static List<string> Keys(StreamQueueModel model, string name) => [.. model.Queue(name).Select(e => e.Key)];

    [Fact]
    public void ProviderQueues()
    {
        var model = new StreamQueueModel();
        model.SetProviderQueues(Queues(("main", new JsonObject { ["2"] = Set(2), ["1"] = Set(1) }), ("side", new JsonArray(Set(3)))));
        Assert.Equal(["main", "side"], model.Streams.Select(s => s.Name));
        Assert.Equal(["set:1", "set:2"], Keys(model, "main"));
        Assert.Equal(["set:1", "set:2"], Keys(model, "MAIN"));

        // Removed streams don't come back, unless added again by hand
        model.RemoveStream("side");
        model.SetProviderQueues(Queues(("main", new JsonArray(Set(1))), ("side", new JsonArray(Set(3)))));
        Assert.Equal(["main"], model.Streams.Select(s => s.Name));
        model.AddStream("side");
        Assert.Equal(["set:3"], Keys(model, "side"));

        model.AutoAddStreams = false;
        model.SetProviderQueues(Queues(("main", new JsonArray(Set(1))), ("new", new JsonArray(Set(4)))));
        Assert.Null(model.GetStream("new"));
    }

    [Fact]
    public void Editing()
    {
        var model = new StreamQueueModel();
        model.SetProviderQueues(Queues(("main", new JsonArray(Set(1), Set(2), Set(3)))));

        model.Move("main", "set:3", -2);
        Assert.Equal(["set:3", "set:1", "set:2"], Keys(model, "main"));

        model.Remove("main", "set:1");
        Assert.Equal(["set:3", "set:2"], Keys(model, "main"));

        model.AddStartggSet("main", 9, Set(9), index: 1);
        Assert.Equal(["set:3", "set:9", "set:2"], Keys(model, "main"));
        var custom = model.AddCustomSet("main", "Team A", "Team B", match: "Exhibition")!;
        Assert.Equal(custom, Keys(model, "main")[^1]);
        Assert.Equal("Team B", (string?)model.Queue("main")[^1].Set["team"]!["2"]!["teamName"]);

        // start.gg's queue changes: new sets go after the ones placed by hand, finished ones leave
        model.SetProviderQueues(Queues(("main", new JsonArray(Set(2), Set(3), Set(4)))));
        Assert.Equal(["set:3", "set:9", "set:2", custom, "set:4"], Keys(model, "main"));

        // Added start.gg sets are refreshed and leave once finished
        Assert.Equal(["9"], model.AddedSetIds());
        model.SetAddedSetData(new JsonObject { ["9"] = Set(9, StreamQueueModel.StateCompleted) });
        Assert.DoesNotContain("set:9", Keys(model, "main"));

        model.Remove("main", custom);
        model.ResetOrder("main");
        Assert.Equal(["set:2", "set:3", "set:4"], Keys(model, "main"));
    }

    [Fact]
    public void NextAndFinished()
    {
        var model = new StreamQueueModel();
        model.SetProviderQueues(Queues(("main", new JsonArray(Set(1), Set(2)))));
        var config = model.GetStream("main")!;
        config.Scoreboard = 1;
        Assert.Same(config, model.StreamOfScoreboard(1));
        Assert.Same(config, model.StreamOfScoreboard("1"));
        Assert.Equal("set:1", model.NextEntry("main")!.Key);
        Assert.Equal("set:2", model.NextEntry("main", currentSetId: 1)!.Key);

        model.AddStartggSet("main", 5, Set(5));
        model.SetFinished(5);
        Assert.DoesNotContain("set:5", Keys(model, "main"));
    }

    [Fact]
    public void SaveAndExport()
    {
        var model = new StreamQueueModel();
        model.SetProviderQueues(Queues(("main", new JsonArray(Set(1), Set(2)))));
        model.AddStream("offline");
        model.AddCustomSet("offline", "A", "B");
        model.Move("main", "set:2", -1);
        model.AfterSet = StreamQueueModel.AfterSetLoadNext;

        var copy = StreamQueueModel.FromJson((JsonObject)JsonNode.Parse(model.ToJson().ToJsonString())!);
        copy.SetProviderQueues(Queues(("main", new JsonArray(Set(1), Set(2)))));
        Assert.Equal(["set:2", "set:1"], Keys(copy, "main"));
        Assert.Equal(StreamQueueModel.AfterSetLoadNext, copy.AfterSet);
        Assert.Single(copy.Queue("offline"));

        var exported = copy.Export(new Dictionary<string, JsonNode?> { ["main"] = 2 });
        var main = exported["byName"]!["main"]!.AsArray();
        Assert.Equal([1, 2], main.Select(s => (int)s!["position"]!));
        Assert.True((bool)main[0]!["onStream"]! && !(bool)main[1]!["onStream"]!);
        Assert.True((bool)exported["streams"]![1]!["manual"]!);
        Assert.Equal(["id", "state", "match", "team", "queueKey", "source", "position", "onStream", "eta", "eta_minutes"],
            main[0]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public void Durations()
    {
        var sets = JsonNode.Parse($$"""
            [{"startedAt": 0, "completedAt": {{10 * Min}}, "totalGames": 3},
             {"startedAt": 0, "completedAt": {{12 * Min}}, "totalGames": 3},
             {"startedAt": 0, "completedAt": {{14 * Min}}, "totalGames": 3},
             {"startedAt": 0, "completedAt": {{30 * Min}}, "totalGames": 5},
             {"startedAt": 0, "completedAt": {{5 * Min}}, "totalGames": 3, "dq": true},
             {"startedAt": null, "completedAt": {{5 * Min}}, "totalGames": 3},
             {"startedAt": 0, "completedAt": {{10 * 60 * Min}}, "totalGames": 3}]
            """)!.AsArray();
        // Left out: a DQ, a set with no start, one reported hours later
        var durations = SetDurations.Durations(sets);
        Assert.Equal([10 * Min, 12 * Min, 14 * Min, 30 * Min], durations[SetDurations.All].Order());
        Assert.Equal(12 * Min, SetDurations.SetSeconds(durations, 3));
        // Not enough best of 5s yet: every set's
        Assert.Equal(13 * Min, SetDurations.SetSeconds(durations, 5));
        Assert.Equal(13 * Min, SetDurations.SetSeconds(durations));
        Assert.Null(SetDurations.SetSeconds(new Dictionary<int, List<long>>(), 3));
    }

    [Fact]
    public void EstimateStarts()
    {
        var durations = new Dictionary<int, List<long>> { [SetDurations.All] = [600, 600, 600], [3] = [600, 600, 600], [5] = [1200, 1200, 1200] };
        const int now = 100000;
        var sets = JsonNode.Parse($$"""
            [{"state": 2, "best_of": 3, "started_at": {{now - 4 * Min}}},
             {"state": 1, "best_of": 3},
             {"state": 3, "best_of": 3},
             {"state": 1, "best_of": 5},
             {"state": 1, "best_of": 3}]
            """)!.AsArray();
        var result = SetDurations.EstimateStarts(sets, durations, now);
        // Started 4 minutes ago: 6 minutes left
        Assert.Equal((now - 4 * Min, 0), result[0]);
        Assert.Equal((now + 6 * Min, 6), result[1]);
        // Finished sets have no start time and take no time
        Assert.Equal((null, null), result[2]);
        Assert.Equal((now + 16 * Min, 16), result[3]);
        Assert.Equal((now + 36 * Min, 36), result[4]);
        // Without data, nothing can be told
        Assert.Equal([(null, null)], SetDurations.EstimateStarts([sets[1]], new Dictionary<int, List<long>>(), now));
    }

    [Fact]
    public void Eta()
    {
        var model = new StreamQueueModel();
        model.SetProviderQueues(Queues(("main", JsonNode.Parse("""[{"id": 1, "state": 1, "best_of": 3}, {"id": 2, "state": 1, "best_of": 3}]""")!)));
        var durations = new Dictionary<int, List<long>> { [SetDurations.All] = [600, 600, 600] };
        var exported = model.Export(new Dictionary<string, JsonNode?> { ["main"] = 1 }, durations, 1000);
        var main = exported["byName"]!["main"]!.AsArray();
        // The set on the stream's scoreboard is being played
        Assert.Equal(0, Json.Number(main[0]!["eta_minutes"]));
        Assert.Equal(1, (int?)main[0]!["state"]);
        Assert.Equal(10, Json.Number(main[1]!["eta_minutes"]));
        Assert.Equal(10, Json.Number(exported["average_set_minutes"]));
        // Without durations, no times
        Assert.Null(model.Export()["byName"]!["main"]![1]!["eta"]);
    }
}

// test_scheduler.py: runs never overlap, runs requested while running are folded into one,
// intervals are clamped, and a job finishing on another thread reschedules correctly
public class SchedulerTests
{
    [Fact]
    public void NoOverlapAndRerun()
    {
        using var scheduler = new Scheduler();
        var calls = new List<Action>();
        scheduler.Register("job", calls.Add, 60000);

        scheduler.TriggerNow("job");
        Assert.Single(calls);
        Assert.True(scheduler.IsRunning("job"));
        // Requested twice while running: folded into a single extra run
        scheduler.TriggerNow("job");
        scheduler.TriggerNow("job");
        Assert.Single(calls);

        calls[0]();
        Assert.Equal(2, calls.Count);
        Assert.True(scheduler.IsRunning("job"));
        // A late or repeated done() from the previous run is ignored
        calls[0]();
        Assert.True(scheduler.IsRunning("job"));

        calls[1]();
        Assert.False(scheduler.IsRunning("job"));
        // Not enabled, so nothing is scheduled
        Assert.Null(scheduler.RemainingMs("job"));
    }

    [Fact]
    public async Task StartStopAndInterval()
    {
        using var scheduler = new Scheduler();
        var calls = 0;
        scheduler.Register("job", done =>
        {
            Interlocked.Increment(ref calls);
            done();
        }, 1000, minIntervalMs: 500);

        scheduler.SetInterval("job", 10);
        Assert.Equal(500, scheduler.IntervalMs("job"));

        scheduler.Start("job");
        Assert.Equal(0, calls);
        Assert.True(scheduler.IsEnabled("job"));
        Assert.InRange(scheduler.RemainingMs("job")!.Value, 1, 500);
        // Runs every interval; a busy machine can delay one, so it's waited for, not timed
        Assert.True(SpinWait.SpinUntil(() => calls >= 2, 5000));

        scheduler.Stop("job");
        var stopped = calls;
        Assert.Null(scheduler.RemainingMs("job"));
        await Task.Delay(700);
        Assert.Equal(stopped, calls);

        scheduler.Start("job", runNow: true);
        Assert.Equal(stopped + 1, calls);
        Assert.NotNull(scheduler.RemainingMs("job"));
        scheduler.Stop("job");
    }

    [Fact]
    public void Unregister()
    {
        using var scheduler = new Scheduler();
        var calls = new List<Action>();
        var changed = new List<string>();
        scheduler.JobStateChanged += changed.Add;
        scheduler.Register("job", calls.Add, 1000);
        scheduler.Start("job", runNow: true);
        Assert.True(scheduler.TickActive);
        // Removed while running, with a rerun pending
        scheduler.TriggerNow("job");
        scheduler.Unregister("job");
        Assert.False(scheduler.HasJob("job"));
        changed.Clear();
        calls[0]();
        // Neither the rerun nor the next scheduled run happen
        Assert.Single(calls);
        Assert.Empty(changed);
        Assert.False(scheduler.TickActive);
        // The name can be registered again
        scheduler.Register("job", done => done(), 1000);
        scheduler.Unregister("job");
        scheduler.Unregister("job");
    }

    [Fact]
    public void GroupInterval()
    {
        using var scheduler = new Scheduler();
        foreach (var name in new[] { "a", "b" }) scheduler.Register(name, done => done(), 5000, minIntervalMs: 3000, group: "g");
        scheduler.Register("other", done => done(), 5000);
        scheduler.Start("a");
        scheduler.SetGroupInterval("g", 1000);
        Assert.Equal(3000, scheduler.IntervalMs("a"));
        Assert.Equal(3000, scheduler.IntervalMs("b"));
        Assert.Equal(5000, scheduler.IntervalMs("other"));
        // The running countdown picks up the new interval right away
        Assert.True(scheduler.RemainingMs("a") <= 3000);
        scheduler.Stop("a");
    }

    [Fact]
    public void FailingCallback()
    {
        using var scheduler = new Scheduler();
        scheduler.Register("job", _ => throw new InvalidOperationException("expected"), 1000);
        scheduler.Start("job", runNow: true);
        Assert.False(scheduler.IsRunning("job"));
        Assert.NotNull(scheduler.RemainingMs("job"));
        scheduler.Stop("job");
    }

    [Fact]
    public async Task FinishedOnAnotherThread()
    {
        using var scheduler = new Scheduler();
        var results = new List<int>();
        var finished = new TaskCompletionSource();
        scheduler.Register("job", done => Task.Run(async () =>
        {
            await Task.Delay(100);
            lock (results) results.Add(42);
            done();
            finished.SetResult();
        }), 60000);
        scheduler.Start("job", runNow: true);
        Assert.True(scheduler.IsRunning("job"));
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([42], results);
        Assert.False(scheduler.IsRunning("job"));
        Assert.NotNull(scheduler.RemainingMs("job"));
        scheduler.Stop("job");
    }
}

// test_game_report.py: the games of a scoreboard's set and what's reported to start.gg
public class GameReportTests
{
    static List<int?> Winners(GameReport report) => [.. report.Games.Select(g => g.Winner)];
    static readonly Dictionary<string, long> CharacterIds = new() { ["Mario"] = 1302, ["Fox"] = 1279 };
    static long? CharacterId(string c) => CharacterIds.TryGetValue(c, out var id) ? id : null;
    static long? StageId(string s) => s == "battlefield" ? 311 : null;

    [Fact]
    public void ScoreSync()
    {
        var report = new GameReport();
        report.SetBestOf(5);
        Assert.Equal(5, report.Games.Count);

        report.SetScore(1, 2);
        report.SetScore(2, 1);
        Assert.Equal((2, 1), report.Score());
        Assert.Equal([1, 1, 2, null, null], Winners(report));

        // Lowering a score removes the team's last win
        report.SetScore(1, 1);
        Assert.Equal([1, null, 2, null, null], Winners(report));
        Assert.Equal(1, report.CurrentGameIndex());

        // Draws are kept and don't count
        report.SetWinner(1, GameReport.Draw);
        Assert.Equal((1, 1), report.Score());
        report.SetScore(2, 2);
        Assert.Equal([1, GameReport.Draw, 2, 2, null], Winners(report));

        // Fewer games shown keeps the ones played
        report.SetBestOf(3);
        Assert.Equal(4, report.Games.Count);
        report.SetBestOf(7);
        Assert.Equal(7, report.Games.Count);
    }

    [Fact]
    public void ScoreAfter()
    {
        var report = new GameReport();
        report.SetBestOf(5);
        int[] winners = [1, GameReport.Draw, 2, 2];
        for (var i = 0; i < winners.Length; i++) report.SetWinner(i, winners[i]);
        Assert.Equal([(1, 0), (1, 0), (1, 1), (1, 2), null], Enumerable.Range(0, 5).Select(report.ScoreAfter));
        Assert.Null(report.ScoreAfter(9));
        // Swapping the teams flips it
        report.Swap();
        Assert.Equal((2, 1), report.ScoreAfter(3));
    }

    [Fact]
    public void Swap()
    {
        var report = new GameReport();
        report.SetBestOf(3);
        report.SetWinner(0, 1);
        report.SetCharacters(0, 1, ["Mario"]);
        report.SetCharacters(0, 2, ["Fox"]);
        report.Swap();
        Assert.Equal(2, report.Games[0].Winner);
        Assert.Equal(["Fox"], report.Games[0].Characters[1]);
        Assert.Equal(["Mario"], report.Games[0].Characters[2]);
    }

    [Fact]
    public void GameData()
    {
        var report = new GameReport();
        report.SetBestOf(3);
        report.SetWinner(0, 1);
        report.SetStage(0, "battlefield");
        report.SetCharacters(0, 1, ["Mario"]);
        report.SetCharacters(0, 2, ["Fox", null]);
        report.SetWinner(1, GameReport.Draw);
        report.SetWinner(2, 2);

        var data = GameReport.BuildGameData(report, ["e1", "e2"], false, CharacterId, StageId);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            [{"gameNum": 1, "winnerId": "e1", "stageId": "311",
              "selections": [{"entrantId": "e1", "characterId": 1302}, {"entrantId": "e2", "characterId": 1279}]},
             {"gameNum": 3, "winnerId": "e2"}]
            """), data), data.ToJsonString());
        Assert.Null(GameReport.SetWinnerEntrant(report, ["e1", "e2"], false));

        // Teams swapped on the scoreboard: team 1 is start.gg's second slot
        data = GameReport.BuildGameData(report, ["e1", "e2"], true, CharacterId, StageId);
        Assert.Equal("e2", (string?)data[0]!["winnerId"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"entrantId": "e2", "characterId": 1302}"""), data[0]!["selections"]![0]));

        report.SetWinner(1, 1);
        Assert.Equal("e1", GameReport.SetWinnerEntrant(report, ["e1", "e2"], false));
        Assert.Equal("e2", GameReport.SetWinnerEntrant(report, ["e1", "e2"], true));
    }

    [Fact]
    public void FromProvider()
    {
        var report = new GameReport();
        report.SetBestOf(5);
        report.SetFromProvider(JsonNode.Parse("""
            [{"winner": 0, "stage": "fd", "characters": [["Mario"], ["Fox"]]},
             {"winner": 1, "stage": null, "characters": [[], []]}]
            """)!.AsArray(), swapped: true);
        Assert.Equal(2, report.Games[0].Winner);
        Assert.Equal(["Fox"], report.Games[0].Characters[1]);
        Assert.Equal(["Mario"], report.Games[0].Characters[2]);
        Assert.Equal((1, 1), report.Score());
        Assert.Equal(5, report.Games.Count);

        var copy = GameReport.FromJson((JsonObject)JsonNode.Parse(report.ToJson().ToJsonString())!);
        Assert.True(JsonNode.DeepEquals(report.ToJson(), copy.ToJson()));
        Assert.Equal("fd", copy.Games[0].Stage);
    }
}

// test_web_reporting.py, its store parts: the sets read from start.gg, the results players submit
// from a reporting station, their approval and the file they're kept in
public class ReportingStoreTests
{
    static JsonObject Node(int id, int state = 1, string?[]? entrants = null, double updatedAt = 100, JsonArray? games = null,
        JsonObject? station = null)
    {
        var node = new JsonObject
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
            ["event"] = new JsonObject { ["slug"] = "tournament/test/event/singles" },
        };
        if (games is not null) node["games"] = games;
        if (station is not null) node["station"] = station;
        return node;
    }

    static JsonArray Games(int?[] winners, bool characters = false) => new([.. winners.Select(w => (JsonNode?)new JsonObject
    {
        ["winner"] = w,
        ["stage"] = characters ? "bf" : null,
        ["characters"] = characters ? JsonNode.Parse("""{"1": ["Mario"], "2": ["Fox"]}""") : new JsonObject(),
    })]);

    static void Equal(string expected, JsonNode? actual) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual?.ToJsonString());

    [Fact]
    public void ParseSets()
    {
        var set = ParseSet(Node(5, state: 6, station: new JsonObject { ["id"] = 3, ["number"] = 12 }));
        Assert.Equal("5", (string?)set["id"]);
        Assert.Equal(Called, (int?)set["state"]);
        Equal("""[{"id": "e1", "name": "Player e1"}, {"id": "e2", "name": "Player e2"}]""", set["entrants"]);
        Equal("""{"id": "3", "number": 12}""", set["station"]);
        Assert.Null(set["stream"]);
        Assert.Equal("Pools", (string?)set["phase"]);
        Assert.Equal("A1", (string?)set["phaseGroup"]);
        Assert.True(IsOpen(set));
        // A player still to come
        var waiting = ParseSet(Node(6, entrants: ["e1", null]));
        Equal("""{"id": null, "name": ""}""", waiting["entrants"]![1]);
        Assert.False(IsOpen(waiting));
        Assert.False(IsOpen(ParseSet(Node(7, state: Completed))));
        Assert.Equal("Player e1 vs Player e2", SetName(set));
    }

    [Fact]
    public void NormalizedGames()
    {
        var games = NormalizeGames(JsonNode.Parse("""
            [{"winner": "1", "stage": "bf", "characters": {"1": ["Mario", ""], "2": ["Fox"]}},
             {"winner": 7, "characters": null},
             {"winner": 2},
             {"winner": null},
             "junk"]
            """));
        Equal("""
            [{"winner": 1, "stage": "bf", "characters": {"1": ["Mario"], "2": ["Fox"]}},
             {"winner": null, "stage": null, "characters": {"1": [], "2": []}},
             {"winner": 2, "stage": null, "characters": {"1": [], "2": []}}]
            """, games);
        Equal("[1, 1]", Score(games));
        Assert.Null(WinnerTeam(games));
        Assert.Throws<ArgumentException>(() => NormalizeGames("2-0"));
    }

    [Fact]
    public void ReportVariables()
    {
        var set = ParseSet(Node(5));
        var games = NormalizeGames(Games([1, 2, 1], characters: true));
        var characters = new Dictionary<string, long> { ["Mario"] = 1302, ["Fox"] = 1279 };
        long? CharacterId(string c) => characters.TryGetValue(c, out var id) ? id : null;
        var variables = Variables(set, games, true, CharacterId, s => s == "bf" ? 311 : null);
        Assert.Equal("e1", (string?)variables["winnerId"]);
        Equal("""
            {"gameNum": 2, "winnerId": "e2", "stageId": "311",
             "selections": [{"entrantId": "e1", "characterId": 1302}, {"entrantId": "e2", "characterId": 1279}]}
            """, variables["gameData"]![1]);
        Assert.False(Variables(set, games, false).ContainsKey("winnerId"));
        Equal("""{"winnerId": "e2"}""", DQVariables(set, 2));
    }

    [Fact]
    public void ProviderGamesOfASet()
    {
        var node = Node(5, games: JsonNode.Parse("""
            [{"orderNum": 2, "winnerId": "e2", "stage": null, "selections": [{"entrant": {"id": "e2"}, "selectionValue": 9}]},
             {"orderNum": 1, "winnerId": "e1", "stage": {"id": 311}, "selections": [{"entrant": {"id": "e1"}, "selectionValue": 1302}]}]
            """)!.AsArray());
        var games = ProviderGames(node, ["e1", "e2"], id => Json.Number(id) == 311 ? "bf" : null, id => throw new KeyNotFoundException());
        Equal("""
            [{"winner": 1, "stage": "bf", "characters": {"1": [], "2": []}},
             {"winner": 2, "stage": null, "characters": {"1": [], "2": []}}]
            """, games);
    }

    [Fact]
    public void SubmitAndApprove()
    {
        using var dir = new TempDir();
        var now = 1000.0;
        var store = new ReportingStore(Path.Combine(dir.Path, "web_reporting.json"), () => now);
        var set = ParseSet(Node(1, state: InProgress));
        var first = store.Add(set, Games([1, 1]));
        var second = store.Add(set, Games([2, 2]), station: "Setup 5", submitter: "Tweek", address: "10.0.0.9");
        Assert.Equal("Setup 5", (string?)second["station"]);
        Assert.Equal("10.0.0.9", (string?)second["address"]);
        Equal("[0, 2]", second["score"]);
        Assert.Equal(2, (int?)second["winner"]);
        Assert.Equal(2, store.PendingCount());
        Assert.Equal(new Dictionary<string, int> { ["1"] = 2 }, store.PendingBySet());
        // Both results for the same set: each a duplicate
        Assert.Equal([ConflictDuplicate], Conflicts(first, set, 2));
        Assert.Empty(Conflicts(first, set));

        // Reported on start.gg meanwhile
        now += 60;
        var completed = ParseSet(Node(1, state: Completed, updatedAt: now));
        Assert.Equal([ConflictCompleted], Conflicts(first, completed));
        Assert.Equal([ConflictUpdated], Conflicts(first, ParseSet(Node(1, state: Called, updatedAt: now))));
        // Players changed on start.gg
        Assert.Equal([ConflictEntrants], Conflicts(first, ParseSet(Node(1, state: InProgress, entrants: ["e1", "e9"]))));
        Assert.Equal([ConflictMissing], Conflicts(first, null));

        // Approved, edited: the other result for the set is superseded
        var approved = store.Resolve((string)second["id"]!, Approved, games: Games([2, 1, 2]))!;
        Assert.Equal(Approved, (string?)approved["status"]);
        Equal("[1, 2]", approved["score"]);
        Assert.True(JsonNode.DeepEquals(NormalizeGames(Games([2, 2])), approved["originalGames"]));
        Assert.Equal(now, Json.Number(approved["resolvedAt"]));
        Assert.Equal(Superseded, (string?)store.Get((string)first["id"]!)!["status"]);
        // Can't be resolved twice
        Assert.Null(store.Resolve((string)second["id"]!, Rejected));
        Assert.Equal(["approved", "submitted", "submitted"], store.Log().Select(e => (string?)e["action"]));
        Assert.Equal("Setup 5", (string?)store.Log()[0]["submitter"]);

        // Rejected with a message
        var third = store.Add(set, Games([1, 1]));
        Assert.Equal("wrong players", (string?)store.Resolve((string)third["id"]!, Rejected, message: "wrong players")!["message"]);
        // Reported from the Admin page: pending results are dropped
        store.Add(set, Games([1, 1]));
        Assert.Equal(1, store.SupersedePending("1"));
        Assert.Equal(0, store.PendingCount());
    }

    [Fact]
    public void Persistence()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "user_data", "web_reporting.json");
        var id = (string)new ReportingStore(path).Add(ParseSet(Node(1)), Games([1, 1]), submitter: "Tweek")["id"]!;
        var store = new ReportingStore(path);
        Assert.Equal("Tweek", (string?)store.Get(id)!["submitter"]);
        Assert.Equal(new Dictionary<string, int> { ["1"] = 1 }, store.PendingBySet());
        Assert.Equal("submitted", (string?)store.Log()[0]["action"]);
        // Written like Python's orjson with OPT_INDENT_2
        Assert.StartsWith("{\n  \"submissions\": [", File.ReadAllText(path).ReplaceLineEndings("\n"));

        // A broken file is put aside, not lost
        File.WriteAllText(path, "{not json");
        store = new ReportingStore(path);
        Assert.Empty(store.Submissions());
        Assert.True(File.Exists(path + ".broken"));
    }
}
