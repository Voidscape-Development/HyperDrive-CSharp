using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dock.Model.Core;
using HyperDrive.App.Panels;
using HyperDrive.App.Services;
using HyperDrive.App.Views;
using HyperDrive.Core.Reporting;
using HyperDrive.Core.Tournament;
using HyperDrive.Server;

namespace HyperDrive.App.Tests;

/// <summary>A scoreboard that keeps what it's asked to do.</summary>
public sealed class QueueScoreboard(int number) : IScoreboard
{
    public int Number => number;
    public GameReport Games => null!;
    public List<JsonObject> Selected { get; } = [];
    public List<string> Calls { get; } = [];
    public event Action<JsonNode?>? SetFinished;
    public event Action? NewSetLoaded;

    public void NewSetSelected(JsonObject data) => Selected.Add(data);
    public void StopAutoUpdate(bool clearVariables = false) => Calls.Add($"StopAutoUpdate({clearVariables})");
    public void CommandClearAll() => Calls.Add("CommandClearAll");
    public void ClearScore() => Calls.Add("ClearScore");
    public void ChangeSetData(JsonObject data) => Calls.Add(data.ToJsonString());
    public void Finish(JsonNode? setId) => SetFinished?.Invoke(setId);
    public void Loaded() => NewSetLoaded?.Invoke();
    // What the stage strike uses: not the stream queue's
    public void GamesEdited() { }
    public bool TeamsSwapped => false;
    public int PlayersPerTeam => 1;
    public int CharactersPerPlayer => 1;
    public void SetScore(int team1, int team2) { }
}

// The stream queue panel's part of test_stream_queue.py and test_stream_queue_refresh.py: loading
// sets into scoreboards, what's exported, the web actions and the panel (the model and its updates
// are Core's, tested in HyperDrive.Tests)
public class StreamQueueTests
{
    static JsonObject Set(int id, string p1, string p2, int state = 1, string match = "Winners Final", int? station = null) => new()
    {
        ["id"] = id, ["state"] = state, ["phase"] = "Top 8", ["match"] = match, ["best_of"] = 3, ["station"] = station,
        ["team"] = new JsonObject
        {
            ["1"] = new JsonObject { ["player"] = new JsonObject { ["1"] = new JsonObject { ["mergedName"] = p1, ["name"] = p1 } } },
            ["2"] = new JsonObject { ["player"] = new JsonObject { ["1"] = new JsonObject { ["mergedName"] = p2, ["name"] = p2 } } },
        },
    };

    static (AppServices App, StreamQueueController Queue, List<QueueScoreboard> Boards) Setup(TestRoot root)
    {
        var app = root.Services();
        var boards = new List<QueueScoreboard>();
        app.Scoreboards.Create = n =>
        {
            var board = new QueueScoreboard(n);
            boards.Add(board);
            return board;
        };
        app.Scoreboards.SetAmount(2);
        var queue = app.WebActions.StreamQueueController;
        queue.Model.SetProviderQueues(new JsonObject
        {
            ["main"] = new JsonArray(Set(1, "Alpha", "Bravo", state: 2, station: 1), Set(2, "Charlie", "Delta"), Set(3, "Echo", "Foxtrot", match: "Losers Final")),
            ["side"] = new JsonArray(Set(4, "Golf", "Hotel", station: 2)),
        });
        queue.Update(save: false);
        return (app, queue, boards);
    }

    static List<string> Keys(StreamQueueController queue, string name) => [.. queue.Model.Queue(name).Select(e => e.Key)];

