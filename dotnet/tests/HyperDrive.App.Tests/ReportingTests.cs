using System.Net;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using HyperDrive.App.Panels;
using HyperDrive.App.Panels.Scoreboard;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using HyperDrive.Core;
using HyperDrive.Core.Tournament;
using HyperDrive.Server;

namespace HyperDrive.App.Tests;

/// <summary>Reporting a scoreboard's set to start.gg (test_report_dirty.py: when its games stop being
/// "changed here"), the games pop-ups (GamesPopup.py) and the web reporting the program serves.
/// start.gg is a held HTTP handler: each request waits until the test lets start.gg answer it.</summary>
public class ReportingTests
{
    static ReportingTests() => Icon.Folder = Path.Combine(TestRoot.Repo, "assets", "icons");

    /// <summary>start.gg's official API, answering when told to.</summary>
    sealed class HeldStartGG : HttpMessageHandler
    {
        readonly SemaphoreSlim _go = new(0);
        public readonly List<JsonObject> Sent = [];
        /// <summary>What the next requests are answered with: a status and body, else 200 with data.</summary>
        public readonly Queue<(int Status, string Body)> Answers = new();
        public int Waiting;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var body = Json.ParseObject(await request.Content!.ReadAsStringAsync(cancel));
            Interlocked.Increment(ref Waiting);
            await _go.WaitAsync(cancel);
            Interlocked.Decrement(ref Waiting);
            (int, string) answer;
            lock (Sent)
            {
                Sent.Add((JsonObject)body["variables"]!);
                answer = Answers.Count > 0 ? Answers.Dequeue() : (200, """{"data": {"x": {"id": 1}}}""");
            }
            return new HttpResponseMessage((HttpStatusCode)answer.Item1) { Content = new StringContent(answer.Item2) };
        }

        public JsonObject Last
        {
            get { lock (Sent) return Sent[^1]; }
        }

