using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperDrive.App.Panels.Stage;
using HyperDrive.App.Services;
using HyperDrive.App.Views;
using HyperDrive.Core.Reporting;
using HyperDrive.Server;
using SkiaSharp;

namespace HyperDrive.App.Tests;

/// <summary>A scoreboard for the tests: the scoreboard panel's is ported on its own.</summary>
public sealed class FakeScoreboard(int number) : IScoreboard
{
    public int Number => number;
    public GameReport Games { get; } = new() { BestOf = 5 };
    public int Edits;
    public void GamesEdited() => Edits++;
    public bool TeamsSwapped { get; set; }
    public int PlayersPerTeam => 1;
    public int CharactersPerPlayer => 1;
    public (int, int)? Score;
    public void SetScore(int team1, int team2) => Score = (team1, team2);
    public event Action? NewSetLoaded;
    public void LoadNewSet() => NewSetLoaded?.Invoke();
    // What the stream queue uses: not the stage strike's
    public event Action<System.Text.Json.Nodes.JsonNode?>? SetFinished { add { } remove { } }
    public void NewSetSelected(System.Text.Json.Nodes.JsonObject data) { }
    public void StopAutoUpdate(bool clearVariables = false) { }
    public void CommandClearAll() { }
    public void ClearScore() { }
    public void ChangeSetData(System.Text.Json.Nodes.JsonObject data) { }
}

/// <summary>A game with stages and characters in a test's program folder, and fake scoreboards.</summary>
public static class TestGame
{
    // (name, start.gg id, color)
    public static readonly (string Name, int Id, string Color)[] Stages =
    [
        ("Battlefield", 311, "#2b3a55"), ("Small Battlefield", 484, "#31406a"), ("Final Destination", 328, "#2a2140"),
        ("Pokémon Stadium 2", 378, "#20453f"), ("Smashville", 387, "#3d4a2a"), ("Town and City", 397, "#4a3a28"),
        ("Hollow Bastion", 497, "#3a2a45"), ("Kalos Pokémon League", 348, "#2a3f4f"), ("Yoshi's Story", 407, "#4a2f3a"),
        ("Lylat Cruise", 359, "#23324a"), ("Northern Cave", 513, "#2f2f3a"), ("Yoshi's Island", 408, "#3e4a2a"),
    ];

    public static string Codename(string name) => name.ToLowerInvariant().Replace(" ", "_").Replace("'", "").Replace("é", "e");

    static void Png(string path, string color, int width, int height)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColor.Parse(color));
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(path, data.ToArray());
    }

    /// <summary>Writes the game "ssbu" and loads it, with n scoreboards.</summary>
    public static AppServices Load(TestRoot root, int scoreboards = 2)
    {
        var dir = Path.Combine(root.Path, "user_data", "games", "ssbu");
        var stages = new JsonObject();
        foreach (var (name, id, color) in Stages)
        {
            stages[name] = new JsonObject { ["codename"] = Codename(name), ["smashgg_id"] = id };
            Png(Path.Combine(dir, "stage_icon", Codename(name) + ".png"), color, 320, 180);
        }
        var characters = new JsonObject();
        foreach (var (name, color) in new[] { ("Mario", "#d33"), ("Luigi", "#3a3"), ("Peach", "#e8a") })
        {
            characters[name] = new JsonObject { ["codename"] = name.ToLowerInvariant() };
            for (var skin = 0; skin < 2; skin++)
                Png(Path.Combine(dir, "base_files", "icon", $"chara_2_{name.ToLowerInvariant()}_0{skin}.png"), color, 64, 64);
        }
        Directory.CreateDirectory(Path.Combine(dir, "base_files"));
        File.WriteAllText(Path.Combine(dir, "base_files", "config.json"), new JsonObject
        {
            ["name"] = "Super Smash Bros. Ultimate", ["smashgg_game_id"] = 1386, ["character_to_codename"] = characters,
            ["stage_to_codename"] = stages,
        }.ToJsonString());
        File.WriteAllText(Path.Combine(dir, "base_files", "icon", "config.json"), """{"prefix": "chara_2_", "postfix": "_", "type": ["icon"]}""");
        File.WriteAllText(Path.Combine(dir, "stage_icon", "config.json"), """{"prefix": "", "postfix": "", "type": ["stage_icon"]}""");

        var app = root.Services();
        app.State.SaveDebounce = TimeSpan.Zero;
        app.Scoreboards.Create = n => new FakeScoreboard(n);
        app.Scoreboards.SetAmount(scoreboards);
        app.Games.LoadGames();
        app.Games.LoadGameAssets("ssbu");
        Dispatcher.UIThread.RunJobs();
        return app;
    }

    /// <summary>The main window with one panel shown, and its view.</summary>
    public static (MainWindow Window, T View) Show<T>(AppServices app, string panel, double width = 1280, double height = 940) where T : Control
    {
        Theming.Icon.Folder = Path.Combine(TestRoot.Repo, "assets", "icons");
        var window = new MainWindow(app) { Width = width, Height = height };
        window.Show();
        // The window starts with one
        app.Scoreboards.SetAmount(2);
        var tools = (Dock.Model.Core.IDock)((Dock.Model.Core.IDock)window.Layout.VisibleDockables![0]).VisibleDockables![0];
        tools.ActiveDockable = tools.VisibleDockables!.Single(d => d.Id == panel);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return (window, window.GetVisualDescendants().OfType<T>().Single());
    }

    public static FakeScoreboard Scoreboard(AppServices app, int n) => (FakeScoreboard)app.Scoreboards.Get(n)!;

    public static void Click(Window window, Control control)
    {
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }
}

