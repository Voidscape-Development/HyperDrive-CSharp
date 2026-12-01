using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using HyperDrive.App.Controls;
using HyperDrive.App.Panels;
using HyperDrive.App.Panels.Commentary;
using HyperDrive.App.Panels.Scoreboard;
using HyperDrive.App.Services;
using HyperDrive.App.Windows;
using HyperDrive.App.Windows.PlayerDatabase;
using HyperDrive.Core.Helpers;
using SkiaSharp;

namespace HyperDrive.App.Tests;

/// <summary>The player database window, the seed editor, player media and the socials editor
/// (test_player_db_seeds.py, test_player_media.py and test_socials.py, their UI parts).</summary>
public class PlayerDatabaseTests
{
    static PlayerDatabaseTests() => Theming.Icon.Folder = Path.Combine(TestRoot.Repo, "assets", "icons");

    static void Settle()
    {
        for (var i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();
    }

    static string Screenshot(Window window, string name)
    {
        Settle();
        var dir = Path.Combine(AppContext.BaseDirectory, "screenshots");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".png");
#pragma warning disable CS0618 // The default PNG encoding is what's wanted
        window.CaptureRenderedFrame()?.Save(path);
#pragma warning restore CS0618
        return path;
    }

    static JsonObject P(string json) => JsonNode.Parse(json)!.AsObject();

