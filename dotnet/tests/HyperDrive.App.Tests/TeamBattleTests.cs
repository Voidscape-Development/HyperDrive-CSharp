using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dock.Model.Core;
using HyperDrive.App.Panels;
using HyperDrive.App.Services;
using HyperDrive.App.Views;
using HyperDrive.Server;

namespace HyperDrive.App.Tests;

/// <summary>The Crew/Team Battle (test_team_battle.py): active players, auto advance, taking stocks
/// in Stock Pool, eliminations in First To, undoing them, Limited Plays, the teams.</summary>
public class TeamBattleTests
{
    static AppServices Services(TestRoot root) => root.Services(s =>
    {
        s.Set("general.team_battle_default_stocks", 3);
        s.Set("general.team_battle_default_first_to", 2);
        s.Set("team_battle.first_player_starts", true);
    });

    /// <summary>Shows a panel in the main window and draws it.</summary>
    public static T ShowPanel<T>(MainWindow window, string id) where T : Avalonia.Controls.Control
    {
        Theming.Icon.Folder = Path.Combine(TestRoot.Repo, "assets", "icons");
        static IEnumerable<IDockable> All(IDockable d) => d is IDock dock ? (dock.VisibleDockables ?? []).SelectMany(All).Prepend(d) : [d];
        var panel = All(window.Layout).Single(d => d.Id == id);
        panel.Factory!.SetActiveDockable(panel);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<T>().First();
    }

