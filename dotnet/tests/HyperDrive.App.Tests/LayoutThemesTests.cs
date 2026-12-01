using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperDrive.App.Services;
using HyperDrive.App.Windows;
using HyperDrive.Core;
using HyperDrive.Core.Layouts;
using static HyperDrive.Core.Layouts.LayoutThemeSchema;
using HyperDrive.App.Controls;

namespace HyperDrive.App.Tests;

/// <summary>The layout themes window (LayoutThemeWindow.py, LayoutThemePreview.py): editing a
/// built-in theme makes a copy, the changed dots and resets, the search, the options that need
/// others, pointing the preview at an option, and managing themes. The themes themselves are
/// tested in HyperDrive.Tests (test_layout_themes.py).</summary>
public class LayoutThemesTests
{
    static LayoutThemesTests() => Theming.Icon.Folder = Path.Combine(TestRoot.Repo, "assets", "icons");

    /// <summary>The program folder, with a layout folder of its own.</summary>
    static TestRoot Root()
    {
        var root = new TestRoot();
        var layout = Path.Combine(root.Path, "layout");
        Directory.Delete(layout);
        Directory.CreateDirectory(layout);
        return root;
    }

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

    static (AppServices App, LayoutThemeWindow Window) Open(TestRoot root)
    {
        var app = root.Services();
        var window = new LayoutThemeWindow(app, AppWindows.LayoutThemes(app));
        window.Show();
        Settle();
        return (app, window);
    }

    static string? Exported(AppServices app, string key) => (string?)JsonPath.Get(app.State.Get("layout_theme"), key);

    static JsonNode Saved(TestRoot root) => JsonNode.Parse(File.ReadAllText(Path.Combine(root.Path, "user_data", "layout_themes.json")))!;

    static List<string> CardNames(LayoutThemeWindow window) => window.ThemeCards.Select(c => c.ThemeName).ToList();

    static TabControl Tabs(LayoutThemeWindow window) => window.FindControl<TabControl>("Tabs")!;

    static string? PreviewKind(LayoutThemeWindow window) => (string?)(window.FindControl<ComboBox>("PreviewKind")!.SelectedItem as ComboBoxItem)?.Tag;

    [AvaloniaFact]
    public void EditingABuiltinThemeMakesACopy()
    {
        using var root = Root();
        var (app, window) = Open(root);
        // The theme in use goes to the layouts as soon as the themes are loaded
        Assert.Equal("Default", Exported(app, "name"));
        Assert.Equal([DefaultTheme, .. BuiltinThemeNames().Select(b => b.Name)], CardNames(window));
        Assert.True(window.BuiltinBanner.IsVisible);
        Assert.True(window.FindControl<Border>("BuiltinBadge")!.IsVisible);
        Assert.False(window.FindControl<Button>("DeleteButton")!.IsVisible);
        Assert.Equal("Default", window.FindControl<TextBlock>("NameLabel")!.Text);
        Assert.Equal(["General", "Animations", "Teams", "Player chips", "Bracket", "Standings", "Stage strike", "Stream queue", "Versus"],
            Tabs(window).Items.OfType<TabItem>().Select(t => (string)t.Header!));
        Assert.True(File.Exists(Screenshot(window, "layout-themes-default")));

        // Changing a built-in theme's option: the user's own copy, in use
        var primary = (ColorButton)window.Editors[("general", "primary_color")].Control;
        Assert.Equal("#ffb800", primary.Color);
        Assert.False(window.ShowsChanged("general", "primary_color"));
        primary.SetColor("#FF0000");
        Assert.Equal("Default (custom)", AppWindows.LayoutThemes(app).ActiveName());
        Assert.True(window.CopiedBanner.IsVisible);
        Assert.Equal("Made your own copy, \"Default (custom)\"", window.CopiedBanner.Title);
        Assert.False(window.BuiltinBanner.IsVisible);
        Assert.True(window.ShowsChanged("general", "primary_color"));
        Assert.Equal(["Default (custom)", DefaultTheme], CardNames(window).Take(2));
        // Saved and sent to the layouts shortly
        window.SaveEdits();
        Assert.Equal("#ff0000", (string?)Saved(root)["themes"]!["Default (custom)"]!["values"]!["general"]!["primary_color"]);
        Assert.Equal("Default (custom)", (string?)Saved(root)["active"]);
        Assert.Equal("#ff0000", Exported(app, "css.--general-primary-color"));
        Assert.Equal("Default (custom)", Exported(app, "name"));

        // Further edits go to the copy, and the default comes back with the reset button
        var radius = (NumericUpDown)window.Editors[("general", "border_radius")].Control;
        radius.Value = 12;
        window.Reset("general", [AppWindows.LayoutThemes(app).Schema[0].Fields.Single(f => f.Key == "primary_color")]);
        Assert.Equal("#ffb800", primary.Color);
        Assert.False(window.ShowsChanged("general", "primary_color"));
        window.SaveEdits();
        Assert.Equal("12px", Exported(app, "css.--general-border-radius"));
        Assert.Equal("#ffb800", Exported(app, "css.--general-primary-color"));
        Assert.Single(AppWindows.LayoutThemes(app).UserThemes());

        // Undo: back to the built-in theme, and no copy
        window.UndoCopy();
        Assert.Equal(DefaultTheme, AppWindows.LayoutThemes(app).ActiveName());
        Assert.Empty(AppWindows.LayoutThemes(app).UserThemes());
        Assert.False(window.CopiedBanner.IsVisible);
        Assert.Equal("Default", Exported(app, "name"));
        Assert.Equal(0m, radius.Value);
        window.Close();
    }

