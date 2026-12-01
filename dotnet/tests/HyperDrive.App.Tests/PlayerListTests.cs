using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using HyperDrive.App.Panels;
using HyperDrive.App.Views;
using HyperDrive.Server;

namespace HyperDrive.App.Tests;

/// <summary>The player list (test_player_list.py): slots collapse to their title row, players fold
/// their details, both kept in the settings; standings, the dashboard's actions, the results text.</summary>
public class PlayerListTests
{
    static PlayerList List(Services.AppServices app, string @base = "player_list", bool startCollapsed = false, int slots = 3, int players = 2)
    {
        var list = new PlayerList(app, @base, startCollapsed);
        list.SetSlotNumber(slots);
        list.SetPlayersPerTeam(players);
        return list;
    }

    static JsonObject Folds(Services.AppServices app, string @base = "player_list") => (JsonObject)app.Settings.Get($"player_list_folds.{@base}")!;

    [AvaloniaFact]
    public void TitleRowAndPlaceholder()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var list = List(app);
        var slot = list.Slots[0];
        // Without a team name, the players' tags hint at who is in the slot
        Assert.Equal("Team Name", slot.Placeholder);
        slot.Players[0].SetText("name", "Alice");
        slot.Players[1].SetText("name", "Bob");
        Assert.Equal("Alice / Bob", slot.Placeholder);
        Assert.Equal("Alice", (string?)app.State.Get("player_list.slot.1.player.1.mergedName"));
        Assert.Equal(0, (int)app.State.Get("player_list.slot.1.score")!);
        Assert.Equal("", (string?)app.State.Get("player_list.slot.1.name"));

