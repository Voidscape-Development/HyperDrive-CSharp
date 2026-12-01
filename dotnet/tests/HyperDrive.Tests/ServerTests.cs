using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Help;
using HyperDrive.Core.Players;
using HyperDrive.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Tests;

/// <summary>Records the actions called, as "Name(args)", with 2 scoreboards.</summary>
public class Recorder : DispatchProxy
{
    public readonly List<string> Calls = [];

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "get_ScoreboardCount") return 2;
        lock (Calls)
            Calls.Add($"{method.Name}({string.Join(", ", args!.Select(a => a is JsonNode n ? n.ToJsonString() : a?.ToString() ?? "null"))})");
        return method.Name == "GetGames" ? new Reply(new JsonObject { ["x"] = 1 }, 201) : "OK";
    }
}

/// <summary>A server on a free port, with recorded actions.</summary>
public sealed class ServerFixture : IAsyncDisposable
{
    readonly TempDir _dir = new();
    public readonly SettingsManager Settings;
    public readonly StateManager State;
    public readonly PlayerDb Players;
    public readonly HyperDriveServer Server;
    public readonly IWebActions Actions = DispatchProxy.Create<IWebActions, Recorder>();
    public readonly HttpClient Http;
    public List<string> Calls => ((Recorder)(object)Actions).Calls;

    ServerFixture()
    {
        Settings = new SettingsManager(Path.Combine(_dir.Path, "user_data", "settings.json"));
        Settings.Load();
        State = new StateManager(_dir.Path, Settings) { SaveDebounce = TimeSpan.Zero };
        Players = new PlayerDb(_dir.Path, Settings);
        Server = new HyperDriveServer(new ServerServices(_dir.Path, State, Settings, Actions,
            NotMigrated.Create<IDashboardActions>(), NotMigrated.Create<IReporting>(), NotMigrated.Create<IWiki>(),
            new InlineDispatcher(), Players), "http://127.0.0.1:0");
        Http = new HttpClient();
    }

    public static async Task<ServerFixture> Start()
    {
        var fixture = new ServerFixture();
        await fixture.Server.StartAsync();
        fixture.Http.BaseAddress = new Uri(fixture.Server.Addresses.First());
        return fixture;
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await Server.StopAsync();
        await Server.DisposeAsync();
        _dir.Dispose();
    }
}

