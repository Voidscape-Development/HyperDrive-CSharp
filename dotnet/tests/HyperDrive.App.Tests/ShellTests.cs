using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Dock.Model.Controls;
using Dock.Model.Core;
using HyperDrive.App.Docking;
using HyperDrive.App.Theming;
using HyperDrive.App.Views;
using HyperDrive.Server;

namespace HyperDrive.App.Tests;

public class ShellTests
{
    /// <summary>Where the tests save what they draw, to look at.</summary>
    public static string Screenshot(MainWindow window, string name)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "screenshots");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".png");
#pragma warning disable CS0618 // The default PNG encoding is what's wanted
        window.CaptureRenderedFrame()?.Save(path);
#pragma warning restore CS0618
        return path;
    }

    [AvaloniaFact]
    public void PicksAnEventFromAList()
    {
        var owner = new Avalonia.Controls.Window();
        owner.Show();
        var pick = InputDialog.Pick(owner, "Select an event", "Genesis", ["Singles", "Doubles"], selected: 1);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var dialog = owner.OwnedWindows.Single();
        var ok = dialog.GetVisualDescendants().OfType<Avalonia.Controls.Button>().Single(b => b.IsDefault);
        ok.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, pick.Result);
    }

    sealed class FakeLookup(string root, JsonObject? tournament) : Core.Tournament.TournamentEventLookup(root)
    {
        public int Queries;
        protected override JsonObject? QueryTournament(string slug) { Queries++; return tournament?.DeepClone().AsObject(); }
    }

    static List<string> Headers(Avalonia.Controls.MenuFlyout menu) =>
        [.. menu.Items.OfType<Avalonia.Controls.MenuItem>().Select(i => (string)i.Header! + (i.IsChecked ? " ✓" : ""))];

    [AvaloniaFact]
    public void ListsTheTournamentsEventsInItsMenu()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var window = new MainWindow(app);
        var lookup = new FakeLookup(root.Path, JsonNode.Parse("""
            {"name": "Genesis", "slug": "tournament/genesis", "events": [
              {"name": "Singles", "slug": "tournament/genesis/event/singles", "numEntrants": 64, "videogame": {"name": "Ultimate"}},
              {"name": "Doubles", "slug": "tournament/genesis/event/doubles", "numEntrants": 16, "videogame": {"name": "Ultimate"}}]}
            """)!.AsObject());
        window.EventLookup = lookup;
        void Load(string url)
        {
            app.Tournament.Provider = app.Tournament.CreateProvider(url);
            app.Tournament.NoTournament(); // Raises TournamentChanged
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            for (var i = 0; i < 50 && window.TournamentMenu().Items.OfType<Avalonia.Controls.MenuItem>().Any(m => (string)m.Header! == "Loading events..."); i++)
            {
                Thread.Sleep(20);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            }
        }

        Load("https://www.start.gg/tournament/genesis/event/doubles");
        Assert.Equal(["Load a different tournament...", "Repull entrants", "Unload tournament", "Events in this tournament", "Singles", "Doubles ✓"],
            Headers(window.TournamentMenu()));
        // Another event of the same tournament keeps the events fetched
        Load("https://www.start.gg/tournament/genesis/event/singles");
        Assert.Equal(1, lookup.Queries);
        Assert.Contains("Singles ✓", Headers(window.TournamentMenu()));

        // Events that couldn't be fetched leave the event picker, which says why
        window.EventLookup = new FakeLookup(root.Path, null);
        Load("https://www.start.gg/tournament/other/event/singles");
        Assert.Equal("Select event...", Headers(window.TournamentMenu())[^1]);
    }

    [AvaloniaFact]
    public void ShowsEveryPanelTabbed()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var window = new MainWindow(app) { Width = 1100, Height = 700 };
        window.Show();

        var tools = window.Layout.VisibleDockables![0] is IProportionalDock main ? main.VisibleDockables![0] as IDocumentDock : null;
        Assert.NotNull(tools);
        Assert.Equal(["scoreboard", "stage", "commentary", "tournament_info", "team_battle", "player_list", "bracket", "stream_queue", "display_controls"],
            tools.VisibleDockables!.Select(d => d.Id));
        Assert.Equal("scoreboard", tools.ActiveDockable!.Id);
        Assert.True(File.Exists(Screenshot(window, "main-dark")));

        app.Settings.Set("appearance.theme", "light");
        Theme.Apply(Application.Current!, app.Settings);
        Assert.True(File.Exists(Screenshot(window, "main-light")));
        window.Close();
    }

    [AvaloniaFact]
    public void ClosedPanelsStayClosedAndNewOnesShow()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var window = new MainWindow(app);
        window.Show();
        var factory = new DockFactory(Panels.PanelRegistry.Create(app));
        var layout = factory.CreateLayout();
        factory.InitLayout(layout);
        factory.CloseDockable(factory.Panels.Single(p => p.Id == "bracket"));
        var node = factory.Describe(layout);
        Assert.Equal(["bracket"], node.Hidden);

        // A workspace saved before a panel existed: the new panel is shown, the closed one isn't
        var saved = node with { Hidden = [], Children = [new("tabs", Panels: ["scoreboard", "stage"])] };
        var workspaces = new Workspaces(app.Settings);
        workspaces.Save("Two", saved);
        Assert.Equal("Two", workspaces.Current);
        Assert.Equal(["scoreboard", "stage"], workspaces.Load("Two")!.Children![0].Panels);
        var rebuilt = factory.Build(node);
        factory.InitLayout(rebuilt);
        Assert.DoesNotContain("bracket", DockFactory.ShownPanels(rebuilt));
        Assert.Equal(8, DockFactory.ShownPanels(rebuilt).Count);

        factory.Show(rebuilt, factory.Panels.Single(p => p.Id == "bracket"));
        Assert.Contains("bracket", DockFactory.ShownPanels(rebuilt));
        workspaces.Delete("Two");
        Assert.Equal("", workspaces.Current);
        window.Close();
    }

    [AvaloniaFact]
    public void RestoresTheLayoutItClosedWith()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var window = new MainWindow(app);
        window.Show();
        var bracket = window.Layout.VisibleDockables![0] is IDock main
            ? ((IDock)main.VisibleDockables![0]).VisibleDockables!.Single(d => d.Id == "bracket") : null;
        bracket!.Factory!.CloseDockable(bracket);
        window.Close();

        var again = new MainWindow(app);
        again.Show();
        Assert.DoesNotContain("bracket", DockFactory.ShownPanels(again.Layout));
        again.Close();
    }

    [AvaloniaFact]
    public void DrawsEveryIcon()
    {
        using var root = new TestRoot();
        root.Services();
        Icon.Folder = Path.Combine(TestRoot.Repo, "assets", "icons");
        var icons = Directory.GetFiles(Icon.Folder, "*.svg").Select(Path.GetFileNameWithoutExtension).Order().ToList();
        var panel = new Avalonia.Controls.WrapPanel { Margin = new Thickness(8) };
        foreach (var name in icons)
            panel.Children.Add(new Avalonia.Controls.StackPanel
            {
                Width = 90, Margin = new Thickness(4),
                Children = { new Icon { Kind = name, Width = 32, Height = 32 }, new Avalonia.Controls.TextBlock { Text = name, FontSize = 10, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center } },
            });
        var window = new Avalonia.Controls.Window { Width = 1000, Height = 760, Content = panel, Background = (IBrush)Application.Current!.Resources["HdWindow"]! };
        window.Show();
        var path = Path.Combine(AppContext.BaseDirectory, "screenshots", "icons.png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
#pragma warning disable CS0618
        window.CaptureRenderedFrame()?.Save(path);
#pragma warning restore CS0618
        Assert.True(icons.Count > 50);
        window.Close();
    }

    [AvaloniaFact]
    public void ThemeColors()
    {
        var dark = Theme.BuiltinTheme(Theme.Dark);
        Assert.Equal("#ffb800", Theme.Hex(dark.Colors["accent"]));
        // The default amber is deeper on light backgrounds
        Assert.Equal("#f0a500", Theme.Hex(Theme.BuiltinTheme(Theme.Light).Colors["accent"]));
        Assert.Equal("#123456", Theme.Hex(Theme.BuiltinTheme(Theme.Light, "#123456").Colors["accent"]));
        var colors = Theme.Colors(dark);
        // Dark text reads better on the amber than white
        Assert.Equal("#111111", Theme.Hex(colors["onAccent"]));
        Assert.True(Theme.Contrast(colors["accentText"], colors["window"]) >= 4.5);

        // A custom theme with only a light background takes the light theme's other colors
        var custom = Theme.Normalize(JsonNode.Parse("""{"colors":{"window":"#fafafa"},"radius":99,"spacing":"x"}"""), "Mine");
        Assert.Equal(Theme.Hex(Theme.BuiltinTheme(Theme.Light).Colors["text"]), Theme.Hex(custom.Colors["text"]));
        Assert.Equal(Theme.MaxRadius, custom.Radius);
        Assert.Equal(Theme.Normal, custom.Spacing);
        Assert.Throws<FormatException>(() => Theme.Normalize(JsonNode.Parse("""{"colors":{}}""")));
        Assert.Equal(0, Theme.PresetTheme("high_contrast_dark").Radius);
    }

    [AvaloniaFact]
    public void ThemeSettings()
    {
        using var root = new TestRoot();
        var app = root.Services();
        Assert.Equal(Theme.Dark, Theme.Mode(app.Settings));
        app.Settings.Set("light_mode", true);
        Assert.Equal(Theme.Light, Theme.Mode(app.Settings));
        app.Settings.Set("appearance.theme", "custom:Nope");
        Assert.Equal(Theme.Light, Theme.Mode(app.Settings));

        var theme = Theme.Normalize(JsonNode.Parse("""{"colors":{"window":"#101010","accent":"#00ff00"}}"""), Theme.UniqueName(app.Settings, " Mine "));
        Theme.SaveCustomTheme(app.Settings, theme);
        Assert.Equal("Mine (2)", Theme.UniqueName(app.Settings, "Mine"));
        app.Settings.Set("appearance.theme", "custom:Mine");
        Theme.Apply(Application.Current!, app.Settings);
        Assert.Equal(Color.Parse("#00ff00"), ((ISolidColorBrush)Application.Current!.Resources["HdAccent"]!).Color);

        var file = Path.Combine(root.Path, "mine.json");
        Theme.Export(theme, file);
        Assert.Equal("Mine", Theme.Import(file).Name);
    }

    [AvaloniaFact]
    public void ShellWebActions()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var names = (JsonObject)app.WebActions.GetMatchNames()!;
        Assert.NotEmpty(names["match"]!.AsObject());
        Assert.Equal(400, ((Reply)app.WebActions.GetStates(null)!).Status);
        Assert.NotEmpty((JsonObject)app.WebActions.GetStates("US")!);
        // No scoreboard panel made, so no scoreboard
        Assert.Equal(404, Assert.Throws<ActionError>(() => app.WebActions.TeamScoreup(1, 1)).Status);
        Assert.Equal("is_event", (string?)((JsonObject)app.WebActions.GetTournamentEvents("https://www.start.gg/tournament/t/event/e")!)["error"]);
    }

    /// <summary>Every web and dashboard action is the program's: none answers NOT_MIGRATED.</summary>
    [Fact]
    public void EveryActionIsImplemented()
    {
        static IEnumerable<string> Missing(Type type, Type @base) => @base.GetMethods()
            .Where(m => m.IsVirtual && m.DeclaringType == @base)
            .Where(m => type.GetMethod(m.Name, [.. m.GetParameters().Select(p => p.ParameterType)])?.DeclaringType == @base)
            .Select(m => m.Name);
        Assert.Empty(Missing(typeof(Web.WebActions), typeof(Web.WebActionsBase)));
        Assert.Empty(Missing(typeof(Web.DashboardActions), typeof(Web.DashboardActionsBase)));
    }

    [AvaloniaFact]
    public void DashboardStatusAndTheme()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var status = (JsonObject)app.DashboardActions.Status()!;
        Assert.False((bool)status["tournament"]!["loaded"]!);
        Assert.False((bool)status["completedSets"]!["supported"]!);
        Assert.Equal(0, (int)status["reporting"]!["pending"]!);
        var theme = (JsonObject)app.DashboardActions.Theme()!;
        Assert.True((bool)theme["dark"]!);
        Assert.Equal("#ffb800", (string?)theme["colors"]!["accent"]);
        Assert.Equal(409, ((Reply)app.DashboardActions.CompletedSetsPull()!).Status);
        Assert.Equal("Could not find game nope", app.WebActions.SetGame(new JsonObject { ["codename"] = "nope" }));
        Assert.Equal("invalid_url", (string?)((JsonObject)app.DashboardActions.TournamentEvents("not a link")!)["error"]);
    }

    /// <summary>The color button keeps each caller's format, and its picker is Avalonia's.</summary>
    [AvaloniaFact]
    public void ColorButtonFormatsAndPicker()
    {
        using var root = new TestRoot();
        root.Services();
        var plain = new Controls.ColorButton("#FF0000");
        Assert.Equal("#ff0000", plain.Color);
        plain.SetColor("#80ff0000");
        Assert.Equal("#ff0000", plain.Color);
        var alpha = new Controls.ColorButton("#8000FF00", alpha: true);
        Assert.Equal("#8000ff00", alpha.Color);
        string? changed = null;
        alpha.ColorChanged += c => changed = c;
        alpha.SetColor("not a color");
        Assert.Null(changed);
        alpha.SetColor("white");
        Assert.Equal("#ffffff", changed);

        var window = new Avalonia.Controls.Window
        {
            Width = 520, Height = 520, Background = (IBrush)Application.Current!.Resources["HdWindow"]!,
            Content = new Avalonia.Controls.ColorView { Color = Color.Parse("#ffb800"), IsAlphaEnabled = true, Margin = new Thickness(12) },
        };
        window.Show();
        var path = Path.Combine(AppContext.BaseDirectory, "screenshots", "color-picker.png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
#pragma warning disable CS0618
        window.CaptureRenderedFrame()?.Save(path);
#pragma warning restore CS0618
        window.Close();
    }

    [AvaloniaFact]
    public void RemembersWindowPlacement()
    {
        using var root = new TestRoot();
        var app = root.Services();
        // An old Qt geometry is ignored
        app.Settings.Set("bracket_phases_window", "AdnQywADAAAAAA==");
        var window = new Avalonia.Controls.Window { Width = 500, Height = 400 };
        Controls.WindowPlacement.Remember(window, app.Settings, "bracket_phases_window");
        window.Show();
        Assert.Equal(500, window.Width);
        window.Width = 640;
        window.Close();
        Assert.Equal(640, Core.Json.Number(app.Settings.Get("bracket_phases_window.width")));
        Assert.Equal(false, (bool?)app.Settings.Get("bracket_phases_window.maximized"));

        var again = new Avalonia.Controls.Window { Width = 500, Height = 400 };
        Controls.WindowPlacement.Remember(again, app.Settings, "bracket_phases_window");
        Assert.Equal(640, again.Width);
    }
}
