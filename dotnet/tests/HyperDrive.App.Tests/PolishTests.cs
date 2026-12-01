using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperDrive.App.Controls;
using HyperDrive.App.Panels;
using HyperDrive.App.Panels.Commentary;
using HyperDrive.App.Panels.Scoreboard;
using HyperDrive.App.Theming;
using HyperDrive.Core.Brackets;
using System.Text.Json.Nodes;
using static HyperDrive.Core.Brackets.Bracket;

namespace HyperDrive.App.Tests;

/// <summary>The panels' shared pieces: the character picker, the flags, the shared player card,
/// dragging to reorder, the bracket's player lists and its phases window.</summary>
public class PolishTests
{
    static PolishTests() => Icon.Folder = Path.Combine(TestRoot.Repo, "assets", "icons");

    /// <summary>Saves what a window shows, to look at.</summary>
    public static string Screenshot(TopLevel window, string name)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "screenshots");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".png");
#pragma warning disable CS0618 // The default PNG encoding is what's wanted
        window.CaptureRenderedFrame()?.Save(path);
#pragma warning restore CS0618
        return path;
    }

    // =====================================================
    // FLAGS
    // =====================================================
    [AvaloniaFact]
    public void DrawsTheFlags()
    {
        using var root = new TestRoot();
        root.Services();
        var flags = Directory.GetFiles(Path.Combine(TestRoot.Repo, "assets", "country_flag"), "*.svg").Order().ToList();
        Assert.True(flags.Count > 250);
        // Every flag reads
        Assert.Empty(flags.Where(f => !Icon.CanDraw(f)).Select(Path.GetFileName));

        // All of them, small, and the hard ones (gradients, use and defs, clip paths, class styles) big
        foreach (var (name, files, size) in new[]
        {
            ("flags", flags, 40.0),
            ("flags-detail", [.. new[] { "cr", "ec", "gs", "gt", "mx", "ni", "vg", "ki", "zw", "us", "gb", "br", "by", "es", "pt", "sa", "ca", "jp", "kr", "np" }
                .Select(c => Path.Combine(TestRoot.Repo, "assets", "country_flag", c + ".svg"))], 120.0),
        })
        {
            var panel = new WrapPanel { Margin = new Thickness(6) };
            foreach (var file in files)
                panel.Children.Add(new StackPanel
                {
                    Margin = new Thickness(3), Width = size + 6,
                    Children =
                    {
                        new Icon { Source = file, Width = size, Height = size * 0.7 },
                        new TextBlock { Text = Path.GetFileNameWithoutExtension(file), FontSize = 9, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center },
                    },
                });
            var window = new Window { Width = 1400, Height = size > 100 ? 760 : 1100, Content = panel, Background = Brushes.DimGray };
            window.Show();
            Assert.True(File.Exists(Screenshot(window, name)));
            window.Close();
        }
    }

    // =====================================================
    // CHARACTER PICKER (test_character_picker.py)
    // =====================================================
    static readonly (string Name, int Skins, string Color)[] Characters =
        [("Bowser", 4, "#fb8c00"), ("Luigi", 1, "#43a047"), ("Mario", 3, "#e53935"), ("Mr. Game & Watch", 1, "#5e35b1"), ("Peach", 2, "#ec407a"), ("Yoshi", 2, "#5e35b1")];

    /// <summary>A PNG of one color.</summary>
    static string Swatch(string dir, string name, Color color, int width, int height)
    {
        var path = Path.Combine(dir, name + ".png");
        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height));
        using (var context = bitmap.CreateDrawingContext()) context.FillRectangle(new SolidColorBrush(color), new Rect(0, 0, width, height));
#pragma warning disable CS0618
        bitmap.Save(path);
