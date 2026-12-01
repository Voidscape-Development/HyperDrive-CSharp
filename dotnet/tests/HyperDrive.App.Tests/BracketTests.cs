using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperDrive.App.Panels;
using HyperDrive.App.Theming;
using HyperDrive.App.Views;
using HyperDrive.Core;
using HyperDrive.Core.Brackets;
using HyperDrive.Server;
using static HyperDrive.Core.Brackets.Bracket;
using Focus = HyperDrive.Core.Brackets.BracketFocus;

namespace HyperDrive.App.Tests;

public class BracketTests
{
    static void Settle()
    {
        for (var i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();
    }

    static bool AllSetsShown(BracketView view) => view.VisibleWorld.Inflate(0.5).Contains(view.Content.Deflate(30));

    // =====================================================
    // THE VIEW: ZOOM AND FIT (test_bracket_view.py)
    // =====================================================
    /// <summary>A bracket set while the view is hidden (behind another tab at startup).</summary>
    static (Window Window, TabControl Tabs, BracketView View) HiddenView()
    {
        var view = new BracketView();
        var tabs = new TabControl
        {
            ItemsSource = new[] { new TabItem { Header = "Other", Content = new Border() }, new TabItem { Header = "Bracket", Content = view } },
        };
        var window = new Window { Width = 1200, Height = 800, Content = tabs };
        window.Show();
        view.SetBracket(BracketGenerator.Generate(DoubleElimination, Enumerable.Range(1, 32)));
        Settle();
        return (window, tabs, view);
    }

    [AvaloniaFact]
    public void FitsWhenShown()
    {
        var (window, tabs, view) = HiddenView();
        Assert.Equal(1, view.Zoom);
        tabs.SelectedIndex = 1;
        Settle();
        var fitted = view.Zoom;
        Assert.True(fitted < 1);
        Assert.True(AllSetsShown(view));
        // The same as fitting it by hand at that size
        view.FitInView();
        Assert.Equal(fitted, view.Zoom, 6);
        window.Close();
    }

    [AvaloniaFact]
    public void FitFollowsTheSize()
    {
        var (window, tabs, view) = HiddenView();
        tabs.SelectedIndex = 1;
        Settle();
        var before = view.Zoom;
        window.Width = 1600;
        window.Height = 1000;
        Settle();
        Assert.True(view.Zoom > before);
        Assert.True(AllSetsShown(view));
        window.Close();
    }

    [AvaloniaFact]
    public void ZoomingStopsTheFit()
    {
        var (window, tabs, view) = HiddenView();
        tabs.SelectedIndex = 1;
        Settle();
        window.MouseWheel(new Point(300, 300), new Vector(0, 1));
        var zoomed = view.Zoom;
        Assert.True(zoomed > 0);
        window.Width = 1600;
        Settle();
        Assert.False(view.AutoFit);
        Assert.Equal(zoomed, view.Zoom, 6);

        // The buttons zoom around the middle, within limits
        view.ZoomBy(100);
        Assert.Equal(BracketView.MaxZoom, view.Zoom, 6);
        view.FitInView();
        Assert.True(view.AutoFit);
        window.Close();
    }

    [AvaloniaFact]
    public void Progressions()
    {
        // Sets whose winners go on to another phase say so, with the phase taking them when there's one
        var view = new BracketView { ProgressionTarget = place => place == 1 ? "Top 8" : null };
        view.SetBracket(BracketGenerator.Generate(DoubleElimination, Enumerable.Range(1, 8), progressionsOut: 2));
        Assert.Equal(["Goes on", "To Top 8"], view.ProgressionLabels.Order());
        Assert.Equal(2, view.Bracket!.ProgressionMatches().Count);

        view.SetBracket(BracketGenerator.Generate(SingleElimination, Enumerable.Range(1, 8), progressionsOut: 4));
        Assert.Equal(["Goes on", "Goes on", "Goes on", "To Top 8"], view.ProgressionLabels.Order());

        // Without progressions out, nothing goes on
        view.SetBracket(BracketGenerator.Generate(DoubleElimination, Enumerable.Range(1, 8)));
        Assert.Empty(view.ProgressionLabels);
    }

    // =====================================================
    // THE VIEW: EDITING AND SELECTING
    // =====================================================
    static (Window Window, BracketView View) Shown(Bracket bracket)
    {
        var view = new BracketView { PlayerName = p => $"P{p}", RosterIds = () => Enumerable.Range(1, 8) };
        var window = new Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        view.SetBracket(bracket);
        Settle();
        view.SetView(1, default);
        return (window, view);
    }

    [AvaloniaFact]
    public void DraggingAPlayerSwapsThem()
    {
        var (window, view) = Shown(BracketGenerator.Generate(SingleElimination, Enumerable.Range(1, 8)));
        var edits = 0;
        view.Edited += () => edits++;
        var first = view.Bracket!.Columns(SideWinners)[0];
        var (a, b) = (first[0], first[1]);
        Assert.Equal([1, 8], a.Players);
        var other = b.Players[0];
        var from = view.SlotPoint(a.Id, 1);
        var to = view.SlotPoint(b.Id, 0);
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(from + new Vector(20, 20));
        window.MouseMove(to);
        window.MouseUp(to, MouseButton.Left);
        Assert.Equal(1, edits);
        Assert.Equal(8, b.Players[0]);
        Assert.Equal(other, a.Players[1]);
        Assert.True(view.Bracket.HasOverrides());

        // Dragging where there's no set pans the bracket instead, once it's bigger than the view
        view.SetView(2, default);
        var offset = view.Offset;
        window.MouseDown(new Point(5, 5), MouseButton.Left);
        window.MouseMove(new Point(5, 5));
        window.MouseMove(new Point(-200, -100));
        window.MouseUp(new Point(-200, -100), MouseButton.Left);
        Assert.Equal(1, edits);
        Assert.False(view.AutoFit);
        Assert.NotEqual(offset, view.Offset);
        window.Close();
    }

    [AvaloniaFact]
    public void CtrlClickSelects()
    {
        var (window, view) = Shown(BracketGenerator.Generate(DoubleElimination, Enumerable.Range(1, 8)));
        var unselected = new List<string>();
        view.Unselected += (sets, rounds) => unselected.AddRange(sets.Concat(rounds));
        var set = view.Bracket!.Columns(SideWinners)[0][0];
        var point = view.SlotPoint(set.Id, 0);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
        Assert.Equal([set.Id], view.Selected);
        var header = view.HeaderPoint("winners:1");
        window.MouseDown(header, MouseButton.Left, RawInputModifiers.Control);
        window.MouseUp(header, MouseButton.Left, RawInputModifiers.Control);
        Assert.Equal(["winners:1"], view.SelectedRounds);

        window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
        Assert.Empty(view.Selected);
        Assert.Equal([set.Id], unselected);

        // Rebuilt without the round: it can't stay selected
        view.SetBracket(BracketGenerator.Generate(RoundRobin, Enumerable.Range(1, 4)), fit: false);
        Assert.Empty(view.SelectedRounds);
        window.Close();
    }

    [AvaloniaFact]
    public void EditingASet()
    {
        var (window, view) = Shown(BracketGenerator.Generate(SingleElimination, Enumerable.Range(1, 4)));
        var bracket = view.Bracket!;
        var semi = bracket.Columns(SideWinners)[0][0];
        var final = bracket.Columns(SideWinners)[1][0];
        Assert.Equal(Pending, final.Players[0]);

        // The editor: scores, then who won by hand, then players put there by hand
        var editor = new MatchEditor(view, semi);
        Assert.StartsWith("From the bracket (P1)", editor.Players[0].SelectedItem!.ToString());
        editor.Scores[0].Value = 3;
        editor.Scores[1].Value = 1;
        editor.Finished.IsChecked = true;
        editor.Apply();
        Assert.Equal([3, 1], semi.Score);
        Assert.Equal(1, final.Players[0]);

        editor = new MatchEditor(view, semi);
        editor.Winner.SelectedIndex = 2;
        editor.Players[0].SelectedIndex = 1;
        editor.Apply();
        Assert.Equal(1, semi.WinnerOverride);
        Assert.Equal(Bye, semi.Override[0]);
        Assert.Equal(4, final.Players[0]);
        editor = new MatchEditor(view, semi);
        Assert.Equal("From the bracket", editor.Players[0].Items[0]!.ToString());
        editor.ClearResult();
        Assert.Equal(0, editor.Winner.SelectedIndex);
        Assert.False(editor.Finished.IsChecked);

        // The menu: who won, the bracket's players back
        var edits = 0;
        view.Edited += () => edits++;
        static void Click(MenuFlyout menu, string header) =>
            menu.Items.OfType<MenuItem>().First(i => (string?)i.Header == header).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Click(view.MatchMenu(semi, 0), "Use the bracket's players");
        Assert.Null(semi.Override[0]);
        Click(view.MatchMenu(semi, 0), "Top player won");
        Assert.Equal(1, final.Players[0]);
        Click(view.MatchMenu(semi, 0), "Clear result");
        Assert.Equal(Pending, final.Players[0]);
        Assert.Equal(3, edits);

        view.SetRoundName("winners:2", " The Final ");
        Assert.Equal("The Final", bracket.RoundName(SideWinners, 2));
        view.SetRoundName("winners:2", "");
        Assert.False(bracket.RoundNames.ContainsKey("winners:2"));
        window.Close();
    }

    // =====================================================
    // THE PANEL: PHASES, CHANNELS AND THE STATE
    // =====================================================
    // start.gg's sets, as in Core's bracket tests
    static JsonObject Seed(int player) => new() { ["prereqType"] = "seed", ["prereqId"] = $"seed{player}", ["player"] = player };
    static JsonObject Winner(string setId) => new() { ["prereqType"] = "set", ["prereqId"] = setId, ["placement"] = 1 };
    static JsonObject Loser(string setId) => new() { ["prereqType"] = "set", ["prereqId"] = setId, ["placement"] = 2 };

    static JsonObject Set(string id, int round, string identifier, JsonObject[] slots, int?[]? score = null, bool finished = false, string? name = null) => new()
    {
        ["id"] = id, ["round"] = round, ["identifier"] = identifier, ["name"] = name, ["slots"] = new JsonArray([.. slots]),
        ["score"] = new JsonArray([.. (score ?? [null, null]).Select(s => (JsonNode?)s)]), ["finished"] = finished, ["winnerSlot"] = null,
    };

    static JsonArray DoubleElim4() =>
    [
        Set("90", 1, "B", [Seed(2), Seed(3)], [0, 2], true, "Winners Semi-Final"),
        Set("95", 1, "A", [Seed(1), Seed(4)], [2, 0], true, "Winners Semi-Final"),
        Set("80", 2, "C", [Winner("95"), Winner("90")], name: "Winners Final"),
        Set("70", -1, "D", [Loser("95"), Loser("90")], name: "Losers Semi-Final"),
        Set("60", -2, "E", [Loser("80"), Winner("70")], name: "Losers Final"),
        Set("50", 3, "F", [Winner("80"), Winner("60")], name: "Grand Final"),
        Set("51", 3, "G", [Winner("50"), Loser("50")], name: "Grand Final Reset"),
    ];

    static JsonObject PhaseGroup() => new()
    {
        ["phaseGroupId"] = 1234,
        ["entrants"] = new JsonArray([.. new[] { "Alpha", "Bravo", "Charlie", "Delta" }.Select(n => (JsonNode?)new JsonObject
        {
            ["players"] = new JsonArray(new JsonObject { ["gamerTag"] = n, ["prefix"] = n == "Bravo" ? "TEAM" : "", ["country_code"] = "BR" }),
        })]),
        ["sets"] = DoubleElim4(),
        ["entrantIds"] = new JsonArray(),
        ["progressions"] = new JsonObject(),
    };

    [AvaloniaFact]
    public void StartsWithAPhaseAndSendsTheBracket()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var manager = BracketManager.For(app);
        Assert.Same(manager, BracketManager.For(app));
        Assert.Single(manager.Tournament.Phases);
        var phase = manager.CurrentPhase!;
        Assert.Equal("Phase 1", phase.Name);
        Assert.Equal(DoubleElimination, phase.Type);

        var state = app.State;
        var phases = (JsonArray)state.Get("bracket.phases")!;
        Assert.Equal("""[{"id":"phase1","name":"Phase 1","type":"DOUBLE_ELIMINATION","source":"local","phaseGroupId":null,"channels":["main"],"current":true}]""",
            phases.ToJsonString());
        var main = (JsonObject)state.Get("bracket.channels.main")!;
        Assert.Equal(["bracket", "phase", "phaseGroup", "phaseId", "playersPath", "placement"], main.Select(p => p.Key));
        Assert.Equal("bracket.rosters.local", (string?)main["playersPath"]);
        Assert.True(Json.SameValue(main["bracket"], state.Get("bracket.bracket")));
        Assert.Equal("Phase 1", (string?)state.Get("bracket.phase"));
        Assert.Equal("", (string?)state.Get("bracket.phaseGroup"));
        Assert.Equal(7, ((JsonObject)state.Get("bracket.bracket.sets")!).Count(s => (string?)s.Value!["side"] == SideWinners));
        Assert.NotNull(state.Get("bracket.channels.main.placement.sets"));
        Assert.Equal(8, ((JsonObject)state.Get("bracket.players.slot")!).Count);
        Assert.Equal("all", (string?)state.Get("bracket.focus.main.mode"));
        Assert.Equal("phase1", (string?)state.Get("bracket.focus.main.phase"));

        // Saved, and loaded back by the next start
        manager.Save();
        Assert.True(File.Exists(Path.Combine(root.Path, "user_data", "bracket_tournament.json")));
    }

