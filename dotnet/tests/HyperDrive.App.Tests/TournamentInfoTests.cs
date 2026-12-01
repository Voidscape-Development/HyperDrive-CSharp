using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperDrive.App.Panels;
using HyperDrive.App.Views;
using HyperDrive.Core.Tournament;
using HyperDrive.Server;
using SkiaSharp;

namespace HyperDrive.App.Tests;

/// <summary>The Tournament Info tab (test_tournament_info.py's UI parts): the header, the "Edited"
/// badges and revert buttons, the side column, the banner, the narrow layout, and the dashboard's
/// actions. Its values are TournamentInfo's, tested in HyperDrive.Tests.</summary>
public class TournamentInfoTests
{
    static long Local(int year, int month, int day) => new DateTimeOffset(new DateTime(year, month, day, 12, 0, 0, DateTimeKind.Local)).ToUnixTimeSeconds();

    static string Png(string path, SKColor color, int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var file = File.Create(path);
        bitmap.Encode(file, SKEncodedImageFormat.Png, 100);
        return path;
    }

    /// <summary>The program folder, with a layout folder of its own: the logo is saved there.</summary>
    static TestRoot Root()
    {
        var root = new TestRoot();
        var layout = Path.Combine(root.Path, "layout");
        Directory.Delete(layout);
        Directory.CreateDirectory(layout);
        return root;
    }

    static void Settle(Func<bool>? until = null)
    {
        for (var i = 0; i < 100 && !(until?.Invoke() ?? i > 2); i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (until is not null) Thread.Sleep(20);
        }
    }

    [AvaloniaFact]
    public void Tab()
    {
        using var root = Root();
        var app = root.Services();
        var window = new MainWindow(app) { Width = 1280, Height = 980 };
        window.Show();
        var view = TeamBattleTests.ShowPanel<TournamentInfoView>(window, "tournament_info");
        var info = TournamentInfoPanel.For(app);
        T Find<T>(string name) where T : Control => view.FindControl<T>(name)!;
        string? Info(string key) => app.State.Get($"tournamentInfo.{key}") is { } v ? Core.Json.PyText(v) : null;
        FieldBlock Block(string keys) => view.GetVisualDescendants().OfType<FieldBlock>().Single(b => b.Keys == keys);
        string Summary(string key) => Find<Grid>("Summary").Children.OfType<TextBlock>().SkipWhile(t => t.Text != key).Skip(1).First().Text!;

        // Before any tournament: nothing to load from
        Assert.False(Find<Button>("btLoadInfoFromTournament").IsEnabled);
        Assert.Equal("No tournament loaded", Find<TextBlock>("HeaderTitle").Text);
        // The fields are named after their key
        foreach (var key in TournamentInfo.TextFields.Concat(TournamentInfo.DateFields).Concat(TournamentInfo.NumberFields.Keys).Append("locationType").Append("tagline"))
            Assert.NotNull(view.FindControl<Control>(key));

        // The tagline is the user's own: typed, sent, and kept in the settings
        var tagline = Find<TextBox>("tagline");
        tagline.Text = "Top 8 · Sunday 6 PM";
        tagline.Focus();
        Find<TextBox>("eventName").Focus();
        Assert.Equal("Top 8 · Sunday 6 PM", Info("tagline"));
        Assert.Equal("Top 8 · Sunday 6 PM", (string?)app.Settings.Get(TournamentInfo.TaglineSetting));

        // A tournament to load from
        app.Tournament.Provider = app.Tournament.CreateProvider("https://www.start.gg/tournament/hd-invitational-42/event/ultimate-singles");
        Assert.NotNull(app.Tournament.Provider);
        view.Refresh();
        Assert.True(Find<Button>("btLoadInfoFromTournament").IsEnabled);
        Assert.Equal("Load from start.gg", Find<TextBlock>("LoadText").Text);
        Assert.Equal("Not loaded from the tournament", Find<TextBlock>("HeaderTitle").Text);

        var banner = new Uri(Png(Path.Combine(root.Path, "banner.png"), new SKColor(0x39, 0x49, 0xab), 1200, 340)).AbsoluteUri;
        long start = Local(2026, 10, 24), end = Local(2026, 10, 25);
        info.Load(JsonNode.Parse($$"""
            {"tournamentName": "HyperDrive Invitational #42", "eventName": "Ultimate Singles", "numEntrants": 128,
             "address": "1 Example Street, Springfield", "city": "Springfield", "state": "IL", "cityState": "Springfield, IL",
             "locationType": "offline", "numAttendees": 300, "timezone": "America/Chicago", "hashtag": "HDI42",
             "discord": "https://discord.gg/example", "shortLink": "start.gg/hdi42", "startAt": {{start}}, "endAt": {{end}},
             "eventStartAt": {{start}}, "eventEndAt": "", "banner": "{{banner}}", "initial_load": false}
            """)!.AsObject());
        Settle();
        Assert.Equal("HyperDrive Invitational #42", Find<TextBox>("tournamentName").Text);
        Assert.Equal("In person", Find<ComboBox>("locationType").SelectedItem);
        Assert.Equal(new DateTime(2026, 10, 24), Find<CalendarDatePicker>("startAt").SelectedDate);
        Assert.Equal(128, Find<NumericUpDown>("numEntrants").Value);
        Assert.Equal("Top 8 · Sunday 6 PM", Find<TextBlock>("PreviewTagline").Text);
        Assert.Equal("Ultimate Singles · 128 entrants", Find<TextBlock>("PreviewDetail").Text);
        Assert.Equal("Loaded from start.gg", Find<TextBlock>("HeaderTitle").Text);
        Assert.Equal(0, info.EditedCount);
        Assert.False(Find<Button>("btRestoreBanner").IsVisible);
        // The banner preview loads
        Settle(() => view.BannerBitmap is not null);
        Assert.NotNull(view.BannerBitmap);

        // Changing a field marks it
        var eventName = Find<TextBox>("eventName");
        eventName.Text = "Ultimate Singles — Top 8";
        eventName.Focus();
        tagline.Focus();
        Assert.Equal("Ultimate Singles — Top 8", Info("eventName"));
        var block = Block("eventName");
        Assert.True(block.Badge.IsVisible && block.Revert.IsVisible);
        Assert.Contains("1 field changed by you", Find<TextBlock>("HeaderDetail").Inlines!.Text);
        Assert.StartsWith("●", Summary("eventName"));
        Assert.Contains("edited", eventName.Classes);
        Assert.True(File.Exists(ShellTests.Screenshot(window, "tournament-info")));

        // The location type can be changed and reverted
        Find<ComboBox>("locationType").SelectedIndex = 3;
        Assert.Equal("hybrid", Info("locationType"));
        Assert.True(Block("locationType").Badge.IsVisible);
        info.Revert(["locationType"]);
        Assert.Equal("offline", Info("locationType"));

        // A typed hashtag loses its "#"
        var hashtag = Find<TextBox>("hashtag");
        hashtag.Text = "#HDI42";
        hashtag.Focus();
        tagline.Focus();
        Assert.Equal("HDI42", Info("hashtag"));
        Assert.Equal("HDI42", hashtag.Text);

        // Going back to the tournament's value
        info.Revert(block.KeyList);
        Assert.Equal("Ultimate Singles", eventName.Text);
        Assert.False(block.Badge.IsVisible);

        // A changed date marks the dates
        Find<CalendarDatePicker>("endAt").SelectedDate = new DateTime(2026, 10, 26);
        Assert.True(Block("startAt,endAt").Badge.IsVisible);
        info.Revert(Block("startAt,endAt").KeyList);
        Assert.Equal(new DateTime(2026, 10, 25), Find<CalendarDatePicker>("endAt").SelectedDate);

        // Removing and restoring the banner
        info.SetBanner("");
        Assert.True(Find<Button>("btRestoreBanner").IsVisible);
        Assert.Equal(1, info.EditedCount);
        Assert.StartsWith("●", Summary("banner"));
        info.RestoreBanner();
        Assert.Equal(banner, Info("banner"));

        // Narrow: the side column goes under the form
        window.Width = 700;
        Settle();
        Assert.True(view.IsNarrow);
        Assert.True(File.Exists(ShellTests.Screenshot(window, "tournament-info-narrow")));
        window.Width = 1280;
        Settle();
        Assert.False(view.IsNarrow);

        // Clearing it all
        info.ClearAll();
        Settle();
        Assert.Equal("", Find<TextBox>("tournamentName").Text);
        Assert.Equal("", tagline.Text);
        Assert.Equal("Not loaded from the tournament", Find<TextBlock>("HeaderTitle").Text);
        Assert.Equal("No banner", Find<TextBlock>("BannerText").Text);

        // A logo saved as the layouts' logo is shown
        Assert.True(info.SetLogoFile(Png(Path.Combine(root.Path, "mylogo.png"), new SKColor(0xe5, 0x39, 0x35), 64, 64)));
        Settle();
        Assert.NotNull(Find<Image>("Logo").Source);
        Assert.True(File.Exists(ShellTests.Screenshot(window, "tournament-info-cleared")));
        window.Close();
    }