        list.SetSlotNumber(2);
        Assert.Null(app.State.Get("player_list.slot.3"));
        list.SetPlayersPerTeam(1);
        Assert.Null(app.State.Get("player_list.slot.1.player.2"));
    }

    [AvaloniaFact]
    public void CollapseAndPlayerDetails()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var list = List(app);
        var slot = list.Slots[1];
        Assert.False(slot.Collapsed);
        slot.ToggleCollapsed();
        Assert.True(slot.Collapsed);
        Assert.Equal("""{"2":true}""", Folds(app)["slots"]!.ToJsonString());

        list.SetAllCollapsed(true);
        Assert.All(list.Slots, s => Assert.True(s.Collapsed));
        list.SetAllCollapsed(false);
        Assert.All(list.Slots, s => Assert.False(s.Collapsed));
        Assert.Equal("""{"2":false,"1":false,"3":false}""", Folds(app)["slots"]!.ToJsonString());

        list.SavePlayerDetailsShown(1, 2, false);
        Assert.False(list.PlayerDetailsShown(1, 2));
        Assert.True(list.PlayerDetailsShown(1, 1));
        list.SetCompactPlayers(true);
        Assert.False(list.PlayerDetailsShown(1, 1));
        // New players follow "compact players"
        list.SetPlayersPerTeam(3);
        Assert.False(list.PlayerDetailsShown(1, 3));
    }

    [AvaloniaFact]
    public void RememberedAndDefaults()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var list = List(app);
        list.Slots[2].ToggleCollapsed();
        list.SavePlayerDetailsShown(1, 1, false);

        // Opened again, as they were left
        var again = List(app);
        Assert.Equal([false, false, true], again.Slots.Select(s => s.Collapsed));
        Assert.False(again.PlayerDetailsShown(1, 1));
        Assert.True(again.PlayerDetailsShown(1, 2));

        // "Start slots collapsed" collapses them all, and new slots too
        again.SetStartCollapsed(true);
        Assert.All(List(app, slots: 4).Slots, s => Assert.True(s.Collapsed));

        // The bracket's rosters don't start collapsed; a base with dots is one settings key
        var roster = List(app, "bracket.rosters.local");
        Assert.DoesNotContain(roster.Slots, s => s.Collapsed);
        roster.Slots[0].ToggleCollapsed();
        Assert.Equal("""{"1":true}""", Folds(app, "bracket_rosters_local")["slots"]!.ToJsonString());
    }

    [AvaloniaFact]
    public void Standings()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var list = List(app);
        var standings = JsonNode.Parse("""
            [
              {"name": "Team One", "wins": 5, "losses": 1, "winPercentage": 83,
               "players": [{"gamerTag": "Azure", "prefix": "HD", "country_code": "BR", "seed": 1},
                           {"gamerTag": "Bolt", "country_code": "US", "state_code": "CA"}]},
              {"name": "", "players": [{"gamerTag": "Cinder"}, {"gamerTag": "Dusk"}]},
              {"players": [{"gamerTag": "Ember"}]},
              {"players": []}
            ]
            """)!.AsArray();
        list.LoadFromStandings(standings);
        Assert.Equal(4, list.Slots.Count);
        Assert.Equal(2, list.PlayersPerTeam);
        Assert.Equal("Team One", (string?)app.State.Get("player_list.slot.1.name"));
        Assert.Equal(5, (int)app.State.Get("player_list.slot.1.wins")!);
        Assert.Equal(1, (int)app.State.Get("player_list.slot.1.loses")!);
        Assert.Equal("HD | Azure", (string?)app.State.Get("player_list.slot.1.player.1.mergedName"));
        Assert.Equal(1, (int)app.State.Get("player_list.slot.1.player.1.seed")!);
        Assert.Equal(5, (int)app.State.Get("player_list.slot.1.player.1.wins")!);
        Assert.Equal("Brazil", (string?)app.State.Get("player_list.slot.1.player.1.country.en_name"));
        Assert.Equal("CA", (string?)app.State.Get("player_list.slot.1.player.2.state.code"));
        Assert.Equal("Ember", (string?)app.State.Get("player_list.slot.3.player.1.name"));
        // A missing player is emptied
        Assert.Equal("", (string?)app.State.Get("player_list.slot.3.player.2.name"));

        // Swapping players
        list.Slots[0].MovePlayer(list.Slots[0].Players[0], 1);
        Assert.Equal("Bolt", (string?)app.State.Get("player_list.slot.1.player.1.name"));
        Assert.Equal("HD | Azure", (string?)app.State.Get("player_list.slot.1.player.2.mergedName"));
        Assert.Equal("CA", (string?)app.State.Get("player_list.slot.1.player.1.state.code"));
    }

    [AvaloniaFact]
    public void DashboardActions()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var d = app.DashboardActions;
        var options = (JsonObject)d.PlayerListOptions()!;
        Assert.Equal(8, (int)options["slots"]!);
        Assert.Equal(1, (int)options["playersPerSlot"]!);
        Assert.False((bool)options["showScores"]!);
        d.PlayerListSetOptions(JsonNode.Parse("""{"slots": 4, "playersPerSlot": 2, "charactersPerPlayer": 2, "showScores": true}""")!.AsObject());
        options = (JsonObject)d.PlayerListOptions()!;
        Assert.Equal(4, (int)options["slots"]!);
        Assert.Equal(2, (int)options["charactersPerPlayer"]!);
        Assert.True((bool)options["showScores"]!);
        Assert.Equal(2, ((JsonObject)app.State.Get("player_list.slot.1.player.1.character")!).Count);

        Assert.Equal("OK", d.PlayerListSetSlot("2", JsonNode.Parse("""{"name": "Crew", "score": "7"}""")!.AsObject()));
        Assert.Equal("Crew", (string?)app.State.Get("player_list.slot.2.name"));
        Assert.Equal(7, (int)app.State.Get("player_list.slot.2.score")!);
        Assert.Equal(404, ((Reply)d.PlayerListSetSlot("9", [])!).Status);
        Assert.Equal("OK", d.PlayerListSetPlayer("2", "2", JsonNode.Parse("""{"gamerTag": "Frost", "pronoun": "she/her"}""")!.AsObject()));
        Assert.Equal("she/her", (string?)app.State.Get("player_list.slot.2.player.2.pronoun"));
        Assert.Equal(404, ((Reply)d.PlayerListSetPlayer("2", "3", [])!).Status);
        // No tournament to load the standings of
        Assert.Equal(409, ((Reply)d.PlayerListLoadStandings()!).Status);

        Assert.Equal("OK", d.PlayerListSetResultsOptions(JsonNode.Parse("""{"options": {"header_text": "Top 4!", "nope": 1}}""")!.AsObject()));
        app.State.FlushPendingSave();
        var results = (JsonObject)d.PlayerListResults("simple")!;
        Assert.Contains("Top 4!", (string?)results["text"]);
        Assert.Contains("Crew", (string?)results["text"]);
        Assert.False(((JsonObject)results["options"]!).ContainsKey("nope"));
    }

    [AvaloniaFact]
    public void Panel()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var window = new MainWindow(app) { Width = 1280, Height = 860 };
        window.Show();
        var view = TeamBattleTests.ShowPanel<PlayerListView>(window, "player_list");
        var list = PlayerList.For(app);
        // The panel's slots start collapsed
        Assert.Equal(8, view.Slots.Count);
        Assert.All(view.Slots, s => Assert.False(s.PlayersShown));

        list.SetPlayersPerTeam(2);
        list.SetScoresVisible(true);
        list.LoadFromStandings(JsonNode.Parse("""
            [{"name": "Team One", "players": [{"gamerTag": "Azure", "prefix": "HD", "country_code": "BR"}, {"gamerTag": "Bolt", "country_code": "US"}]},
             {"players": [{"gamerTag": "Cinder", "country_code": "JP"}, {"gamerTag": "Dusk"}]},
             {"players": [{"gamerTag": "Ember"}, {"gamerTag": "Frost"}]}]
            """)!.AsArray());
        list.Slots[1].ToggleCollapsed();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, view.Slots.Count);
        Assert.True(view.Slots[1].PlayersShown);
        Assert.True(view.Slots[0].Score.IsVisible);
        Assert.Equal("Cinder / Dusk", view.Slots[1].NameBox.PlaceholderText);

        // The slot's collapse button folds it, and it's remembered
        list.Slots[0].ToggleCollapsed();
        Dispatcher.UIThread.RunJobs();
        Assert.True(view.Slots[0].PlayersShown);
        Assert.True(File.Exists(ShellTests.Screenshot(window, "player-list")));
        window.Close();
    }
}