    [AvaloniaFact]
    public void OptionsFollowTheirSwitches()
    {
        using var root = Root();
        var (app, window) = Open(root);
        window.SelectTheme(BuiltinPrefix + "esports_neon");
        Assert.Equal("Esports Neon", Exported(app, "name"));
        Assert.True(window.ThemeCards.Single(c => c.ThemeName == BuiltinPrefix + "esports_neon").IsChecked);
        var applyColors = (ToggleSwitch)window.Editors[("general", "apply_colors")].Control;
        Assert.True(applyColors.IsChecked);
        Assert.Equal("#00e5ff", ((ColorButton)window.Editors[("general", "primary_color")].Control).Color);
        Assert.True(((FillEditor)window.Editors[("general", "background")].Control).Second.IsVisible);

        // Sponsor colors only while they're custom; a glow's own color only while it's picked
        Tabs(window).SelectedIndex = 8;
        Settle();
        Assert.Equal("versus", PreviewKind(window));
        var sponsor = window.Editors[("versus", "team1_sponsor_color")].Control;
        Assert.False(sponsor.IsEffectivelyEnabled);
        ((ToggleSwitch)window.Editors[("versus", "custom_sponsor_colors")].Control).IsChecked = true;
        Assert.True(sponsor.IsEffectivelyEnabled);
        Assert.Equal("Esports Neon (custom)", AppWindows.LayoutThemes(app).ActiveName());
        var glowColor = window.Editors[("bracket", "focus_glow_color_rounds")].Control;
        Assert.False(glowColor.IsVisible);
        ((ComboBox)window.Editors[("bracket", "focus_glow_custom_rounds")].Control).SelectedIndex = 1;
        Assert.True(glowColor.IsVisible);
        Assert.True(window.ShowsChanged("bracket", "focus_glow_color_rounds"));

        // The colors off: the options that need them say so
        applyColors.IsChecked = false;
        window.SaveEdits();
        Assert.False((bool)Saved(root)["themes"]!["Esports Neon (custom)"]!["values"]!["general"]!["apply_colors"]!);
        Tabs(window).SelectedIndex = 0;
        Settle();
        var general = window.Editors[("general", "primary_color")].Control.FindAncestorOfType<SettingRow>()!;
        Assert.Equal(0.5, general.Label.Opacity);
        Assert.True(File.Exists(Screenshot(window, "layout-themes-colors-off")));
        window.Close();
    }

