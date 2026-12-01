using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using HyperDrive.App.Windows;
using HyperDrive.App.Windows.Settings;
using HyperDrive.Core;
using HyperDrive.Core.Helpers;
using HyperDrive.App.Controls;

namespace HyperDrive.App.Tests;

/// <summary>The settings window (Settings/*.py) and the themes (test_theme.py).</summary>
public class SettingsTests
{
    static string Shot(Window window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        var dir = Path.Combine(AppContext.BaseDirectory, "screenshots");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".png");
#pragma warning disable CS0618 // The default PNG encoding is what's wanted
        window.CaptureRenderedFrame()?.Save(path);
#pragma warning restore CS0618
        return path;
    }

    static (AppServices App, SettingsWindow Window) Open(TestRoot root, Action<SettingsManager>? settings = null)
    {
        Icon.Folder = Path.Combine(TestRoot.Repo, "assets", "icons");
        var app = root.Services(settings);
        var owner = new Window();
        owner.Show();
        return (app, AppWindows.OpenSettings(app, owner));
    }

    static void Apply(AppServices app) => Theme.Apply(Application.Current!, app.Settings);

    static Color Brush(string key) => ((ISolidColorBrush)Application.Current!.Resources[key]!).Color;

    // =====================================================
    // THE WINDOW
    // =====================================================
    [AvaloniaFact]
    public void ShowsEveryPageDarkAndLight()
    {
        using var root = new TestRoot();
        var (app, window) = Open(root);
        // The same pages as Python's, so the guide's settings/<page> links open them (parry.gg's
        // key isn't ported, the API keys page is)
        var python = Regex.Matches(File.ReadAllText(Path.Combine(TestRoot.Repo, "src", "Settings", "SettingsWindow.py")), @"self\.AddPage\(\s*""([^""]+)""")
            .Select(m => m.Groups[1].Value);
        Assert.Equal(python, window.Pages.Select(p => p.Key));
        Assert.Equal("general", window.Pages.First(p => p.Page == window.CurrentPage).Key);

        foreach (var (variant, mode) in new[] { ("dark", Theme.Dark), ("light", Theme.Light) })
        {
            app.Settings.Set("appearance.theme", mode);
            Apply(app);
            window.Appearance.Refresh();
            foreach (var (key, _, page) in window.Pages)
            {
                window.Open(key);
                Assert.Same(page, window.CurrentPage);
                Assert.True(File.Exists(Shot(window, $"settings-{key}-{variant}")));
            }
        }
        window.Search("pin");
        Shot(window, "settings-search-light");
        window.Close();
        // Closing hides it, to open it again as it was
        Assert.False(window.IsVisible);
        var owner = new Window();
        owner.Show();
        Assert.Same(window, AppWindows.OpenSettings(app, owner, "pronouns"));
        Assert.True(window.IsVisible);
        Assert.Equal("pronouns", window.Pages.First(p => p.Page == window.CurrentPage).Key);
        window.Close();
    }

    [AvaloniaFact]
    public void RowsSaveTheSameKeysAsPython()
    {
        using var root = new TestRoot();
        var (app, window) = Open(root);
        var autoUpdate = window.Settings["general.disable_autoupdate"];
        var interval = window.Settings["general.scoreboard_auto_update_interval"];
        // Stored as "disable X", shown as an "X" switch
        Assert.Equal(true, ((ToggleSwitch)autoUpdate.Control).IsChecked);
        Assert.True(interval.Row.IsEnabled);
        ((ToggleSwitch)autoUpdate.Control).IsChecked = false;
        Assert.True(app.Settings.Get("general.disable_autoupdate", false));
        Assert.False(interval.Row.IsEnabled);
        Assert.True(autoUpdate.Row.Changed);
        autoUpdate.Reset();
        Assert.False(app.Settings.Get("general.disable_autoupdate", true));
        Assert.True(interval.Row.IsEnabled);
        Assert.False(autoUpdate.Row.Changed);

        var number = (NumericUpDown)window.Settings["general.completed_sets_pull_interval"].Control;
        Assert.Equal(Scheduler.CompletedSetsDefaultIntervalSecs, (int)number.Value!);
        Assert.Equal(Scheduler.CompletedSetsMinIntervalSecs, (int)number.Minimum);
        number.Value = 90;
        Assert.Equal("90", app.Settings.Get("general.completed_sets_pull_interval")!.ToJsonString());

        var pin = window.Settings["general.dashboard_pin"];
        Assert.Equal('•', ((TextBox)pin.Control).PasswordChar);
        ((TextBox)pin.Control).Text = "1234";
        Assert.Equal("1234", app.Settings.Get<string>("general.dashboard_pin", ""));

        var key = window.Settings["api_keys.startgg"];
        Assert.Contains(key.Row.TitleLine.Children.OfType<TextBlock>(), t => t.Text == "Not set");
        ((TextBox)key.Control).Text = "token";
        Assert.Contains(key.Row.TitleLine.Children.OfType<TextBlock>(), t => t.Text == "Set");

        // The station PIN follows the stations switch
        var stations = (ToggleSwitch)window.Settings["web_reporting.stations_enabled"].Control;
        stations.IsChecked = false;
        Assert.False(window.Settings["web_reporting.station_pin"].Row.IsEnabled);
        Assert.False(app.Settings.Get("web_reporting.stations_enabled", true));

        foreach (var shown in new[] { "show_name", "show_pronouns" })
        {
            ((ToggleSwitch)window.Settings["display_options." + shown].Control).IsChecked = false;
            Assert.False(app.Settings.Get("display_options." + shown, true));
        }
        var color = (ColorButton)window.Settings["general.team_1_default_color"].Control;
        Assert.Equal("#fe3636", color.Color);
        color.SetColor("#00FF00");
        Assert.Equal("#00ff00", app.Settings.Get<string>("general.team_1_default_color", ""));
        window.Close();
    }

    [AvaloniaFact]
    public void SettingsLoadWhatsSaved()
    {
        using var root = new TestRoot();
        var (_, window) = Open(root, s =>
        {
            s.Set("general.webserver_port", 6000);
            s.Set("general.disable_scoreupdate", true);
            s.Set("appearance.ui_scale", 125);
        });
        Assert.Equal(6000, (int)((NumericUpDown)window.Settings["general.webserver_port"].Control).Value!);
        Assert.Equal(false, ((ToggleSwitch)window.Settings["general.disable_scoreupdate"].Control).IsChecked);
        Assert.Equal("125%", ((ComboBoxItem)((ComboBox)window.Settings["appearance.ui_scale"].Control).SelectedItem!).Content);
        Assert.True(window.Settings["general.webserver_port"].Row.Changed);
        Assert.False(window.Settings["general.profanity_filter"].Row.Changed);
        window.Close();
    }

    [AvaloniaFact]
    public void RestartBannerCountsChanges()
    {
        using var root = new TestRoot();
        var (app, window) = Open(root);
        Assert.False(window.RestartBannerShown);
        var port = (NumericUpDown)window.Settings["general.webserver_port"].Control;
        port.Value = 5600;
        Assert.True(window.RestartBannerShown);
        Assert.Equal("1 change takes effect after HyperDrive restarts.", window.RestartBanner.Title);
        // The interface size applies at restart too
        ((ComboBox)window.Settings["appearance.ui_scale"].Control).SelectedIndex = 0;
        Assert.Equal(80, app.Settings.Get("appearance.ui_scale", 100));
        Assert.Equal("2 changes take effect after HyperDrive restarts.", window.RestartBanner.Title);
        window.Open("web-pages");
        Shot(window, "settings-restart-dark");
        port.Value = 5500;
        window.Settings["appearance.ui_scale"].Reset();
        Assert.False(window.RestartBannerShown);
        window.Close();
    }

    [AvaloniaFact]
    public void SearchFindsPagesAndRows()
    {
        using var root = new TestRoot();
        var (_, window) = Open(root);
        window.Search("pin");
        var results = window.SearchResults().ToList();
        Assert.Contains(results, r => r.Row?.Title == "Web dashboard PIN");
        Assert.Contains(results, r => r.Row?.Title == "Reporting station PIN");
        // A page's title and description
        Assert.Contains(results, r => r.Row is null && r.Page.Title == "Web pages & PIN");
        // Every word has to match
        window.Search("station pin");
        Assert.Equal(["Reporting station PIN"], window.SearchResults().Select(r => r.Row?.Title));
        window.OpenFirstResult();
        Assert.Equal("web-reporting", window.Pages.First(p => p.Page == window.CurrentPage).Key);
        window.Search("nothing like this");
        Assert.Empty(window.SearchResults());
        // The appearance page's rows, found by their titles
        window.Search("accent");
        Assert.Contains(window.SearchResults(), r => r.Row?.Title == "Accent color");
        window.Search("");
        // Old links open the page they were merged into
        window.Open("state-manager");
        Assert.Equal("data", window.Pages.First(p => p.Page == window.CurrentPage).Key);
        window.Close();
    }

    // =====================================================
    // APPEARANCE
    // =====================================================
    [AvaloniaFact]
    public void AppearancePicksThemesAndAccents()
    {
        using var root = new TestRoot();
        var (app, window) = Open(root);
        var page = window.Appearance;
        window.Open("appearance");
        Assert.Equal(["dark", "light", "system"], page.Cards.Take(3).Select(c => c.Mode));
        Assert.Equal(3 + Theme.Presets.Count() + 1, page.Cards.Count);
        Assert.True(page.Cards[0].IsChecked);
        Assert.False(page.Editor.IsVisible);

        page.ThemeSelected(Theme.Light);
        Assert.Equal("light", app.Settings.Get<string>("appearance.theme", ""));
        Assert.Equal(Color.Parse("#f2f3f7"), Brush("HdWindow"));
        Assert.True(page.Cards.Single(c => c.Mode == Theme.Light).IsChecked);

        page.AccentButton.SetColor("#4f8cff");
        Assert.Equal("#4f8cff", app.Settings.Get<string>("appearance.accent_color", ""));
        Assert.Equal(Color.Parse("#4f8cff"), Brush("HdAccent"));
        Shot(window, "settings-appearance-accent-light");

        // A preset comes with its own accent, so the accent row hides
        page.ThemeSelected(Theme.PresetPrefix + "synthwave");
        Assert.Equal(Color.Parse("#ff4fd8"), Brush("HdAccent"));
        Shot(window, "settings-appearance-synthwave");
        page.ThemeSelected(Theme.Dark);
        window.Close();
    }

    [AvaloniaFact]
    public async Task AppearanceEditsCustomThemes()
    {
        using var root = new TestRoot();
        var (app, window) = Open(root);
        var page = window.Appearance;
        window.Open("appearance");
        var asked = new List<string>();
        page.AskName = (title, name) =>
        {
            asked.Add(name);
            return Task.FromResult<string?>(" Mine ");
        };
        page.Confirm = (_, _) => Task.FromResult(true);

        await page.NewTheme();
        Assert.Equal("Dark (custom)", asked[0]);
        Assert.Equal("custom:Mine", app.Settings.Get<string>("appearance.theme", ""));
        Assert.True(page.Editor.IsVisible);
        Assert.Equal("Customize Mine", page.Editor.TitleLabel!.Text);
        Assert.Contains(page.Cards, c => c.Mode == "custom:Mine" && c.IsChecked);

        // Edits are saved and applied once they stop
        page.ColorButton("window").SetColor("#202040");
        page.ColorButton("accent").SetColor("#00ff88");
        page.SaveEdits();
        var saved = Theme.CustomThemes(app.Settings)["Mine"];
        Assert.Equal(Color.Parse("#202040"), saved.Colors["window"]);
        Assert.Equal(Color.Parse("#00ff88"), Brush("HdAccent"));
        Shot(window, "settings-appearance-custom-dark");

        await page.ResetAllColors();
        page.SaveEdits();
        Assert.Equal(Theme.BuiltinTheme(Theme.Dark).Colors["window"], Theme.CustomThemes(app.Settings)["Mine"].Colors["window"]);

        page.AskName = (_, _) => Task.FromResult<string?>("Renamed");
        await page.Rename();
        Assert.Equal(["Renamed"], Theme.CustomThemes(app.Settings).Keys);
        Assert.Equal("custom:Renamed", app.Settings.Get<string>("appearance.theme", ""));

        // Export, then import it back under a new name
        var file = Path.Combine(root.Path, "renamed.json");
        Theme.Export(Theme.CustomThemes(app.Settings)["Renamed"], file);
        await page.ImportFile(file);
        Assert.Equal("custom:Renamed (2)", app.Settings.Get<string>("appearance.theme", ""));

        await page.Delete();
        Assert.Equal(["Renamed"], Theme.CustomThemes(app.Settings).Keys);
        Assert.Equal("dark", app.Settings.Get<string>("appearance.theme", ""));
        Assert.False(page.Editor.IsVisible);
        window.Close();
    }

    // =====================================================
    // TOURNAMENT TERMS AND PRONOUNS
    // =====================================================
    [AvaloniaFact]
    public async Task TermsAreSavedThroughTheLocale()
    {
        using var root = new TestRoot();
        var (app, window) = Open(root);
        window.Open("match-names");
        var terms = window.Terms;
        var key = app.Locale.DefaultNames["match"].Keys.First();
        terms.Editors["match"].CustomField(key)!.Text = "  My Round {0} ";
        terms.Editors["phase"].AddExtra("Top 8");
        terms.Editors["phase"].AddExtra("  ");
        // Saved when the window closes, if the timer hasn't yet
        window.Close();
        var file = JsonNode.Parse(File.ReadAllText(Path.Combine(root.Path, "user_data", "tournament_terms.json")))!;
        Assert.Equal("My Round {0}", (string?)file["match"]![key]);
        Assert.Equal(["Top 8"], file["custom_phase"]!.AsArray().Select(n => (string?)n));
        Assert.Equal("My Round {0}", app.Locale.MatchNames[key]);
        Assert.Contains("Top 8", app.Locale.PhaseNameOptions());

        terms.Confirm = (_, _) => Task.FromResult(true);
        await terms.ResetAll();
        Assert.Empty(app.Locale.CustomTerms.Match);
        Assert.Empty(app.Locale.CustomTerms.CustomPhase);
        Assert.Equal("", terms.Editors["match"].CustomField(key)!.Text);
    }

    [AvaloniaFact]
    public async Task PronounsEditTheSharedList()
    {
        using var root = new TestRoot();
        var (app, window) = Open(root);
        window.Open("pronouns");
        var pronouns = window.Pronouns;
        var file = Path.Combine(root.Path, "user_data", "pronouns_list.txt");
        // The defaults are added the first time the list is loaded
        Assert.Equal(Core.Helpers.Pronouns.Defaults, pronouns.List.Items.Cast<string>());

        pronouns.List.SelectedIndex = 0;
        pronouns.Remove();
        Assert.DoesNotContain("he/him", File.ReadAllLines(file));
        pronouns.Ask = (_, _) => Task.FromResult<string?>(" ze/zir ");
        await pronouns.Add();
        Assert.Equal("ze/zir", File.ReadAllLines(file)[^1]);
        pronouns.AddDefaults();
        Assert.Equal(11, File.ReadAllLines(file).Length);
        pronouns.Sort();
        Assert.Equal(File.ReadAllLines(file).Order(StringComparer.Ordinal), File.ReadAllLines(file));

        // Added from elsewhere (a player's field)
        app.Pronouns.Add("fae/faer");
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("fae/faer", pronouns.List.Items.Cast<string>());
        window.Close();
    }

    // =====================================================
    // THEMES (test_theme.py)
    // =====================================================
    static SettingsManager Settings(TestRoot root, string json)
    {
        var settings = new SettingsManager(Path.Combine(root.Path, "user_data", "settings.json"));
        File.WriteAllText(settings.Path, json);
        settings.Load();
        return settings;
    }

    [AvaloniaFact]
    public void NormalizeFillsMissingAndCleans()
    {
        var theme = Theme.Normalize(JsonNode.Parse("""{"colors":{"accent":"#00ff88"}}"""), "Mine");
        var dark = Theme.BuiltinTheme(Theme.Dark);
        Assert.Equal("Mine", theme.Name);
        Assert.Equal("#00ff88", Theme.Hex(theme.Colors["accent"]));
        Assert.Equal(dark.Colors["window"], theme.Colors["window"]);
        Assert.Equal(Theme.DefaultRadius, theme.Radius);
        Assert.Equal(Theme.Normal, theme.Spacing);
        Assert.Equal("", theme.Font);
        Assert.Equal(Theme.ColorKeys.Order(), theme.Colors.Keys.Order());

        theme = Theme.Normalize(JsonNode.Parse("""{"name":"  Spaced  ","colors":{"window":"not a color","accent":"#ABCDEF"},"radius":99,"spacing":"huge","font":12}"""));
        Assert.Equal("Spaced", theme.Name);
        Assert.Equal(dark.Colors["window"], theme.Colors["window"]);
        Assert.Equal("#abcdef", Theme.Hex(theme.Colors["accent"]));
        Assert.Equal(Theme.MaxRadius, theme.Radius);
        Assert.Equal(Theme.Normal, theme.Spacing);
        Assert.Equal("", theme.Font);
        Assert.Equal(0, Theme.Normalize(JsonNode.Parse("""{"colors":{"text":"#fff"},"radius":-3}""")).Radius);
        Assert.Equal(Theme.DefaultRadius, Theme.Normalize(JsonNode.Parse("""{"colors":{"text":"#fff"},"radius":"x"}""")).Radius);

        foreach (var data in new[] { "null", "[]", "\"theme\"", "{}", """{"colors":{}}""", """{"colors":"red"}""", """{"colors":{"other":"#fff"}}""" })
            Assert.Throws<FormatException>(() => Theme.Normalize(JsonNode.Parse(data)));
    }

    [AvaloniaFact]
    public void ExportAndImport()
    {
        using var root = new TestRoot();
        var theme = Theme.Normalize(JsonNode.Parse("""{"colors":{"accent":"#f4b400"},"radius":12,"spacing":"compact","font":"DejaVu Serif"}"""), "Midnight");
        var path = Path.Combine(root.Path, "midnight.json");
        Theme.Export(theme, path);
        var data = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal(1, (int)data["hyperdrive_theme"]!);
        var imported = Theme.Import(path);
        Assert.Equal(theme.ToJson().ToJsonString(), imported.ToJson().ToJsonString());

        // The file name is used when the theme has none
        data.Remove("name");
        var unnamed = Path.Combine(root.Path, "Sunset.json");
        File.WriteAllText(unnamed, data.ToJsonString());
        Assert.Equal("Sunset", Theme.Import(unnamed).Name);
        // Files exported before the rename have the old key
        data["tsh_theme"] = 1;
        data.Remove("hyperdrive_theme");
        File.WriteAllText(unnamed, data.ToJsonString());
        Assert.Equal("Sunset", Theme.Import(unnamed).Name);

        var bad = Path.Combine(root.Path, "bad.json");
        foreach (var content in new[] { """{"colors": {"text": "#fff"}}""", "not json", "[1, 2]", """{"hyperdrive_theme": 1}""" })
        {
            File.WriteAllText(bad, content);
            Assert.Throws<FormatException>(() => Theme.Import(bad));
        }
        Assert.Throws<FormatException>(() => Theme.Import(Path.Combine(root.Path, "missing.json")));
    }

    [AvaloniaFact]
    public void ModePresetsAndAccent()
    {
        using var root = new TestRoot();
        var settings = Settings(root, """{"appearance":{}}""");
        Assert.Equal(Theme.Dark, Theme.Mode(settings));
        Assert.True(Theme.IsDark(Theme.Current(settings)));
        // Light mode from before the Appearance settings
        settings = Settings(root, """{"light_mode":true}""");
        Assert.Equal(Theme.Light, Theme.Mode(settings));
        Assert.False(Theme.IsDark(Theme.Current(settings)));
        settings = Settings(root, """{"appearance":{"theme":"dark"},"light_mode":true}""");
        Assert.Equal(Theme.Dark, Theme.Mode(settings));
        settings = Settings(root, """{"appearance":{"theme":"custom:Mine","custom_themes":{"Mine":{"colors":{"window":"#ffffff"}}}}}""");
        Assert.Equal("custom:Mine", Theme.Mode(settings));
        Assert.Equal("Mine", Theme.Current(settings).Name);
        Assert.False(Theme.IsDark(Theme.Current(settings)));
        // A custom theme or preset that's gone falls back to the default
        foreach (var gone in new[] { "custom:Gone", "nonsense", "preset:gone" })
            Assert.Equal(Theme.Dark, Theme.Mode(Settings(root, "{\"appearance\":{\"theme\":\"" + gone + "\"}}")));

        foreach (var (key, name) in Theme.Presets)
        {
            var theme = Theme.PresetTheme(key);
            Assert.Equal(name, theme.Name);
            // Text and secondary text read on the background and on panels
            var c = theme.Colors;
            var minimum = key.StartsWith("high_contrast") ? 15 : 7;
            foreach (var background in new[] { c["window"], c["surface"] })
            {
                Assert.True(Theme.Contrast(c["text"], background) >= minimum, key);
                Assert.True(Theme.Contrast(c["muted"], background) >= 4.5, key);
            }
            settings = Settings(root, "{\"appearance\":{\"theme\":\"preset:" + key + "\",\"accent_color\":\"#123456\"}}");
            Assert.Equal(Theme.PresetPrefix + key, Theme.Mode(settings));
            // A preset keeps its own accent
            Assert.Equal(theme.ToJson().ToJsonString(), Theme.Current(settings).ToJson().ToJsonString());
        }

        Assert.Equal("#2f80ed", Theme.Hex(Theme.Current(Settings(root, """{"appearance":{"theme":"light","accent_color":"#2f80ed"}}""")).Colors["accent"]));
        Assert.Equal(Theme.DefaultAccent, Theme.Hex(Theme.Current(Settings(root, """{"appearance":{"accent_color":"nope"}}""")).Colors["accent"]));
        // The default amber is the logo's deeper one on the light theme; it takes dark text, and
        // is darkened as text on a light window
        var light = Theme.Current(Settings(root, """{"appearance":{"theme":"light"}}"""));
        Assert.Equal(Theme.DefaultAccentOnLight, Theme.Hex(light.Colors["accent"]));
        var colors = Theme.Colors(light);
        Assert.Equal("#111111", Theme.Hex(colors["onAccent"]));
        Assert.True(Theme.Contrast(colors["accentText"], colors["window"]) >= 4.5);
        // Text on a light accent is dark, on a dark accent white
        Assert.Equal("#111111", Theme.Hex(Theme.Colors(Theme.Current(Settings(root, """{"appearance":{"accent_color":"#ffe066"}}""")))["onAccent"]));
        Assert.Equal("#ffffff", Theme.Hex(Theme.Colors(Theme.Current(Settings(root, """{"appearance":{"accent_color":"#1a237e"}}""")))["onAccent"]));
    }

    [AvaloniaFact]
    public void CustomThemes()
    {
        using var root = new TestRoot();
        var settings = Settings(root, """{"appearance":{"custom_themes":{"Good":{"colors":{"text":"#fff"}},"Broken":"x"}}}""");
        Assert.Equal(["Good"], Theme.CustomThemes(settings).Keys);
        Theme.SaveCustomTheme(settings, Theme.Normalize(JsonNode.Parse("""{"colors":{"text":"#000"}}"""), "New"));
        Assert.Equal(["Good", "New"], Theme.CustomThemes(settings).Keys.Order());
        Assert.Equal("New (2)", Theme.UniqueName(settings, "New"));
        Assert.Equal("Other", Theme.UniqueName(settings, "Other"));
        // Renaming replaces the old entry
        Theme.SaveCustomTheme(settings, Theme.Normalize(JsonNode.Parse("""{"colors":{"text":"#000"}}"""), "Renamed"), "New");
        Assert.Equal(["Good", "Renamed"], Theme.CustomThemes(settings).Keys.Order());
        Theme.DeleteCustomTheme(settings, "Good");
        Assert.Equal(["Renamed"], Theme.CustomThemes(settings).Keys);

        // A custom theme resets to the built-in theme it's closest to
        Theme.SaveCustomTheme(settings, Theme.Normalize(JsonNode.Parse("""{"colors":{"window":"#eeeeee"}}"""), "Bright"));
        Assert.Equal(Theme.BuiltinTheme(Theme.Light).Colors, AppearanceSettings.DefaultColors(Theme.CustomThemes(settings)["Bright"].Colors));
        Assert.Equal(Theme.BuiltinTheme(Theme.Dark).Colors, AppearanceSettings.DefaultColors(Theme.CustomThemes(settings)["Renamed"].Colors));
    }
}
