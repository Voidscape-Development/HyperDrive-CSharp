using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using HyperDrive.App.Views;
using HyperDrive.App.Windows;
using HyperDrive.Core.Assets;
using HyperDrive.Core.Help;

namespace HyperDrive.App.Tests;

/// <summary>Answers the program's web requests: the asset catalog, pack files (held until the gate
/// opens), the latest release and the alerts. Logos aren't found.</summary>
sealed class FakeWeb : HttpMessageHandler
{
    public readonly List<string> Requests = [];
    public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public JsonObject Catalog = [];
    public string Release = """{"tag_name": "v9.1.0", "body": "## What's new\n\n- **Faster** downloads\n- A `guide`"}""";
    public string Alerts = "{}";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        var url = request.RequestUri!.ToString();
        lock (Requests) Requests.Add(url);
        if (url == AssetCatalog.CatalogUrl) return Ok(Catalog.ToJsonString());
        if (url.StartsWith(AssetCatalog.ReleaseUrl))
        {
            await Gate.Task.WaitAsync(cancel);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1000]) };
        }
        if (url.EndsWith("/releases/latest")) return Ok(Release);
        if (url.EndsWith("alerts.json")) return Ok(Alerts);
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
}

/// <summary>The asset downloader, the guide, the about window and the update check
/// (test_asset_downloader.py's window, WikiWindow.py, AboutWidget.py, HyperDrive.py's CheckForUpdates).
/// Nothing goes on the network.</summary>
public class WindowsTests
{
    static WindowsTests() => Theming.Icon.Folder = System.IO.Path.Combine(TestRoot.Repo, "assets", "icons");

    public static string Screenshot(TopLevel window, string name)
    {
        var dir = System.IO.Path.Combine(AppContext.BaseDirectory, "screenshots");
        Directory.CreateDirectory(dir);
        var path = System.IO.Path.Combine(dir, name + ".png");
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
#pragma warning disable CS0618 // The default PNG encoding is what's wanted
        window.CaptureRenderedFrame()?.Save(path);
#pragma warning restore CS0618
        return path;
    }