    [AvaloniaFact]
    public void DashboardActions()
    {
        using var root = Root();
        var app = root.Services();
        var d = app.DashboardActions;
        Assert.Equal("OK", d.TournamentInfoSet(JsonNode.Parse("""
            {"tournamentName": "Weekly #12", "numEntrants": "42", "startAt": "2026-03-01", "endAt": "not a date",
             "locationType": "online", "hashtag": "#weekly"}
            """)!.AsObject()));
        var info = TournamentInfoPanel.For(app);
        Assert.Equal("Weekly #12", (string?)app.State.Get("tournamentInfo.tournamentName"));
        Assert.Equal(42, (int)app.State.Get("tournamentInfo.numEntrants")!);
        Assert.Equal(new DateOnly(2026, 3, 1), info.FieldValue("startAt"));
        Assert.Equal(TournamentInfo.MinDate, info.FieldValue("endAt"));
        Assert.Equal("online", (string?)app.State.Get("tournamentInfo.locationType"));
        Assert.Equal("weekly", (string?)app.State.Get("tournamentInfo.hashtag"));

        Assert.Equal(409, ((Reply)d.TournamentInfoAction("load")!).Status);
        Assert.Equal(409, ((Reply)d.TournamentInfoAction("download_icon")!).Status);
        Assert.Equal(400, ((Reply)d.TournamentInfoAction("explode")!).Status);
        Assert.Equal("OK", d.TournamentInfoAction("default_icon"));
        Assert.True(File.Exists(Path.Combine(root.Path, TournamentInfo.LogoPath)));
        Assert.Equal("OK", d.TournamentInfoAction("clear"));
        Assert.Equal("", (string?)app.State.Get("tournamentInfo.tournamentName"));
    }
}