    static string Image(TestRoot root, string name, string color, int size = 64)
    {
        var path = Path.Combine(root.Path, name);
        using var bitmap = new SKBitmap(size, size);
        bitmap.Erase(SKColor.Parse(color));
        using var data = bitmap.Encode(name.EndsWith(".jpg") ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    /// <summary>The window, open on a tab, with the questions answered by answer.</summary>
    static PlayerDatabaseWindow Open(AppServices app, int tab, Func<string, string, string?>? answer = null)
    {
        Ask.Answer = answer ?? ((_, _) => "Yes");
        Ask.TextAnswer = null;
        var window = AppWindows.ShowPlayerDatabase(app, null);
        window.Open(tab);
        Settle();
        return window;
    }

    static void Close(PlayerDatabaseWindow window)
    {
        window.Close();
        Settle();
        Ask.Answer = null;
        Ask.TextAnswer = null;
    }

    static (ScoreboardView Board, Window Window) Board(AppServices app)
    {
        var panel = new ScoreboardPanel(app);
        app.Scoreboards.SetAmount(1);
        var window = new Window { Width = 1200, Height = 900, Content = panel.CreateView() };
        window.Show();
        Settle();
        return ((ScoreboardView)app.Scoreboards.Get(1)!, window);
    }

    // =====================================================
    // PLAYERS
    // =====================================================
    [AvaloniaFact]
    public async Task EditsRenamesAndDeletesPlayers()
    {
        using var root = new TestRoot();
        var app = TestGame.Load(root);
        app.Players.AddPlayers([
            P("""
              {"prefix": "TSM", "gamerTag": "Bob", "name": "Bob B", "country_code": "BR", "state_code": "SP", "seed": 4,
               "mains": {"ssbu": [["Mario", 1, ""]], "other": [["Link", 0, ""]]}, "twitter": "bob", "socials": {"twitch": "bobtv"}}
              """),
            P("""{"prefix": "", "gamerTag": "Alice", "pronoun": "she/her"}"""),
            P("""{"prefix": "", "gamerTag": "Carol"}"""),
        ]);
        app.Seeds.SetSeed("TSM Bob", 2);
        var window = Open(app, PlayerDatabaseWindow.PlayersTabIndex);
        var tab = window.PlayersTab;

        Assert.Equal(["Alice", "Carol", "TSM Bob"], tab.Rows.Select(r => r.Tag));
        Assert.Equal("3 players", tab.CountText);
        var bob = tab.Rows.Single(r => r.Tag == "TSM Bob");
        Assert.Equal("BR / SP", bob.Country);
        Assert.Equal("bob, bobtv", bob.Socials);
        Assert.NotNull(bob.Icon);

        // Loading a player in the form
        await tab.Select("TSM Bob");
        Assert.Equal("TSM Bob", tab.EditingTag);
        Assert.Equal("TSM Bob", tab.Title);
        Assert.Equal(1, tab.MainCount);
        Assert.Equal("+1", tab.SocialsEditor.Text);
        Assert.Equal("SP", (string?)tab.GetFormData()["state_code"]);
        Screenshot(window, "player-database");

        // Renamed: what the form doesn't show is kept, and so are the other game's mains and the seed set by hand
        tab.Type("prefix", "G2");
        tab.Type("name", "Bobby");
        tab.AddMain("Peach");
        Assert.True(tab.Dirty);
        Assert.Equal("TSM Bob *", tab.Title);
        tab.Save();
        Assert.Equal("G2 Bob", tab.EditingTag);
        Assert.False(app.Players.HasPlayer("TSM Bob"));
        var saved = app.Players.GetPlayer("G2 Bob")!;
        Assert.Equal("Bobby", (string?)saved["name"]);
        Assert.Equal(4, (int?)saved["seed"]);
        Assert.Equal("""{"ssbu":[["Mario",1,""],["Peach",0,""]],"other":[["Link",0,""]]}""", saved["mains"]!.ToJsonString());
        Assert.Equal("""{"twitter":"bob","twitch":"bobtv"}""", saved["socials"]!.ToJsonString());
        Assert.Equal(2, app.Seeds.GetOverride("G2 Bob"));
        Assert.Null(app.Seeds.GetOverride("TSM Bob"));
        Assert.Contains(app.Players.ReadDB().Keys, t => t == "G2 Bob");

        // Another player's tag is refused
        tab.Type("prefix", "");
        tab.Type("gamerTag", "Alice");
        tab.Save();
        Assert.Equal("There is already a player called Alice.", tab.Error);
        tab.Revert();
        Assert.Equal("G2 Bob", tab.Title);

        // A new one needs a tag
        await tab.NewPlayer();
        Assert.Null(tab.EditingTag);
        Assert.Equal("New player", tab.Title);
        tab.Save();
        Assert.Equal("The player needs a tag.", tab.Error);
        tab.Type("gamerTag", " Eve ");
        tab.Type("pronoun", "they/them");
        tab.SetCountry("US", "CA");
        tab.Save();
        Assert.Equal("Eve", tab.EditingTag);
        Assert.Equal("US", (string?)app.Players.GetPlayer("Eve")!["country_code"]);
        Assert.Equal("CA", (string?)app.Players.GetPlayer("Eve")!["state_code"]);
        Assert.Contains("they/them", app.Pronouns.List);

        // Unsaved changes are asked about before another player is loaded
        tab.Type("name", "Evelyn");
        Ask.Answer = (_, _) => "No";
        await tab.Select("Alice");
        Assert.Equal("Eve", tab.EditingTag);
        Assert.Equal(["Eve"], tab.SelectedTags());
        Ask.Answer = (_, _) => "Yes";
        await tab.Select("Alice");
        Assert.Equal("Alice", tab.EditingTag);

        // Searching, and deleting from the list
        tab.FindControl<TextBox>("Search")!.Text = "aro";
        Assert.Equal(["Carol"], tab.Rows.Select(r => r.Tag));
        Assert.Equal("1 of 4 players", tab.CountText);
        tab.FindControl<TextBox>("Search")!.Text = "";
        await tab.Select("Alice", "Carol");
        await tab.DeleteSelected();
        Settle();
        Assert.Equal(["Eve", "G2 Bob"], tab.Rows.Select(r => r.Tag));
        Assert.Null(tab.EditingTag);
        Close(window);
    }

    [AvaloniaFact]
    public async Task ImportsAndExportsJson()
    {
        using var root = new TestRoot();
        var app = root.Services();
        app.Players.AddPlayers([P("""{"prefix": "", "gamerTag": "Alice", "twitter": "alice"}"""), P("""{"prefix": "TSM", "gamerTag": "Bob"}""")]);
        string? told = null;
        var window = Open(app, 0, (_, text) => { told = text; return "OK"; });
        var tab = window.PlayersTab;

        var path = Path.Combine(root.Path, "user_data", "local_players_export.json");
        await tab.ExportJson(path);
        Assert.Equal(["Alice", "Bob"], JsonNode.Parse(File.ReadAllText(path))!.AsArray().Select(p => (string?)p!["gamerTag"]).Order());

        app.Players.DeletePlayers(["Alice", "TSM Bob"]);
        Settle();
        Assert.Empty(tab.Rows);
        await tab.ImportJson(path);
        Settle();
        Assert.Equal("Imported 2 players.", told);
        Assert.Equal(["Alice", "TSM Bob"], tab.Rows.Select(r => r.Tag));
        Assert.Equal("alice", (string?)app.Players.GetPlayer("Alice")!["twitter"]);
        Close(window);
    }

    // =====================================================
    // SEEDS
    // =====================================================
    [AvaloniaFact]
    public async Task EditsSeedsAndTheScoreboardFollows()
    {
        using var root = new TestRoot();
        var app = root.Services();
        app.Players.AddPlayers([P("""{"prefix": "", "gamerTag": "Alice", "seed": 7}"""), P("""{"prefix": "", "gamerTag": "Bob", "seed": 3}"""),
            P("""{"prefix": "", "gamerTag": "Carol"}""")]);
        var (board, boardWindow) = Board(app);
        var card = board.Team1[0];
        card.SetData(P("""{"gamerTag": "Alice", "seed": 7}"""));
        Assert.Equal(7, (int?)app.State.Get("score.1.team.1.player.1.seed"));

        var window = Open(app, PlayerDatabaseWindow.SeedsTabIndex);
        Assert.Equal(PlayerDatabaseWindow.SeedsTabIndex, window.SelectedTab);
        var tab = window.SeedsTab;
        Assert.Equal(["Bob", "Alice"], tab.Rows.Select(r => r.Tag));
        Assert.Equal("2 seeded players, 0 set by hand", tab.CountText);

        // A seed typed in the list, and a player who isn't in the database
        tab.SeedEdited("Alice", 1);
        tab.SetAdd("Guest", 5);
        tab.Add();
        Settle();
        Assert.Equal(1, app.Seeds.GetOverride("Alice"));
        Assert.Equal(5, app.Seeds.GetOverride("Guest"));
        Assert.Equal(["Alice", "Bob", "Guest"], tab.Rows.Select(r => r.Tag));
        Assert.True(tab.Rows[0].SetByHand);
        Assert.False(tab.Rows[2].InDb);
        Assert.Equal("3 seeded players, 2 set by hand", tab.CountText);
        Screenshot(window, "player-database-seeds");
        Assert.True(File.Exists(Path.Combine(root.Path, "user_data", "seeds.json")));

        // The scoreboard shows it, and keeps it when the player is loaded again
        Assert.Equal(1, (int?)app.State.Get("score.1.team.1.player.1.seed"));
        card.SetData(P("""{"gamerTag": "Alice", "seed": 7}"""));
        Assert.Equal(1, (int?)app.State.Get("score.1.team.1.player.1.seed"));

        // Every unseeded player
        tab.FindControl<CheckBox>("OnlySeeded")!.IsChecked = false;
        Assert.Equal(["Alice", "Bob", "Guest", "Carol"], tab.Rows.Select(r => r.Tag));

        // Back to the imported seed
        tab.Select("Alice");
        tab.ResetSelected();
        Settle();
        Assert.Null(app.Seeds.GetOverride("Alice"));
        Assert.Equal(7, (int?)app.State.Get("score.1.team.1.player.1.seed"));

        // Clearing them all doesn't wipe the seeds that came with the set
        card.SetData(P("""{"gamerTag": "Nobody"}"""));
        card.SetSeed(9);
        await tab.ClearAll();
        Settle();
        Assert.Empty(app.Seeds.Overrides);
        Assert.Equal(9, (int?)app.State.Get("score.1.team.1.player.1.seed"));
        Close(window);
        boardWindow.Close();
    }

    // =====================================================
    // PLAYER MEDIA
    // =====================================================
    [AvaloniaFact]
    public async Task EditsAPlayersMedia()
    {
        using var root = new TestRoot();
        var app = root.Services();
        app.Players.AddPlayers([P("""{"prefix": "HD", "gamerTag": "Azure"}""")]);
        app.Media.SaveImageAsPng(Image(root, "hd.png", "#3366ff"), MediaHelper.SponsorLogoPath("HD"));
        // Someone with only an avatar is listed too
        app.Media.SaveImageAsPng(Image(root, "k.png", "#22aa55"), MediaHelper.AvatarPath("", "Kestrel"));
        var (board, boardWindow) = Board(app);
        board.Team1[0].SetData(P("""{"prefix": "HD", "gamerTag": "Azure"}"""));

        // From the player card's Media... button
        board.Team1[0].OpenMedia();
        var window = AppWindows.ShowPlayerDatabase(app, null);
        Ask.Answer = (_, _) => "Yes";
        Settle();
        Assert.Equal(PlayerDatabaseWindow.MediaTabIndex, window.SelectedTab);
        var editor = window.MediaTab.Editor;
        Assert.Equal(("HD", "Azure"), editor.Person());
        Assert.Equal(["HD Azure", "Kestrel"], window.MediaTab.Shown.Select(p => p.ToString()));

        // The avatar, saved as the tag alone, converted to PNG
        await editor.SetAvatar(Image(root, "photo.jpg", "#ff8800"));
        var avatar = MediaHelper.AvatarPath("", "Azure");
        Assert.True(File.Exists(app.Media.Full(avatar)));
        Assert.Equal(SKEncodedImageFormat.Png, SKCodec.Create(app.Media.Full(avatar))!.EncodedFormat);
        app.Export.Refresh(force: true);
        Assert.Equal(avatar, (string?)app.State.Get("score.1.team.1.player.1.avatar"));

        // Custom data: a text file, saved; invalid JSON isn't
        Ask.TextAnswer = (_, _) => "bio";
        await editor.NewTextFile();
        Assert.Equal("./user_data/custom_player_export/Azure/bio.txt", editor.EditingFile);
        editor.EditedText = "From Brazil";
        Assert.True(editor.Dirty);
        Assert.Equal("Not saved", editor.Status);
        Assert.True(editor.SaveText());
        Assert.Equal("From Brazil", File.ReadAllText(app.Media.Full("./user_data/custom_player_export/Azure/bio.txt")));
        Assert.Equal("Saved", editor.Status);

        await editor.AddFiles([Image(root, "logo.png", "#aa00aa"), Path.Combine(root.Path, "user_data", "settings.json")]);
        Assert.Equal(["bio.txt", "logo.png", "settings.json"], editor.Files.Select(f => f.Name));
        await editor.SelectFile("settings.json");
        editor.EditedText = "{oops";
        Assert.False(editor.SaveText());
        Assert.StartsWith("Not valid JSON", editor.Status);
        // Leaving it asks: discarded
        Ask.Answer = (_, _) => "Discard";
        await editor.SelectFile("bio.txt");
        Assert.Equal("From Brazil", editor.EditedText);
        Ask.Answer = (_, _) => "Yes";
        Screenshot(window, "player-database-media");

        Ask.TextAnswer = (_, _) => "about";
        await editor.RenameFile();
        Assert.Equal(["about.txt", "logo.png", "settings.json"], editor.Files.Select(f => f.Name));
        await editor.DeleteFile();
        Assert.Equal(["logo.png", "settings.json"], editor.Files.Select(f => f.Name));

        await editor.RemoveAvatar();
        Assert.False(File.Exists(app.Media.Full(avatar)));
        Close(window);
        boardWindow.Close();
    }

    [AvaloniaFact]
    public async Task EditsSponsorAndTeamLogos()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var window = Open(app, PlayerDatabaseWindow.SponsorLogosTabIndex);
        var logos = window.SponsorLogos;
        Assert.Equal("0 logos", logos.CountText);

        // Named as typed in HyperDrive, saved as Python names them
        Ask.TextAnswer = (_, name) => name == "gg" ? "gg" : "hd";
        await logos.AddImages([Image(root, "gg.jpg", "#00aa00"), Image(root, "hd.png", "#3366ff")]);
        Assert.Equal(["GG", "HD"], logos.Logos.Select(l => l.Name));
        Assert.Equal(["GG", "HD"], logos.Selected.Order());
        Assert.True(File.Exists(app.Media.Full("./user_data/sponsor_logo/HD.png")));
        Assert.Equal("2 logos", logos.CountText);
        Screenshot(window, "player-database-sponsor-logos");

        logos.Select("GG");
        Ask.TextAnswer = (_, _) => "VIT";
        await logos.Rename();
        Assert.Equal(["HD", "VIT"], logos.Logos.Select(l => l.Name));
        logos.Select("HD", "VIT");
        await logos.Delete();
        Assert.Empty(logos.Logos);

        // Team logos are named in lower case
        window.Open(PlayerDatabaseWindow.TeamLogosTabIndex);
        Settle();
        Ask.TextAnswer = (_, _) => "Team Azure";
        await window.TeamLogos.AddImages([Image(root, "t.png", "#123456")]);
        Assert.True(File.Exists(app.Media.Full("./user_data/team_logo/team azure.png")));
        Close(window);
    }

    // =====================================================
    // SOCIALS
    // =====================================================
    [AvaloniaFact]
    public void EditsSocialsOnTheCards()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var (board, boardWindow) = Board(app);
        var card = board.Team1[0];
        var button = card.SocialsEditor;
        card.Type("twitter", "beast");
        Assert.Equal("+", button.Text);

        button.MergeOthers(P("""{"twitter": "ignored", "twitch": "beasttv"}"""));
        button.MergeOthers(P("""{"youtube": "yt"}"""));
        Assert.Equal("""{"twitter":"beast","twitch":"beasttv","youtube":"yt"}""", button.Socials().ToJsonString());
        Assert.Equal("+2", button.Text);
        Assert.Equal("""{"twitter":"beast","twitch":"beasttv","youtube":"yt"}""", app.State.Get("score.1.team.1.player.1.socials")!.ToJsonString());

        // What the dialog gives back: Twitter goes to its field
        button.ApplyEdit(P("""{"twitter": "beast2", "kick": "bk"}"""));
        Assert.Equal("""{"twitter":"beast2","kick":"bk"}""", app.State.Get("score.1.team.1.player.1.socials")!.ToJsonString());
        Assert.Equal("beast2", (string?)app.State.Get("score.1.team.1.player.1.twitter"));
        Assert.Equal("+1", button.Text);

        // Loaded and saved with the player
        card.SetData(P("""{"gamerTag": "Beast", "socials": {"twitch": "beasttv"}}"""));
        Assert.Equal("""{"twitch":"beasttv"}""", button.Others.ToJsonString());
        card.Type("name", "Beast");
        card.SavePlayerToDb();
        Assert.Equal("""{"twitch":"beasttv"}""", app.Players.GetPlayer("Beast")!["socials"]!.ToJsonString());
        button.Clear();
        Assert.Equal("{}", app.State.Get("score.1.team.1.player.1.socials")!.ToJsonString());
        Screenshot(boardWindow, "player-card-socials");
        boardWindow.Close();

        // The commentators' cards too
        var commentator = app.Commentary.All[0];
        var commentatorCard = new CommentatorCard(app, app.Commentary, commentator);
        var window = new Window { Width = 520, Height = 700, Content = commentatorCard };
        window.Show();
        Settle();
        commentatorCard.SocialsEditor.ApplyEdit(P("""{"twitter": "azure", "bluesky": "azure.bsky.social"}"""));
        Assert.Equal("azure", commentator.Twitter);
        Assert.Equal("""{"twitter":"azure","bluesky":"azure.bsky.social"}""", app.State.Get("commentary.1.socials")!.ToJsonString());
        commentator.SetOtherSocials(P("""{"twitch": "a"}"""));
        Settle();
        Assert.Equal("+1", commentatorCard.SocialsEditor.Text);
        Screenshot(window, "commentator-card-socials");
        window.Close();
    }

