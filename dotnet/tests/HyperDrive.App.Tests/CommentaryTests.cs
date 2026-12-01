using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperDrive.App.Panels.Commentary;
using HyperDrive.Server;

namespace HyperDrive.App.Tests;

public class CommentaryTests
{
    static JsonNode? State(Services.AppServices app, string key) => app.State.Get(key);

    [AvaloniaFact]
    public void ExportsCommentators()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        var commentary = app.Commentary;

        // Two to start with, each with what an empty player card exports
        Assert.Equal(2, commentary.Count);
        Assert.Equal(["1", "2"], State(app, "commentary")!.AsObject().Select(p => p.Key));
        var first = State(app, "commentary.1")!;
        Assert.Equal("{}", first["socials"]!.ToJsonString());
        Assert.Equal(0, (int?)first["seed"]);
        Assert.False((bool)first["birthday"]!);
        Assert.Equal("{}", first["country"]!.ToJsonString());
        Assert.Equal("", (string?)first["character"]!["1"]!["name"]);
        Assert.Equal(-1, (int?)first["character"]!["1"]!["skin"]);
        Assert.NotNull(first["mains"]);
        Assert.Null(first["name"]);

        // The tag and sponsor
        var one = commentary.All[0];
        one.SetText("name", "Azure");
        one.SetText("team", "HD");
        Assert.Equal("HD | Azure", (string?)State(app, "commentary.1.mergedName"));
        Assert.Equal("Azure", (string?)State(app, "commentary.1.mergedOnlyName"));
        Assert.Equal("HD Azure", one.Tag);
        one.SetText("twitter", "@azure");
        Assert.Equal("""{"twitter":"@azure"}""", State(app, "commentary.1.socials")!.ToJsonString());

        // Location
        one.SetCountry("BR");
        Assert.Equal("BR", (string?)State(app, "commentary.1.country.code"));
        Assert.Equal("./assets/country_flag/br.svg", (string?)State(app, "commentary.1.country.asset"));
        one.SetState("SP");
        Assert.Equal("SP", (string?)State(app, "commentary.1.state.code"));
        one.SetCountry("US");
        Assert.Equal("{}", State(app, "commentary.1.state")!.ToJsonString());

        // Characters: their data, skin and assets
        commentary.SetCharacters(2);
        one.SetCharacter(0, "Mario");
        one.SetSkin(0, 1);
        var mario = State(app, "commentary.1.character.1")!;
        Assert.Equal("mario", (string?)mario["codename"]);
        Assert.Equal(1, (int?)mario["skin"]);
        Assert.NotNull(mario["assets"]);
        Assert.Equal(2, State(app, "commentary.2.character")!.AsObject().Count);