    static void WaitFor(Func<bool> condition, int seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    static JsonObject Pack(string name, string version = "26.10.02.1", JsonObject? extra = null)
    {
        var file = name.Replace(' ', '_') + ".bin";
        var pack = new JsonObject
        {
            ["name"] = name, ["version"] = version, ["description"] = $"{name} for the layouts",
            ["files"] = new JsonObject { [file] = new JsonObject { ["name"] = file, ["size"] = 23_000_000 } },
        };
        foreach (var (key, value) in extra ?? []) pack[key] = value?.DeepClone();
        return pack;
    }

    static JsonObject Catalog() => new()
    {
        ["ssbu"] = new JsonObject
        {
            ["name"] = "Super Smash Bros. Ultimate",
            ["assets"] = new JsonObject
            {
                ["base_files"] = Pack("Ultimate"),
                ["portrait"] = Pack("Portraits", extra: new JsonObject { ["credits"] = "The community", ["has_stage_data"] = true }),
                ["webm"] = Pack("Webms"),
            },
        },
        ["ggst"] = new JsonObject
        {
            ["name"] = "Guilty Gear -STRIVE-",
            ["assets"] = new JsonObject { ["base_files"] = Pack("Guilty Gear"), ["chibi"] = Pack("Chibi characters", extra: new JsonObject { ["has_eyesight_data"] = true }) },
        },
    };

    /// <summary>The program, with ssbu's base files and an old portrait pack installed, and its
    /// windows' web requests answered by web.</summary>
    static AppServices Program(TestRoot root, FakeWeb web, string? repository = "voidscape/hyperdrive")
    {
        void Write(string path, string text)
        {
            var full = System.IO.Path.Combine(root.Path, path);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        Write("user_data/games/ssbu/base_files/config.json", """{"version": "26.10.02.1", "name": "Super Smash Bros. Ultimate", "character_to_codename": {}}""");
        Write("user_data/games/ssbu/portrait/config.json", """{"version": "25.01.20.1", "name": "Portraits"}""");
        web.Catalog = Catalog();
        var app = root.Services();
        app.Games.LoadGames();
        AppWindows.State(app, new HttpClient(web), repository);
        return app;
    }

    [AvaloniaFact]
    public void AssetDownloader()
    {
        using var root = new TestRoot();
        var web = new FakeWeb();
        var app = Program(root, web);
        var downloader = AppWindows.State(app).Assets;
        try
        {
            var window = AppWindows.OpenAssetDownloader(app, new Window());
            window.Width = 1240;
            window.Height = 780;
            WaitFor(() => !window.Offline);
            Assert.Same(window, AppWindows.OpenAssetDownloader(app, new Window()));
            Assert.Equal(["ggst", "ssbu"], window.GameItems.Keys.Order());
            Assert.Equal([("ssbu", "portrait")], window.Updates);
            Assert.True(window.ReviewButton.IsVisible);

            // A pack of a game without base files brings them along
            window.SelectGame("ggst");
            Assert.Equal(["base_files", "chibi"], window.PackRows.Keys.Order());
            window.PackRows["chibi"].Check.IsChecked = true;
            Assert.True(window.IsAutoBase("ggst", "base_files"));
            Assert.True(window.PackRows["base_files"].Check.IsChecked);
            Assert.False(window.PackRows["base_files"].Check.IsEnabled);
            Assert.Equal([("ggst", "base_files"), ("ggst", "chibi")], window.SelectedPacks());
            Assert.True(window.DownloadButton.IsEnabled);
            Assert.Contains("+ base files", window.SelectionLabel.Text);
            Screenshot(window, "asset-downloader-selection");
            window.PackRows["chibi"].Check.IsChecked = false;
            Assert.Empty(window.SelectedPacks());
            Assert.False(window.DownloadButton.IsEnabled);

            // Installed packs can't be picked; one with an update can
            window.SelectGame("ssbu");
            Assert.False(window.PackRows["base_files"].Check.IsVisible);
            Assert.True(window.PackRows["portrait"].UpdateButton.IsVisible);
            Assert.Equal("Update available", window.PackRows["portrait"].StatusLabel.Text);
            Assert.True(window.PackRows["webm"].Check.IsEnabled);
            Screenshot(window, "asset-downloader-installed");

            // Filters and search
            window.SetFilter(AssetDownloaderWindow.FilterInstalled);
            Assert.False(window.GameItems["ggst"].IsVisible);
            Assert.True(window.GameItems["ssbu"].IsVisible);
            window.SetFilter(AssetDownloaderWindow.FilterUpdates);
            Assert.False(window.GameItems["ggst"].IsVisible);
            window.SetFilter(AssetDownloaderWindow.FilterAll);
            void Search(string text)
            {
                window.Search.Text = text;
                Dispatcher.UIThread.RunJobs();
            }
            Search("chibi");
            Assert.False(window.GameItems["ssbu"].IsVisible);
            Assert.Equal("ggst", window.CurrentGame);
            Assert.Equal(["chibi"], window.PackRows.Keys);
            Search("smash ultimate");
            Assert.Equal("ssbu", window.CurrentGame);
            Assert.Equal(3, window.PackRows.Count);
            Search("nothing like this");
            Assert.Null(window.CurrentGame);
            Assert.True(window.EmptyLabel.IsVisible);
            Search("");

            // Review updates lists what "update all" would download
            var dialog = new UpdatesDialog(window, window.Updates);
            Assert.Equal([("ssbu", "portrait")], dialog.Selected());
            dialog.Show(window);
            Screenshot(dialog, "asset-downloader-review");
            dialog.Checks[0].Check.IsChecked = false;
            Assert.Empty(dialog.Selected());
            Assert.False(dialog.OkButton.IsEnabled);
            dialog.Close();

            // Downloading: the rows and the panel follow the queue
            window.SelectGame("ggst");
            window.PackRows["chibi"].Check.IsChecked = true;
            window.DownloadSelected();
            Assert.Empty(window.Selection);
            Assert.Equal(2, downloader.Jobs.Count);
            WaitFor(() => downloader.RunningJob is not null && window.Downloads.Rows.Count == 2);
            Assert.True(window.Downloads.IsVisible);
            Assert.False(window.PackRows["chibi"].Check.IsVisible);
            Assert.Equal("Waiting in queue", window.PackRows["chibi"].StatusLabel.Text);
            Screenshot(window, "asset-downloader-downloading");
            web.Gate.SetResult();
            WaitFor(() => downloader.Jobs.All(j => j.State == DownloadJobState.Done) && downloader.RunningJob is null);
            WaitFor(() => window.Downloads.Rows.Values.All(r => r.Detail == "Installed"));
            Assert.Equal(AssetCatalog.StateInstalled, window.PackState("ggst", "chibi"));
            Assert.True(window.Downloads.ClearButton.IsVisible);
            Screenshot(window, "asset-downloader-done");
            downloader.ClearFinished();
            WaitFor(() => !window.Downloads.IsVisible);

            // Offline: what's installed, nothing to download
            downloader.Catalog = null;
            downloader.CatalogError = "no connection";
            window.RefreshAll();
            Assert.True(window.Offline);
            Assert.True(window.Banner.IsVisible);
            Assert.Equal(["ssbu"], window.GameItems.Keys);
            Assert.False(window.PackRows["portrait"].Check.IsVisible);
            Assert.False(window.DownloadButton.IsEnabled);
            Assert.False(window.FilterButtons[AssetDownloaderWindow.FilterUpdates].IsVisible);
            Screenshot(window, "asset-downloader-offline");
            window.Close();
        }
        finally
        {
            web.Gate.TrySetResult();
            downloader.CancelAll();
        }
    }

    [AvaloniaFact]
    public void UpdatesAreShownOnceTheWindowIsUp()
    {
        using var root = new TestRoot();
        var web = new FakeWeb { Alerts = """{"new": {"alert": "Hello"}, "old": {"alert": "Gone", "dateEnd": 1}}""" };
        var app = Program(root, web);
        var main = new MainWindow(app) { Width = 1100, Height = 700 };
        main.Show();
        Assert.True(app.Settings.FirstLaunch);
        AppWindows.UiMounted(app, main);
        var state = AppWindows.State(app);

        // The first launch opens the guide on Getting Started
        Assert.Equal(Wiki.GettingStartedPage, state.Guide?.Page);
        state.Guide!.Close();

        // A newer release: the menu says so
        WaitFor(() => state.NewVersion is not null);
        Assert.Equal("v9.1.0", state.NewVersion);
        Assert.Contains("Update available!", AppWindows.UpdatesMenuText(app));
        Assert.True(main.FindControl<Ellipse>("MenuBadge")!.IsVisible);

        // Loading a game checks its assets for updates
        _ = app.Games.LoadGameAssetsAsync("ssbu");
        WaitFor(() => state.AssetUpdatesAvailable, 10);
        Assert.Contains("Update available!", AppWindows.AssetsMenuText(app));
        Screenshot(main, "main-update-badge");

        // The alerts not read yet, and in their dates
        WaitFor(() => main.OwnedWindows.Count > 0);
        var alert = main.OwnedWindows[0];
        Assert.Equal("Notifications (1/1)", alert.Title);
        Assert.Equal(["[]"], [File.ReadAllText(System.IO.Path.Combine(root.Path, "user_data", "alerts_read.json"))]);
        alert.Close();
        state.Updates.MarkRead("new");
        Assert.Empty(state.Updates.AlertsAsync().GetAwaiter().GetResult());
        main.Close();
    }

    [AvaloniaFact]
    public void CheckForUpdates()
    {
        using var root = new TestRoot();
        var web = new FakeWeb();
        var app = Program(root, web);
        var main = new MainWindow(app) { Width = 1100, Height = 700 };
        main.Show();
        _ = AppWindows.CheckForUpdates(app, main);
        WaitFor(() => main.OwnedWindows.Count > 0);
        var dialog = main.OwnedWindows[0];
        Assert.Equal("Updater", dialog.Title);
        Screenshot(dialog, "check-for-updates");
        dialog.Close();

        // Up to date
        web.Release = """{"tag_name": "1.0.0", "body": ""}""";
        _ = AppWindows.CheckForUpdates(app, main);
        WaitFor(() => main.OwnedWindows.Count > 0);
        Assert.Equal("Info", main.OwnedWindows[0].Title);
        main.OwnedWindows[0].Close();
        main.Close();

        // Until the project has a repository, there's nothing to check
        using var root2 = new TestRoot();
        var app2 = Program(root2, new FakeWeb(), repository: null);
        var main2 = new Window();
        main2.Show();
        _ = AppWindows.CheckForUpdates(app2, main2);
        WaitFor(() => main2.OwnedWindows.Count > 0);
        var message = main2.OwnedWindows[0];
        Assert.Contains(message.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "Updates aren't available for HyperDrive yet.");
        message.Close();
        main2.Close();
    }

    [Fact]
    public void ComparesVersions()
    {
        Assert.True(UpdateChecker.IsNewer("1.9.0", "1.10.0"));
        Assert.True(UpdateChecker.IsNewer("1.0.0", "v1.0.1"));
        Assert.True(UpdateChecker.IsNewer("1.0.0rc1", "1.0.0"));
        Assert.True(UpdateChecker.IsNewer("1.0", "1.0.1"));
        Assert.False(UpdateChecker.IsNewer("1.0.0", "1.0.0"));
        Assert.False(UpdateChecker.IsNewer("1.10.0", "1.9.0"));
        Assert.False(UpdateChecker.IsNewer("1.0.0", "1.0.0rc1"));
        Assert.False(UpdateChecker.IsNewer("1.0.0", "not a version"));
    }

    [AvaloniaFact]
    public void Guide()
    {
        using var root = new TestRoot();
        var app = Program(root, new FakeWeb());
        var main = new MainWindow(app) { Width = 1100, Height = 700 };
        main.Show();
        var guide = AppWindows.OpenGuide(app, main, Wiki.GettingStartedPage);
        guide.Width = 1000;
        guide.Height = 700;
        Assert.Same(guide, AppWindows.OpenGuide(app, main));
        Assert.Equal(Wiki.GettingStartedPage, guide.Page);
        Assert.StartsWith(app.Wiki.Get(Wiki.GettingStartedPage)!.Title + " - ", guide.Title);
        Assert.Equal(Wiki.GettingStartedPage, (guide.Contents.SelectedItem as ListBoxItem)?.Tag);
        Screenshot(guide, "guide-getting-started");

        // Every link of every page goes somewhere: a page and its heading, or a part of the app
        foreach (var page in app.Wiki.Pages.Keys)
        {
            guide.ShowPage(page);
            foreach (var href in guide.View.Links.ToList())
                if (Wiki.AppLinkTarget(href) is { } target)
                    Assert.True(guide.AppLinks.ContainsKey(target.Split('/')[0]), $"{page} links to {href}");
                else if (Wiki.PageLink(href) is var (linked, anchor))
                {
                    Assert.NotNull(app.Wiki.Get(linked));
                    if (anchor == "") continue;
                    guide.ShowPage(linked, anchor, addToHistory: false);
                    Assert.True(guide.View.Anchors.ContainsKey(anchor), $"{page} links to {href}");
                    guide.ShowPage(page, addToHistory: false);
                }
        }

        // Page links, back and forward
        guide.ShowPage(Wiki.HomePage);
        guide.LinkClicked("scoreboard.md");
        Assert.Equal("scoreboard", guide.Page);
        Assert.True(guide.BackButton.IsEnabled);
        guide.Navigate(-1);
        Assert.Equal(Wiki.HomePage, guide.Page);
        Assert.True(guide.ForwardButton.IsEnabled);
        guide.Navigate(1);
        Assert.Equal("scoreboard", guide.Page);
        guide.LinkClicked("missing.md");
        Assert.Equal("The page missing doesn't exist.", guide.Status.Text);

        // Links into the app
        var factory = (DockFactory)main.Layout.Factory!;
        factory.CloseDockable(factory.Panels.Single(p => p.Id == "stream_queue"));
        Assert.DoesNotContain("stream_queue", DockFactory.ShownPanels(main.Layout));
        guide.LinkClicked("hyperdrive://open/stream-queue");
        Assert.Contains("stream_queue", DockFactory.ShownPanels(main.Layout));
        guide.LinkClicked("hyperdrive://open/nothing-here");
        Assert.Equal("This version of HyperDrive can't open nothing-here.", guide.Status.Text);
        guide.LinkClicked("hyperdrive://open/about");
        Assert.NotNull(AppWindows.State(app).About);
        AppWindows.State(app).About!.Close();

        // Search
        guide.Search.Text = "obs browser source";
        Dispatcher.UIThread.RunJobs();
        Assert.True(guide.Results.IsVisible);
        Assert.False(guide.Contents.IsVisible);
        Assert.NotEmpty(guide.ResultPages);
        Screenshot(guide, "guide-search");
        guide.OpenFirstResult();
        Assert.Equal(guide.ResultPages[0], guide.Page);
        Assert.NotNull(guide.View.Find(["obs"]));
        guide.Search.Text = "zzzzqqq";
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(guide.ResultPages);
        guide.Search.Text = "";
        Dispatcher.UIThread.RunJobs();
        Assert.True(guide.Contents.IsVisible);

        // A page with a table, in the light theme
        guide.ShowPage("display-controls");
        app.Settings.Set("appearance.theme", "light");
        Theme.Apply(Application.Current!, app.Settings);
        Screenshot(guide, "guide-light");
        guide.Close();
        Assert.Null(AppWindows.State(app).Guide);
        main.Close();
    }

    [AvaloniaFact]
    public void MarkdownView()
    {
        using var root = new TestRoot();
        root.Services();
        var view = new Windows.MarkdownView { Margin = new Thickness(16) };
        view.Show(Wiki.Parse("""
            # Home

            Some **bold**, *italic* and `code`, a [page](other.md#part) and [the app](hyperdrive://open/about).

            ## Home

            1. One
            2. Two
               - Nested

            > A quote

            | Name | What |
            | - | - |
            | `a` | The first |

            ```sh
            run <this>
            ```
            """));
        Assert.Equal(["home", "home_1"], view.Anchors.Keys);
        Assert.Equal(["other.md#part", "hyperdrive://open/about"], view.Links);
        Assert.Contains(view.Texts, t => t.Text == "Some bold, italic and code, a page and the app.");
        var window = new Window { Content = new ScrollViewer { Content = view }, Width = 600, Height = 520 };
        window[!TemplatedControl.BackgroundProperty] = window.GetResourceObservable("HdSurface").ToBinding();
        window.Show();
        Screenshot(window, "markdown");
        window.Close();
    }

    [AvaloniaFact]
    public void About()
    {
        using var root = new TestRoot();
        var app = Program(root, new FakeWeb());
        var owner = new Window();
        owner.Show();
        var about = AppWindows.OpenAbout(app, owner);
        Assert.Equal("HyperDrive v1.0.0", about.VersionTitle.Text);
        Assert.Same(about, AppWindows.OpenAbout(app, owner));
        Screenshot(about, "about");
        about.Close();
        owner.Close();
    }
}