public class ServerTests
{
    /// <summary>Every route and event clients use (test/fixtures/web_server_surface.json, kept
    /// by the Python server's tests) is there, and answered with the same events.</summary>
    [Fact]
    public async Task HasThePythonServersSurface()
    {
        await using var f = await ServerFixture.Start();
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "web_server_surface.json")))!;
        var routes = f.Server.Routes.Select(r => System.Text.RegularExpressions.Regex.Replace(r, @"{\*\*(\w+)}", "{$1:path}")).ToHashSet();
        if (routes.Contains("GET /admin/{path:path}")) routes.Add("MOUNT /admin");
        Assert.Equal([], expected["routes"]!.AsArray().Select(r => (string)r!).Where(r => !routes.Contains(r)).ToArray());
        Assert.Equal([], expected["events"]!.AsArray().Select(e => (string)e!).Except(f.Server.Socket.Events).ToArray());
        foreach (var (socket, replies) in expected["replies"]!.AsObject())
            Assert.Equal(replies!.AsArray().Select(r => (string)r!), ActionRegistry.Actions.Single(a => a.Socket == socket).ReplyEvents);
    }

    [Theory]
    [InlineData("GET", "/scoreboard2-team1-scoreup", null, "TeamScoreup(2, 1)")]
    [InlineData("POST", "/scoreboard1-load-set?set=5&no-mains", null, "LoadSet(1, \"5\", True)")]
    [InlineData("GET", "/scoreboard1-set?best-of=5&losers=false&phase=Top%208", null, "SetRoute(1, 5, \"Top 8\", null, null, null, False, null)")]
    [InlineData("POST", "/scoreboard1-update-team-2-3", "{\"name\":\"x\"}", "SetTeamData(1, 2, 3, {\"name\":\"x\"})")]
    [InlineData("GET", "/scoreboard1-team2-color-ff0000", null, "TeamColor(1, 2, #ff0000)")]
    [InlineData("GET", "/scoreboard1-stats-last-sets-both", null, "StatsLastSets(1, \"both\")")]
    [InlineData("GET", "/scoreboard2-load-player-from-tag-1-2?tag=a%26amp%3Bb", null, "LoadPlayerFromTag(2, a&b, 1, 2, False)")]
    [InlineData("POST", "/score", "{\"scoreboard\":2,\"team1score\":1}", "PostScore(2, {\"scoreboard\":2,\"team1score\":1})")]
    [InlineData("POST", "/stage_strike_rps_win?scoreboard=2&team=1", "{\"winner\":0}", "RpsWin(0, 2, \"1\")")]
    [InlineData("GET", "/bracket-focus/next-round?channel=c", null, "BracketFocusSet({\"move\":1}, \"c\")")]
    [InlineData("GET", "/display/all/show", null, "DisplayAll(\"show\")")]
    [InlineData("GET", "/display/group/g", null, "Display(\"kind\", \"g\", null)")]
    [InlineData("GET", "/get-match-12", null, "GetMatch(12)")]
    [InlineData("POST", "/dashboard-api/game", "{\"codename\":\"ssbu\"}", "SetGame({\"codename\":\"ssbu\"})")]
    public async Task RoutesToTheActions(string method, string path, string? body, string call)
    {
        await using var f = await ServerFixture.Start();
        var response = await f.Http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
            { Content = body is null ? null : new StringContent(body) });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("OK", await response.Content.ReadAsStringAsync());
        Assert.Equal([call.Replace("\"kind\"", "\"group\"")], f.Calls);
    }

    [Theory]
    [InlineData("/scoreboard3-get", 404, "Scoreboard 3 not found")]
    [InlineData("/scoreboard1-team3-scoreup", 400, "team must be 1 or 2")]
    [InlineData("/get-match-1.5", 400, "1.5 is not a whole number")]
    [InlineData("/games", 201, "{\"x\":1}")]
    [InlineData("/bracket-focus/nope", 404, "Unknown action")]
    [InlineData("/user_data/settings.json", 403, "Not allowed")]
    [InlineData("/user_data/x/../SETTINGS.json.tmp", 403, "Not allowed")]
    [InlineData("/dashboard-api/status", 501, "NOT_MIGRATED: Status isn't available in the C# server yet")]
    public async Task Answers(string path, int status, string text)
    {
        await using var f = await ServerFixture.Start();
        var response = await f.Http.GetAsync(path);
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Equal(text, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ServesTheState()
    {
        await using var f = await ServerFixture.Start();
        f.State.Set("a", 1);
        Assert.Equal("""{"state":{"a":1},"delta_index":1}""", await f.Http.GetStringAsync("/program-state"));
    }

    [Fact]
    public async Task LocksTheDashboardWithItsPin()
    {
        await using var f = await ServerFixture.Start();
        f.Settings.Set("general.dashboard_pin", "1234");
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Http.GetAsync("/dashboard-api/status")).StatusCode);
        Assert.Equal("""{"pinRequired":true,"unlocked":false}""", await f.Http.GetStringAsync("/dashboard-api/session"));
        var wrong = await f.Http.PostAsync("/dashboard-api/unlock", new StringContent("""{"pin":"1"}"""));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        // The tokens Python makes, so browsers stay unlocked
        var right = await f.Http.PostAsync("/dashboard-api/unlock", new StringContent("""{"pin":" 1234 "}"""));
        Assert.Equal("""{"token":"WFCRlc0NrIzBqMjZngPk9vH2TmHPnR0o_zWRocbbERQ"}""", await right.Content.ReadAsStringAsync());
        f.Http.DefaultRequestHeaders.Add("X-Dashboard-Token", "WFCRlc0NrIzBqMjZngPk9vH2TmHPnR0o_zWRocbbERQ");
        Assert.Equal(HttpStatusCode.NotImplemented, (await f.Http.GetAsync("/dashboard-api/status")).StatusCode);

        f.Settings.Set("web_reporting.station_pin", 1234);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Http.GetAsync("/reporting-api/sets")).StatusCode);
        var station = await f.Http.PostAsync("/reporting-api/unlock", new StringContent("""{"pin":1234}"""));
        Assert.Equal("""{"token":"vz4Zw8hlfB6okCohQ97K54IzfxDgdt7BCTCMQ6MseGY"}""", await station.Content.ReadAsStringAsync());

        for (var i = 0; i < 5; i++) await f.Http.PostAsync("/dashboard-api/unlock", new StringContent("{}"));
        var locked = await f.Http.PostAsync("/dashboard-api/unlock", new StringContent("""{"pin":"1234"}"""));
        Assert.Equal((HttpStatusCode)429, locked.StatusCode);
    }
}

/// <summary>A socket.io client speaking the protocol by hand.</summary>
sealed class RawClient : IAsyncDisposable
{
    readonly ClientWebSocket _ws = new();
    public bool AnswerPings = true;

    public static async Task<RawClient> Connect(Uri server, string? auth = null)
    {
        var client = new RawClient();
        await client._ws.ConnectAsync(new Uri($"ws://{server.Authority}/socket.io/?EIO=4&transport=websocket"), default);
        Assert.StartsWith("0{\"sid\":", await client.Next());
        await client.Send("40" + auth);
        Assert.Matches("^40{\"sid\":\"[^\"]+\"}$", await client.Next());
        return client;
    }