        // More and fewer commentators: the removed ones' state goes
        commentary.SetCount(3);
        Assert.NotNull(State(app, "commentary.3"));
        commentary.SetCount(1);
        Assert.Equal(["1"], State(app, "commentary")!.AsObject().Select(p => p.Key));
    }

    [AvaloniaFact]
    public void LoadsAndSavesPlayers()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        var commentary = app.Commentary;
        app.Players.AddPlayers([JsonNode.Parse("""
            {"gamerTag": "Azure", "prefix": "HD", "name": "Ana", "twitter": "azure_hd", "pronoun": "she/her",
             "country_code": "BR", "state_code": "SP", "socials": {"twitch": "azuretv"},
             "mains": {"ssbu": [["Luigi", 1, ""], ["Mario", 0, ""]]}}
            """)!.AsObject()]);

        // From the web: by tag, from the player database
        var actions = app.WebActions;
        Assert.Equal("No tag provided", actions.LoadCommentatorFromTag(1, null, false));
        Assert.Equal("ERROR : index can't be lower than 1", actions.LoadCommentatorFromTag(0, "Azure", false));
        Assert.Equal("OK", actions.LoadCommentatorFromTag(2, "azure", false));
        Dispatcher.UIThread.RunJobs();
        var two = State(app, "commentary.2")!;
        Assert.Equal("Azure", (string?)two["name"]);
        Assert.Equal("HD | Azure", (string?)two["mergedName"]);
        Assert.Equal("Ana", (string?)two["real_name"]);
        Assert.Equal("she/her", (string?)two["pronoun"]);
        Assert.Equal("SP", (string?)two["state"]!["code"]);
        Assert.Equal("""{"twitter":"azure_hd","twitch":"azuretv"}""", two["socials"]!.ToJsonString());
        Assert.Equal("luigi", (string?)two["character"]!["1"]!["codename"]);

        // Data from the web goes over what's there; a commentator past the last is added
        Assert.Equal("OK", Run(app, "set_commentary_data", new() { ["commentator"] = "3", ["gamerTag"] = "Guest", ["pronoun"] = "they/them" }));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, app.Commentary.Count);
        Assert.Equal("Guest", (string?)State(app, "commentary.3.name"));
        Assert.Equal("they/them", (string?)State(app, "commentary.3.pronoun"));
        Assert.Equal("ERROR : index can't be lower than 1", actions.SetCommentaryData(0, []));
        Assert.Equal(State(app, "commentary")!.ToJsonString(), ((JsonNode)actions.GetComms()!).ToJsonString());

        // Reordering swaps everything
        commentary.MoveUp(2);
        Assert.Equal("Guest", (string?)State(app, "commentary.2.name"));
        Assert.Equal("Azure", (string?)State(app, "commentary.3.name"));
        Assert.Equal("SP", (string?)State(app, "commentary.3.state.code"));
        Assert.Equal("luigi", (string?)State(app, "commentary.3.character.1.codename"));
        Assert.Equal("{}", State(app, "commentary.2.state")!.ToJsonString());

        // Saving a commentator to the player database
        var guest = commentary.All[1];
        Assert.False(guest.InPlayerDb);
        guest.SetText("team", "TV");
        guest.SetCharacter(0, "Peach");
        guest.SaveToPlayerDb();
        var saved = app.Players.GetPlayer("TV Guest")!;
        Assert.Equal("they/them", (string?)saved["pronoun"]);
        Assert.Equal("""[["Peach",0,""]]""", saved["mains"]!["ssbu"]!.ToJsonString());
        Assert.Contains("they/them", app.Pronouns.List);
        Assert.True(guest.InPlayerDb);

        // Clearing, but the characters with noMains
        guest.Clear(noMains: true);
        Assert.Equal("", (string?)State(app, "commentary.2.name"));
        Assert.Equal("peach", (string?)State(app, "commentary.2.character.1.codename"));
        guest.Clear();
        Assert.Equal("", (string?)State(app, "commentary.2.character.1.name"));
    }

    static object? Run(Services.AppServices app, string name, JsonObject body) =>
        ActionRegistry.Run(app.WebActions, app.Ui, ActionRegistry.ByName[name],
            new Source(new Dictionary<string, string?>(), new Dictionary<string, string?>(), body));

    [AvaloniaFact]
    public void DashboardOptionsAndPreview()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        var dashboard = app.DashboardActions;
        Assert.Equal("""{"commentators":2,"characters":1}""", ((JsonNode)dashboard.CommentaryOptions()!).ToJsonString());
        Assert.Equal("OK", dashboard.CommentarySetOptions(new() { ["commentators"] = "4", ["characters"] = 2 }));
        Assert.Equal(4, app.Commentary.Count);
        Assert.Equal(2, app.Commentary.CharactersPerPlayer);
        // At least one commentator; not a number changes nothing
        Assert.Equal("OK", dashboard.CommentarySetOptions(new() { ["commentators"] = 0, ["characters"] = "many" }));
        Assert.Equal(1, app.Commentary.Count);
        Assert.Equal(2, app.Commentary.CharactersPerPlayer);

        // Without a tournament, no stats: the players' media only
        var preview = (JsonObject)app.WebActions.CommentaryPreview(JsonNode.Parse("""{"teams": [[{"name": "Azure", "team": "HD"}], [{"name": "Other"}]]}""")!.AsObject())!;
        Assert.False((bool)preview["stats"]!);
        Assert.Equal(2, preview["teams"]!.AsArray().Count);
        Assert.Null(preview["recent_sets"]);
    }

    [AvaloniaFact]
    public void Panel()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        app.Players.AddPlayers([JsonNode.Parse("""
            {"gamerTag": "Azure", "prefix": "HD", "name": "Ana", "twitter": "azure_hd", "pronoun": "she/her",
             "country_code": "BR", "state_code": "SP", "mains": {"ssbu": [["Luigi", 1, ""]]}}
            """)!.AsObject()]);
        app.Commentary.LoadFromTag(0, "Azure", false);
        var (window, view) = TestGame.Show<CommentaryView>(app, "commentary");
        var cards = view.CardViews.ToList();
        Assert.Equal(2, cards.Count);
        Assert.Contains("/commentary-dashboard", view.DashboardUrl);
        T Find<T>(Control parent, string name) where T : Control => parent.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
        Assert.Equal("Azure", Find<AutoCompleteBox>(cards[0], "NameBox").Text);
        Assert.Equal("Update player", Find<TextBlock>(cards[0], "SaveText").Text);
        Assert.StartsWith("Brazil", Find<ComboBox>(cards[0], "CountryBox").SelectedItem?.ToString());
        Assert.True(File.Exists(ShellTests.Screenshot(window, "commentary")));

        // Typing a field: taken once leaving it
        var team = Find<TextBox>(cards[1], "TeamBox");
        team.Focus();
        team.Text = "TV";
        Find<TextBox>(cards[1], "TwitterBox").Focus();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("TV", (string?)State(app, "commentary.2.team"));
        // Picking a character
        var character = Find<ComboBox>(cards[1], "character_1");
        character.SelectedIndex = 3;
        Assert.Equal("peach", (string?)State(app, "commentary.2.character.1.codename"));

        // The number of commentators
        Find<NumericUpDown>(view, "CommentatorCount").Value = 3;
        Assert.Equal(3, view.CardViews.Count());
        Assert.Same(cards[0], view.CardViews.First());

        // Display options: no real names, compact cards
        app.Commentary.SetShown("show_name", false);
        Assert.False(Find<TextBox>(cards[0], "RealNameBox").IsVisible);
        Assert.True(Find<AutoCompleteBox>(cards[0], "PronounBox").IsVisible);
        app.Commentary.SetCompact(true);
        Assert.False(Find<AutoCompleteBox>(cards[0], "PronounBox").IsVisible);
        Assert.True(Find<StackPanel>(cards[0], "CharacterRows").IsVisible);
        Assert.True(File.Exists(ShellTests.Screenshot(window, "commentary-compact")));
        // A card shows its details again
        TestGame.Click(window, Find<Button>(cards[0], "DetailsButton"));
        Assert.True(Find<AutoCompleteBox>(cards[0], "PronounBox").IsVisible);
        app.Commentary.SetCompact(false);
        app.Commentary.SetShown("show_name", true);

        app.Settings.Set("appearance.theme", "light");
        Theming.Theme.Apply(Application.Current!, app.Settings);
        Dispatcher.UIThread.RunJobs();
        Assert.True(File.Exists(ShellTests.Screenshot(window, "commentary-light")));
        window.Close();
    }

    /// <summary>Seeds set by hand in the seed editor win over loaded ones, and follow its changes.</summary>
    [AvaloniaFact]
    public void CommentatorsFollowTheSeedEditor()
    {
        using var root = new TestRoot();
        var app = root.Services();
        app.Seeds.SetSeed("Azure", 4);
        var commentator = app.Commentary.All[0];
        commentator.SetData(JsonNode.Parse("""{"gamerTag": "Azure", "seed": 9}""")!.AsObject(), dontLoadFromDB: true);
        Assert.Equal(4, commentator.Seed);
        app.Seeds.SetSeed("Azure", 2);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, commentator.Seed);
        Assert.Equal(2, (int)app.State.Get($"{commentator.Path}.seed")!);
    }
}