    [AvaloniaFact]
    public void StockPoolFirstToAndLimitedPlays()
    {
        using var root = new TestRoot();
        var app = Services(root);
        var w = app.TeamBattle;
        JsonNode? Get(string key) => app.State.Get(key);
        List<int> Stocks(int team) => [.. w.Players(team).Select(p => p.Spinner)];
        List<bool> Eliminated(int team) => [.. w.Players(team).Select(p => p.IsEliminated)];
        List<bool> Active(int team) => [.. w.Players(team).Select(p => p.IsActive)];
        List<string?> Status(int team) => [.. Enumerable.Range(1, 7).Select(i => (string?)Get($"team_battle.team.{team}.player.{i}.status"))];
        List<int?> Order(int team) => [.. Enumerable.Range(1, 7).Select(i => (int?)Get($"team_battle.team.{team}.player.{i}.play_order"))];

        // Stock Pool
        w.AutoAdvance = true;
        Assert.Equal(TeamBattleMode.StockPool, w.Mode);
        Assert.Equal(3, w.BattleValue);
        w.SetPlayersPerTeam(3);
        Assert.Equal([3, 3, 3], Stocks(1));
        Assert.Equal([3, 3, 3], Stocks(2));
        Assert.DoesNotContain(true, Active(1).Concat(Active(2)));
        Assert.False((bool)Get("team_battle.limited")!);
        Assert.Equal(3, (int)Get("team_battle.plays")!);
        w.SetActivePlayer(1, 0);
        w.SetActivePlayer(2, 0);
        Assert.Equal([true, false, false], Active(1));
        Assert.Equal(1, (int)Get("team_battle.team.1.active_player")!);
        Assert.Equal(9, (int)Get("team_battle.team1_spinner-total")!);
        Assert.Equal(3, (int)Get("team_battle.battle_value")!);

        for (var i = 0; i < 3; i++) w.TeamScored(1);
        Assert.Equal([0, 3, 3], Stocks(2));
        Assert.Equal([true, false, false], Eliminated(2));
        // Auto advance brings in the next player
        Assert.Equal([false, true, false], Active(2));

        // Undo gives the stock back to the eliminated player, and brings them back
        w.UndoTeamScored(1);
        Assert.Equal([1, 3, 3], Stocks(2));
        Assert.Equal([false, false, false], Eliminated(2));
        Assert.Equal([true, false, false], Active(2));

        // An undo after the next player lost a stock is theirs
        w.TeamScored(1);
        w.TeamScored(1);
        w.UndoTeamScored(1);
        Assert.Equal([0, 3, 3], Stocks(2));

        w.NextActivePlayer(2);
        Assert.Equal([false, false, true], Active(2));
        // Next player wraps around past eliminated players
        w.NextActivePlayer(2);
        Assert.Equal([false, true, false], Active(2));

        w.SetActivePlayer(1, 2);
        Assert.Equal([false, false, true], Active(1));

        // The active player stays active when moved, and the active index follows
        w.SetActivePlayer(1, 0);
        w.MovePlayer(1, w.Players(1)[0], 1);
        Assert.Equal([false, true, false], Active(1));
        Assert.Equal(1, w.GetActiveIndex(1));

        // Auto advance can be turned off
        w.AutoAdvance = false;
        for (var i = 0; i < 3; i++) w.TeamScored(1);
        Assert.True(Eliminated(2)[1]);
        Assert.Equal([false, true, false], Active(2));
        w.AutoAdvance = true;

        w.ResetAllStocks();
        Assert.Equal([3, 3, 3], Stocks(2));
        Assert.Equal([false, false, false], Eliminated(2));

        // Clearing a player doesn't eliminate them
        w.Players(1)[0].Clear();
        Assert.Equal(3, Stocks(1)[0]);
        Assert.False(Eliminated(1)[0]);

        // First To
        w.SwitchBattleMode(TeamBattleMode.FirstTo);
        Assert.Equal(2, w.BattleValue);
        Assert.Equal(2, (int)Get("team_battle.battle_value")!);
        Assert.Equal([0, 0, 0], Stocks(1));
        Assert.Equal([false, false, false], Eliminated(2));

        // Nobody plays after reset everything, even with First player starts
        w.ResetEverything();
        Assert.DoesNotContain(true, Active(1));
        w.SetActivePlayer(1, 0);
        w.SetActivePlayer(2, 0);

        w.AutoAdvance = false;
        w.TeamScored(1);
        w.TeamScored(1);
        Assert.Equal(2, Stocks(1)[0]);
        Assert.Equal([true, false, false], Eliminated(2));
        w.UndoTeamScored(1);
        Assert.Equal([false, false, false], Eliminated(2));
        w.TeamScored(1);
        // The winner starts over when the next opponent comes in
        w.NextActivePlayer(2);
        Assert.Equal(0, Stocks(1)[0]);

        // Auto advance in First To
        w.AutoAdvance = true;
        w.TeamScored(1);
        w.TeamScored(1);
        Assert.Equal([false, false, true], Active(2));
        Assert.Equal(0, Stocks(1)[0]);

        w.SetPlayersPerTeam(2);
        Assert.Equal(2, w.Players(1).Count);
        Assert.False(((JsonObject)Get("team_battle.team.1.player")!).ContainsKey("3"));

        // Limited Plays: only some of the players play, the others wait on deck
        void Kill(int team)
        {
            for (var i = 0; i < 3; i++) w.TeamScored(team == 2 ? 1 : 2);
        }

        w.SwitchBattleMode(TeamBattleMode.StockPool);
        w.SetPlayersPerTeam(7);
        Assert.False(w.IsLimited);
        Assert.Equal(7, (int)Get("team_battle.plays")!);
        w.SwitchBattleMode(TeamBattleMode.StockPoolLimited);
        // Starts with one player sitting out
        Assert.True(w.IsLimited);
        Assert.Equal(6, w.PlaysValue);
        Assert.Equal("STOCK_POOL", (string?)Get("team_battle.battle_mode"));
        Assert.True((bool)Get("team_battle.limited")!);
        Assert.Equal(3, w.BattleValue);
        w.SetPlays(4);
        Assert.Equal(4, (int)Get("team_battle.plays")!);
        w.ResetEverything();
        Assert.Equal(["playing", "on_deck", "on_deck", "on_deck", "on_deck", "on_deck", "on_deck"], Status(2));
        // Only the plays' stocks count
        Assert.Equal(12, (int)Get("team_battle.team2_spinner-total")!);
        Assert.Equal(4, (int)Get("team_battle.team.2.plays_left")!);
        Assert.Equal([1, null, null, null, null, null, null], Order(2));
        Assert.Equal("ON DECK", w.Players(2)[1].StatusText);

        w.AutoAdvance = true;
        Kill(2);
        // Nobody comes in on their own: the team picks
        Assert.True(Eliminated(2)[0] && Active(2)[0]);
        Assert.Equal(["out", "on_deck"], Status(2)[..2]);
        Assert.Equal(9, (int)Get("team_battle.team2_spinner-total")!);
        w.NextActivePlayer(2);
        Assert.True(Active(2)[1]);
        // Undo brings back the player, and the pick that's undone goes back on deck
        w.UndoTeamScored(1);
        Assert.True(Active(2)[0] && !Eliminated(2)[0] && Stocks(2)[0] == 1);
        Assert.Null(Order(2)[1]);

        w.TeamScored(1);
        w.SetActivePlayer(2, 4);
        Assert.True(Active(2)[4]);
        Assert.Equal(2, Order(2)[4]);
        w.TeamScored(1);
        Assert.Equal(2, Stocks(2)[4]);
        foreach (var pick in new[] { 5, 6 })
        {
            Kill(2);
            w.SetActivePlayer(2, pick);
        }
        Kill(2);
        // The team is out once the plays are used
        Assert.True(w.TeamIsOut(2));
        Assert.Equal(["out", "unused", "unused", "unused", "out", "out", "out"], Status(2));
        Assert.Equal(0, (int)Get("team_battle.team2_spinner-total")!);
        Assert.False(w.NextActivePlayer(2));
        Assert.Equal("DIDN'T PLAY", w.Players(2)[1].StatusText);

        w.SwitchBattleMode(TeamBattleMode.StockPool);
        Assert.False(w.IsLimited);
        Assert.Equal("on_deck", Status(2)[1]);
        Assert.False(w.Players(2)[1].StatusShown);
        w.SwitchBattleMode(TeamBattleMode.StockPoolLimited);
        w.SetPlays(7);
        Assert.Equal(7, (int)Get("team_battle.plays")!);
        // Plays can't be more than the players, and don't follow them
        w.SetPlayersPerTeam(5);
        Assert.Equal(5, w.PlaysValue);
        w.SetPlayersPerTeam(6);
        Assert.Equal(5, w.PlaysValue);
        w.SetPlays(3);

        // Without "First player starts", nobody plays until the team picks
        w.FirstPlayerStartsOption = false;
        w.ResetEverything();
        Assert.DoesNotContain(true, Active(2));
        Assert.Null(w.ActivePlayer(2));
        Assert.Equal(Enumerable.Repeat<string?>("on_deck", 6), Status(2)[..6]);
        Assert.Null(Get("team_battle.team.2.active_player"));
        w.TeamScored(1);
        Assert.Equal([3, 3, 3, 3, 3, 3], Stocks(2));
        w.SetActivePlayer(2, 2);
        Assert.True(Active(2)[2]);
        Assert.Equal("playing", Status(2)[2]);
        w.TeamScored(1);
        Assert.Equal(2, Stocks(2)[2]);
        w.FirstPlayerStartsOption = true;
        w.ResetEverything();
        Assert.True(Active(2)[0]);

        w.SwitchBattleMode(TeamBattleMode.FirstToLimited);
        Assert.Equal(TeamBattleMode.FirstTo, w.Mode.Base());
        Assert.Equal(3, w.PlaysValue);
        Assert.Equal(2, w.BattleValue);
        w.ResetEverything();
        w.TeamScored(1);
        w.TeamScored(1);
        // First To: the team picks too, and the winner starts over against the picked player
        Assert.True(Eliminated(2)[0] && Active(2)[0]);
        w.SetActivePlayer(2, 3);
        Assert.Equal(0, Stocks(1)[0]);
        w.SetPlays(6);
        w.SetPlayersPerTeam(2);

        // Team name, short name and logo
        w.SetTeamName(1, "No Logo Team");
        Assert.Equal("No Logo Team", (string?)Get("team_battle.team.1.sponsor"));
        w.SetShortName(2, " NCAT ");
        Assert.Equal("NCAT", (string?)Get("team_battle.team.2.short_name"));
        Assert.Null(Get("team_battle.team.1.logo"));
        var logo = "./user_data/team_logo/test battle team.png";
        Directory.CreateDirectory(Path.Combine(root.Path, "user_data", "team_logo"));
        File.WriteAllBytes(Path.Combine(root.Path, logo), []);
        w.SetTeamName(1, "Test Battle Team");
        Assert.Equal(logo, (string?)Get("team_battle.team.1.logo"));
        File.Delete(Path.Combine(root.Path, logo));
        w.RefreshTeamLogos();
        Assert.Null(Get("team_battle.team.1.logo"));
        Assert.Equal("#fe3636", (string?)Get("team_battle.team.1.color"));
    }