    [AvaloniaFact]
    public void LoadsAPhaseGroupAndItsResults()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var manager = BracketManager.For(app);
        manager.SetPhaseGroupInfo("1234", new JsonObject { ["name"] = "Top 4", ["groups"] = new JsonArray(new JsonObject(), new JsonObject()) },
            new JsonObject { ["id"] = 1234, ["name"] = "A1", ["bracketType"] = DoubleElimination });
        manager.UpdatePhaseGroup(PhaseGroup());

        var phase = manager.ProviderPhase("1234")!;
        Assert.Equal("Top 4 - A1", phase.Name);
        Assert.True(phase.Bracket!.FromProvider);
        // Loaded from elsewhere (update-bracket): not shown on the channel until it's picked
        Assert.Equal("phase1", manager.Ch.Phase);
        manager.Ch.SetPhase(phase.Id);
        var state = app.State;
        Assert.Equal("Top 4", (string?)state.Get("bracket.phase"));
        Assert.Equal("A1", (string?)state.Get("bracket.phaseGroup"));
        Assert.Equal("bracket.rosters.1234", (string?)state.Get("bracket.channels.main.playersPath"));
        Assert.Equal("startgg", (string?)state.Get("bracket.phases")![1]!["source"]);
        Assert.Equal("1234", (string?)state.Get("bracket.phases")![1]!["phaseGroupId"]);
        Assert.Equal("TEAM|Bravo", (string?)state.Get("bracket.rosters.1234.slot.2.player.1.mergedName"));
        Assert.Equal("BR", (string?)state.Get("bracket.players.slot.1.player.1.country.code"));
        Assert.Equal("Alpha", manager.PlayerName(1));
        var sets = (JsonObject)state.Get("bracket.bracket.sets")!;
        var final = sets.Select(s => s.Value!).First(s => (string?)s["startggId"] == "80");
        Assert.Equal(["Alpha", "Charlie"], ((JsonArray)final["players"]!).Select(p => (string?)p!["name"]));