    [AvaloniaFact]
    public void LoadsSetsIntoScoreboards()
    {
        using var root = new TestRoot();
        var (app, queue, boards) = Setup(root);

        // A scoreboard shows one stream
        Assert.True(queue.SetScoreboard("main", 1));
        Assert.True(queue.SetScoreboard("side", 1));
        Assert.Null(queue.Model.GetStream("main")!.Scoreboard);
        queue.SetScoreboard("main", 1);
        Assert.Null(queue.Model.GetStream("side")!.Scoreboard);
        Assert.Equal(1, (int)app.Settings.Get("stream_queue.streams")![0]!["scoreboard"]!);

        // The next set: the first one, then the one after the set on the scoreboard
        queue.LoadNext("main").Wait();
        Assert.Equal("""{"id":1,"auto_update":"set"}""", boards[0].Selected.Single().ToJsonString());
        app.State.Set("score.1.set_id", 1);
        queue.LoadNext("main").Wait();
        Assert.Equal(2, (int)boards[0].Selected[^1]["id"]!);
        Assert.Equal(1, (int)queue.OnStream()["main"]!);

        // A set typed in by hand: only its names
        var key = queue.Model.AddCustomSet("side", "Ivy", "Juliet", match: "Exhibition");
        queue.LoadEntry(queue.Model.Queue("side").Single(e => e.Key == key), 2);
        Assert.Empty(boards[1].Selected);
        Assert.Equal(["StopAutoUpdate(True)", "CommandClearAll", "ClearScore",
            """{"team":1,"player":1,"data":{"gamerTag":"Ivy"}}""", """{"team":2,"player":1,"data":{"gamerTag":"Juliet"}}""",
            """{"round_name":"Exhibition"}"""], boards[1].Calls);

        // A scoreboard removed isn't linked anymore
        queue.SetScoreboard("side", 2);
        app.Scoreboards.SetAmount(1);
        Assert.Null(queue.Model.GetStream("side")!.Scoreboard);
    }

    [AvaloniaFact]
    public void AfterASet()
    {
        using var root = new TestRoot();
        var (app, queue, boards) = Setup(root);
        queue.SetScoreboard("main", 1);
        app.State.Set("score.1.set_id", 1);

        queue.SetAfterSet(StreamQueueModel.AfterSetNothing);
        boards[0].Finish(1);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(boards[0].Selected);

        queue.SetAfterSet(StreamQueueModel.AfterSetLoadNext);
        boards[0].Finish(1);
        Assert.Equal(2, (int)boards[0].Selected.Single()["id"]!);

        // Asked first: loaded once the user says yes
        var answers = new Queue<bool>([false, true]);
        var asked = new List<string>();
        queue.Confirm = (_, text) =>
        {
            asked.Add(text);
            return Task.FromResult(answers.Dequeue());
        };
        queue.SetAfterSet(StreamQueueModel.AfterSetAsk);
        boards[0].Finish(1);
        Dispatcher.UIThread.RunJobs();
        Assert.Single(boards[0].Selected);
        Assert.Equal("Load Charlie vs Delta into Scoreboard 1?", asked.Single());
        boards[0].Finish(1);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, boards[0].Selected.Count);