    [AvaloniaFact]
    public void SearchLeavesWhatMatches()
    {
        using var root = Root();
        var (_, window) = Open(root);
        var search = window.FindControl<TextBox>("Search")!;
        search.Text = "glow round";
        Settle();
        var tabs = Tabs(window).Items.OfType<TabItem>().ToList();
        Assert.Equal(["Bracket"], tabs.Where(t => t.IsEnabled).Select(t => (string)t.Header!));
        Assert.Equal(4, Tabs(window).SelectedIndex);
        Assert.False(window.Editors[("bracket", "focus_color")].Control.FindAncestorOfType<SettingRow>()!.IsVisible);
        Assert.True(window.Editors[("bracket", "focus_glow_rounds")].Control.IsVisible);
        Assert.False(window.Editors[("bracket", "focus_glow_sets")].Control.IsVisible);
        Assert.True(File.Exists(Screenshot(window, "layout-themes-search")));

        search.Text = "";
        Settle();
        Assert.All(tabs, t => Assert.True(t.IsEnabled));
        Assert.True(window.Editors[("bracket", "focus_glow_sets")].Control.IsVisible);
        // The glow's own color stays hidden while it isn't picked
        Assert.False(window.Editors[("bracket", "focus_glow_color_sets")].Control.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void PreviewPointsAtAnOption()
    {
        using var root = Root();
        var (app, window) = Open(root);
        window.SelectTheme(BuiltinPrefix + "classic_broadcast");
        var preview = window.Preview;
        Assert.Equal(LayoutThemePreview.Scoreboard, preview.Kind);
        Assert.Equal([LayoutThemePreview.StageStrike], preview.KindsShowing(["stage_strike.striked_color"]));
        Assert.Equal([LayoutThemePreview.Bracket], preview.KindsShowing(["bracket.focus_glow_tour"]));
        Assert.Empty(preview.KindsShowing(["animation.speed"]));

        // An option the scoreboard doesn't draw: the preview that does, until the mouse leaves
        var schema = AppWindows.LayoutThemes(app).Schema;
        ThemeField Field(string section, string key) => schema.Single(s => s.Key == section).Fields.Single(f => f.Key == key);
        var striked = window.Editors[("stage_strike", "striked_color")].Control;
        window.PointAt(striked, "stage_strike", [Field("stage_strike", "striked_color")]);
        Settle();
        Assert.Equal(LayoutThemePreview.StageStrike, preview.Kind);
        Assert.Equal(LayoutThemePreview.StageStrike, PreviewKind(window));
        Assert.Equal(2, preview.Marks.Count);
        Assert.True(File.Exists(Screenshot(window, "layout-themes-pointing")));
        window.StopPointing(striked);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (preview.Kind != LayoutThemePreview.Scoreboard && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert.Equal(LayoutThemePreview.Scoreboard, preview.Kind);
        Assert.Equal(LayoutThemePreview.Scoreboard, PreviewKind(window));

        // Something the preview doesn't draw says so
        var speed = window.Editors[("animation", "speed")].Control;
        window.PointAt(speed, "animation", [Field("animation", "speed")]);
        Settle();
        Assert.Empty(preview.Marks);
        Assert.True(File.Exists(Screenshot(window, "layout-themes-not-shown")));
        window.StopPointing(speed);

        // Turned off: nothing is pointed at, and that's kept
        window.FindControl<CheckBox>("HighlightCheck")!.IsChecked = false;
        window.PointAt(striked, "stage_strike", [Field("stage_strike", "striked_color")]);
        Assert.Equal(LayoutThemePreview.Scoreboard, preview.Kind);
        Assert.False(app.Settings.Get(LayoutThemeWindow.HighlightSetting, true));

        // Every kind, picked by hand
        foreach (var (kind, _) in LayoutThemePreview.KindLabels())
        {
            window.FindControl<ComboBox>("PreviewKind")!.SelectedItem = window.FindControl<ComboBox>("PreviewKind")!.Items.OfType<ComboBoxItem>().Single(i => (string?)i.Tag == kind);
            Assert.Equal(kind, preview.Kind);
            Assert.Single(window.ThumbnailPreviews, t => t.Selected);
            Assert.True(window.ThumbnailPreviews.Single(t => t.Selected).Kind == kind);
            Assert.True(File.Exists(Screenshot(window, $"layout-themes-preview-{kind}")));
        }
        window.Close();
    }

    [AvaloniaFact]
    public async Task ManagesThemes()
    {
        using var root = Root();
        var (app, window) = Open(root);
        var themes = AppWindows.LayoutThemes(app);
        window.SelectTheme(BuiltinPrefix + "daytime");

        window.NewTheme("Mine");
        Assert.Equal("Mine", themes.ActiveName());
        Assert.Equal("#2563eb", Exported(app, "css.--general-primary-color"));
        Assert.True(window.FindControl<Button>("DeleteButton")!.IsVisible);
        Assert.False(window.BuiltinBanner.IsVisible);
        window.NewTheme("Mine");
        Assert.Equal("Mine (2)", themes.ActiveName());
        Assert.Equal(["Mine", "Mine (2)"], CardNames(window).Take(2));

        window.Rename("Ours");
        Assert.Equal("Ours", themes.ActiveName());
        Assert.Equal(["Mine", "Ours"], themes.UserThemes().Keys);

        // Exported with its name, and imported under a free one
        var file = Path.Combine(root.Path, "shared");
        await window.Export(file);
        Assert.Equal("Ours", (string?)JsonNode.Parse(File.ReadAllText(file + ".json"))!["name"]);
        await window.Import(file + ".json");
        Assert.Equal("Ours (2)", themes.ActiveName());
        Assert.True(File.Exists(Screenshot(window, "layout-themes-user-themes")));

        window.Delete("Ours (2)");
        Assert.Equal(DefaultTheme, themes.ActiveName());
        Assert.Equal(["Mine", "Ours"], themes.UserThemes().Keys);
        Assert.Equal(["Mine", "Ours"], (Saved(root)["themes"]!.AsObject()).Select(p => p.Key));
        window.Close();
    }

    [AvaloniaFact]
    public void Light()
    {
        using var root = Root();
        var app = root.Services(s => s.Set("appearance.theme", "light"));
        var window = new LayoutThemeWindow(app, AppWindows.LayoutThemes(app));
        window.Show();
        window.SelectTheme(BuiltinPrefix + "esports_neon");
        Tabs(window).SelectedIndex = 4;
        Assert.True(File.Exists(Screenshot(window, "layout-themes-light")));
        window.Close();
    }
}