    [AvaloniaFact]
    public void WebAndDashboardActions()
    {
        using var root = new TestRoot();
        var app = Services(root);
        var web = app.WebActions;
        var dashboard = app.DashboardActions;

        Assert.Equal("OK", dashboard.TeamBattleSetOptions(JsonNode.Parse("""{"players": 3, "mode": "FIRST_TO", "battleValue": 3, "autoAdvance": false}""")!.AsObject()));
        var options = (JsonObject)dashboard.TeamBattleOptions()!;
        Assert.Equal("FIRST_TO", (string?)options["mode"]);
        Assert.False((bool)options["limited"]!);
        Assert.Equal(3, (int)options["players"]!);
        Assert.Equal(3, (int)options["battleValue"]!);
        Assert.False((bool)options["autoAdvance"]!);
        // A scoring mode keeps limited plays unless "limited" says otherwise
        dashboard.TeamBattleSetOptions(JsonNode.Parse("""{"limited": true, "plays": 2}""")!.AsObject());
        dashboard.TeamBattleSetOptions(JsonNode.Parse("""{"mode": "STOCK_POOL"}""")!.AsObject());
        Assert.Equal(TeamBattleMode.StockPoolLimited, app.TeamBattle.Mode);
        Assert.Equal(2, app.TeamBattle.PlaysValue);
        dashboard.TeamBattleSetOptions(JsonNode.Parse("""{"limited": false}""")!.AsObject());

        Assert.Equal(400, Assert.Throws<ActionError>(() => web.TeamBattleScoreup("3")).Status);
        Assert.Equal(400, ((Reply)web.TeamBattleSetActive(1, 9)!).Status);
        Assert.Equal("OK", web.TeamBattleSetActive("2", "1"));
        Assert.Equal("OK", web.TeamBattleScoreup(1));
        Assert.Equal(2, (int)app.State.Get("team_battle.team.2.player.1.dynamic_spinner")!);
        web.TeamBattleScoredown(1);
        Assert.Equal(3, (int)app.State.Get("team_battle.team.2.player.1.dynamic_spinner")!);
        web.TeamBattleNextPlayer(2);
        Assert.Equal(2, (int)app.State.Get("team_battle.team.2.active_player")!);
        web.TeamBattleResetStocks();
        web.TeamBattleReset();
        Assert.Null(app.State.Get("team_battle.team.2.active_player"));
        Assert.Equal("STOCK_POOL", (string?)((JsonObject)web.GetTeamBattle()!)["battle_mode"]);

        Assert.Equal("OK", dashboard.TeamBattleSetTeam("1", new JsonObject { ["name"] = "Crew A" }));
        Assert.Equal("Crew A", (string?)app.State.Get("team_battle.team.1.sponsor"));
        Assert.Equal(404, ((Reply)dashboard.TeamBattleSetTeam("3", [])!).Status);
        Assert.Equal(404, ((Reply)dashboard.TeamBattleSetPlayer("1", "9", [])!).Status);
        Assert.Equal("OK", dashboard.TeamBattleSetPlayer("1", "2", JsonNode.Parse("""{"gamerTag": "Azure", "prefix": "HD", "country_code": "BR"}""")!.AsObject()));
        Assert.Equal("HD | Azure", (string?)app.State.Get("team_battle.team.1.player.2.mergedName"));
        Assert.Equal("BR", (string?)app.State.Get("team_battle.team.1.player.2.country.code"));
        // Loading a player keeps their stocks
        Assert.Equal(3, (int)app.State.Get("team_battle.team.1.player.2.dynamic_spinner")!);
    }