    [AvaloniaFact]
    public void TheSocialsDialogHasEveryPlatform()
    {
        using var root = new TestRoot();
        root.Services();
        var dialog = new SocialsDialog(P("""{"twitter": "beast", "twitch": "beasttv", "myspace": "tom"}"""));
        dialog.Show();
        // The known platforms, then the player's others
        Assert.Equal(["twitter", "bluesky", "twitch", "youtube", "instagram", "tiktok", "kick", "discord", "xbox", "steam", "myspace"], dialog.Edits.Keys);
        Assert.Equal("social_twitch", dialog.Edits["twitch"].Name);
        Assert.True(PlatformIcon.Has("twitch"));
        Assert.False(PlatformIcon.Has("myspace"));
        dialog.Edits["twitch"].Text = " ";
        dialog.Edits["youtube"].Text = " yt ";
        Assert.Equal("""{"twitter":"beast","youtube":"yt","myspace":"tom"}""", dialog.Socials().ToJsonString());
        Screenshot(dialog, "socials-dialog");
        dialog.Close();
    }

    [AvaloniaFact]
    public void SortsByColumn()
    {
        using var root = new TestRoot();
        var app = root.Services();
        app.Players.AddPlayers([P("""{"prefix": "", "gamerTag": "Alice", "name": "Zed"}"""), P("""{"prefix": "", "gamerTag": "Bob", "name": "Amy"}"""),
            P("""{"prefix": "", "gamerTag": "Carol", "name": "Amy"}""")]);
        var window = Open(app, 0);
        var tab = window.PlayersTab;
        Settle();
        Assert.Equal(["Alice", "Bob", "Carol"], tab.Rows.Select(r => r.Tag));
        tab.SortBy(1);
        // The same real name stays in tag order
        Assert.Equal(["Bob", "Carol", "Alice"], tab.Rows.Select(r => r.Tag));
        tab.SortBy(1);
        Assert.Equal(["Alice", "Bob", "Carol"], tab.Rows.Select(r => r.Tag));
        tab.SortBy(0);
        Assert.Equal(["Alice", "Bob", "Carol"], tab.Rows.Select(r => r.Tag));
        tab.SortBy(0);
        Assert.Equal(["Carol", "Bob", "Alice"], tab.Rows.Select(r => r.Tag));
        Close(window);
    }
}
