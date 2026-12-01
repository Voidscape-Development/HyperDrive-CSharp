using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HyperDrive.App.Panels;
using HyperDrive.App.Panels.Scoreboard;
using HyperDrive.App.Services;
using HyperDrive.App.Views;
using HyperDrive.Core.Reporting;
using HyperDrive.Core.Tournament;
using HyperDrive.Server;

namespace HyperDrive.App.Tests;

/// <summary>The scoreboard panel: the state it writes, its web actions, following sets, the set
/// list, moving players and the games tracker (test_scoreboard_auto_update.py,
/// test_select_set_window.py, test_player_drag.py, test_games_tracker.py, test_game_report.py).</summary>
public class ScoreboardTests
{
    // =====================================================
    // HELPERS
    // =====================================================
    static ScoreboardTests() => Theming.Icon.Folder = Path.Combine(TestRoot.Repo, "assets", "icons");

    static void Settle()
    {
        for (var i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Any window, saved like ShellTests.Screenshot.</summary>
    static string Screenshot(Window window, string name)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "screenshots");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".png");
#pragma warning disable CS0618 // The default PNG encoding is what's wanted
        window.CaptureRenderedFrame()?.Save(path);
#pragma warning restore CS0618
        return path;
    }

    static JsonNode? S(AppServices app, string key) => app.State.Get(key);
    static string? Text(AppServices app, string key) => (string?)(app.State.Get(key) as JsonValue);

    /// <summary>A scoreboard panel with one scoreboard, shown in a window.</summary>
    static (ScoreboardView Board, ScoreboardPanel Panel, Window Window) Board(AppServices app)
    {
        var panel = new ScoreboardPanel(app);
        app.Scoreboards.SetAmount(1);
        var window = new Window { Width = 1200, Height = 900, Content = panel.CreateView() };
        window.Show();
        Settle();
        return ((ScoreboardView)app.Scoreboards.Get(1)!, panel, window);
    }

    /// <summary>A game with three characters (Mario has two skins), a color and a stage, loaded.</summary>
    static void LoadTestGame(TestRoot root, AppServices app)
    {
        var game = Path.Combine(root.Path, "user_data", "games", "tst");
        Directory.CreateDirectory(Path.Combine(game, "base_files", "icon"));
        File.WriteAllText(Path.Combine(game, "base_files", "config.json"), """
            {"name": "Test Game", "smashgg_game_id": 1,
             "character_to_codename": {"Mario": {"codename": "mario"}, "Luigi": {"codename": "luigi"}, "Peach": {"codename": "peach"}},
             "preset_colors": [{"name": "Red", "value": "ff0000", "force_opponent": "0000ff"}],
             "stage_to_codename": {"Battlefield": {"codename": "bf"}}}
            """);
        File.WriteAllText(Path.Combine(game, "base_files", "icon", "config.json"), """{"prefix": "chara_2_", "postfix": "_", "type": ["icon"]}""");
        foreach (var (file, color) in new[] { ("mario_00", Colors.Red), ("mario_01", Colors.White), ("luigi_00", Colors.Green), ("peach_00", Colors.Pink) })
            Png(Path.Combine(game, "base_files", "icon", $"chara_2_{file}.png"), color);
        app.Games.LoadGames();
        app.Games.LoadGameAssets("tst");
        Settle();
    }

    static void Png(string path, Color color)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize(32, 32));
        using (var context = bitmap.CreateDrawingContext())
        {
            context.DrawRectangle(new SolidColorBrush(color), null, new Rect(0, 0, 32, 32), 8, 8);
            context.DrawEllipse(Brushes.Black, null, new Point(16, 16), 6, 6);
        }
#pragma warning disable CS0618 // The default PNG encoding is what's wanted
        bitmap.Save(path);