        /// <summary>Lets start.gg answer the request waiting, and the program take the answer.</summary>
        public void RunNext(AppServices app)
        {
            WaitFor(() => Waiting > 0, "No request was sent");
            var finished = 0;
            void Finished(int s, ReportRequest r, bool ok) => Interlocked.Increment(ref finished);
            app.Reporter.RequestFinished += Finished;
            _go.Release();
            WaitFor(() => finished > 0, "start.gg's answer wasn't taken");
            app.Reporter.RequestFinished -= Finished;
            Settle();
        }
    }

    static void WaitFor(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, what);
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }

    static void Settle()
    {
        for (var i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();
    }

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

    /// <summary>The program with a start.gg token, its reporter on start (given up on at the first
    /// network failure), and a scoreboard in a window.</summary>
    static (AppServices App, HeldStartGG StartGG, ScoreboardView Board, Window Window) Program(TestRoot root, Action<AppServices>? before = null)
    {
        var startgg = new HeldStartGG();
        var app = new AppServices(root.Path, reporter: settings => new StartGGReporter(settings, new HttpClient(startgg), []));
        app.Load();
        app.Settings.Set("api_keys.startgg", "token");
        Theme.Apply(Application.Current!, app.Settings);
        before?.Invoke(app);
        var panel = new ScoreboardPanel(app);
        app.Scoreboards.SetAmount(1);
        var window = new Window { Width = 1200, Height = 900, Content = panel.CreateView() };
        window.Show();
        Settle();
        return (app, startgg, (ScoreboardView)app.Scoreboards.Get(1)!, window);
    }

    /// <summary>Set id loaded, as start.gg has it: no games yet (state 2: already in progress).</summary>
    static ScoreboardGames Setup(ScoreboardView board, string setId = "100")
    {
        var games = board.GamesController;
        board.SetBestOf(5);
        games.NewSet(setId);
        games.ApplySetData(new JsonObject { ["id"] = setId, ["entrant_ids"] = new JsonArray("11", "22"), ["state"] = 2, ["games"] = new JsonArray() });
        Assert.Equal((true, ""), games.CanSend());
        return games;
    }

    /// <summary>start.gg's games arrive for the set, as a refresh brings them.</summary>
    static void ProviderGames(ScoreboardGames games, params int[] winners) => games.ApplySetData(new JsonObject
    {
        ["id"] = games.SetId!.DeepClone(), ["entrant_ids"] = new JsonArray("11", "22"), ["state"] = 2,
        ["games"] = new JsonArray([.. winners.Select(w => (JsonNode?)new JsonObject { ["winner"] = w, ["stage"] = null, ["characters"] = new JsonArray(new JsonArray(), new JsonArray()) })]),
    });

    static int?[] Winners(ScoreboardGames games) => [.. games.Report.Games.Select(g => g.Winner).Where(w => w is not null)];

    // =====================================================
    // DIRTY (test_report_dirty.py)
    // =====================================================
    [AvaloniaFact]
    public void DirtyUntilStartGGTakesIt()
    {
        using var root = new TestRoot();
        var (app, startgg, board, window) = Program(root);
        var games = Setup(board);
        games.SetWinner(0, 1);
        Assert.True(games.Dirty);
        Assert.True(games.LiveUpdateWaiting);
        games.StopLiveUpdate();
        games.SendLiveUpdate();
        // Queued, not taken yet: still dirty
        WaitFor(() => startgg.Waiting == 1, "The update wasn't sent");
        Assert.True(games.Dirty, "dirty was cleared when the update was only queued");

        startgg.RunNext(app);
        Assert.Equal("11", (string?)startgg.Last["gameData"]![0]!["winnerId"]);
        Assert.False(games.Dirty, "start.gg took the games: not dirty anymore");
        Assert.Equal("synced", (string?)app.State.Get("score.1.report.status"));
        Assert.Equal((Tr.App("Games sent to start.gg"), ScoreboardGames.StatusKindOk), games.Status());
        window.Close();
    }

    [AvaloniaFact]
    public void DirtyWhenGivenUp()
    {
        foreach (var failure in new[] { (200, """{"errors": [{"message": "not an admin"}]}"""), (500, "{}") })
        {
            using var root = new TestRoot();
            var (app, startgg, board, window) = Program(root);
            var games = Setup(board);
            games.SetWinner(0, 1);
            games.StopLiveUpdate();
            startgg.Answers.Enqueue(failure);
            games.SendLiveUpdate();
            startgg.RunNext(app);
            Assert.Equal(StartGGReporter.StatusError, app.Reporter.Status(1).State);
            Assert.True(games.Dirty, $"{failure}: the games never reached start.gg");
            Assert.Equal(ScoreboardGames.StatusKindError, games.Status().Kind);

            // A refresh brings start.gg's games: the ones here are kept, even once the grace period
            // after sending is over
            games.LastSent = 0;
            Assert.True(games.HoldProviderResults());
            ProviderGames(games, 1);
            Assert.Equal([1], Winners(games));

            // Retried, and taken this time
            Assert.True(games.CanRetry());
            games.RetryLast();
            startgg.RunNext(app);
            Assert.False(games.Dirty);
            window.Close();
        }
    }

    [AvaloniaFact]
    public void DirtyWhenChangedSinceSent()
    {
        using var root = new TestRoot();
        var (app, startgg, board, window) = Program(root);
        var games = Setup(board);
        games.SetWinner(0, 1);
        games.StopLiveUpdate();
        games.SendLiveUpdate();
        // Another game while the first update is on its way
        games.SetWinner(1, 2);
        games.StopLiveUpdate();
        startgg.RunNext(app);
        Assert.True(games.Dirty, "the second game isn't on start.gg yet");

        games.SendLiveUpdate();
        startgg.RunNext(app);
        Assert.Equal(2, startgg.Last["gameData"]!.AsArray().Count);
        Assert.False(games.Dirty);
        window.Close();
    }

    [AvaloniaFact]
    public void ReportClearsDirty()
    {
        using var root = new TestRoot();
        var (app, startgg, board, window) = Program(root);
        app.Settings.Set("startgg_reporting.confirm_report", false);
        var games = Setup(board);
        JsonNode? finished = null;
        board.SetFinished += id => finished = id;
        for (var game = 0; game < 3; game++) games.SetWinner(game, 1);
        games.StopLiveUpdate();
        _ = games.ReportSet();
        Assert.True(games.Dirty);
        startgg.RunNext(app);
        Assert.False(games.Dirty);
        Assert.True(games.Reported());
        Assert.True(startgg.Last.ContainsKey("winnerId"));
        Assert.Equal("11", (string?)startgg.Last["winnerId"]);
        Assert.Equal("reported", (string?)app.State.Get("score.1.report.status"));
        // The scoreboard knows the set is over
        Assert.Equal("100", Json.PyText(finished));
        window.Close();
    }

    [AvaloniaFact]
    public void LateReportOfThePreviousSet()
    {
        using var root = new TestRoot();
        var (app, startgg, board, window) = Program(root);
        app.Settings.Set("startgg_reporting.confirm_report", false);
        var games = Setup(board, "100");
        for (var game = 0; game < 3; game++) games.SetWinner(game, 1);
        games.StopLiveUpdate();
        _ = games.ReportSet();

        // The next set is loaded before start.gg answered
        games.NewSet("200");
        games.ApplySetData(new JsonObject { ["id"] = "200", ["entrant_ids"] = new JsonArray("33", "44"), ["state"] = 2, ["games"] = new JsonArray() });
        startgg.RunNext(app);
        var status = app.Reporter.Status(1);
        Assert.Equal(StartGGReporter.StatusReported, status.State);
        Assert.Equal("100", status.SetId);

        // Set 100's report says nothing about set 200
        Assert.False(games.Reported(), "set 200 looks reported");
        Assert.NotEqual(Tr.App("Reported to start.gg"), games.Status().Text);
        Assert.False(games.Dirty);

        // ...and its games are still sent
        games.SetWinner(0, 2);
        games.StopLiveUpdate();
        games.SendLiveUpdate();
        WaitFor(() => startgg.Waiting == 1, "set 200's games weren't sent");
        startgg.RunNext(app);
        Assert.Equal("200", (string?)startgg.Last["setId"]);
        Assert.Equal("44", (string?)startgg.Last["gameData"]![0]!["winnerId"]);
        Assert.False(games.Dirty);
        window.Close();
    }

    [AvaloniaFact]
    public void ASetToStartIsMarkedInProgressOnce()
    {
        using var root = new TestRoot();
        var (app, startgg, board, window) = Program(root);
        var games = board.GamesController;
        games.NewSet("300");
        var data = new JsonObject { ["id"] = "300", ["entrant_ids"] = new JsonArray("1", "2"), ["state"] = 1 };
        games.ApplySetData(data);
        games.ApplySetData(data);
        startgg.RunNext(app);
        Assert.Single(startgg.Sent);
        Assert.Equal("""{"setId":"300"}""", startgg.Last.ToJsonString());
        // Not without a token, nor for a set whose bracket hasn't started
        app.Settings.Set("api_keys.startgg", "");
        Assert.Equal(Tr.App("Set a start.gg API token in Settings > API Keys to report sets"), games.CanSend().Why);
        Assert.False(games.Reporting);
        app.Settings.Set("api_keys.startgg", "token");
        games.NewSet("preview_1_2");
        Assert.Equal(Tr.App("This set's bracket hasn't started on start.gg yet"), games.CanSend().Why);
        window.Close();
    }

    // =====================================================
    // THE GAMES POP-UPS (GamesPopup.py)
    // =====================================================
    static void LoadTestGame(TestRoot root, AppServices app)
    {
        var game = Path.Combine(root.Path, "user_data", "games", "tst");
        Directory.CreateDirectory(Path.Combine(game, "base_files"));
        File.WriteAllText(Path.Combine(game, "base_files", "config.json"), """
            {"name": "Test Game", "smashgg_game_id": 1,
             "character_to_codename": {"Mario": {"codename": "mario"}, "Luigi": {"codename": "luigi"}, "Peach": {"codename": "peach"}},
             "stage_to_codename": {"Battlefield": {"codename": "bf"}, "Final Destination": {"codename": "fd"}}}
            """);
        app.Games.LoadGames();
        app.Games.LoadGameAssets("tst");
        Settle();
    }

    static Window Show(Control content, double width = 460)
    {
        var window = new Window { Width = width, SizeToContent = SizeToContent.Height, Content = new Border { Padding = new Thickness(8), Child = content } };
        window.Show();
        Settle();
        return window;
    }

    [AvaloniaFact]
    public void TheGamePopupEditsAGame()
    {
        using var root = new TestRoot();
        var (app, startgg, board, window) = Program(root);
        LoadTestGame(root, app);
        app.Settings.Set("startgg_reporting.live_updates", false);
        Assert.True(board.GamesController.HasStages);
        board.SetTeamName(1, "Vale");
        board.SetTeamName(2, "Ninefold");
        var games = Setup(board);
        games.SetCharacters(0, 1, ["Mario"]);

        // Clicking a square of the games tracker opens its game
        board.OpenGame(0);
        Settle();
        Assert.IsType<GamePopup>(board.GamesPopup);

        var lists = new ScoreboardLists(app);
        var popup = new GamePopup(games, lists, 0, app.Games.StageItems);
        var shown = Show(popup);
        Assert.Equal(Py.App("Game {0}", 1), popup.Title);
        Assert.True(popup.ShowsNow);
        Assert.Equal("Vale", popup.WinnerText(1));

        // The winner, by key or by its button
        popup.Focus();
        shown.KeyPressQwerty(Avalonia.Input.PhysicalKey.Digit2, Avalonia.Input.RawInputModifiers.None);
        Settle();
        Assert.Equal(2, games.Report.Games[0].Winner);
        Assert.True(popup.WinnerChecked(2));
        Assert.Equal("Ninefold\n" + Tr.App("Won"), popup.WinnerText(2));
        Assert.Equal("0–1", popup.ScoreText);

        // Characters and the stage
        var luigi = lists.Characters.FindIndex(o => Py.Str(o.Data?["en_name"]) == "Luigi");
        popup.CharacterBoxes(2)[0].SelectedIndex = luigi;
        Assert.Equal(["Luigi"], games.Report.Games[0].Characters[2]);
        Assert.Equal(["Mario"], games.Report.Games[0].Characters[1]);
        popup.Stage!.SelectedIndex = 1;
        Assert.False(string.IsNullOrEmpty(games.Report.Games[0].Stage));
        Assert.Equal(games.Report.Games[0].Stage, (string?)app.State.Get("score.1.games.1.stage"));

        // The next game takes the last game's characters, shown until it has its own
        popup.Go(1);
        Assert.Equal(Py.App("Game {0}", 2), popup.Title);
        Assert.Equal(Py.App("Characters from game {0}", 1), popup.CarriedText);
        Assert.False(popup.ShowsSetOver);
        Assert.True(File.Exists(Screenshot(shown, "games-popup-game")));

        // The game that takes the set offers to report it
        games.SetWinner(1, 2);
        games.SetWinner(2, 2);
        Settle();
        Assert.True(popup.ShowsSetOver);
        Assert.Equal(Py.App("{0} wins the set {1}–{2}", "Ninefold", 3, 0), popup.SetOverText);
        Assert.True(popup.CanReport);
        // Games after the set was won aren't needed
        Assert.False(games.GameNeeded(3));
        Assert.True(File.Exists(Screenshot(shown, "games-popup-set-won")));
        shown.Close();
        window.Close();
    }

    [AvaloniaFact]
    public void TheGamesSheetReportsTheSet()
    {
        using var root = new TestRoot();
        var (app, startgg, board, window) = Program(root);
        LoadTestGame(root, app);
        app.Settings.Set("startgg_reporting.confirm_report", false);
        app.Settings.Set("startgg_reporting.live_updates", false);
        board.SetTeamName(1, "Vale");
        board.SetTeamName(2, "Ninefold");
        var games = Setup(board);
        games.SetCharacters(0, 1, ["Mario"]);
        games.SetCharacters(0, 2, ["Peach"]);

        board.OpenGames();
        Settle();
        Assert.IsType<GamesSheetPopup>(board.GamesPopup);

        var sheet = new GamesSheetPopup(games, new ScoreboardLists(app));
        var shown = Show(sheet, 680);
        Assert.Equal(5, sheet.RowCount);
        Assert.True(sheet.Highlighted(0));
        Assert.Equal(Tr.App("Report when the set ends"), sheet.ReportText);
        Assert.False(sheet.CanReport);
        Assert.Equal(Tr.App("Games are sent when the set is reported"), sheet.StatusText);

        // 1 and 2 pick the winner of the game being played
        sheet.Focus();
        foreach (var key in new[] { Avalonia.Input.PhysicalKey.Digit1, Avalonia.Input.PhysicalKey.Digit2, Avalonia.Input.PhysicalKey.Digit1, Avalonia.Input.PhysicalKey.Digit1 })
            shown.KeyPressQwerty(key, Avalonia.Input.RawInputModifiers.None);
        Settle();
        Assert.Equal([1, 2, 1, 1], Winners(games));
        Assert.Equal((3, 1), board.Score);
        Assert.Equal("3–1", sheet.ScoreText(3));
        Assert.Equal(Tr.App("Not needed"), sheet.ScoreText(4));
        Assert.True(sheet.WinnerChecked(1, 2));
        Assert.Equal(Py.App("Report {0}–{1} · {2} wins", 3, 1, "Vale"), sheet.ReportText);
        Assert.True(sheet.CanReport);
        Assert.True(File.Exists(Screenshot(shown, "games-sheet")));

        // Ctrl+Enter reports it
        shown.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.Control);
        startgg.RunNext(app);
        Assert.Equal("11", (string?)startgg.Last["winnerId"]);
        Assert.Equal(4, startgg.Last["gameData"]!.AsArray().Count);
        Settle();
        Assert.Equal(Tr.App("Reported to start.gg"), sheet.ReportText);
        Assert.False(sheet.CanReport);
        Assert.Equal(Tr.App("Reported to start.gg"), sheet.StatusText);
        Assert.True(File.Exists(Screenshot(shown, "games-sheet-reported")));
        shown.Close();
        window.Close();
    }

    [AvaloniaFact]
    public void TheScoreboardShowsTheReportStatus()
    {
        using var root = new TestRoot();
        var (app, startgg, board, window) = Program(root);
        board.SetTeamName(1, "Vale");
        board.SetTeamName(2, "Ninefold");
        var loads = new List<JsonNode?>();
        board.LoadMatch = (id, _, _, _) => loads.Add(id?.DeepClone());
        board.NewSetSelected(new JsonObject { ["id"] = "100", ["auto_update"] = "set", ["keep_updated"] = true });
        board.UpdateSetData(new JsonObject
        {
            ["id"] = "100", ["bestOf"] = 3, ["team1score"] = 0, ["team2score"] = 0, ["entrant_ids"] = new JsonArray("11", "22"), ["state"] = 2,
        });
        Assert.True(board.TrackingBar.IsVisible);
        Assert.Equal(Tr.App("Live on start.gg"), board.TrackingBar.ReportText);

        // A game won here is sent, and start.gg's older score doesn't undo it meanwhile
        board.SetScore(1, 0);
        board.GamesController.StopLiveUpdate();
        board.GamesController.SendLiveUpdate();
        board.UpdateSetData(new JsonObject { ["id"] = "100", ["team1score"] = 0, ["team2score"] = 0, ["state"] = 2 });
        Assert.Equal((1, 0), board.Score);
        startgg.RunNext(app);
        Assert.Equal(Tr.App("Games sent to start.gg"), board.TrackingBar.ReportText);
        Assert.True(File.Exists(Screenshot(window, "scoreboard-report-status")));
        window.Close();
    }

    // =====================================================
    // WEB REPORTING
    // =====================================================
    [AvaloniaFact]
    public void TheWebPagesReportTheLoadedEvent()
    {
        using var root = new TestRoot();
        var (app, _, _, window) = Program(root);
        Assert.Equal("NO_TOURNAMENT", Assert.Throws<ReportingError>(() => app.Reporting.Sets(false)).Code);
        app.Tournament.Provider = new FakeProvider(app, "ParryGG");
        Assert.Equal("NOT_STARTGG", Assert.Throws<ReportingError>(() => app.Reporting.StationSets()).Code);
        Assert.True(app.Reporting.HasToken());
        Assert.Empty(app.Reporting.Submissions(null)!.AsArray());
        Assert.Equal(Path.Combine(app.Root, "user_data", "web_reporting.json"), app.Reporting.Store.Path);
        window.Close();
    }
}