    public Task Send(string packet) => _ws.SendAsync(Encoding.UTF8.GetBytes(packet), WebSocketMessageType.Text, true, default);

    /// <summary>The next packet other than a ping; null once closed.</summary>
    public async Task<string?> Next()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var buffer = new byte[1 << 16];
            WebSocketReceiveResult result;
            try { result = await _ws.ReceiveAsync(buffer, timeout.Token); }
            catch (WebSocketException) { return null; } // Dropped
            if (result.MessageType == WebSocketMessageType.Close) return null;
            var packet = Encoding.UTF8.GetString(buffer, 0, result.Count);
            if (packet != "2") return packet;
            if (AnswerPings) await Send("3");
        }
    }

    public ValueTask DisposeAsync()
    {
        _ws.Dispose();
        return ValueTask.CompletedTask;
    }
}

public class SocketIoTests
{
    [Fact]
    public async Task FollowsTheStateProtocol()
    {
        await using var f = await ServerFixture.Start();
        f.State.Set("game.name", "G");
        f.State.Set("score.1", 0);
        await using var all = await RawClient.Connect(f.Http.BaseAddress!);
        await using var game = await RawClient.Connect(f.Http.BaseAddress!, """{"state_keys":["game"]}""");
        Assert.Equal("""42["program_state",{"state":{"game":{"name":"G"},"score":{"1":0}},"delta_index":2}]""", await all.Next());
        Assert.Equal("""42["program_state",{"state":{"game":{"name":"G"}},"delta_index":2}]""", await game.Next());

        f.State.Set("score.1", 1);
        Assert.Equal("""42["program_state_update",{"delta_index":3,"delta":[{"path":["score","1"],"action":"values_changed","value":1}]}]""", await all.Next());
        // Every update, with only the keys subscribed to, so the numbers stay one by one
        Assert.Equal("""42["program_state_update",{"delta_index":3,"delta":[]}]""", await game.Next());

        // Asking for the whole state
        await game.Send("""42["program_state",{}]""");
        Assert.Equal("""42["program_state",{"state":{"game":{"name":"G"}},"delta_index":3}]""", await game.Next());
    }

    [Fact]
    public async Task RunsActionsAndAcknowledges()
    {
        await using var f = await ServerFixture.Start();
        await using var client = await RawClient.Connect(f.Http.BaseAddress!);
        await client.Next(); // program_state

        await client.Send("""4212["games",{}]""");
        Assert.Equal("""42["games",{"x":1},201]""", await client.Next());
        Assert.Equal("""4312[{"x":1},201]""", await client.Next());

        // Messages as JSON text too, and errors with their status
        await client.Send("""42["team_scoreup","{\"scoreboardNumber\":2,\"team\":2}"]""");
        Assert.Equal("""42["team_scoreup","OK"]""", await client.Next());
        await client.Send("""42["team_scoreup",{"scoreboardNumber":5,"team":1}]""");
        Assert.Equal("""42["team_scoreup",{"error":"Scoreboard 5 not found","status":404}]""", await client.Next());
        await client.Send("""42["current_game"]""");
        Assert.Equal("""42["current_game","OK"]""", await client.Next());
        Assert.Equal("""42["get_current_game","OK"]""", await client.Next());
        await client.Send("""42["display",{"group":"g","action":"hide"}]""");
        Assert.Equal("""42["display","OK"]""", await client.Next());
        Assert.Equal(["GetGames()", "TeamScoreup(2, 2)", "GetCurrentGame()", "Display(\"group\", \"g\", \"hide\")"], f.Calls);

        f.Server.BroadcastAction("get_current_game");
        Assert.Equal("""42["current_game","OK"]""", await client.Next());
    }

    [Fact]
    public async Task DropsClientsThatDontAnswerPings()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        var io = new SocketIoServer(NullLogger.Instance) { PingInterval = TimeSpan.FromMilliseconds(500) };
        app.UseWebSockets();
        app.Map("/socket.io/", c => io.Handle(c, app.Lifetime.ApplicationStopping));
        await app.StartAsync();
        var gone = 0;
        io.Disconnected += _ => gone++;

        await using var client = await RawClient.Connect(new Uri(app.Urls.First()));
        var next = client.Next(); // Answers the pings meanwhile
        await Task.Delay(1600);
        Assert.Single(io.Clients);
        client.AnswerPings = false;
        Assert.Null(await next);
        Assert.True(SpinWait.SpinUntil(() => !io.Clients.Any() && gone == 1, 2000));
        await app.StopAsync();
    }
}