        // A set added by hand leaves the queue once it's over
        queue.Model.AddStartggSet("side", 9, Set(9, "Kilo", "Lima"));
        boards[1].Finish(9);
        Assert.DoesNotContain("set:9", Keys(queue, "side"));
        Assert.Equal("ask", (string?)app.Settings.Get("stream_queue.afterSet"));
    }

    [AvaloniaFact]
    public void Exports()
    {
        using var root = new TestRoot();
        var (app, queue, boards) = Setup(root);
        app.Settings.Set("twitch_username", "main");
        queue.SetScoreboard("main", 1);
        app.State.Set("score.1.set_id", 2);
        boards[0].Loaded();
        Dispatcher.UIThread.RunJobs();

        var state = (JsonObject)app.State.Get("stream_queue")!;
        Assert.Equal(["streams", "byName", "lastUpdated", "average_set_minutes", "currentStream", "stale"], state.Select(p => p.Key));
        Assert.Equal("main", (string?)state["currentStream"]);
        Assert.False((bool)state["stale"]!);
        var main = (JsonArray)state["byName"]!["main"]!;
        Assert.Equal([false, true, false], main.Select(s => (bool)s!["onStream"]!));
        Assert.Equal(["set:1", "set:2", "set:3"], main.Select(s => (string)s!["queueKey"]!));
        Assert.Equal(1, (int)state["streams"]![0]!["scoreboard"]!);
        Assert.True(JsonNode.DeepEquals(state, (JsonNode)app.WebActions.StreamQueue()!));

        // Saved, and loaded again after a restart (start.gg's queues come with the next update)
        queue.Model.Move("main", "set:3", -2);
        queue.Update();
        var again = new StreamQueueController(new AppServices(root.Path).Also(a => a.Load()));
        Assert.Equal(["main", "side"], again.Model.Streams.Select(s => s.Name));
        Assert.Equal(["set:3", "set:1", "set:2"], again.Model.GetStream("main")!.Order);

        Assert.Equal("Alpha vs Bravo", StreamQueueController.SetTitle(Set(1, "Alpha", "Bravo")));
        Assert.Equal("TBD vs TBD", StreamQueueController.SetTitle([]));
        Assert.Equal("In progress", StreamQueueController.StateText(new JsonObject { ["state"] = 2 }));
        Assert.Equal("Now", StreamQueueController.EtaText(1000, 0));
        Assert.StartsWith("~5 min (", StreamQueueController.EtaText(1000, 5));
        Assert.Equal("", StreamQueueController.EtaText(null, null));
    }

    [AvaloniaFact]
    public void WebActions()
    {
        using var root = new TestRoot();
        var (app, queue, boards) = Setup(root);
        var web = app.WebActions;
        var dashboard = app.DashboardActions;

        Assert.Equal(new Reply("NO_STREAM", 404), web.StreamQueueLoadNext("nope", null));
        Assert.Equal(new Reply("NO_SCOREBOARD", 409), web.StreamQueueLoadNext("main", null));
        // By scoreboard (1 without one): the stream linked to it
        Assert.Equal(new Reply("NO_STREAM", 404), web.StreamQueueLoadNext(null, null));
        Assert.Equal("OK", dashboard.StreamQueueSetScoreboard("main", "1"));
        Assert.Equal("OK", web.StreamQueueLoadNext(null, "1"));
        Assert.Equal(1, (int)boards[0].Selected.Single()["id"]!);
        Assert.Equal("OK", web.StreamQueueRefresh());

        // Options
        Assert.Equal("OK", dashboard.StreamQueueSetOptions(new JsonObject { ["afterSet"] = "load_next", ["interval"] = "30", ["autoRefresh"] = false }));
        var options = (JsonObject)dashboard.StreamQueueOptions()!;
        Assert.Equal("load_next", (string?)options["afterSet"]);
        Assert.Equal(30, (int)options["interval"]!);
        Assert.False((bool)options["autoRefresh"]!);
        Assert.True((bool)options["autoAdd"]!);
        dashboard.StreamQueueSetOptions(new JsonObject { ["afterSet"] = "explode", ["interval"] = 1 });
        Assert.Equal("load_next", queue.Model.AfterSet);
        Assert.Equal(StreamQueueRefresh.MinIntervalSecs, queue.Interval);

        // Streams
        Assert.Equal(new Reply("NO_NAME", 400), dashboard.StreamQueueAddStream("  "));
        Assert.Equal("OK", dashboard.StreamQueueAddStream(" extra "));
        Assert.Equal("OK", dashboard.StreamQueueRemoveStream("EXTRA"));
        Assert.Equal(new Reply("NO_STREAM", 404), dashboard.StreamQueueRemoveStream("extra"));
        Assert.Equal(new Reply("NO_STREAM", 404), dashboard.StreamQueueSetScoreboard("nope", 1));

        // Editing a queue
        Assert.Equal("OK", dashboard.StreamQueueEdit("main", "move", new JsonObject { ["key"] = "set:1", ["offset"] = 1 }));
        Assert.Equal(["set:2", "set:1", "set:3"], Keys(queue, "main"));
        Assert.Equal("OK", dashboard.StreamQueueEdit("main", "move_to", new JsonObject { ["key"] = "set:3", ["index"] = "0" }));
        Assert.Equal(["set:3", "set:2", "set:1"], Keys(queue, "main"));
        Assert.Equal("OK", dashboard.StreamQueueEdit("main", "remove", new JsonObject { ["key"] = "set:2" }));
        Assert.Equal(["set:3", "set:1"], Keys(queue, "main"));
        Assert.Equal(new Reply("NO_PLAYERS", 400), dashboard.StreamQueueEdit("main", "add_custom", new JsonObject { ["team1"] = " " }));
        Assert.Equal("OK", dashboard.StreamQueueEdit("main", "add_custom", new JsonObject { ["team1"] = "Mike", ["match"] = "Exhibition" }));
        Assert.Equal(3, Keys(queue, "main").Count);
        Assert.Equal(new Reply("NO_SET", 400), dashboard.StreamQueueEdit("main", "add_set", []));
        Assert.Equal("OK", dashboard.StreamQueueEdit("main", "add_set", new JsonObject { ["setId"] = 4 }));
        Assert.Contains("set:4", Keys(queue, "main"));
        Assert.Equal(new Reply("NO_SET", 404), dashboard.StreamQueueEdit("main", "load", new JsonObject { ["key"] = "set:99" }));
        Assert.Equal("OK", dashboard.StreamQueueEdit("main", "load", new JsonObject { ["key"] = "set:3", ["scoreboard"] = 2 }));
        Assert.Equal(3, (int)boards[1].Selected.Single()["id"]!);
        Assert.Equal(new Reply("NO_SCOREBOARD", 409), dashboard.StreamQueueEdit("side", "load", new JsonObject { ["key"] = "set:4" }));
        Assert.Equal(new Reply("NO_SCOREBOARD", 409), dashboard.StreamQueueEdit("side", "load_next", []));
        Assert.Equal("OK", dashboard.StreamQueueEdit("main", "reset", []));
        Assert.Equal(["set:1", "set:2", "set:3"], Keys(queue, "main"));
        Assert.Equal(new Reply("UNKNOWN_ACTION", 400), dashboard.StreamQueueEdit("main", "explode", []));
        Assert.Equal(new Reply("NO_STREAM", 404), dashboard.StreamQueueEdit("nope", "reset", []));
        Assert.Equal("OK", dashboard.StreamQueueRefresh());
    }

    [AvaloniaFact]
    public void Panel()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var boards = new List<QueueScoreboard>();
        app.Scoreboards.Create = n => new QueueScoreboard(n).Also(boards.Add);
        Theming.Icon.Folder = Path.Combine(TestRoot.Repo, "assets", "icons");
        var window = new MainWindow(app) { Width = 1100, Height = 650 };
        window.Show();
        app.Scoreboards.SetAmount(2);
        var queue = app.WebActions.StreamQueueController;
        queue.Model.SetProviderQueues(new JsonObject
        {
            ["main"] = new JsonArray(Set(1, "Alpha", "Bravo", state: 2, station: 1), Set(2, "Charlie", "Delta", state: 6, station: 3),
                Set(3, "Echo", "Foxtrot", match: "Losers Final")),
            ["side"] = new JsonArray(Set(4, "Golf", "Hotel", station: 2)),
        });
        queue.Model.AddCustomSet("main", "Ivy", "Juliet", match: "Exhibition");
        queue.SetScoreboard("main", 1);
        app.State.Set("score.1.set_id", 1);
        var panel = ((IDock)((IDock)window.Layout.VisibleDockables![0]).VisibleDockables![0]).VisibleDockables!.Single(d => d.Id == "stream_queue");
        panel.Factory!.SetActiveDockable(panel);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var view = window.GetVisualDescendants().OfType<StreamQueueView>().Single();
        var tabs = view.StreamTabs.ToList();
        Assert.Equal(["main", "side"], tabs.Select(t => t.StreamName));
        var rows = tabs[0].Rows;
        Assert.Equal(["1", "Top 8 - Winners Final", "Alpha vs Bravo", "1", "On stream", "Now"], rows[0]);
        Assert.Equal(["2", "Top 8 - Winners Final", "Charlie vs Delta", "3", "Called", ""], rows[1]);
        Assert.Equal(["4", "Exhibition", "Ivy vs Juliet", "", "", ""], rows[3]);

        // Editing from the tab
        tabs[0].SelectedKey = "set:3";
        tabs[0].FindControl<Avalonia.Controls.Button>("UpButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Echo vs Foxtrot", tabs[0].Rows[1][2]);
        Assert.Equal("set:3", tabs[0].SelectedKey);
        Assert.Equal(["Load into scoreboard", "Move to the top", "Remove"],
            tabs[0].ContextMenuItems().OfType<Avalonia.Controls.MenuItem>().Select(i => (string)i.Header!));

        // A stream added by hand gets a tab; one removed loses it
        queue.AddStream("Extra");
        queue.RemoveStream("side");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["main", "Extra"], view.StreamTabs.Select(t => t.StreamName));
        Assert.True(File.Exists(ShellTests.Screenshot(window, "stream-queue")));
        window.Close();
    }
}

static class StreamQueueTestExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