#pragma warning restore CS0618
    }

    static JsonObject Player(string tag, string? sponsor = null, string? country = null, string? state = null, JsonNode? mains = null) => new()
    {
        ["gamerTag"] = tag, ["prefix"] = sponsor, ["name"] = tag + " Real", ["country_code"] = country, ["state_code"] = state,
        ["pronoun"] = "they/them", ["twitter"] = tag.ToLowerInvariant(), ["mains"] = mains,
    };

    // =====================================================
    // THE STATE
    // =====================================================
    [AvaloniaFact]
    public void AnEmptyScoreboardWritesWhatPythonDid()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var window = new MainWindow(app) { Width = 1300, Height = 820 };
        window.Show();
        Settle();

        Assert.Equal(1, app.Scoreboards.Count);
        Assert.IsType<ScoreboardView>(app.Scoreboards.Get(1));
        var score = S(app, "score.1")!.AsObject();
        Assert.Equal("#fe3636", Text(app, "score.1.team.1.color"));
        Assert.Equal("#2e89ff", Text(app, "score.1.team.2.color"));
        foreach (var t in new[] { 1, 2 })
        {
            Assert.Equal("", Text(app, $"score.1.team.{t}.teamName"));
            Assert.False((bool)S(app, $"score.1.team.{t}.losers")!);
            Assert.Equal(0, (int)S(app, $"score.1.team.{t}.score")!);
            Assert.Equal("", Text(app, $"score.1.team.{t}.mergedTeamName"));
            Assert.Equal("", Text(app, $"score.1.team.{t}.losersIndicator"));
            var player = S(app, $"score.1.team.{t}.player.1")!.AsObject();
            Assert.Equal(0, (int)player["seed"]!);
            Assert.False((bool)player["birthday"]!);
            Assert.Empty(player["country"]!.AsObject());
            Assert.Empty(player["state"]!.AsObject());
            Assert.Empty(player["socials"]!.AsObject());
            Assert.Equal("""{"name":"","assets":{},"skin":-1,"variant":{}}""", player["character"]!["1"]!.ToJsonString());
            Assert.Equal(player["character"]!.ToJsonString(), player["mains"]!.ToJsonString());
        }
        Assert.Null(S(app, "score.1.team.1.player.2"));
        Assert.Equal("", Text(app, "score.1.phase"));
        Assert.Equal("", Text(app, "score.1.match"));
        Assert.Equal(0, (int)score["best_of"]!);
        Assert.Equal("BO0", (string?)score["best_of_short_text"]);
        Assert.Equal("", (string?)score["best_of_text"]);
        Assert.Equal("FT0", (string?)score["first_to_short_text"]);
        Assert.Empty(score["games"]!.AsObject());
        Assert.Null(score["report"]!["setId"]);
        Assert.True((bool)score["report"]!["liveUpdates"]!);
        foreach (var key in new[] { "last_sets", "history_sets" }) Assert.Empty(score[key]!["1"]!.AsObject());
        Assert.Empty(score["station_queue"]!.AsObject());

        Assert.True(File.Exists(ShellTests.Screenshot(window, "scoreboard-empty")));
        window.Close();
    }

    [AvaloniaFact]
    public void PlayersWriteTheirFields()
    {
        using var root = new TestRoot();
        var app = root.Services();
        LoadTestGame(root, app);
        var window = new MainWindow(app) { Width = 1300, Height = 900 };
        window.Show();
        Settle();
        var board = (ScoreboardView)app.Scoreboards.Get(1)!;

        board.SetCharacterCount(2);
        board.Team1[0].SetData(Player("Azure", "HD", "BR", "SP", new JsonObject { ["tst"] = new JsonArray(new JsonArray("Mario", 1), new JsonArray("Peach", 0)) }));
        board.Team2[0].SetData(Player("Kaito", null, "US", "CA", new JsonObject { ["tst"] = new JsonArray(new JsonArray("Luigi", 0)) }));
        board.Team2[0].SetSeed(4);
        board.SetBestOf(5);
        board.SetScore(2, 1);
        board.SetPhaseOrMatch("phase", "Top 8");
        board.SetPhaseOrMatch("match", "Winners Final");
        Settle();

        var p = "score.1.team.1.player.1";
        Assert.Equal("Azure", Text(app, $"{p}.name"));
        Assert.Equal("HD", Text(app, $"{p}.team"));
        Assert.Equal("HD | Azure", Text(app, $"{p}.mergedName"));
        Assert.Equal("Azure", Text(app, $"{p}.mergedOnlyName"));
        Assert.Equal("Azure Real", Text(app, $"{p}.real_name"));
        Assert.Equal("they/them", Text(app, $"{p}.pronoun"));
        Assert.Equal("azure", Text(app, $"{p}.twitter"));
        Assert.Equal("""{"twitter":"azure"}""", S(app, $"{p}.socials")!.ToJsonString());
        Assert.Equal("BR", Text(app, $"{p}.country.code"));
        Assert.Equal("./assets/country_flag/br.svg", Text(app, $"{p}.country.asset"));
        Assert.Equal("SP", Text(app, $"{p}.state.code"));
        Assert.Equal("Mario", Text(app, $"{p}.character.1.en_name"));
        Assert.Equal("mario", Text(app, $"{p}.character.1.codename"));
        Assert.Equal(1, (int)S(app, $"{p}.character.1.skin")!);
        Assert.EndsWith("chara_2_mario_01.png", Text(app, $"{p}.character.1.assets.base_files/icon.asset"));
        Assert.Equal("Peach", Text(app, $"{p}.character.2.en_name"));
        Assert.Equal(4, (int)S(app, "score.1.team.2.player.1.seed")!);
        Assert.Equal("HD | Azure", Text(app, "score.1.team.1.mergedTeamName"));
        Assert.Equal("Kaito", Text(app, "score.1.team.2.mergedTeamName"));
        Assert.Equal(5, (int)S(app, "score.1.best_of")!);
        Assert.Equal(app.Locale.MatchNames["best_of"].Replace("{0}", "5"), Text(app, "score.1.best_of_text"));
        Assert.Equal(3, (int)S(app, "score.1.first_to")!);
        Assert.Equal("FT3", Text(app, "score.1.first_to_short_text"));
        Assert.Equal("Top 8", Text(app, "score.1.phase"));
        Assert.Equal("Winners Final", Text(app, "score.1.match"));
        Assert.Equal(2, (int)S(app, "score.1.team.1.score")!);

        // The games follow the score, with the players' characters
        var games = S(app, "score.1.games")!.AsObject();
        Assert.Equal(5, games.Count);
        Assert.Equal([1, 1, 2], games.Take(3).Select(g => (int)g.Value!["winner"]!));
        Assert.Equal("""["Mario","Peach"]""", games["1"]!["characters"]!["1"]!.ToJsonString());
        Assert.Equal("Luigi", (string?)games["1"]!["characterData"]!["2"]![0]!["en_name"]);
        Assert.True((bool)games["4"]!["current"]!);
        Assert.Equal("""{"1":2,"2":1}""", games["3"]!["scoreAfter"]!.ToJsonString());

        // Saved to the player database, then loaded from it by tag
        board.Team1[0].SavePlayerToDb();
        Assert.Equal("Update player", board.Team1[0].SaveButtonText);
        Assert.Equal("""{"tst":[["Mario",1,""],["Peach",0,""]]}""", app.Players.GetPlayer("HD Azure")!["mains"]!.ToJsonString());

        Assert.True(File.Exists(ShellTests.Screenshot(window, "scoreboard-players")));
        board.SetPlayerCount(2);
        board.SetTeamName(1, "Team Azure");
        board.SetLosers(2, true);
        Settle();
        Assert.Equal("Team Azure", Text(app, "score.1.team.1.mergedTeamName"));
        Assert.Equal("Kaito [L]", Text(app, "score.1.team.2.mergedTeamName"));
        Assert.Equal("[L]", Text(app, "score.1.team.2.losersIndicator"));
        Assert.True(File.Exists(ShellTests.Screenshot(window, "scoreboard-doubles")));
        window.Close();
    }

    [AvaloniaFact]
    public void ClearingSwappingAndFewerPlayers()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (board, _, window) = Board(app);
        board.SetPlayerCount(2);
        board.Team1[0].SetData(Player("Azure"));
        board.Team1[1].SetData(Player("Pell"));
        board.Team2[0].SetData(Player("Kaito"));
        board.SetTeamName(2, "Blue");
        board.SetScore(3, 1);
        board.SetLosers(1, true);
        board.CommandTeamColor(0, "#123456");
        Assert.Equal("Azure / Pell [L]", Text(app, "score.1.team.1.mergedTeamName"));

        board.SwapTeams();
        Assert.True((bool)S(app, "score.1.teamsSwapped")!);
        Assert.Equal("Kaito", Text(app, "score.1.team.1.player.1.name"));
        Assert.Equal("Azure", Text(app, "score.1.team.2.player.1.name"));
        Assert.Equal("Pell", Text(app, "score.1.team.2.player.2.name"));
        Assert.Equal((1, 3), board.Score);
        Assert.Equal(1, (int)S(app, "score.1.team.1.score")!);
        Assert.False(board.Losers(1));
        Assert.True(board.Losers(2));
        Assert.Equal("Blue", Text(app, "score.1.team.1.teamName"));
        // Colors stay on their side
        Assert.Equal("#123456", Text(app, "score.1.team.1.color"));
        Assert.Equal("True", app.WebActions.GetSwap(1));

        // Fewer players: the others go, and the team names with them
        board.SetPlayerCount(1);
        Assert.Null(S(app, "score.1.team.2.player.2"));
        Assert.Equal("", Text(app, "score.1.team.1.teamName"));

        board.ClearAll();
        Assert.Equal("", Text(app, "score.1.team.1.player.1.name"));
        Assert.Equal(0, (int)S(app, "score.1.team.2.score")!);
        Assert.False(board.Losers(2));
        // The colors stay
        Assert.Equal("#123456", Text(app, "score.1.team.1.color"));
        window.Close();
    }

    [AvaloniaFact]
    public void TabsAreAddedRemovedAndRenamed()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (_, panel, window) = Board(app);
        app.Scoreboards.SetAmount(3);
        Settle();
        Assert.Equal(3, panel.Boards.Count);
        Assert.NotNull(S(app, "score.3.team.1.color"));
        var tabs = (TabControl)((Panel)window.Content!).Children[0];
        Assert.Equal(3, tabs.ItemCount);
        app.Scoreboards.SetName(2, "Stream");
        Assert.Equal("Stream", ((TextBlock)((Border)((TabItem)tabs.Items[1]!).Header!).Child!).Text);
        app.Scoreboards.SetAmount(2);
        Assert.Equal(2, tabs.ItemCount);
        Assert.Null(S(app, "score.3"));
        Assert.Equal(2, app.WebActions.ScoreboardCount);
        Assert.False(app.Scheduler.HasJob("scoreboard_3_auto_update"));
        window.Close();
    }

    // =====================================================
    // WEB ACTIONS
    // =====================================================
    [AvaloniaFact]
    public void WebActionsChangeTheScoreboard()
    {
        using var root = new TestRoot();
        var app = root.Services();
        LoadTestGame(root, app);
        var (board, _, window) = Board(app);
        var web = app.WebActions;

        Assert.Equal("OK", web.PostScore(1, new JsonObject { ["team1score"] = 2, ["team2score"] = 1 }));
        Assert.Equal((2, 1), board.Score);
        web.TeamScoreup(1, 2);
        web.TeamScoredown(1, 1);
        Assert.Equal((1, 2), board.Score);
        web.TeamColor(1, 2, "#00ff00");
        Assert.Equal("#00ff00", Text(app, "score.1.team.2.color"));
        web.TeamInfo(1, 1, new JsonObject { ["losers"] = true, ["color"] = "#abcdef" });
        Assert.True(board.Losers(1));
        Assert.Equal("#abcdef", board.TeamColor(1));

        web.SetRoute(1, 5, "Top 8", "Grand Final", 2, 2, true, "2");
        Assert.Equal(5, board.BestOfValue);
        Assert.Equal("Top 8", Text(app, "score.1.phase"));
        Assert.Equal("Grand Final", Text(app, "score.1.match"));
        Assert.Equal(2, board.PlayersPerTeam);
        Assert.Equal(2, board.CharactersPerPlayer);
        Assert.True(board.Losers(2));
        web.SetRoute(1, null, "", null, null, null, null, null);
        Assert.Equal("", Text(app, "score.1.phase"));

        // Characters by codename
        web.SetTeamData(1, 1, 2, new JsonObject { ["gamerTag"] = "Pell", ["mains"] = new JsonObject { ["tst"] = new JsonArray(new JsonArray("luigi", 0)) } });
        Settle();
        Assert.Equal("Pell", Text(app, "score.1.team.1.player.2.name"));
        Assert.Equal("Luigi", Text(app, "score.1.team.1.player.2.character.1.en_name"));

        app.Players.AddPlayers([new JsonObject { ["gamerTag"] = "Halcyon", ["prefix"] = "VX", ["country_code"] = "FR" }]);
        Assert.Equal("OK", web.LoadPlayerFromTag(1, "halcyon", 2, 1, false));
        Assert.Equal("VX | Halcyon", Text(app, "score.1.team.2.player.1.mergedName"));
        Assert.Equal("FR", Text(app, "score.1.team.2.player.1.country.code"));
        Assert.Equal("ERROR", web.LoadPlayerFromTag(1, "nobody", 2, 1, false));
        Assert.Equal("ERROR", web.LoadPlayerFromTag(1, "halcyon", 2, 3, false));

        Assert.Equal("Pell", ((JsonNode)web.GetScoreboard(1)!)["team"]!["1"]!["player"]!["2"]!["name"]!.GetValue<string>());
        web.SetCurrentStage(1, "bf");
        Assert.Equal("bf", Text(app, "score.1.stage_strike.selectedStage"));
        Assert.Equal("bf", Text(app, $"score.1.games.{board.Games.CurrentGameIndex() + 1}.stage"));

        web.ResetScores(1);
        Assert.Equal((0, 0), board.Score);
        web.ResetMatch(1);
        Assert.Equal(0, board.BestOfValue);
        Assert.Equal("", Text(app, "score.1.match"));
        web.ResetPlayers(1);
        Assert.Equal("", Text(app, "score.1.team.2.player.1.name"));
        web.ClearAll(1);
        Assert.Equal(1, board.PlayersPerTeam);

        // Loading a set by id, as text
        var loaded = new List<JsonNode?>();
        board.LoadMatch = (id, _, _, _) => loaded.Add(id);
        web.LoadSet(1, "123", false);
        Assert.Equal("123", (string?)loaded.Single());
        Assert.Equal("123", web.GetSet(1));
        Assert.Equal("123", Text(app, "score.1.set_id"));
        Assert.Equal("set", Text(app, "score.1.auto_update"));
        Assert.Equal("OK", app.DashboardActions.ScoreboardStopTracking("1"));
        Assert.False(board.TrackingBar.IsVisible);
        Assert.Equal(404, Assert.IsType<Reply>(app.DashboardActions.ScoreboardStopTracking("7")).Status);
        Assert.Equal(404, Assert.Throws<ActionError>(() => web.GetSwap(4)).Status);
        Assert.Empty(Assert.IsType<JsonArray>(web.GetSets(false)));
        window.Close();
    }

    // =====================================================
    // FOLLOWING SETS (test_scoreboard_auto_update.py)
    // =====================================================
    /// <summary>A scoreboard whose sets load into loads.</summary>
    static (ScoreboardView Board, List<JsonNode?> Loads, Window Window) Tracked(AppServices app)
    {
        var (board, _, window) = Board(app);
        var loads = new List<JsonNode?>();
        board.LoadMatch = (id, _, _, _) => loads.Add(id);
        return (board, loads, window);
    }

    static JsonObject Set(JsonNode? id, string mode, JsonObject? fields = null)
    {
        var set = fields?.DeepClone().AsObject() ?? [];
        if (id is not null) set["id"] = id;
        set["auto_update"] = mode;
        return set;
    }

    static JsonObject Queued(int id, string a, string b, int state = 1, string match = "Winners Semi-Final") => new()
    {
        ["id"] = id, ["match"] = match, ["phase"] = "Top 32", ["state"] = state,
        ["team"] = new JsonObject { ["1"] = new JsonObject { ["teamName"] = a }, ["2"] = new JsonObject { ["teamName"] = b } },
    };

    static List<int> Ids(List<JsonNode?> loads) => [.. loads.Select(l => (int)l!)];

    [AvaloniaFact]
    public void WaitsForTheNextSet()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (board, loads, window) = Tracked(app);
        var job = board.AutoUpdateJob;

        // The set on the stream when tracking starts isn't loaded, but it's followed from then on
        board.LoadStationSets(new JsonObject { ["identifier"] = "main", ["type"] = "stream", ["wait_for_next"] = true });
        board.NewSetSelected(Set(5, "stream"));
        Assert.Empty(loads);
        Assert.True(app.Scheduler.IsEnabled(job));
        board.NewSetSelected(Set(5, "stream"));
        Assert.Empty(loads);
        board.NewSetSelected(Set(6, "stream"));
        Assert.Equal([6], Ids(loads));

        // Nothing on it when tracking starts: its first set loads
        loads.Clear();
        board.StopAutoUpdate(clearVariables: true);
        board.LoadStationSets(new JsonObject { ["identifier"] = "4", ["type"] = "station", ["wait_for_next"] = true });
        board.NewSetSelected(Set(null, "station"));
        board.NewSetSelected(Set(7, "station"));
        Assert.Equal([7], Ids(loads));

        // Not waiting: the set on it now loads
        loads.Clear();
        board.StopAutoUpdate(clearVariables: true);
        board.LoadStationSets(new JsonObject { ["identifier"] = "main", ["type"] = "stream" });
        board.NewSetSelected(Set(5, "stream"));
        Assert.Equal([5], Ids(loads));
        window.Close();
    }

    [AvaloniaFact]
    public void KeepsSetsUpdatedOrNot()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (board, loads, window) = Tracked(app);

        // Off: the set loads, without updates
        board.NewSetSelected(Set(8, "set", new JsonObject { ["keep_updated"] = false }));
        Assert.Equal([8], Ids(loads));
        Assert.False(app.Scheduler.IsEnabled(board.AutoUpdateJob));
        Assert.Null(board.AutoUpdateData);
        Assert.False(board.TrackingBar.IsVisible);

        // On: updated even with the setting off
        app.Settings.Set("general.disable_autoupdate", true);
        var data = Set(9, "set", new JsonObject { ["keep_updated"] = true });
        board.NewSetSelected(data);
        Assert.Equal([8, 9], Ids(loads));
        Assert.Same(data, board.AutoUpdateData);
        Assert.True(board.TrackingBar.IsVisible);

        // Not said: the setting decides
        board.StopAutoUpdate(clearVariables: true);
        board.NewSetSelected(Set(10, "set"));
        Assert.Equal([8, 9, 10], Ids(loads));
        Assert.Null(board.AutoUpdateData);
        window.Close();
    }

    [AvaloniaFact]
    public void TrackingBarTexts()
    {
        using var root = new TestRoot();
        root.Services();
        Assert.Equal("Tracking stream main", SetInfo.TrackingTitle(SetInfo.ModeStream, "main"));
        Assert.Equal("Tracking station 4", SetInfo.TrackingTitle(SetInfo.ModeStation, "4"));
        Assert.Equal("Keeping this set updated", SetInfo.TrackingTitle(SetInfo.ModeSet));
        Assert.Equal("checks again in 9s", SetInfo.CountdownText(8200));
        Assert.Equal("checks again in 0s", SetInfo.CountdownText(0));
        Assert.Equal("checking now...", SetInfo.CountdownText(null));

        List<JsonObject> queue = [Queued(1, "A", "B", state: 3), Queued(2, "C", "D"), Queued(3, "E", "F")];
        // Past the set on the scoreboard and finished sets
        Assert.Equal(2, (int)SetInfo.NextQueued(queue, null)!["id"]!);
        Assert.Equal(3, (int)SetInfo.NextQueued(queue, 2)!["id"]!);
        Assert.Equal(3, (int)SetInfo.NextQueued(queue, "2")!["id"]!);
        Assert.Null(SetInfo.NextQueued([Queued(2, "C", "D")], 2));
        Assert.Null(SetInfo.NextQueued([], null));

        var queues = new JsonObject { ["Main"] = new JsonArray([.. queue.Select(q => (JsonNode)q.DeepClone())]) };
        Assert.Equal([1, 2, 3], SetInfo.QueueOf(SetInfo.ModeStream, "main", queues, null).Select(s => (int)s["id"]!));
        Assert.Equal(3, SetInfo.QueueOf(SetInfo.ModeStream, "main (Slot 1/2)", queues, null).Count);
        Assert.Empty(SetInfo.QueueOf(SetInfo.ModeStream, "side", queues, null));
        var stationQueue = new JsonObject { ["2"] = queue[2].DeepClone(), ["1"] = queue[1].DeepClone() };
        Assert.Equal([2, 3], SetInfo.QueueOf(SetInfo.ModeStation, "4", null, stationQueue).Select(s => (int)s["id"]!));
        Assert.Empty(SetInfo.QueueOf(SetInfo.ModeSet, "", queues, stationQueue));
    }

    [AvaloniaFact]
    public void TrackingBarShowsNowAndNext()
    {
        using var root = new TestRoot();
        var app = root.Services();
        app.State.Set("stream_queue", new JsonObject
        {
            ["byName"] = new JsonObject { ["main"] = new JsonArray(Queued(5, "Kaito", "Mira", state: 2), Queued(6, "Sable", "Oriel")) },
        });
        var (board, _, window) = Tracked(app);
        var bar = board.TrackingBar;
        board.LoadStationSets(new JsonObject { ["identifier"] = "main", ["type"] = "stream" });
        board.NewSetSelected(Set(5, "stream", Queued(5, "Kaito", "Mira")));
        Assert.True(bar.IsVisible);
        Assert.Equal("Tracking stream main", bar.Title);
        Assert.Equal("Kaito vs Mira · Winners Semi-Final · Top 32", bar.Now);
        // Next: past the set on the scoreboard
        Assert.Equal("Sable vs Oriel · Winners Semi-Final · Top 32", bar.Next);
        Assert.True(bar.ShowsNext);

        // Waiting: the stream's set now isn't the scoreboard's
        board.StopAutoUpdate(clearVariables: true);
        board.LoadStationSets(new JsonObject { ["identifier"] = "main", ["type"] = "stream", ["wait_for_next"] = true });
        board.NewSetSelected(Set(5, "stream"));
        Assert.Equal("Waiting for the next set", bar.Now);
        Assert.StartsWith("Sable vs Oriel", bar.Next);

        // A station's next comes from its queue
        board.StopAutoUpdate(clearVariables: true);
        board.LoadStationSets(new JsonObject { ["identifier"] = 4, ["type"] = "station" });
        board.StationSetsLoaded(new JsonObject { ["1"] = Queued(9, "Rook", "Juno") });
        board.NewSetSelected(Set(8, "station", Queued(8, "Ash", "Lux")));
        Assert.Equal("Tracking station 4", bar.Title);
        Assert.StartsWith("Rook vs Juno", bar.Next);

        // A set: no next
        board.StopAutoUpdate(clearVariables: true);
        board.NewSetSelected(Set(10, "set", new JsonObject { ["p1_name"] = "Pell", ["p2_name"] = "Halcyon", ["round_name"] = "Grand Final" }));
        Assert.Equal("Keeping this set updated", bar.Title);
        Assert.Equal("Pell vs Halcyon · Grand Final", bar.Now);
        Assert.False(bar.ShowsNext);

        // The bracket's data for the set, once loaded, is what's shown; not another set's
        var full = new JsonObject { ["id"] = 10, ["p1_name"] = "Pell", ["p2_name"] = "Halcyon", ["round_name"] = "Grand Final", ["team1score"] = 1 };
        board.UpdateSetData(full);
        Assert.Same(full, board.TrackedSet);
        Assert.Equal((1, 0), board.Score);
        board.UpdateSetData(new JsonObject { ["id"] = 11, ["p1_name"] = "Other", ["team1score"] = 3 });
        Assert.Same(full, board.TrackedSet);
        Assert.Equal((1, 0), board.Score);

        // Turned off for a set: no bar
        board.StopAutoUpdate(clearVariables: true);
        board.NewSetSelected(Set(12, "set", new JsonObject { ["keep_updated"] = false }));
        Assert.False(bar.IsVisible);
        window.Close();
    }

    static JsonObject Next(int id, string a = "Sable", string b = "Oriel") => Set(id, "stream", Queued(id, a, b));

    [AvaloniaFact]
    public void TheNextSetWaitsForItsCountdown()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (board, loads, window) = Tracked(app);
        var bar = board.TrackingBar;
        board.LoadStationSets(new JsonObject { ["identifier"] = "main", ["type"] = "stream" });
        board.NewSetSelected(Set(5, "stream", Queued(5, "Kaito", "Mira")));
        loads.Clear();

        // The next set waits, the set on the scoreboard stays
        board.NewSetSelected(Next(6));
        Assert.Empty(loads);
        Assert.Equal(5, (int)board.LastSetSelected!);
        Assert.True(bar.ShowsNotice && bar.ShowsHold);
        Assert.Equal("Next set: Sable vs Oriel loads in 5s.", bar.NoticeText);
        Assert.True(board.NextSetCounting);
        board.NewSetSelected(Next(6));
        Assert.Empty(loads);

        board.LoadNextSet();
        Assert.Equal([6], Ids(loads));
        Assert.Equal(6, (int)board.LastSetSelected!);
        Assert.False(bar.ShowsNotice);
        Assert.False(board.NextSetCounting);
        // Loaded: the next check doesn't count it as new
        loads.Clear();
        board.NewSetSelected(Next(6));
        Assert.Empty(loads);
        Assert.False(bar.ShowsNotice);

        // Held: it waits until loaded by hand, even if another comes up
        board.NewSetSelected(Next(7, "Rook", "Juno"));
        board.HoldNextSet();
        Assert.False(board.NextSetCounting);
        Assert.False(bar.ShowsHold);
        Assert.Contains("is held", bar.NoticeText);
        board.NewSetSelected(Next(7, "Rook", "Juno"));
        board.NewSetSelected(Next(8, "Ash", "Lux"));
        Assert.Empty(loads);
        Assert.True(board.NextSetHeld);
        Assert.False(board.NextSetCounting);
        Assert.Contains("Ash vs Lux", bar.NoticeText);
        board.LoadNextSet();
        Assert.Equal([8], Ids(loads));
        Assert.False(board.NextSetHeld);

        // The set on the scoreboard back on top: nothing to switch to
        board.NewSetSelected(Next(9));
        Assert.True(bar.ShowsNotice);
        board.NewSetSelected(Next(8));
        Assert.False(bar.ShowsNotice);
        Assert.Equal([8], Ids(loads));

        // A set picked by hand: no switch waits any more
        board.NewSetSelected(Next(9));
        board.NewSetSelected(Set(20, "set", new JsonObject { ["p1_name"] = "A", ["p2_name"] = "B" }));
        Assert.False(bar.ShowsNotice);
        Assert.Null(board.NextSet);
        Assert.Equal([8, 20], Ids(loads));
        window.Close();
    }

    [AvaloniaFact]
    public void TheNextSetLoadsAfterTheDelay()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (board, loads, window) = Tracked(app);
        void Track()
        {
            board.StopAutoUpdate(clearVariables: true);
            board.LoadStationSets(new JsonObject { ["identifier"] = "main", ["type"] = "stream" });
            board.NewSetSelected(Set(5, "stream", Queued(5, "Kaito", "Mira")));
            loads.Clear();
        }

        // The countdown runs out
        app.Settings.Set("general.tracking_next_set_delay", 0.1);
        Track();
        board.NewSetSelected(Next(6));
        Assert.Empty(loads);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (loads.Count == 0 && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert.Equal([6], Ids(loads));
        Assert.False(board.TrackingBar.ShowsNotice);

        // 0: at once
        app.Settings.Set("general.tracking_next_set_delay", 0);
        Track();
        board.NewSetSelected(Next(6));
        Assert.Equal([6], Ids(loads));
        window.Close();
    }

    [AvaloniaFact]
    public void StartGGSetsGetTheDefaultBestOf()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (board, _, window) = Board(app);
        app.Settings.Set("general.startgg_default_best_of", 3);
        foreach (var (provider, expected) in new[] { ("StartGG", 3), ("ParryGG", 0) })
        {
            app.Tournament.Provider = new FakeProvider(app, provider);
            board.SetBestOf(0);
            board.ChangeSetData(new JsonObject { ["overwrite"] = true, ["bestOf"] = null });
            Assert.Equal(expected, board.BestOfValue);
        }
        // Auto updates leave a best-of changed by hand
        app.Tournament.Provider = new FakeProvider(app, "StartGG");
        board.SetBestOf(5);
        board.ChangeSetData(new JsonObject { ["overwrite"] = false, ["bestOf"] = null });
        Assert.Equal(5, board.BestOfValue);
        // start.gg's own best-of comes first
        board.ChangeSetData(new JsonObject { ["overwrite"] = true, ["bestOf"] = 7 });
        Assert.Equal(7, board.BestOfValue);
        app.Settings.Set("general.startgg_default_best_of", 0);
        board.SetBestOf(0);
        board.ChangeSetData(new JsonObject { ["overwrite"] = true, ["bestOf"] = null });
        Assert.Equal(0, board.BestOfValue);
        window.Close();
    }

    [AvaloniaFact]
    public void ASetsDataFillsTheScoreboard()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (board, loads, window) = Tracked(app);
        board.NewSetSelected(Set(42, "set"));
        board.UpdateSetData(new JsonObject
        {
            ["id"] = 42, ["overwrite"] = true, ["round_name"] = "Winners Final", ["tournament_phase"] = "Bracket", ["roundDivision"] = 8,
            ["isPools"] = false, ["bestOf"] = 5, ["team1score"] = 2, ["team2score"] = 1, ["team2losers"] = true,
            ["p1_name"] = "Vale", ["p2_name"] = "Ninefold", ["bracket_type"] = "DOUBLE_ELIMINATION", ["state"] = 3,
            ["entrants"] = new JsonArray(
                new JsonArray(new JsonObject { ["gamerTag"] = "Ash", ["id"] = new JsonArray(11) }, new JsonObject { ["gamerTag"] = "Pim" }),
                new JsonArray(new JsonObject { ["gamerTag"] = "Corr", ["seed"] = 3 }, new JsonObject { ["gamerTag"] = "Lux" })),
        });
        Assert.Equal("Winners Final", Text(app, "score.1.match"));
        Assert.Equal("Bracket - Top 8", Text(app, "score.1.phase"));
        Assert.Equal(5, board.BestOfValue);
        Assert.Equal((2, 1), board.Score);
        Assert.True(board.Losers(2));
        Assert.Equal(2, board.PlayersPerTeam);
        Assert.Equal("Vale", board.TeamName(1));
        Assert.Equal("Ninefold [L]", Text(app, "score.1.team.2.mergedTeamName"));
        Assert.Equal("Pim", Text(app, "score.1.team.1.player.2.name"));
        Assert.Equal("[11]", S(app, "score.1.team.1.player.1.id")!.ToJsonString());
        Assert.Equal(3, (int)S(app, "score.1.team.2.player.1.seed")!);
        Assert.Equal("DOUBLE_ELIMINATION", Text(app, "score.bracket_type"));

        // Swapped, the set's teams go to the other sides
        board.SwapTeams();
        board.UpdateSetData(new JsonObject { ["id"] = 42, ["team1score"] = 3, ["team2score"] = 1 });
        Assert.Equal((1, 3), board.Score);
        window.Close();
    }

    // =====================================================
    // THE SET LIST (test_select_set_window.py)
    // =====================================================
    const int InProgress = 2, Called = 6, Done = 3;

    static JsonObject SetOf(int id, string p1, string p2, int state = 1, JsonObject? fields = null)
    {
        var s = new JsonObject
        {
            ["id"] = id, ["p1_name"] = p1, ["p2_name"] = p2, ["p1_seed"] = null, ["p2_seed"] = null, ["state"] = state,
            ["round_name"] = "Winners Semi-Final", ["tournament_phase"] = "Top 32", ["stream"] = "", ["station"] = "",
            ["team1score"] = 0, ["team2score"] = 0, ["entrants"] = new JsonArray(new JsonArray(), new JsonArray()),
        };
        foreach (var (key, value) in fields ?? []) s[key] = value?.DeepClone();
        return s;
    }

    static List<JsonObject> Sets() =>
    [
        SetOf(1, "Halcyon", "Pell", fields: new() { ["p1_seed"] = 1, ["p2_seed"] = 4, ["round_name"] = "Winners Quarter-Final" }),
        SetOf(2, "Kaito", "Mira", InProgress, new() { ["stream"] = "https://twitch.tv/mainstage", ["station"] = 1 }),
        SetOf(3, "Sable", "Oriel", Called, new() { ["stream"] = "https://twitch.tv/mainstage", ["station"] = 1 }),
        SetOf(4, "Rook", "", fields: new() { ["round_name"] = "Losers Round 3", ["station"] = 4, ["tournament_phase"] = "Top 8" }),
        SetOf(5, "Tamsin", "Quill", Done, new() { ["team1score"] = 3, ["team2score"] = 1, ["station"] = 10 }),
        SetOf(6, "Team Vale", "Ninefold", Called, new()
        {
            ["station"] = 6,
            ["entrants"] = new JsonArray(new JsonArray(new JsonObject { ["gamerTag"] = "Ash" }, new JsonObject { ["gamerTag"] = "Pim" }),
                new JsonArray(new JsonObject { ["gamerTag"] = "Corr" }, new JsonObject { ["gamerTag"] = "Lux" })),
        }),
    ];

    static string GroupIds(List<(string Status, List<JsonObject> Sets)> groups) =>
        string.Join(" ", groups.Select(g => g.Status + ":" + string.Join(",", g.Sets.Select(s => (int)s["id"]!))));

    [Fact]
    public void SetFields()
    {
        var sets = Sets();
        Assert.Equal([SetInfo.Upcoming, SetInfo.InProgress, SetInfo.Called, SetInfo.Upcoming, SetInfo.Completed, SetInfo.Called], sets.Select(SetInfo.SetStatus));
        // Ready and queued sets haven't started either
        Assert.All(new[] { 4, 7 }, s => Assert.Equal(SetInfo.Upcoming, SetInfo.SetStatus(new JsonObject { ["state"] = s })));
        Assert.Equal("mainstage", SetInfo.StreamName("https://twitch.tv/mainstage"));
        Assert.Equal("@channel", SetInfo.StreamName("https://youtube.com/@channel/"));
        Assert.Equal("side", SetInfo.StreamName("twitch.tv/side"));
        Assert.Equal("", SetInfo.StreamName(null));
        Assert.Equal("@channel", SetInfo.StreamName("https://www.youtube.com/@channel/live"));
        Assert.Equal("Smash Club", SetInfo.SetStreamName(new JsonObject { ["stream"] = "https://youtube.com/channel/UCi", ["stream_name"] = "Smash Club" }));
        Assert.Equal("", SetInfo.SetStreamName([]));
        Assert.Equal("twitch", SetInfo.StreamPlatform("https://twitch.tv/mainstage"));
        Assert.Equal("youtube", SetInfo.StreamPlatform("https://www.youtube.com/@channel/live"));
        Assert.Equal("youtube", SetInfo.StreamPlatform("youtu.be/x"));
        Assert.Equal("kick", SetInfo.StreamPlatform("https://kick.com/side"));
        Assert.Null(SetInfo.StreamPlatform("https://nottwitch.tv/x"));
        Assert.Null(SetInfo.StreamPlatform("mainstage"));
        Assert.Equal("4", SetInfo.StationText(new JsonObject { ["station"] = 4 }));
        Assert.Equal("", SetInfo.StationText(new JsonObject { ["station"] = -1 }));
        Assert.Equal(["Ash, Pim", "Corr, Lux"], SetInfo.TeamMembers(sets[5]));
        Assert.Equal(["", ""], SetInfo.TeamMembers(sets[0]));
        Assert.True(SetInfo.HasEmptySlot(sets[3]));
        Assert.False(SetInfo.HasEmptySlot(sets[0]));
        Assert.Equal("3–1", SetInfo.ScoreText(sets[4]));
        Assert.Equal("", SetInfo.ScoreText(sets[0]));
    }

    [Fact]
    public void GroupsAndFiltersSets()
    {
        var sets = Sets();
        Assert.Equal("in_progress:2 called:3,6 upcoming:1,4", GroupIds(SetInfo.GroupSets(sets)));
        Assert.Equal("in_progress:2", GroupIds(SetInfo.GroupSets(sets, SetInfo.ShowInProgress)));
        Assert.Equal("completed:5", GroupIds(SetInfo.GroupSets(sets, SetInfo.ShowCompleted)));
        Assert.Equal(SetInfo.StatusOrder, SetInfo.GroupSets(sets, SetInfo.ShowAll).Select(g => g.Status));
        Assert.Equal("in_progress:2", GroupIds(SetInfo.GroupSets(sets, text: "kaito")));
        Assert.Equal("called:3", GroupIds(SetInfo.GroupSets(sets, text: "mainstage sable")));
        Assert.Equal("called:6", GroupIds(SetInfo.GroupSets(sets, text: "LUX")));
        Assert.Equal("upcoming:4", GroupIds(SetInfo.GroupSets(sets, text: "losers")));
        Assert.Empty(SetInfo.GroupSets(sets, text: "nobody"));
        Assert.EndsWith("upcoming:1", GroupIds(SetInfo.GroupSets(sets, hideEmptySlots: true)));
        Assert.Equal("in_progress:2 called:3", GroupIds(SetInfo.GroupSets(sets, stream: "mainstage")));
        Assert.Equal("upcoming:4", GroupIds(SetInfo.GroupSets(sets, station: "4")));
        Assert.Equal("upcoming:4", GroupIds(SetInfo.GroupSets(sets, phase: "Top 8")));

        var (streams, stations, phases) = SetInfo.FilterOptions(sets);
        Assert.Equal(["mainstage"], streams);
        // By number, not as text
        Assert.Equal(["1", "4", "6", "10"], stations);
        Assert.Equal(["Top 32", "Top 8"], phases);
    }

    static JsonObject Finished(IEnumerable<JsonObject> sets) =>
        new() { ["progress"] = 0, ["totalPages"] = 0, ["sets"] = new JsonArray([.. sets.Select(s => (JsonNode)s.DeepClone())]) };

    static (SelectSetWindow Window, List<bool> Fetches, List<JsonNode?> Loads, ScoreboardView Board, Window Host) OpenSetList(AppServices app)
    {
        var (board, loads, host) = Tracked(app);
        var fetches = new List<bool>();
        var window = new SelectSetWindow(app, board) { Fetch = fetches.Add };
        window.LoadSets();
        window.Show();
        Settle();
        return (window, fetches, loads, board, host);
    }

    [AvaloniaFact]
    public void TheSetListFetchesAndGroupsSets()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (window, fetches, _, _, host) = OpenSetList(app);
        // Not finished sets only, until the completed ones are asked for
        Assert.Equal([false], fetches);
        Assert.True(window.IsLoading);
        Assert.False(window.CanLoad);
        window.SetsUpdated(new JsonObject { ["progress"] = 2, ["totalPages"] = 5, ["sets"] = new JsonArray() });
        Assert.Equal((2, 5), window.ProgressValue);

        window.SetsUpdated(Finished(Sets().Where(s => (int)s["state"]! != Done)));
        Assert.False(window.IsLoading);
        Assert.Equal([(SetInfo.InProgress, 1), 2, (SetInfo.Called, 2), 3, 6, (SetInfo.Upcoming, 2), 1, 4], window.Rows);
        Assert.True(File.Exists(Screenshot(window, "scoreboard-set-list")));

        // Completed: they're fetched, once
        window.SetShowing(SetInfo.ShowCompleted);
        Assert.Equal([false, true], fetches);
        window.SetsUpdated(Finished(Sets()));
        Assert.Equal([(SetInfo.Completed, 1), 5], window.Rows);
        window.SetShowing(SetInfo.ShowAll);
        window.SetShowing(SetInfo.ShowNotFinished);
        Assert.Equal([false, true], fetches);
        Assert.DoesNotContain(5, window.Rows);
        window.Close();
        host.Close();
    }

    [AvaloniaFact]
    public void TheSetListSelectsAndLoads()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (window, _, loads, board, host) = OpenSetList(app);
        window.SetsUpdated(Finished(Sets()));

        // The first set is selected and shown
        Assert.Equal(2, (int)window.SelectedSet!["id"]!);
        Assert.Equal("Kaito", window.DetailsName(0));
        Assert.Equal(("mainstage", "https://twitch.tv/mainstage"), window.FactValues["stream"]);
        Assert.True(window.CanLoad);

        // Up and down skip the headers
        window.MoveSelection(1);
        Assert.Equal(3, (int)window.SelectedSet!["id"]!);
        window.MoveSelection(1);
        Assert.Equal(6, (int)window.SelectedSet!["id"]!);
        window.MoveSelection(1);
        Assert.Equal(1, (int)window.SelectedSet!["id"]!);
        window.MoveSelection(-1);
        window.MoveSelection(-1);
        Assert.Equal(3, (int)window.SelectedSet!["id"]!);

        // The selection stays while it's still listed
        window.SearchText = "mainstage";
        Settle();
        Assert.Equal(3, (int)window.SelectedSet!["id"]!);
        window.SearchText = "pell";
        Settle();
        Assert.Equal(1, (int)window.SelectedSet!["id"]!);

        // Nothing matches: nothing to load
        window.SearchText = "nobody";
        Settle();
        Assert.Null(window.SelectedSet);
        Assert.False(window.CanLoad);
        window.LoadSelectedSet();
        Assert.Empty(loads);

        window.SearchText = "";
        Settle();
        window.HideEmpty = true;
        Assert.DoesNotContain(4, window.Rows);
        // The filters list what the sets have, and keep what was picked
        window.SetFilter("station", "6");
        Assert.Equal([(SetInfo.Called, 1), 6], window.Rows);
        Assert.Equal("Corr, Lux", window.DetailsMembers(1));
        window.SetsUpdated(Finished(Sets()));
        Assert.Equal("6", window.Filter("station"));

        // Loading
        window.SetFilter("station", null);
        window.SearchText = "sable";
        Settle();
        Assert.True(window.KeepScoresUpdated);
        window.LoadSelectedSet();
        Assert.Equal([3], Ids(loads));
        Assert.Equal("set", Text(app, "score.1.auto_update"));
        Assert.Equal(3, (int)board.LastSetSelected!);
        Assert.True(board.TrackingBar.IsVisible);

        // As the setting says each time it opens, changed for one set only
        app.Settings.Set("general.disable_autoupdate", true);
        var second = new SelectSetWindow(app, board) { Fetch = _ => { } };
        Assert.False(second.KeepScoresUpdated);
        second.SetsUpdated(Finished(Sets()));
        second.Select(6);
        second.KeepScoresUpdated = true;
        second.LoadSelectedSet();
        Assert.Same(board.AutoUpdateData, board.TrackedSet);
        Assert.True((bool)board.AutoUpdateData!["keep_updated"]!);
        host.Close();
    }

    [AvaloniaFact]
    public void TheStationListStartsTracking()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (board, _, host) = Tracked(app);
        var window = new SelectStationWindow(app, board) { Fetch = () => { } };
        window.LoadStations();
        window.SetStations(new JsonArray(
            new JsonObject { ["id"] = 10, ["identifier"] = "4", ["type"] = "station", ["stream"] = "main" },
            new JsonObject { ["id"] = 11, ["identifier"] = "main", ["type"] = "stream" }));
        Assert.Equal(["Stream main", "Station 4  ·  main"], window.Entries);
        window.StartFromNext = true;
        window.StartTracking();
        Assert.Equal("main", (string?)board.LastStationSelected!["identifier"]);
        Assert.True((bool)board.LastStationSelected!["wait_for_next"]!);
        host.Close();
    }

    // =====================================================
    // MOVING PLAYERS (test_player_drag.py)
    // =====================================================
    sealed class Fake(string name)
    {
        public string Name = name;
        public override string ToString() => Name;
    }

    static string Swapped(List<Fake> team, List<Fake> other, Fake source, Fake target)
    {
        foreach (var (a, b) in ScoreboardView.MovePairs<Fake>([team, other], source, target)) (a.Name, b.Name) = (b.Name, a.Name);
        return string.Concat(team.Select(f => f.Name)) + "|" + string.Concat(other.Select(f => f.Name));
    }

    static (List<Fake>, List<Fake>) Teams() => ([.. "ABCD".Select(c => new Fake(c.ToString()))], [.. "WXYZ".Select(c => new Fake(c.ToString()))]);

    [Fact]
    public void PlayersMoveByTheirPlaces()
    {
        var (t1, t2) = Teams();
        Assert.Equal("BCAD|WXYZ", Swapped(t1, t2, t1[0], t1[2]));
        (t1, t2) = Teams();
        Assert.Equal("ADBC|WXYZ", Swapped(t1, t2, t1[3], t1[1]));
        (t1, t2) = Teams();
        // Across the teams they swap
        Assert.Equal("AZCD|WXYB", Swapped(t1, t2, t1[1], t2[3]));
        Assert.Empty(ScoreboardView.MovePairs<Fake>([t1, t2], t1[0], t1[0]));
        Assert.Empty(ScoreboardView.MovePairs<Fake>([t1, t2], new Fake("Q"), t1[0]));
    }

    [AvaloniaFact]
    public void MovingACardMovesItsPlayer()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (board, _, window) = Board(app);
        board.SetPlayerCount(3);
        foreach (var (card, name) in board.Team1.Zip(new[] { "Ash", "Pim", "Lux" })) card.SetData(new JsonObject { ["gamerTag"] = name, ["id"] = name });
        var asked = new List<string>();
        foreach (var card in board.Team1) card.IdChanged += () => asked.Add(card.Path);
        board.MovePlayer(board.Team1[0], board.Team1[2]);
        Assert.Equal(["Pim", "Lux", "Ash"], board.Team1.Select(c => c.GamerTag));
        Assert.Equal("Ash", Text(app, "score.1.team.1.player.3.id"));
        // Asked once for each player whose place changed
        Assert.Equal(3, asked.Count);
        board.Team1[2].SwapWith(board.Team1[1]);
        Assert.Equal(["Pim", "Ash", "Lux"], board.Team1.Select(c => c.GamerTag));
        window.Close();
    }

    // =====================================================
    // GAMES (test_games_tracker.py, test_game_report.py)
    // =====================================================
    static GamesTracker Tracker(int?[] winners, double width = 300)
    {
        var report = new GameReport();
        report.SetBestOf(winners.Length);
        for (var i = 0; i < winners.Length; i++) report.SetWinner(i, winners[i]);
        var tracker = new GamesTracker();
        tracker.SetColors(Color.Parse("#e53935"), Color.Parse("#1e88e5"));
        tracker.SetGames(report.Games, report.CurrentGameIndex());
        tracker.Measure(new Size(width, 200));
        tracker.Arrange(new Rect(0, 0, width, tracker.DesiredSize.Height));
        return tracker;
    }

    [AvaloniaFact]
    public void TheGamesTrackerDrawsEachGame()
    {
        var tracker = Tracker([1, 2, GameReport.Draw, null, null]);
        var rects = tracker.Rects();
        Assert.Equal(5, rects.Count);
        // Centered in one row
        Assert.Single(rects.Select(r => r.Top).Distinct());
        Assert.True(Math.Abs(rects[0].Left - (tracker.Bounds.Width - rects[^1].Right)) <= 2);
        Assert.Equal(3, tracker.Current);
        Assert.Equal(1, tracker.IndexAt(rects[1].Center));
        Assert.Equal(-1, tracker.IndexAt(new Point(rects[0].Right + 2.5, rects[0].Center.Y)));

        using var bitmap = new RenderTargetBitmap(new PixelSize(300, (int)tracker.Bounds.Height));
        bitmap.Render(tracker);
        Color Pixel(Point p)
        {
            var pixel = new byte[4];
            var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
            try
            {
                bitmap.CopyPixels(new PixelRect((int)p.X, (int)p.Y, 1, 1), buffer, 4, 4);
                System.Runtime.InteropServices.Marshal.Copy(buffer, pixel, 0, 4);
            }
            finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer); }
            return Color.FromRgb(pixel[2], pixel[1], pixel[0]);
        }
        bool Close(Color a, string b) => Math.Abs(a.R - Color.Parse(b).R) <= 12 && Math.Abs(a.G - Color.Parse(b).G) <= 12 && Math.Abs(a.B - Color.Parse(b).B) <= 12;
        var corner = new Point(5, 5);
        Assert.True(Close(Pixel(rects[0].TopLeft + corner), "#e53935"));
        Assert.True(Close(Pixel(rects[1].TopLeft + corner), "#1e88e5"));
        // A draw: team 1's color top left, team 2's bottom right
        Assert.True(Close(Pixel(rects[2].TopLeft + corner), "#e53935"));
        Assert.True(Close(Pixel(rects[2].BottomRight - corner), "#1e88e5"));
        var empty = Pixel(rects[3].TopLeft + corner);
        Assert.False(Close(empty, "#e53935") || Close(empty, "#1e88e5"));
    }

    [AvaloniaFact]
    public void TheGamesTrackerWrapsAndHides()
    {
        var tracker = Tracker([null, null, null, null, null, null, null], 3 * GamesTracker.Square + 20);
        Assert.Equal(3, tracker.Rects().Select(r => r.Top).Distinct().Count());
        Assert.Equal(tracker.HeightForWidth(tracker.Bounds.Width), tracker.DesiredSize.Height);
        tracker.SetGames([], 0);
        Assert.False(tracker.IsVisible);
    }

    [AvaloniaFact]
    public void GamesAndTheScoreFollowEachOther()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (board, _, window) = Board(app);
        board.SetBestOf(3);
        Assert.Equal(3, board.GamesTracker.Games.Count);
        // A game won from the tracker counts in the score
        board.GamesController.SetWinner(0, 2);
        Assert.Equal((0, 1), board.Score);
        Assert.Equal(1, (int)S(app, "score.1.team.2.score")!);
        Assert.Equal(1, board.GamesTracker.Current);
        // And the score adds wins to the next games, or takes the last ones away
        board.SetScore(1, 1);
        Assert.Equal([2, 1, null], board.Games.Games.Select(g => g.Winner));
        board.SetScore(0, 1);
        Assert.Equal([2, null, null], board.Games.Games.Select(g => g.Winner));
        Assert.Contains("Won by", board.GamesController.GameTooltip(0));
        // Swapping the teams swaps who won
        board.SwapTeams();
        Assert.Equal([1, null, null], board.Games.Games.Select(g => g.Winner));
        Assert.Equal(1, (int)S(app, "score.1.games.1.winner")!);
        // A new set starts with no games played
        board.LoadMatch = (_, _, _, _) => { };
        board.NewSetSelected(Set(9, "set"));
        Assert.Null(S(app, "score.1.games.1.winner"));
        Assert.Equal(9, (int)S(app, "score.1.report.setId")!);
        window.Close();
    }
}