public class StageTests
{
    static JsonObject Genesis => JsonNode.Parse("""
        {"videogameId": 1386, "name": "Genesis", "settings": {
          "stages": {"neutral": [378, 311, 328, 484, 387], "counterpick": [397, 497, 348, 407]},
          "strikeOrder": null,
          "additionalFlags": {"banCountByMaxGames": {"3": 3, "5": 2}, "useDSR": true}}}
        """)!.AsObject();

    static (MainWindow Window, StageView View) Show(AppServices app, double width = 1280, double height = 940) =>
        TestGame.Show<StageView>(app, "stage", width, height);

    [AvaloniaFact]
    public void EditsAndSavesRulesets()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        var stage = app.WebActions.Stage;
        var (window, view) = Show(app);

        Assert.Equal(TestGame.Stages.Length, view.Tiles.Count);
        Assert.Equal("No stages yet", stage.StatusText);

        // A start.gg ruleset
        stage.StartGGRulesets = [Genesis];
        stage.LoadRulesets();
        Assert.Contains(stage.Choices, c => c.Name == "Genesis" && c.StartGG);
        stage.Select("Genesis");
        // Not in alphabetical order: the order is kept
        Assert.Equal(["pokemon_stadium_2", "battlefield", "final_destination", "small_battlefield", "smashville"], stage.Neutral);
        Assert.Equal(4, stage.Counterpick.Count);
        Assert.Equal([1, 2, 1], stage.StrikeOrder);
        Assert.Equal("dsr", view.Clause.Value);
        Assert.Equal("bestOf", view.BanMode.Value);
        var current = stage.GetCurrentRuleset();
        Assert.Equal(0, current.BanCount);
        Assert.Equal(new Dictionary<string, int> { ["3"] = 3, ["5"] = 2 }, current.BanByMaxGames);
        Assert.False(stage.Dirty);
        Assert.Equal("ok", stage.Status);
        Assert.Equal("3 not used", window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "UnusedCount").Text);

        var shared = app.State.Get("score.ruleset")!;
        Assert.True((bool)shared["useDSR"]!);
        Assert.Equal("[1,2,1]", shared["strikeOrder"]!.ToJsonString());
        Assert.Equal("pokemon_stadium_2", (string?)shared["neutralStages"]![0]!["codename"]);
        Assert.NotNull(app.State.Get("score.1.ruleset"));
        Assert.Equal("Genesis", (string?)app.State.Get("score.2.ruleset.name"));
        Assert.True(File.Exists(ShellTests.Screenshot(window, "stage")));

        // Clicking a tile cycles it: not used → neutral
        TestGame.Click(window, view.Tiles.Single(t => t.Codename == "lylat_cruise"));
        Assert.Equal(Rulesets.Neutral, stage.StateOf("lylat_cruise"));
        // Like the lists before: adding a stage sorts them by name
        Assert.Equal(["battlefield", "final_destination"], stage.Neutral.Take(2));
        Assert.True(stage.Dirty);
        Assert.Equal("bad", stage.Status);
        Assert.Contains("Strike 1 more", stage.StrikeIssue);
        Assert.Equal(["left", "play"], Rulesets.StrikePips(stage.StrikeOrder, stage.Neutral.Count).TakeLast(2));
        Assert.True(File.Exists(ShellTests.Screenshot(window, "stage-issue")));

        // Fixing the strike order
        TestGame.Click(window, window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AddStepButton"));
        Assert.Equal([1, 2, 1, 1], stage.StrikeOrder);
        Assert.Equal("ok", stage.Status);
        Assert.Equal("[1,2,1,1]", app.State.Get("score.ruleset.strikeOrder")!.ToJsonString());

        // Neutral → counterpick → not used
        stage.Cycle("lylat_cruise");
        Assert.Equal(Rulesets.Counterpick, stage.StateOf("lylat_cruise"));
        stage.Cycle("lylat_cruise");
        Assert.Equal(Rulesets.Off, stage.StateOf("lylat_cruise"));
        stage.SetStrikeOrder(stage.StrikeOrder.Take(3));
        Assert.Equal("ok", stage.Status);

        // Only the stages in the ruleset, and searching
        TestGame.Click(window, view.StageFilter.Buttons["in"]);
        Assert.Equal(9, view.Tiles.Count(t => t.IsVisible));
        TestGame.Click(window, view.StageFilter.Buttons["all"]);
        window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "StageSearch").Text = "battle";
        Assert.Equal(2, view.Tiles.Count(t => t.IsVisible));
        window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "StageSearch").Text = "";

        // Bans: the same every set
        TestGame.Click(window, view.BanMode.Buttons["fixed"]);
        window.UpdateLayout();
        var stepper = window.GetVisualDescendants().OfType<Stepper>().Single(s => Avalonia.Automation.AutomationProperties.GetName(s) == "Banned stages");
        stepper.Step(1);
        stepper.Step(1);
        Assert.Equal(2, stage.GetCurrentRuleset().BanCount);
        Assert.Empty(stage.GetCurrentRuleset().BanByMaxGames);
        Assert.Equal(2, (int?)app.State.Get("score.ruleset.banCount"));

        // MDSR
        TestGame.Click(window, view.Clause.Buttons["mdsr"]);
        Assert.True(stage.GetCurrentRuleset().UseMDSR);
        Assert.False(stage.GetCurrentRuleset().UseDSR);
        Assert.Contains("won on", window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ClauseHelp").Text);

        // Saving it as a new ruleset
        var name = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "RulesetName");
        name.Text = "My ruleset";
        var saveText = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SaveText");
        Assert.Equal("Save new", saveText.Text);
        TestGame.Click(window, window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SaveButton"));
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(root.Path, "user_data", "rulesets.json")))!.AsArray();
        Assert.Single(saved);
        Assert.Equal("My ruleset", (string?)saved[0]!["name"]);
        Assert.Equal("Battlefield", (string?)saved[0]!["neutralStages"]![0]);
        Assert.Equal("ssbu", (string?)saved[0]!["videogame"]);
        Assert.Equal(2, (int?)saved[0]!["banCount"]);
        Assert.True((bool)saved[0]!["useMDSR"]!);
        Assert.Equal("My ruleset", stage.Selected);
        Assert.Equal("Update", saveText.Text);
        Assert.True(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "DeleteButton").IsEnabled);
        Assert.False(stage.Dirty);

        // Reverting goes back to the saved ruleset
        stage.Cycle("northern_cave");
        var revert = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RevertButton");
        Assert.True(revert.IsEnabled);
        TestGame.Click(window, revert);
        Assert.Equal(Rulesets.Off, stage.StateOf("northern_cave"));
        Assert.Equal("battlefield", stage.Neutral[0]);
        Assert.Equal(2, stage.GetCurrentRuleset().BanCount);
        Assert.False(stage.Dirty);
        Assert.False(revert.IsEnabled);

        // A scoreboard with its own ruleset
        app.Scoreboards.SetName(2, "Side stream");
        stage.SetEditTarget(2);
        TestGame.Click(window, window.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Name == "OwnRuleset"));
        Assert.True(stage.Custom.ContainsKey(2));
        TestGame.Click(window, view.Clause.Buttons["none"]);
        Assert.False(stage.Custom[2].UseMDSR);
        Assert.True(stage.Shared.UseMDSR);
        Assert.False((bool)app.State.Get("score.2.ruleset.useMDSR")!);
        Assert.True((bool)app.State.Get("score.1.ruleset.useMDSR")!);
        Assert.Contains("Side stream", window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "EditingLabel").Text);
        Assert.Contains("scoreboard=2", view.WebappUrl);
        Assert.True(File.Exists(ShellTests.Screenshot(window, "stage-own-ruleset")));
        stage.SetEditTarget(0);

        // Deleting the saved ruleset
        stage.Select("My ruleset");
        stage.DeleteRuleset();
        Assert.DoesNotContain(stage.Choices, c => c.Name == "My ruleset");
        window.Close();
    }

    [AvaloniaFact]
    public void NarrowStacksTheRules()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        app.WebActions.Stage.StartGGRulesets = [Genesis];
        app.WebActions.Stage.LoadRulesets();
        app.WebActions.Stage.Select("Genesis");
        var (window, view) = Show(app, 760, 1200);
        Assert.True(view.IsNarrow);
        Assert.True(File.Exists(ShellTests.Screenshot(window, "stage-narrow")));

        app.Settings.Set("appearance.theme", "light");
        Theming.Theme.Apply(Application.Current!, app.Settings);
        window.Width = 1280;
        window.Height = 940;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.False(view.IsNarrow);
        Assert.True(File.Exists(ShellTests.Screenshot(window, "stage-light")));
        window.Close();
    }

    [AvaloniaFact]
    public void ReadsSavedRulesets()
    {
        using var root = new TestRoot();
        File.WriteAllText(Path.Combine(root.Path, "user_data", "rulesets.json"), """
            [{"name": "Local", "videogame": "ssbu", "neutralStages": ["Smashville", "Battlefield", "Gone"],
              "counterpickStages": ["Lylat Cruise"], "banByMaxGames": {}, "banCount": 3, "useDSR": false,
              "useMDSR": true, "strikeOrder": [1, 1], "errors": []},
             {"name": "Other game", "videogame": "melee", "neutralStages": []}]
            """);
        var app = TestGame.Load(root);
        var stage = app.WebActions.Stage;
        Assert.Equal(["Local"], stage.Choices.Where(c => !c.StartGG).Select(c => c.Name));
        stage.Select("Local");
        Assert.Equal(["smashville", "battlefield"], stage.Neutral);
        Assert.Equal(["lylat_cruise"], stage.Counterpick);
        Assert.Equal([1, 1], stage.StrikeOrder);
        Assert.Equal("mdsr", stage.Clause);
        Assert.Equal("fixed", stage.BanMode);
        Assert.Equal(3, stage.BanCount);
        // 2 neutral stages need 1 strike
        Assert.Contains("Strike 1 fewer", stage.StrikeIssue);

        // Switching to bans by best-of starts with Bo3 and Bo5 at the current count
        stage.SetBanMode("bestOf");
        Assert.Equal([(3, 3), (5, 3)], stage.BestOfBans);
        stage.AddBestOf();
        Assert.Equal((7, 3), stage.BestOfBans[^1]);
        Assert.Equal(new Dictionary<string, int> { ["3"] = 3, ["5"] = 3, ["7"] = 3 }, stage.GetCurrentRuleset().BanByMaxGames);
    }

    [AvaloniaFact]
    public void ScoreboardsStrikeOnTheirOwn()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        var stage = app.WebActions.Stage;
        stage.StartGGRulesets = [Genesis];
        stage.LoadRulesets();
        stage.Select("Genesis");

        var one = stage.GetLogic(1);
        one.RpsResult(0);
        one.StageClicked("battlefield");
        Assert.Equal(["battlefield"], one.CurrentState().StrikedStages[0]);
        Assert.Equal(-1, stage.GetLogic(2).CurrentState().CurrPlayer);
        Assert.True(TestGame.Scoreboard(app, 1).Edits > 0);

        // Renaming the ruleset doesn't restart the strikes; changing its rules does
        stage.SetName("Renamed");
        Assert.Equal(["battlefield"], stage.GetLogic(1).CurrentState().StrikedStages[0]);
        Assert.Equal("Renamed", stage.GetLogic(1).Ruleset!.Name);
        stage.SetClause("mdsr");
        Assert.Empty(stage.GetLogic(1).CurrentState().StrikedStages[0]);

        // A new set restarts its scoreboard's strikes
        stage.GetLogic(1).RpsResult(1);
        TestGame.Scoreboard(app, 1).LoadNewSet();
        Assert.Equal(-1, stage.GetLogic(1).CurrentState().CurrPlayer);

        // Restarting from the panel: the scoreboard edited, or every scoreboard
        stage.GetLogic(1).RpsResult(0);
        stage.GetLogic(2).RpsResult(0);
        stage.SetEditTarget(2);
        stage.ResetStrike();
        Assert.Equal(0, stage.GetLogic(1).CurrentState().CurrPlayer);
        Assert.Equal(-1, stage.GetLogic(2).CurrentState().CurrPlayer);
        stage.SetEditTarget(0);
        stage.ResetStrike();
        Assert.Equal(-1, stage.GetLogic(1).CurrentState().CurrPlayer);

        // A third scoreboard gets the shared ruleset; a removed one's own ruleset goes
        stage.SetEditTarget(2);
        stage.SetOwnRuleset(true);
        app.Scoreboards.SetAmount(3);
        Assert.Equal("Renamed", (string?)app.State.Get("score.3.ruleset.name"));
        app.Scoreboards.SetAmount(1);
        Assert.Empty(stage.Custom);
        Assert.Equal(0, stage.EditTarget);

        // Loading a game again empties the form and the scoreboards' own rulesets
        stage.SetName("Changed");
        app.Games.LoadGameAssets("ssbu", modsReloadMode: true);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("", stage.Name);
        Assert.Empty(stage.Neutral);
    }

    [AvaloniaFact]
    public void StageStrikeWebActions()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        var stage = app.WebActions.Stage;
        stage.StartGGRulesets = [Genesis];
        stage.LoadRulesets();
        stage.Select("Genesis");
        var actions = app.WebActions;
        app.State.Set("score.1.team.1.player.1", JsonNode.Parse("""{"name": "Azure", "team": "HD", "country": {"code": "BR"}, "character": {"1": {"codename": "mario", "en_name": "Mario", "skin": 1}, "2": {}}}"""));
        app.State.Set("score.1.team.2.teamName", "Team Two");

        var data = (JsonObject)actions.Ruleset("1")!;
        Assert.Equal(1, (int?)data["scoreboard"]);
        Assert.Equal(2, data["scoreboards"]!.AsArray().Count);
        Assert.Equal("Genesis", (string?)data["ruleset"]!["name"]);
        Assert.Equal("Azure", (string?)data["p1"]);
        Assert.Equal("BR", (string?)data["p1_country"]);
        Assert.Equal("Team Two", (string?)data["p2"]);
        Assert.Equal(1, (int?)data["teams"]![0]!["players"]![0]!["characters"]![0]!["skin"]);
        Assert.Null(data["teams"]![0]!["players"]![0]!["characters"]![1]);
        Assert.Equal("[0,0]", data["score"]!.ToJsonString());
        // A scoreboard that's gone: scoreboard 1's
        Assert.Equal(1, (int?)((JsonObject)actions.Ruleset("9")!)["scoreboard"]);

        // Through the registry, as the stage strike page sends them
        object? Run(string name, JsonObject body, Dictionary<string, string?>? query = null) =>
            ActionRegistry.Run(actions, app.Ui, ActionRegistry.ByName[name], new Source(new Dictionary<string, string?>(), query ?? [], body));

        Assert.Equal("OK", Run("rps_win", new() { ["winner"] = 0 }));
        // Team 2's page on team 1's turn
        Assert.Equal(409, Assert.IsType<Reply>(Run("stage_clicked", new() { ["codename"] = "battlefield" }, new() { ["team"] = "2" })).Status);
        Assert.Equal("OK", Run("stage_clicked", new() { ["codename"] = "battlefield" }, new() { ["team"] = "1" }));
        Assert.Equal("OK", Run("confirm_clicked", [], new() { ["team"] = "1" }));
        Assert.Equal(1, stage.GetLogic(1).CurrentState().CurrPlayer);
        // Team 2 can't undo team 1's strike
        Assert.Equal(409, Assert.IsType<Reply>(Run("stage_strike_undo", [], new() { ["team"] = "2" })).Status);
        Assert.Equal(403, Assert.IsType<Reply>(Run("reset", [], new() { ["team"] = "1" })).Status);
        Assert.Equal(404, Assert.Throws<ActionError>(() => Run("rps_win", new() { ["winner"] = 0, ["scoreboardNumber"] = 5 })).Status);

        // Swapped teams strike as the other player
        TestGame.Scoreboard(app, 1).TeamsSwapped = true;
        Assert.Equal("OK", Run("stage_clicked", new() { ["codename"] = "final_destination" }, new() { ["team"] = "1" }));
        Assert.Equal(["final_destination"], stage.GetLogic(1).CurrentState().StrikedStages[1]);
        TestGame.Scoreboard(app, 1).TeamsSwapped = false;

        // Gentleman's pick, then both teams report the winner
        Assert.Equal("OK", Run("set_gentlemans", new() { ["value"] = true }));
        Assert.Equal("OK", Run("stage_clicked", new() { ["codename"] = "smashville" }));
        Assert.Equal("WAITING_FOR_OTHER_TEAM", Run("match_win", new() { ["winner"] = 1 }, new() { ["team"] = "1" }));
        Assert.Equal("OK", Run("match_win", new() { ["winner"] = 1 }, new() { ["team"] = "2" }));
        Assert.Equal((0, 1), TestGame.Scoreboard(app, 1).Score);
        Assert.Equal("smashville", TestGame.Scoreboard(app, 1).Games.Games[0].Stage);

        // The score isn't the stage strike's to set when turned off
        app.Settings.Set("general.control_score_from_stage_strike", false);
        TestGame.Scoreboard(app, 1).Score = null;
        Assert.Equal("OK", Run("stage_strike_undo", []));
        Assert.Null(TestGame.Scoreboard(app, 1).Score);
        app.Settings.Set("general.control_score_from_stage_strike", true);

        Assert.Equal("OK", Run("reset", []));
        Assert.Equal(-1, stage.GetLogic(1).CurrentState().CurrPlayer);
        Assert.All(TestGame.Scoreboard(app, 1).Games.Games, g => Assert.Null(g.Stage));
        Assert.Equal((0, 0), TestGame.Scoreboard(app, 1).Score);

        // A team's characters wait for the other team's
        Assert.Equal("OK", Run("report_characters", JsonNode.Parse("""{"characters": {"1": {"1": [["Mario", 0]]}, "2": {"1": [["Luigi", 1]]}}}""")!.AsObject(), new() { ["team"] = "1" }));
        Assert.True((bool)app.State.Get("score.1.stage_strike.characterSelect.submitted.1")!);
        Assert.False((bool)app.State.Get("score.1.stage_strike.characterSelect.submitted.2")!);
    }

    [AvaloniaFact]
    public void RulesetJson()
    {
        var stages = new JsonObject
        {
            ["Battlefield"] = new JsonObject { ["codename"] = "bf", ["smashgg_id"] = 311, ["en_name"] = "Battlefield" },
            ["Final Destination"] = new JsonObject { ["codename"] = "fd", ["smashgg_id"] = 328, ["en_name"] = "Final Destination" },
        };
        var ruleset = Rulesets.FromStartGG(JsonNode.Parse("""
            {"name": "SWT", "settings": {"stages": {"neutral": [328, 311, 999]}, "strikeOrder": [1, 2, 1],
             "additionalFlags": {"banCount": 2, "useMDSR": true}}}
            """)!.AsObject(), stages);
        Assert.Equal(["fd", "bf"], ruleset.NeutralStages.Select(s => Rulesets.Codename(s)));
        Assert.Equal(2, ruleset.BanCount);
        Assert.True(ruleset.UseMDSR);
        var saved = Rulesets.ToSaved(ruleset);
        Assert.Equal("""["Final Destination","Battlefield"]""", saved["neutralStages"]!.ToJsonString());
        Assert.Equal("[]", saved["errors"]!.ToJsonString());
        var again = Rulesets.FromSaved(saved, stages);
        Assert.Equal(Rulesets.Signature(ruleset), Rulesets.Signature(again));
        again.Name = "Other";
        Assert.Equal(Rulesets.Signature(ruleset), Rulesets.Signature(again));
        again.BanCount = 1;
        Assert.NotEqual(Rulesets.Signature(ruleset), Rulesets.Signature(again));

        Assert.Null(Rulesets.StrikeIssue([1, 2, 1], 5));
        Assert.Null(Rulesets.StrikeIssue([1, 2, 1], 0));
        Assert.Equal(["A", "B", "B", "A", "play"], Rulesets.StrikePips([1, 2, 1], 5));
        Assert.Equal(["A", "B", "over", "over"], Rulesets.StrikePips([1, 3], 3));
    }
}