#pragma warning restore CS0618
        return path;
    }

    /// <summary>A character, skin and variant dropdown with the picker, as the player cards make them.</summary>
    static (Window Window, CharacterPicker Picker, ComboBox Character, ComboBox Skin, ComboBox Variant) Row(Core.SettingsManager settings, string dir)
    {
        var character = new ComboBox
        {
            Width = 160,
            ItemsSource = new List<Option> { new("", null) }.Concat(Characters.Select(c =>
                new Option(c.Name, new JsonObject { ["en_name"] = c.Name, ["display_name"] = c.Name, ["name"] = c.Name }, Swatch(dir, c.Name, Color.Parse(c.Color), 32, 32)))).ToList(),
        };
        var skin = new ComboBox { Width = 120 };
        var variant = new ComboBox
        {
            Width = 120,
            ItemsSource = new List<Option> { new("", null) }.Concat(new[] { ("Classic", "#607d8b"), ("Gold", "#fbc02d"), ("Metal", "#90a4ae") }
                .Select(v => new Option(v.Item1, new JsonObject { ["en_name"] = v.Item1, ["display_name"] = v.Item1 }, Swatch(dir, v.Item1, Color.Parse(v.Item2), 32, 32)))).ToList(),
        };
        character.SelectionChanged += (_, _) =>
        {
            var data = (character.SelectedItem as Option)?.Data;
            var found = Characters.FirstOrDefault(c => c.Name == (string?)data?["en_name"]);
            skin.ItemsSource = found.Name is null ? new List<Option>() : Enumerable.Range(0, found.Skins).Select(i =>
            {
                var c = Color.Parse(found.Color);
                var shade = Color.FromRgb((byte)(c.R * 100 / (100 + 40 * i)), (byte)(c.G * 100 / (100 + 40 * i)), (byte)(c.B * 100 / (100 + 40 * i)));
                return new Option($"{found.Name} {i + 1}", new JsonObject(), Swatch(dir, $"{found.Name}_{i}", shade, 96, 72));
            }).ToList();
            skin.SelectedIndex = found.Name is null ? -1 : 0;
        };
        character.SelectedIndex = 0;
        variant.SelectedIndex = 0;
        var window = new Window
        {
            Width = 700, Height = 600,
            Content = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8), Children = { character, skin, variant } },
        };
        window.Show();
        var picker = CharacterPicker.Attach(settings, () => "fake", character, skin, variant);
        return (window, picker, character, skin, variant);
    }

    static void Press(CharacterPicker picker, Key key) =>
        picker.Search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });

    static void Settle() => Dispatcher.UIThread.RunJobs();

    static string? EnName(ComboBox combo) => (string?)((Option)combo.SelectedItem!).Data!["en_name"];

    [AvaloniaFact]
    public void CharacterPickerPicksCharacterThenSkin()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (window, picker, character, skin, _) = Row(app.Settings, root.Path);
        picker.Mains = () => ["Peach", "Nobody"];
        // Opening the dropdown opens the grid instead
        character.IsDropDownOpen = true;
        Settle();
        Assert.False(character.IsDropDownOpen);
        Assert.True(picker.IsOpen);
        var (mains, recent, everyone) = (picker.Sections[0].Tiles, picker.Sections[1].Tiles, picker.Sections[2].Tiles);
        Assert.Equal(["Peach"], CharacterPicker.Names(mains));
        Assert.False(recent.IsVisible);
        Assert.Equal(["None", "Bowser", "Luigi", "Mario", "Mr. Game & Watch", "Peach", "Yoshi"], CharacterPicker.Names(everyone));

        // Searching hides the rows above, Enter picks the first match
        picker.Search.Text = "mar";
        Assert.Equal(["Mario"], CharacterPicker.Names(everyone));
        Assert.False(mains.IsVisible);
        Press(picker, Key.Enter);
        Assert.Equal("Mario", EnName(character));

        // Then the skins, the current one selected
        Assert.Equal("skin", picker.Step);
        Assert.True(picker.IsOpen);
        Assert.Equal(["Mario 1", "Mario 2", "Mario 3"], CharacterPicker.Names(everyone));
        Assert.Equal(0, picker.CurrentRow);
        Press(picker, Key.Right);
        Press(picker, Key.Right);
        Press(picker, Key.Enter);
        Assert.Equal(2, skin.SelectedIndex);
        Assert.False(picker.IsOpen);
        Assert.Equal(["Mario"], picker.RecentCharacters());

        // Only one skin: nothing more to pick, and the recent row
        picker.Open();
        Assert.Equal(["Mario"], CharacterPicker.Names(recent));
        picker.Search.Text = "lui";
        Press(picker, Key.Enter);
        Assert.Equal("Luigi", EnName(character));
        Assert.False(picker.IsOpen);
        Assert.Equal(["Luigi", "Mario"], picker.RecentCharacters()[..2]);
        // The mains and recent rows can be turned off (Settings > Character Select)
        app.Settings.Set(CharacterPicker.ShowRecentKey, false);
        picker.Open();
        Assert.False(recent.IsVisible);
        picker.Close();
        window.Close();
    }

    [AvaloniaFact]
    public void CharacterPickerSkinsNoneTypingAndVariants()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (window, picker, character, skin, variant) = Row(app.Settings, root.Path);
        var everyone = picker.Sections[2].Tiles;

        // The skin dropdown opens the grid on the skins; Backspace in the empty search goes back
        character.SelectedIndex = 1;
        skin.SelectedIndex = 3;
        skin.IsDropDownOpen = true;
        Settle();
        Assert.Equal("skin", picker.Step);
        Assert.Equal(3, picker.CurrentRow);
        Press(picker, Key.Back);
        Assert.Equal("character", picker.Step);
        picker.Close();

        // Typing on the dropdown opens the grid with the text searched; the None tile clears it
        character.SelectedIndex = 5;
        character.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "y" });
        Assert.True(picker.IsOpen);
        Assert.Equal("y", picker.Search.Text);
        picker.Search.Text = "";
        picker.Picked(0);
        Assert.Equal(0, character.SelectedIndex);
        Assert.False(picker.IsOpen);

        // The variants' grid: the character and skin are left alone
        character.SelectedIndex = 1;
        skin.SelectedIndex = 2;
        variant.IsDropDownOpen = true;
        Settle();
        Assert.Equal("variant", picker.Step);
        Assert.Equal(["None", "Classic", "Gold", "Metal"], CharacterPicker.Names(everyone));
        Assert.False(picker.Sections[0].Tiles.IsVisible);
        picker.Search.Text = "gol";
        Assert.Equal(["Gold"], CharacterPicker.Names(everyone));
        Press(picker, Key.Enter);
        Assert.Equal("Gold", EnName(variant));
        Assert.False(picker.IsOpen);
        Assert.Equal(1, character.SelectedIndex);
        Assert.Equal(2, skin.SelectedIndex);
        variant.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "m" });
        Assert.Equal("variant", picker.Step);
        Assert.Equal(["Metal"], CharacterPicker.Names(everyone));
        picker.Search.Text = "";
        picker.Picked(0);
        Assert.Equal(0, variant.SelectedIndex);
        window.Close();
    }

    [AvaloniaFact]
    public void CharacterPickerScreenshots()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (window, picker, character, _, variant) = Row(app.Settings, root.Path);
        picker.Mains = () => ["Peach", "Bowser"];
        character.SelectedIndex = 3;
        foreach (var (step, name) in new[] { ("character", "picker"), ("skin", "picker-skins"), ("variant", "picker-variants") })
        {
            if (step == "variant") variant.SelectedIndex = 2;
            picker.Open(step);
            Settle();
            var popup = TopLevel.GetTopLevel(picker.Content);
            Assert.NotNull(popup);
            Assert.True(File.Exists(Screenshot(popup, name)));
            picker.Close();
        }
        window.Close();
    }

    // =====================================================
    // DRAGGING (test_player_drag.py)
    // =====================================================
    static T Named<T>(Control parent, string name) where T : Control => parent.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    static Point Center(Control control, Window window) => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    /// <summary>Presses on from, moves to to and lets go there, as the user drags.</summary>
    static void Drag(Window window, Control from, Control to)
    {
        var (start, end) = (Center(from, window), Center(to, window));
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(new Point((start.X + end.X) / 2, (start.Y + end.Y) / 2));
        window.MouseMove(end);
        window.MouseUp(end, MouseButton.Left);
        Settle();
    }

    [AvaloniaFact]
    public void PlayersAreDraggedInTheirSlotsAndAcross()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        var list = app.PlayerList;
        list.SetPlayersPerTeam(4);
        list.SetSlotNumber(2);
        list.SetStartCollapsed(false);
        var (window, view) = TestGame.Show<PlayerListView>(app, "player_list", 1600, 1000);
        list.SetAllCollapsed(false);
        list.SetCompactPlayers(true);
        foreach (var (slot, names) in new[] { (0, "ABCD"), (1, "WXYZ") })
            for (var i = 0; i < 4; i++) list.Slots[slot].Players[i].SetText("name", names[i].ToString());
        Settle();
        window.UpdateLayout();
        string Names(int slot) => string.Concat(list.Slots[slot].Players.Select(p => p.Text("name")));
        var cards = view.Slots.Select(s => s.Cards).ToList();
        Assert.Equal(4, cards[0].Count);

        // In a slot the player moves there, the ones between shift
        Drag(window, Named<Border>(cards[0][0], "Grip"), cards[0][2]);
        Assert.Equal("BCAD", Names(0));
        Assert.Equal("WXYZ", Names(1));
        Drag(window, Named<Border>(cards[0][3], "Grip"), cards[0][1]);
        Assert.Equal("BDCA", Names(0));
        // Across slots the two swap
        Drag(window, Named<Border>(cards[0][1], "Grip"), cards[1][3]);
        Assert.Equal("BZCA", Names(0));
        Assert.Equal("WXYD", Names(1));
        // The cards show their entries' players
        Assert.Equal("Z", ((AutoCompleteBox)cards[0][1].Field("name")).Text);
        window.Close();
    }

    [AvaloniaFact]
    public void CommentatorsAreDragged()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        app.Commentary.SetCount(3);
        foreach (var (i, name) in new[] { (0, "Ann"), (1, "Bea"), (2, "Cid") }) app.Commentary.At(i).SetText("name", name);
        var (window, view) = TestGame.Show<CommentaryView>(app, "commentary", 1600, 1000);
        var cards = view.CardViews.ToList();
        Drag(window, Named<Border>(cards[0], "Grip"), cards[2]);
        Assert.Equal(["Bea", "Cid", "Ann"], app.Commentary.All.Select(c => c.Name));
        Assert.Equal("Ann", (string?)app.State.Get("commentary.3.name"));
        Drag(window, Named<Border>(cards[2], "Grip"), cards[0]);
        Assert.Equal(["Ann", "Bea", "Cid"], app.Commentary.All.Select(c => c.Name));
        window.Close();
    }

    static JsonObject QueueSet(int id, string p1, string p2) => new()
    {
        ["id"] = id, ["state"] = 1, ["phase"] = "Top 8", ["match"] = "Winners Final", ["best_of"] = 3,
        ["team"] = new JsonObject
        {
            ["1"] = new JsonObject { ["player"] = new JsonObject { ["1"] = new JsonObject { ["mergedName"] = p1, ["name"] = p1 } } },
            ["2"] = new JsonObject { ["player"] = new JsonObject { ["1"] = new JsonObject { ["mergedName"] = p2, ["name"] = p2 } } },
        },
    };

    [AvaloniaFact]
    public void StreamQueueSetsAndStreamsAreDragged()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        var queue = app.StreamQueue;
        queue.Model.SetProviderQueues(new JsonObject
        {
            ["main"] = new JsonArray(QueueSet(1, "Alpha", "Bravo"), QueueSet(2, "Charlie", "Delta"), QueueSet(3, "Echo", "Foxtrot")),
            ["side"] = new JsonArray(QueueSet(4, "Golf", "Hotel")),
        });
        queue.Update();
        var (window, view) = TestGame.Show<StreamQueueView>(app, "stream_queue");
        Settle();
        window.UpdateLayout();
        var tab = view.StreamTabs.First();
        ListBoxItem Row(int i) => tab.GetVisualDescendants().OfType<ListBoxItem>().Single(r => (string?)r.Tag == $"set:{i}");
        List<string> Keys() => [.. queue.Model.Queue("main").Select(e => e.Key)];

        // A set dragged onto another takes its place
        Drag(window, Row(1), Row(3));
        Assert.Equal(["set:2", "set:3", "set:1"], Keys());
        Assert.Equal("Alpha vs Bravo", tab.Rows[2][2]);
        Drag(window, Row(3), Row(2));
        Assert.Equal(["set:3", "set:2", "set:1"], Keys());

        // So does a stream's tab
        var tabs = view.GetVisualDescendants().OfType<TabItem>().ToList();
        Drag(window, tabs[1], tabs[0]);
        Assert.Equal(["side", "main"], queue.Model.Streams.Select(s => s.Name));
        Assert.Equal(["side", "main"], view.StreamTabs.Select(t => t.StreamName));
        window.Close();
    }

    // =====================================================
    // THE SHARED PLAYER CARD
    // =====================================================
    [AvaloniaFact]
    public void PlayerListAndTeamBattleCardsKeepTheirKeys()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        var list = app.PlayerList;
        list.SetSlotNumber(1);
        list.SetCharactersPerPlayer(2);
        var (window, view) = TestGame.Show<PlayerListView>(app, "player_list");
        list.SetAllCollapsed(false);
        Settle();
        var card = view.Slots[0].Cards[0];
        var entry = list.Slots[0].Players[0];
        Assert.Same(entry, card.Entry);
        var keys = ((JsonObject)app.State.Get(entry.Path)!).Select(p => p.Key).Order().ToList();

        // Loaded on the entry: the card shows it, with its mains in the character slots
        entry.SetData(new JsonObject { ["gamerTag"] = "Azure", ["prefix"] = "HD", ["country_code"] = "BR", ["mains"] = new JsonObject { ["ssbu"] = new JsonArray(new JsonArray("Peach", 1)) } });
        Settle();
        Assert.Equal("Azure", card.GamerTag);
        Assert.Equal("HD", card.SponsorText);
        Assert.Equal(["Peach", ""], card.Characters);
        Assert.StartsWith("Brazil", Named<ComboBox>(card, "Country").SelectedItem?.ToString());

        // Edited on the card: sent to the entry, which writes the state
        card.Type("name", "Bolt");
        card.SetCharacter(1, "Mario", 1);
        Assert.Equal("Bolt", entry.Text("name"));
        Assert.Equal("HD | Bolt", (string?)app.State.Get($"{entry.Path}.mergedName"));
        Assert.Equal(("Mario", 1), entry.Characters[1]);
        Assert.Equal("Mario", (string?)app.State.Get($"{entry.Path}.character.2.en_name"));
        card.SetCountry("JP");
        Assert.Equal("JP", entry.Country);
        card.SetSeed(5);
        Assert.Equal(5, (int?)app.State.Get($"{entry.Path}.seed"));
        // The state keys stay the player list's: no birthday nor free text
        Assert.Equal(keys, ((JsonObject)app.State.Get(entry.Path)!).Select(p => p.Key).Where(keys.Contains).Order());
        Assert.DoesNotContain("birthday", ((JsonObject)app.State.Get(entry.Path)!).Select(p => p.Key));
        Assert.DoesNotContain("custom_textbox", ((JsonObject)app.State.Get(entry.Path)!).Select(p => p.Key));
        // Cleared from the card: the entry is
        card.Clear();
        Settle();
        Assert.Equal("", entry.Text("name"));
        Assert.Equal("", card.GamerTag);
        Assert.True(File.Exists(Screenshot(window, "player-list-cards")));
        window.Close();

        // A team battle player has its battle row and no seed
        var battle = app.TeamBattle;
        var (window2, battleView) = TestGame.Show<TeamBattleView>(app, "team_battle");
        var battleCard = battleView.Cards(1)[0];
        Assert.Same(battle.Players(1)[0], battleCard.Battle);
        battleCard.Type("name", "Cinder");
        Assert.Equal("Cinder", (string?)app.State.Get("team_battle.team.1.player.1.name"));
        Assert.Null(app.State.Get("team_battle.team.1.player.1.seed"));
        Assert.False(Named<StackPanel>(battleCard, "SeedRow").IsVisible);
        window2.Close();
    }

    [AvaloniaFact]
    public void CardsPickCharactersFromTheGrid()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        app.Players.AddPlayers([new JsonObject { ["gamerTag"] = "Azure", ["mains"] = new JsonObject { ["ssbu"] = new JsonArray(new JsonArray("Luigi", 0)) } }]);
        var (window, view) = TestGame.Show<CommentaryView>(app, "commentary");
        app.Commentary.At(0).SetText("name", "Azure");
        Settle();
        var character = view.CardViews.First().GetVisualDescendants().OfType<ComboBox>().First(c => c.Name == "character_1");
        // Clicking the dropdown opens the grid, with the commentator's mains first
        TestGame.Click(window, character);
        var picker = CharacterPicker.Of(character)!;
        Assert.True(picker.IsOpen);
        var grid = picker.Sections.Select(s => s.Tiles).ToList();
        Assert.Equal(["Luigi"], CharacterPicker.Names(grid[0]));
        Assert.Equal(["None", "Luigi", "Mario", "Peach"], CharacterPicker.Names(grid[2]));
        var mario = grid[2].Children.OfType<Button>().Single(b => (int?)b.Tag == 2);
        mario.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        // Then its skins
        Assert.Equal(2, CharacterPicker.Names(grid[2]).Count);
        grid[2].Children.OfType<Button>().Last().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle();
        Assert.Equal("Mario", app.Commentary.At(0).Characters[0].Character);
        Assert.Equal(1, app.Commentary.At(0).Characters[0].Skin);
        Assert.Equal(["Mario"], app.Settings.Get(CharacterPicker.RecentKey + ".ssbu")!.AsArray().Select(n => (string?)n));
        Assert.True(File.Exists(Screenshot(window, "commentary-picker")));
        window.Close();
    }

    // =====================================================
    // BRACKET PLAYER LISTS AND PHASES WINDOW
    // =====================================================
    static JsonArray Teams(int count) => [.. Enumerable.Range(1, count).Select(i => (JsonNode?)new JsonObject
    {
        ["players"] = new JsonArray(new JsonObject
        {
            ["gamerTag"] = $"Player {i}", ["prefix"] = i == 1 ? "HD" : "", ["country_code"] = i % 2 == 0 ? "BR" : "JP",
            ["mains"] = new JsonObject { ["ssbu"] = new JsonArray(new JsonArray(i % 3 == 0 ? "Peach" : i % 3 == 1 ? "Mario" : "Luigi", 0)) },
        }),
    })];

    [AvaloniaFact]
    public void BracketRostersArePlayerListsWithCharacters()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        var manager = app.Bracket;
        manager.WriteRoster(BracketManager.Local, [.. Teams(6)], 8);
        Settle();
        var roster = manager.Roster(BracketManager.Local);
        Assert.Equal(8, roster.Slots.Count);
        Assert.Equal(Enumerable.Range(1, 8), manager.RosterIds(BracketManager.Local));
        // The player list widget's keys, characters and all
        Assert.Equal("HD | Player 1", (string?)app.State.Get("bracket.rosters.local.slot.1.player.1.mergedName"));
        Assert.Equal("Mario", (string?)app.State.Get("bracket.rosters.local.slot.1.player.1.character.1.en_name"));
        Assert.Equal("Luigi", (string?)app.State.Get("bracket.rosters.local.slot.2.player.1.character.1.en_name"));
        Assert.Equal("BR", (string?)app.State.Get("bracket.rosters.local.slot.2.player.1.country.code"));
        Assert.Equal("Player 3", manager.PlayerName(3));
        // The main channel's list is bracket.players
        Assert.Equal("Peach", (string?)app.State.Get("bracket.players.slot.3.player.1.character.1.en_name"));

        // Edited in the list: the bracket shows it
        roster.Slots[1].SetName("Team Two");
        Settle();
        Assert.Equal("Team Two", manager.PlayerName(2));
        Assert.Contains("Team Two", app.State.Get("bracket.bracket")!.ToJsonString());

        // Saved and loaded back
        manager.Save();
        var again = new Services.AppServices(root.Path);
        again.Load();
        again.Games.LoadGames();
        again.Games.LoadGameAssets("ssbu");
        Settle();
        Assert.Equal(8, again.Bracket.RosterIds(BracketManager.Local).Count);
        Assert.Equal("Team Two", again.Bracket.PlayerName(2));
        Assert.Equal("Player 3", (string?)again.State.Get("bracket.rosters.local.slot.3.player.1.name"));
    }

    [AvaloniaFact]
    public void PhasesWindowBuildsThePhases()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        var manager = app.Bracket;
        manager.WriteRoster(BracketManager.Local, [.. Teams(8)]);
        var (window, view) = TestGame.Show<BracketPanelView>(app, "bracket", 1300, 900);
        view.SetPhasesWindowShown(true);
        Settle();
        var phases = view.PhasesWindow!;
        Assert.True(app.Settings.Get(PhasesWindow.ShownSetting, false));
        var answer = true;
        phases.Confirm = (_, _) => Task.FromResult(answer);
        Assert.Single(manager.Tournament.Phases);
        var first = manager.CurrentPhase!;
        Assert.Equal(DoubleElimination, first.Type);
        Assert.Equal(8, first.SeedSources.Count);
        Assert.Equal("Player 1", phases.SeedChoice(0).SelectedItem!.ToString());

        // Its options: losers seeds are the last ones
        phases.LosersSeedCount.Value = 2;
        Settle();
        Assert.Equal(2, first.LosersSeedCount);
        Assert.Equal(["1", "2", "3", "4", "5", "6", "L1", "L2"], Enumerable.Range(0, 8).Select(phases.SeedLabel));
        // Fewer seeds, then a type without losers seeds
        phases.SeedCount.Value = 4;
        Settle();
        Assert.Equal(4, first.SeedSources.Count);
        Assert.Equal(2, first.LosersSeedCount);
        phases.PhaseType.SelectedIndex = Array.IndexOf(BracketTypes, SingleElimination);
        Settle();
        Assert.Equal(SingleElimination, first.Type);
        Assert.Equal(SingleElimination, first.Bracket!.Type);
        Assert.Equal(0, first.LosersSeedCount);
        Assert.False(phases.LosersSeedCount.IsVisible);
        Assert.True(phases.ThirdPlace.IsVisible);
        // A seed is a bye, then moved down
        phases.SeedChoice(0).SelectedIndex = 0;
        Settle();
        Assert.Null(first.SeedSources[0]);
        phases.Seeds.SelectedIndex = 0;
        phases.SeedDown.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle();
        Assert.Null(first.SeedSources[1]);
        Assert.Equal(1, phases.Seeds.SelectedIndex);
        // Back to the player list's order
        phases.SeedFromList.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle();
        Assert.Equal(8, first.SeedSources.Count);
        Assert.Equal(8, first.Bracket.Seeds.Count(s => s > 0));

        // Rebuilding a phase with results asks first
        var played = first.Bracket.Order.First(m => !m.IsBye && m.Players[0] > 0 && m.Players[1] > 0);
        (played.Score, played.Finished) = ([2, 0], true);
        manager.Edited();
        answer = false;
        phases.Rebuild.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle();
        Assert.True(BracketManager.HasResults(first));
        answer = true;
        phases.Rebuild.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle();
        Assert.False(BracketManager.HasResults(first));
        manager.RenamePhase(first, "Top 8");

        // Two pools, and the top 8 taking the top 2 of each (test_bracket_model.py's linked phases)
        BracketPhase Pool(string name)
        {
            phases.NewPhase.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Settle();
            var pool = manager.CurrentPhase!;
            phases.PhaseName.Text = name;
            manager.RenamePhase(pool, name);
            phases.PhaseType.SelectedIndex = Array.IndexOf(BracketTypes, RoundRobin);
            phases.SeedCount.Value = 4;
            Settle();
            return pool;
        }
        var (a, b) = (Pool("Pool A"), Pool("Pool B"));
        Assert.Equal(RoundRobin, a.Bracket!.Type);
        Assert.Equal(3, manager.Tournament.Phases.Count);
        Assert.Equal("Pool B (Round Robin)  ◀ Main", phases.PhaseList.Items[2]!.ToString());
        manager.Ch.SetPhase(first.Id);
        Settle();
        Assert.Equal(0, phases.PhaseList.SelectedIndex);
        Assert.Equal([a, b], manager.SeedablePhases(first));
        Assert.Contains(manager.SeedSourceOptions(first), o => o.Text == "Pool A: #2");
        manager.SeedFromPhases(first, [a.Id, b.Id], 2, losers: false);
        manager.Rebuild(first);
        Assert.Equal(["A1", "B1", "B2", "A2"], first.SeedSources.Select(s => $"{((string?)s!["phase"] == a.Id ? "A" : "B")}{s["place"]}"));
        Assert.Equal([Pending, Pending, Pending, Pending], first.Bracket!.Seeds);
        // The pools played: their places are the top 8's seeds
        foreach (var pool in new[] { a, b })
        {
            foreach (var m in pool.Bracket!.Order.Where(m => !m.IsBye)) (m.Score, m.Finished) = (m.Players[0] < m.Players[1] ? [2, 0] : [0, 2], true);
            pool.Bracket.Resolve();
        }
        manager.Edited();
        Assert.DoesNotContain(Pending, first.Bracket.Seeds);
        Assert.Contains(manager.SeedSourceOptions(a), o => o.Text == "Player 1");
        // Double elimination: the pools' winners start on the winners side
        phases.PhaseType.SelectedIndex = Array.IndexOf(BracketTypes, DoubleElimination);
        Settle();
        manager.SeedFromPhases(first, [a.Id, b.Id], 2, losers: true);
        manager.Rebuild(first);
        Assert.Equal(2, first.LosersSeedCount);
        Assert.Equal(["A1", "B1", "B2", "A2"], first.SeedSources.Select(s => $"{((string?)s!["phase"] == a.Id ? "A" : "B")}{s["place"]}"));

        // Swiss: its rounds are paired one at a time
        phases.NewPhase.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle();
        var swiss = manager.CurrentPhase!;
        phases.PhaseType.SelectedIndex = Array.IndexOf(BracketTypes, Swiss);
        Settle();
        Assert.True(phases.SwissRounds.IsVisible);
        Assert.Single(swiss.Bracket!.PoolRounds());
        Assert.False(phases.PairNext.IsEnabled);
        foreach (var m in swiss.Bracket.Order.Where(m => !m.IsBye)) (m.Score, m.Finished) = ([2, 1], true);
        manager.Edited();
        Assert.True(phases.PairNext.IsEnabled);
        phases.PairNext.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle();
        Assert.Equal(2, swiss.Bracket.PoolRounds().Count);
        phases.UnpairLast.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle();
        Assert.Single(swiss.Bracket.PoolRounds());

        // Removing a phase asks first
        phases.RemovePhase.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle();
        Assert.Equal(3, manager.Tournament.Phases.Count);

        manager.Ch.SetPhase(first.Id);
        Settle();
        phases.Width = 440;
        phases.Height = 900;
        Settle();
        Assert.True(File.Exists(Screenshot(phases, "bracket-phases")));
        phases.Tabs.SelectedIndex = 1;
        Settle();
        Assert.True(File.Exists(Screenshot(phases, "bracket-players")));

        // Closed, the panel's button follows
        phases.Close();
        Settle();
        Assert.Null(view.PhasesWindow);
        Assert.False(app.Settings.Get(PhasesWindow.ShownSetting, true));
        window.Close();
    }
}