        // The results come in
        manager.ApplySetsUpdate(new JsonObject
        {
            ["phaseGroupId"] = "1234",
            ["data"] = new JsonObject { ["sets"] = new JsonArray(new JsonObject { ["id"] = "80", ["score"] = new JsonArray(1, 3), ["finished"] = true }) },
        });
        final = ((JsonObject)state.Get("bracket.bracket.sets")!).Select(s => s.Value!).First(s => (string?)s["startggId"] == "80");
        Assert.Equal(1, (int?)final["winner"]);
        Assert.Equal("OK", manager.RefreshSets());
        Assert.Equal(1, manager.Fetching);
        Assert.Equal("ALREADY_UPDATING", manager.RefreshSets());

        // Saved with its player list, and back after a restart
        manager.Save();
        using var again = new TestRoot();
        File.Copy(Path.Combine(root.Path, "user_data", "bracket_tournament.json"), Path.Combine(again.Path, "user_data", "bracket_tournament.json"));
        File.Copy(Path.Combine(root.Path, "user_data", "settings.json"), Path.Combine(again.Path, "user_data", "settings.json"));
        var app2 = again.Services();
        var restored = BracketManager.For(app2);
        Assert.Equal(2, restored.Tournament.Phases.Count);
        Assert.Equal(phase.Id, restored.Ch.Phase);
        Assert.Equal("Bravo", (string?)app2.State.Get("bracket.players.slot.2.player.1.name"));
        Assert.Equal("Charlie", restored.PlayerName(3));