/// <summary>A tournament provider that's only there to be named.</summary>
sealed class FakeProvider(AppServices app, string name) : TournamentDataProvider("https://fake.gg/event", app.Context)
{
    public override string Name => name;
    public override string Host => "fake.gg";
    public override string GameIdKind => "startgg";
    public override string? GetIconURL() => null;
    public override JsonObject GetTournamentData(CancellationToken cancel = default) => [];
    public override JsonArray GetTournamentPhases(CancellationToken cancel = default) => [];
    public override JsonObject GetTournamentPhaseGroup(JsonNode id, CancellationToken cancel = default) => [];
    public override JsonObject? GetMatch(JsonNode? setId, CancellationToken cancel = default) => new() { ["id"] = setId?.DeepClone() };
    public override JsonArray GetMatches(bool getFinished = false, Action<int, int>? progress = null, CancellationToken cancel = default) => [];
    public override JsonObject GetFutureMatch(JsonNode? matchId, CancellationToken cancel = default) => [];
    public override JsonObject GetFutureMatchesList(IReadOnlyList<JsonObject> sets, CancellationToken cancel = default) => [];
    public override JsonArray GetStations(CancellationToken cancel = default) => [];
    public override JsonObject GetStreamQueue(CancellationToken cancel = default) => [];
    public override JsonNode? GetStreamMatchId(JsonNode? station) => null;
    public override JsonArray? GetStationMatchsId(JsonNode? stationId) => null;
    public override JsonObject? GetRecentSets(JsonNode id1, JsonNode id2, JsonNode? videogame, JsonNode? requestTime, CancellationToken cancel = default) => null;
    public override JsonObject GetLastSets(JsonNode? playerID, JsonNode? playerNumber, CancellationToken cancel = default) => [];
    public override JsonArray GetCompletedSets(CancellationToken cancel = default) => [];
    public override JsonObject GetPlayerHistoryStandings(JsonNode? playerID, JsonNode? playerNumber, JsonNode? gameType, CancellationToken cancel = default) => [];
    public override JsonArray GetStandings(int playerNumber, Action<int, int>? progress = null, CancellationToken cancel = default) => [];
}