    [AvaloniaFact]
    public void Panel()
    {
        using var root = new TestRoot();
        var app = Services(root);
        var window = new MainWindow(app) { Width = 1280, Height = 860 };
        window.Show();
        var view = ShowPanel<TeamBattleView>(window, "team_battle");
        var battle = app.TeamBattle;
        battle.SetPlayersPerTeam(3);
        battle.SetTeamName(1, "Team Azure");
        battle.SetTeamName(2, "Team Crimson");
        foreach (var (team, player, tag) in new[] { (1, 0, "Azure"), (1, 1, "Bolt"), (1, 2, "Cinder"), (2, 0, "Dusk"), (2, 1, "Ember"), (2, 2, "Frost") })
            battle.Players(team)[player].Entry.SetData(new JsonObject { ["gamerTag"] = tag, ["country_code"] = "US" });
        battle.SetActivePlayer(1, 0);
        battle.SetActivePlayer(2, 0);
        battle.TeamScored(1);
        battle.TeamScored(1);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(3, view.Cards(1).Count);
        Assert.Equal("Azure", ((Avalonia.Controls.AutoCompleteBox)view.Cards(1)[0].Field("name")).Text);
        // Typing in a card sends it
        var name = (Avalonia.Controls.AutoCompleteBox)view.Cards(2)[2].Field("name");
        name.Text = "Gale";
        name.Focus();
        view.Cards(1)[0].Field("pronoun").Focus();
        Assert.Equal("Gale", (string?)app.State.Get("team_battle.team.2.player.3.name"));
        Assert.True(File.Exists(ShellTests.Screenshot(window, "team-battle")));

        // Limited Plays shows who's on deck
        battle.SwitchBattleMode(TeamBattleMode.StockPoolLimited);
        battle.ResetEverything();
        Dispatcher.UIThread.RunJobs();
        Assert.True(view.Cards(2)[1].Battle!.StatusShown);
        Assert.True(File.Exists(ShellTests.Screenshot(window, "team-battle-limited")));
        window.Close();
    }
}