        // Removing it: its channel shows the other phase
        restored.RemovePhase(phase.Id);
        Assert.Equal("phase1", restored.Ch.Phase);
        Assert.Null(app2.State.Get("bracket.rosters.1234"));
    }

    [AvaloniaFact]
    public void Channels()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var manager = BracketManager.For(app);
        var channels = manager.Channels;
        var second = manager.NewPhase(SingleElimination, "Top 8");
        Assert.Equal(second.Id, channels.Main.Phase);

        Assert.Equal("TV 1", channels.AddChannel(" TV.1 "));
        Assert.Null(channels.AddChannel("tv 1"));
        Assert.Null(channels.AddChannel("Main"));
        Assert.Equal("TV 1", channels.Current);
        channels.CurrentChannel.SetPhase("phase1");
        channels.CurrentChannel.SetLimit(4);
        Assert.Equal("Phase 1", (string?)app.State.Get("bracket.channels.TV 1.phase"));
        Assert.Equal(4, (int?)app.State.Get("bracket.channels.TV 1.bracket.limitExportNumber"));
        Assert.Equal(["TV 1"], ((JsonArray)app.State.Get("bracket.phases")![0]!["channels"]!).Select(n => (string?)n));

        Assert.Equal("Cam", channels.RenameChannel("TV 1", "Cam"));
        Assert.Null(app.State.Get("bracket.channels.TV 1"));
        Assert.NotNull(app.State.Get("bracket.channels.Cam"));
        // Saved in the settings, with their phase and top N
        Assert.Equal(4, (int?)app.Settings.Get("bracket_focus_channels.Cam.limit"));
        Assert.Equal("Cam", (string?)app.Settings.Get("bracket_focus_current"));
        Assert.False(channels.RemoveChannel("main"));
        Assert.True(channels.RemoveChannel("Cam"));
        Assert.Null(app.State.Get("bracket.focus.Cam"));
        Assert.Equal("main", channels.Current);
    }

    [AvaloniaFact]
    public void FocusModes()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var manager = BracketManager.For(app);
        var channel = manager.Ch;
        var bracket = channel.Bracket();
        var first = Focus.Columns(bracket)[0];

        channel.FocusRounds([(string)first["key"]!]);
        Assert.Equal("rounds", (string?)app.State.Get("bracket.focus.main.mode"));
        Assert.Equal(4, ((JsonArray)app.State.Get("bracket.focus.main.sets")!).Count);
        channel.MoveRound(1);
        Assert.Equal(Focus.Columns(bracket)[1]["key"]!.ToString(), (string?)app.State.Get("bracket.focus.main.rounds")![0]);
        channel.FocusSide(Focus.SideLosers);
        Assert.Equal("Losers Side", (string?)app.State.Get("bracket.focus.main.label"));
        channel.FocusPlayer(1);
        Assert.Equal(1, (int?)app.State.Get("bracket.focus.main.player"));
        channel.Toggle(Focus.ModeTour);
        Assert.Equal(Focus.ModeTour, channel.Mode);
        channel.MoveRound(1);
        Assert.Equal(1, (int?)app.State.Get("bracket.focus.main.step"));
        channel.Toggle(Focus.ModeTour);
        Assert.Equal(Focus.ModeAll, channel.Mode);
        channel.Follow(2);
        Assert.Equal(2, (int?)app.State.Get("bracket.focus.main.scoreboard"));
        // Another phase: what was picked was the other bracket's
        channel.FocusSets(["m1"]);
        manager.NewPhase();
        Assert.Equal(Focus.ModeAll, channel.Mode);
        // The focus bar shows the channel's mode
        var bar = new BracketFocusBar(manager.Channels, new BracketView());
        channel.Follow(3);
        bar.UpdateFocus();
        Assert.True(bar.FindControl<Avalonia.Controls.Primitives.ToggleButton>("ModeFollow")!.IsChecked);
        Assert.Equal(3, bar.FindControl<NumericUpDown>("Scoreboard")!.Value);
        bar.SegmentClicked("side");
        Assert.Equal(Focus.ModeSide, channel.Mode);
        bar.SegmentClicked("all");
        Assert.Equal(Focus.ModeAll, channel.Mode);
    }

    [AvaloniaFact]
    public void WebActions()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var manager = BracketManager.For(app);
        var web = app.WebActions;
        manager.WriteRoster(BracketManager.Local, [.. Enumerable.Range(1, 8).Select(i => (JsonNode?)new JsonObject { ["name"] = $"Team {i}" })]);
        manager.Changed();
        var state = (JsonObject)web.BracketFocus(null)!;
        Assert.Equal("main", (string?)state["channel"]);
        Assert.Equal(["main"], ((JsonArray)state["channels"]!).Select(n => (string?)n));
        Assert.Equal(8, ((JsonArray)state["players"]!).Count);
        Assert.Equal("Phase 1", (string?)Assert.Single((JsonArray)state["phases"]!)!["label"]);
        Assert.Equal(404, ((Reply)web.BracketFocus("nope")!).Status);

        state = (JsonObject)web.BracketFocusSet(new JsonObject { ["mode"] = "rounds", ["rounds"] = new JsonArray("winners:1") }, null)!;
        Assert.Equal("rounds", (string?)state["focus"]!["mode"]);
        state = (JsonObject)web.BracketFocusSet(new JsonObject { ["move"] = 1 }, null)!;
        Assert.NotEqual("winners:1", (string?)state["focus"]!["rounds"]![0]);
        Assert.Equal(400, ((Reply)web.BracketFocusSet(new JsonObject { ["move"] = "x" }, null)!).Status);
        web.BracketFocusSet(new JsonObject { ["projected"] = "toggle" }, null);
        Assert.True(manager.Ch.Projected);
        Assert.True((bool?)app.State.Get("bracket.focus.main.projected"));
        web.BracketFocusSet(new JsonObject { ["projected"] = "off" }, "main");
        Assert.False(manager.Ch.Projected);
        Assert.Equal(404, ((Reply)web.BracketFocusSet(new JsonObject { ["phase"] = "nope" }, null)!).Status);
        Assert.Equal(404, ((Reply)web.BracketFocusSet(new JsonObject { ["channel"] = "nope" }, null)!).Status);

        // Nothing loaded from start.gg
        Assert.Equal("NO_PHASE_GROUP", web.UpdateBracketSets());
        Assert.Equal(409, ((Reply)web.UpdateBracket()!).Status);

        var dashboard = app.DashboardActions;
        var options = (JsonObject)dashboard.BracketOptions()!;
        Assert.Equal(["channels", "phases", "sources", "loaded", "fetching", "autoUpdate"], options.Select(p => p.Key));
        Assert.False((bool?)options["loaded"]);
        Assert.Equal("""{"name":"main","phase":"phase1","limit":null,"projected":false}""", options["channels"]![0]!.ToJsonString());
        Assert.Equal("OK", dashboard.BracketSetChannel("main", new JsonObject { ["limit"] = 4, ["projected"] = true }));
        Assert.Equal(4, manager.Ch.Limit);
        Assert.True(manager.Ch.Projected);
        Assert.Equal("OK", dashboard.BracketSetChannel("main", new JsonObject { ["limit"] = 0 }));
        Assert.Null(manager.Ch.Limit);
        Assert.Equal(404, ((Reply)dashboard.BracketSetChannel("nope", [])!).Status);
        Assert.Equal(404, ((Reply)dashboard.BracketSetChannel("main", new JsonObject { ["phase"] = "x" })!).Status);
        Assert.Equal(409, ((Reply)dashboard.BracketLoad(1, 0)!).Status);
        Assert.Equal("NO_PHASE_GROUP", dashboard.BracketUpdateSets());
        Assert.Equal("OK", dashboard.BracketAutoUpdate(true));
        Assert.True(manager.AutoUpdate);
        Assert.True(app.Scheduler.IsEnabled(BracketManager.Job));
        dashboard.BracketAutoUpdate(false);
        Assert.False(app.Scheduler.IsEnabled(BracketManager.Job));
    }

    // =====================================================
    // SCREENSHOTS
    // =====================================================
    [AvaloniaFact]
    public void DrawsTheBracket()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var manager = BracketManager.For(app);
        // The sample state's players, in a 16 player double elimination bracket half played
        var sample = Json.ParseObject(File.ReadAllText(Path.Combine(TestRoot.Repo, "scripts", "previews", "sample_state.json")));
        var slots = (JsonObject)sample["bracket"]!["players"]!["slot"]!;
        var teams = slots.Select(s => (JsonNode?)new JsonObject
        {
            ["players"] = new JsonArray(new JsonObject { ["gamerTag"] = s.Value!["player"]!["1"]!["name"]?.DeepClone(), ["prefix"] = s.Value["player"]!["1"]!["team"]?.DeepClone() }),
        }).ToList();
        while (teams.Count < 16) teams.Add(new JsonObject { ["players"] = new JsonArray(new JsonObject { ["gamerTag"] = $"Player {teams.Count + 1}" }) });
        manager.WriteRoster(BracketManager.Local, teams);
        var phase = manager.NewPhase(DoubleElimination, "Top 16");
        var bracket = phase.Bracket!;
        foreach (var m in bracket.Order.Where(m => m.Side == SideWinners && m.Column <= 2 && !m.IsBye))
            (m.Score, m.Finished) = (m.Players[0] % 3 == 0 ? [1, 3] : [3, 2], true);
        bracket.Resolve();
        foreach (var m in bracket.Order.Where(m => m.Side == SideLosers && m.Column == 1)) (m.Score, m.Finished) = ([2, 0], true);
        bracket.Resolve();
        manager.Edited();
        manager.Ch.FocusRounds(["winners:3"]);

        var window = new MainWindow(app) { Width = 1400, Height = 900 };
        window.Show();
        var panel = (BracketPanel)window.Layout.VisibleDockables!.OfType<Dock.Model.Core.IDock>().SelectMany(Docks).First(d => d.Id == "bracket");
        if (panel.Owner is Dock.Model.Core.IDock dock) dock.ActiveDockable = panel;
        Settle();
        var view = window.GetVisualDescendants().OfType<BracketPanelView>().Single().View;
        Settle();
        Assert.Same(bracket, view.Bracket);
        Assert.True(view.Zoom < 1);
        Assert.Equal(["winners:3"], view.FocusedRounds);
        Assert.True(File.Exists(ShellTests.Screenshot(window, "bracket-dark")));
        view.SetView(1, new Vector(-20, -10));
        Assert.True(File.Exists(ShellTests.Screenshot(window, "bracket-dark-zoomed")));

        app.Settings.Set("appearance.theme", "light");
        Theme.Apply(Application.Current!, app.Settings);
        view.FitInView();
        Settle();
        Assert.True(File.Exists(ShellTests.Screenshot(window, "bracket-light")));

        // A round robin pool, with its standings
        var pool = manager.NewPhase(RoundRobin, "Pool A");
        foreach (var m in pool.Bracket!.Order.Take(4)) (m.Score, m.Finished) = ([2, 1], true);
        manager.Edited();
        Settle();
        Assert.True(File.Exists(ShellTests.Screenshot(window, "bracket-pool-light")));
        window.Close();
    }

    static IEnumerable<Dock.Model.Core.IDockable> Docks(Dock.Model.Core.IDock dock) =>
        (dock.VisibleDockables ?? []).SelectMany(d => d is Dock.Model.Core.IDock inner ? Docks(inner).Prepend(d) : [d]);
}
