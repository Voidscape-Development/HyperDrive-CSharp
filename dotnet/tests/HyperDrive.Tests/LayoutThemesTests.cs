using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HyperDrive.Core;
using HyperDrive.Core.Layouts;
using static HyperDrive.Core.Layouts.LayoutThemeSchema;

namespace HyperDrive.Tests;

/// <summary>test_layout_themes.py: checking themes, the CSS exported for the layouts, saving,
/// importing and exporting themes, and the theme in use.</summary>
public sealed class LayoutThemesTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly StateManager _state;
    readonly LayoutThemes _themes;

    public LayoutThemesTests()
    {
        var settings = new SettingsManager(Path.Combine(_dir.Path, "user_data", "settings.json"));
        _state = new StateManager(_dir.Path, settings) { SaveDebounce = TimeSpan.Zero };
        _themes = new LayoutThemes(_dir.Path, _state);
    }

    public void Dispose() => _dir.Dispose();

    static JsonObject Normalize(string json, string? name = null) => LayoutTheme.Normalize(JsonNode.Parse(json), name);

    static void Same(JsonNode? expected, JsonNode? actual) =>
        Assert.True(Json.SameValue(expected, actual), $"{expected?.ToJsonString()} != {actual?.ToJsonString()}");

    string? Exported(string key) => (string?)JsonPath.Get(_state.Get("layout_theme"), key);

    [Fact]
    public void Schema()
    {
        var keys = new HashSet<(string, string)>();
        var normalized = LayoutTheme.Normalize(new JsonObject { ["values"] = DefaultValues() });
        foreach (var section in Default)
        {
            foreach (var field in section.Fields)
            {
                Assert.True(keys.Add((section.Key, field.Key)));
                // Every default is valid for its own field
                Same(field.Default, normalized["values"]![section.Key]![field.Key]);
            }
            // A group's fields are together, so its heading shows once
            var groups = section.Fields.Where(f => f.Group is not null).Select(f => f.Group!).ToList();
            var runs = groups.Where((g, i) => i == 0 || groups[i - 1] != g).ToList();
            Assert.Equal(runs.Count, runs.Distinct().Count());
            // A field enabled by a checkbox: one of its section's
            foreach (var field in section.Fields.Where(f => f.EnabledBy is not null))
                Assert.Equal(FieldType.Checkbox, section.Fields.Single(f => f.Key == field.EnabledBy).Type);
        }
        // Each focus mode has its glow, its own color switch and its color
        var bracket = Default.Single(s => s.Key == "bracket").Fields.Select(f => f.Key).ToHashSet();
        foreach (var mode in new[] { "sets", "rounds", "side", "player", "follow", "tour" })
            foreach (var key in new[] { "focus_glow_{0}", "focus_glow_custom_{0}", "focus_glow_color_{0}" })
                Assert.Contains(string.Format(key, mode), bracket);
    }

    [Fact]
    public void Normalizes()
    {
        foreach (var bad in new[] { "null", "[]", """{"values": "nope"}""", """{"values": null}""" })
            Assert.Throws<InvalidDataException>(() => Normalize(bad));

        // Empty theme: all defaults
        Same(new JsonObject { ["name"] = "x", ["values"] = DefaultValues() }, Normalize("{}", "x"));

        var theme = Normalize("""
            {"name": " Mine ", "values": {
              "general": {"primary_color": "#FF0000", "text_color": "not a color", "border_radius": "12",
                          "font_family": "  Roboto ", "background": "#00ff00", "unknown_field": 1},
              "chip": {"pronouns_display": "yes", "seed_display": false,
                       "background": {"color": "#80112233", "gradient": true, "direction": "sideways"}},
              "bracket": {"score_background": 5},
              "not_a_section": {"a": 1}}}
            """);
        var values = theme["values"]!;
        Assert.Equal("Mine", (string?)theme["name"]);
        Assert.Equal("#ff0000", (string?)values["general"]!["primary_color"]);
        Assert.Equal("#ffffff", (string?)values["general"]!["text_color"]);
        Assert.Equal(12, (int)values["general"]!["border_radius"]!);
        Assert.Equal("Roboto", (string?)values["general"]!["font_family"]);
        // A plain color for a fill
        Same(Fill("#00ff00"), values["general"]!["background"]);
        Assert.False(values["general"]!.AsObject().ContainsKey("unknown_field"));
        Assert.False(values.AsObject().ContainsKey("not_a_section"));
        Assert.True((bool)values["chip"]!["pronouns_display"]!);
        Assert.False((bool)values["chip"]!["seed_display"]!);
        // Alpha is kept; missing and bad parts come from the default
        Same(JsonNode.Parse("""{"color": "#80112233", "color2": "#121212", "gradient": true, "direction": "to right", "position": 50}"""),
            values["chip"]!["background"]);
        Same(DefaultValues()["bracket"]!["score_background"], values["bracket"]!["score_background"]);

        // Out of range numbers are clamped; booleans aren't numbers
        Assert.Equal(64, (int)Normalize("""{"values": {"general": {"border_radius": 1000}}}""")["values"]!["general"]!["border_radius"]!);
        Assert.Equal(0, (int)Normalize("""{"values": {"general": {"border_radius": true}}}""")["values"]!["general"]!["border_radius"]!);
        // Python's int(): truncated, or whole numbers in text
        Assert.Equal(12, (int)Normalize("""{"values": {"general": {"border_radius": 12.9}}}""")["values"]!["general"]!["border_radius"]!);
        Assert.Equal(0, (int)Normalize("""{"values": {"general": {"border_radius": "12.5"}}}""")["values"]!["general"]!["border_radius"]!);
        // Colors as Qt reads them
        Assert.Equal("#ff0000", ThemeColor.Parse("red")?.Name);
        Assert.Equal("#00000000", ThemeColor.Parse("transparent")?.Name);
        Assert.Equal("#aabbcc", ThemeColor.Parse("#abc")?.Name);
        Assert.Null(ThemeColor.Parse("ff0000"));
        Assert.Null(ThemeColor.Parse("#12345"));
    }

    [Fact]
    public void Css()
    {
        var theme = Normalize("""
            {"name": "t", "values": {
              "general": {"font_family": "Bad\"Font", "border_radius": 4},
              "chip": {"text_color": "#80ff0000",
                       "background": {"color": "#000000", "color2": "#ffffff", "gradient": true, "direction": "to bottom"}}}}
            """);
        var css = LayoutTheme.CssVariables(theme);
        Assert.Equal("#ffb800", (string?)css["--general-primary-color"]);
        Assert.Equal("4px", (string?)css["--general-border-radius"]);
        Assert.Equal("\"BadFont\"", (string?)css["--general-font-family"]);
        Assert.Equal("rgba(255, 0, 0, 0.502)", (string?)css["--chip-text-color"]);
        Assert.Equal("linear-gradient(to bottom, #000000, #ffffff)", (string?)css["--chip-background"]);

        // Where the colors meet: a color hint, none for an even blend
        (JsonNode Fill, string Css) Gradient(JsonNode? position)
        {
            var fill = Fill("#000000", "#ffffff", true, "to right");
            fill["position"] = position;
            var theme = LayoutTheme.Normalize(new JsonObject { ["name"] = "x", ["values"] = new JsonObject { ["chip"] = new JsonObject { ["background"] = fill } } });
            return (theme["values"]!["chip"]!["background"]!, (string)LayoutTheme.CssVariables(theme)["--chip-background"]!);
        }
        var (fill30, css30) = Gradient(30);
        Same(Fill("#000000", "#ffffff", true, position: 30), fill30);
        Assert.Equal("linear-gradient(to right, #000000, 30%, #ffffff)", css30);
        Assert.Equal("linear-gradient(to right, #000000, #ffffff)", Gradient(50).Css);
        // Out of range, not a number or missing (themes from before it)
        Assert.Equal(100, (int)Gradient(150).Fill["position"]!);
        Assert.Equal(0, (int)Gradient(-5).Fill["position"]!);
        Assert.Equal(13, (int)Gradient(12.6).Fill["position"]!);
        foreach (var bad in new JsonNode?[] { "30", true, null })
            Assert.Equal(50, (int)Gradient(bad).Fill["position"]!);
        Assert.Equal(50, (int)Normalize("""{"name": "x", "values": {"chip": {"background": {"color": "#000000", "color2": "#ffffff", "gradient": true, "direction": "to top"}}}}""")
            ["values"]!["chip"]!["background"]!["position"]!);
        Assert.Equal("#26272c", (string?)css["--bracket-score-background"]);
        Assert.Equal("rgba(0, 0, 0, 0.0)", (string?)css["--bracket-sponsor-background"]);
        // Toggles aren't CSS
        Assert.False(css.ContainsKey("--chip-pronouns-display"));
        Assert.Equal("inherit", (string?)LayoutTheme.CssVariables(Normalize("{}"))["--general-font-family"]);

        var exported = LayoutTheme.StateExport(theme);
        Assert.Equal("t", (string?)exported["name"]);
        Assert.True((bool)exported["values"]!["chip"]!["pronouns_display"]!);
        var stylesheet = (string)exported["stylesheet"]!;
        Assert.StartsWith(":root {\n", stylesheet);
        Assert.Contains("  --chip-background: linear-gradient(to bottom, #000000, #ffffff);\n", stylesheet);

        // The custom properties ApplyLayoutTheme() in layout/include/globals.js maps onto the layouts' own
        var defaults = LayoutTheme.CssVariables(Normalize("{}"));
        foreach (var key in new[]
        {
            "--general-text-color", "--general-background", "--general-border-radius", "--general-chip-radius",
            "--general-primary-color", "--general-secondary-color", "--teams-team1-color", "--teams-team2-color",
            "--teams-team1-score-color", "--teams-team2-score-color", "--chip-text-color", "--chip-background",
            "--bracket-score-background", "--bracket-sponsor-background", "--bracket-winner-color", "--bracket-lines-color",
            "--stage-strike-striked-color", "--stage-strike-selected-color", "--versus-team1-sponsor-color", "--versus-team2-sponsor-color",
        })
            Assert.True(defaults.ContainsKey(key), key);
        Assert.Equal("rgba(0, 0, 0, 0.69)", (string?)defaults["--stage-strike-striked-color"]);
    }

    [Fact]
    public void LayoutDefaults()
    {
        var values = DefaultValues();
        // The default theme leaves the layouts' own colors alone...
        Assert.False((bool)values["general"]!["apply_colors"]!);
        Assert.False((bool)values["versus"]!["custom_sponsor_colors"]!);
        // ...and its display options show everything, as the layouts do
        Assert.Equal("layout", (string?)values["general"]!["text_case"]);
        Same(JsonNode.Parse("""{"enabled": true, "speed": 100}"""), values["animation"]);
        Assert.All(values["chip"]!.AsObject().Where(p => p.Key.EndsWith("_display")), p => Assert.True((bool)p.Value!));

        // Its colors are the layouts' own (main.css), so turning "Use this theme's colors" on doesn't
        // change the look, and they change together
        var root = Regex.Match(File.ReadAllText(Path.Combine(Repo.Root, "layout", "main.css")), @":root \{(.*?)\n\}", RegexOptions.Singleline).Groups[1].Value;
        var tokens = Regex.Matches(root, @"(--[a-z0-9-]+):\s*(#[0-9a-f]{6});").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        foreach (var (token, section, field) in new[]
        {
            ("--accent-color", "general", "primary_color"), ("--accent-secondary-color", "general", "secondary_color"),
            ("--text-color", "general", "text_color"), ("--p1-score-bg-color", "teams", "team1_color"),
            ("--p2-score-bg-color", "teams", "team2_color"), ("--bracket-score-bg", "bracket", "score_background"),
        })
        {
            var value = values[section]![field]!;
            Assert.Equal(tokens[token], (string?)(value is JsonObject fill ? fill["color"] : value));
        }
        Assert.Equal(tokens["--accent-color"], (string?)values["bracket"]!["winner_color"]);

        var theme = Normalize("""{"values": {"general": {"text_case": "shouting"}, "animation": {"speed": 1000}, "standings": {"highlight_top": -3}}}""")["values"]!;
        Assert.Equal("layout", (string?)theme["general"]!["text_case"]);
        Assert.Equal(400, (int)theme["animation"]!["speed"]!);
        Assert.Equal(0, (int)theme["standings"]!["highlight_top"]!);
    }

    [Fact]
    public void ImportExport()
    {
        var path = Path.Combine(_dir.Path, "Shared.json");
        var theme = Normalize("""{"name": "Shared", "values": {"general": {"primary_color": "#123456"}}}""");
        LayoutTheme.Export(theme, path);
        var text = File.ReadAllText(path);
        Assert.Equal(1, (int)JsonNode.Parse(text)!["hyperdrive_layout_theme"]!);
        // json.dump(indent=2)
        Assert.StartsWith("{\n  \"hyperdrive_layout_theme\": 1,\n  \"name\": \"Shared\",\n  \"values\": {\n    \"general\": {\n      \"apply_colors\": false,"
            .Replace("\n", Environment.NewLine), text);
        Same(theme, LayoutTheme.Import(path));

        // Non-ASCII is escaped, as Python writes it, and read back
        var accents = Normalize("""{"name": "Café ✨"}""");
        LayoutTheme.Export(accents, path);
        Assert.Contains("\"name\": \"Caf\\u00e9 \\u2728\"", File.ReadAllText(path));
        Assert.Equal("Café ✨", (string?)LayoutTheme.Import(path)["name"]);

        // No name: the file's
        File.WriteAllText(path, """{"hyperdrive_layout_theme": 1, "values": {}}""");
        Assert.Equal("Shared", (string?)LayoutTheme.Import(path)["name"]);
        // Files exported before the rename have the old key
        File.WriteAllText(path, """{"tsh_layout_theme": 1, "values": {}}""");
        Assert.Equal("Shared", (string?)LayoutTheme.Import(path)["name"]);

        foreach (var content in new[] { "{}", "not json", """{"values": {}}""" })
        {
            File.WriteAllText(path, content);
            Assert.Throws<InvalidDataException>(() => LayoutTheme.Import(path));
        }
        Assert.Throws<InvalidDataException>(() => LayoutTheme.Import(Path.Combine(_dir.Path, "missing.json")));
    }

    [Fact]
    public void Manager()
    {
        var path = Path.Combine(_dir.Path, "user_data", "layout_themes.json");
        _themes.Load(path);
        Assert.Equal(DefaultTheme, _themes.ActiveName());
        Same(DefaultValues(), _themes.Active()["values"]);
        Assert.Empty(_themes.UserThemes());

        _themes.ExportToState();
        Assert.Equal("Default", Exported("name"));

        // The default theme can't be overwritten
        foreach (var name in new[] { "", DefaultTheme })
            Assert.Throws<InvalidDataException>(() => _themes.SaveTheme(new JsonObject { ["name"] = name, ["values"] = new JsonObject() }));

        _themes.SaveTheme(Normalize("""{"name": "Mine", "values": {"general": {"primary_color": "#111111"}}}"""));
        Assert.Equal("Mine (2)", _themes.UniqueName("Mine"));
        Assert.Equal("Default (2)", _themes.UniqueName("Default"));
        // Saving a theme that isn't in use doesn't change the layouts
        Assert.Equal("Default", Exported("name"));

        _themes.SetActive("Mine");
        Assert.Equal("Mine", Exported("name"));
        Assert.Equal("#111111", Exported("css.--general-primary-color"));

        // Edits to the theme in use go straight to the layouts
        _themes.SaveTheme(Normalize("""{"name": "Mine", "values": {"general": {"primary_color": "#222222"}}}"""));
        Assert.Equal("#222222", Exported("css.--general-primary-color"));

        // Kept in the file, as orjson writes it
        var saved = File.ReadAllText(path);
        Assert.StartsWith("{\n  \"active\": \"Mine\",\n  \"themes\": {\n    \"Mine\": {\n      \"values\": {\n        \"general\": {\n          \"apply_colors\": false,", saved);
        _themes.Load(path);
        Assert.Equal("Mine", _themes.ActiveName());
        Assert.Equal("#222222", (string?)_themes.Active()["values"]!["general"]!["primary_color"]);

        // Renaming the theme in use keeps it in use
        var renamed = _themes.Active();
        renamed["name"] = "Renamed";
        _themes.SaveTheme(renamed, "Mine");
        Assert.Equal("Renamed", _themes.ActiveName());
        Assert.Equal(["Renamed"], _themes.UserThemes().Keys);
        Assert.Equal("Renamed", Exported("name"));

        // Unknown themes fall back to the default
        _themes.SetActive("Nope");
        Assert.Equal(DefaultTheme, _themes.ActiveName());

        _themes.SetActive("Renamed");
        _themes.DeleteTheme("Renamed");
        Assert.Equal(DefaultTheme, _themes.ActiveName());
        Assert.Equal("Default", Exported("name"));

        // A broken file means no user themes, not a crash
        File.WriteAllText(path, "[1, 2");
        _themes.Load(path);
        Assert.Empty(_themes.UserThemes());
        File.WriteAllText(path, """{"active": "x", "themes": {"x": {"values": "bad"}, "y": {"values": {}}}}""");
        _themes.Load(path);
        Assert.Equal(["y"], _themes.UserThemes().Keys);
        Assert.Equal(DefaultTheme, _themes.ActiveName());
        // Themes that weren't changed are written back as they were
        _themes.SaveTheme(Normalize("""{"name": "z"}"""));
        Assert.Equal("bad", (string?)JsonNode.Parse(File.ReadAllText(path))!["themes"]!["x"]!["values"]);
    }

    [Fact]
    public void ApplyColorsFieldsMatchGlobals()
    {
        // The fields the theme window says need "apply_colors" are the ones globals.js only sends with it on
        var fields = Default.SelectMany(s => s.Fields.Select(f => (s.Key, f.Key))).ToHashSet();
        Assert.Subset(fields, ApplyColorsFields);
        var globals = File.ReadAllText(Path.Combine(Repo.Root, "layout", "include", "globals.js"));
        var block = Regex.Match(globals, @"const THEME_COLORS = \{(.*?)\};", RegexOptions.Singleline).Groups[1].Value;
        var sent = Regex.Matches(block, "\"--[a-z0-9-]+\":\\s*\"(--[a-z0-9-]+)\"").Select(m => m.Groups[1].Value);
        var css = fields.ToDictionary(f => $"--{f.Item1}-{f.Item2}".Replace('_', '-'));
        var gated = sent.Select(p => css[p]).ToHashSet();
        // Also behind apply_colors there: the background and the sponsor colors
        gated.UnionWith([("general", "background"), ("versus", "custom_sponsor_colors"), ("versus", "team1_sponsor_color"), ("versus", "team2_sponsor_color")]);
        Assert.True(gated.SetEquals(ApplyColorsFields));
    }

    [Fact]
    public void BuiltinThemes()
    {
        var builtinValues = BuiltinValues();
        Assert.Equal(builtinValues.Select(p => p.Key), BuiltinThemeNames().Select(b => b.Name));
        var schema = Default.ToDictionary(s => s.Key, s => s.Fields.ToDictionary(f => f.Key));
        var defaults = DefaultValues();
        var fonts = Regex.Matches(File.ReadAllText(Path.Combine(Repo.Root, "layout", "main.css")), "font-family:\\s*\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value).ToHashSet();

        foreach (var (name, values) in builtinValues)
        {
            var theme = _themes.BuiltinTheme(name);
            Assert.Equal(name, (string?)theme["name"]);
            foreach (var (sectionKey, fields) in values!.AsObject())
                foreach (var (fieldKey, value) in fields!.AsObject())
                {
                    // Every value is valid, so none was replaced by its default
                    Assert.True(schema[sectionKey].ContainsKey(fieldKey), $"{name} {fieldKey}");
                    Same(value, theme["values"]![sectionKey]![fieldKey]);
                    // They change the look only
                    Assert.True(schema[sectionKey][fieldKey].Type != FieldType.Checkbox || fieldKey is "apply_colors" or "text_outline");
                }
            Assert.True((bool)theme["values"]!["general"]!["apply_colors"]!);
            // What isn't set is the default
            foreach (var (sectionKey, fields) in defaults)
                foreach (var (fieldKey, value) in fields!.AsObject())
                    if (values[sectionKey]?[fieldKey] is null)
                        Same(value, theme["values"]![sectionKey]![fieldKey]);
            // The layouts can load the font
            var font = (string)theme["values"]!["general"]!["font_family"]!;
            Assert.True(font == "" || fonts.Contains(font), font);
        }

        var path = Path.Combine(_dir.Path, "user_data", "layout_themes.json");
        _themes.Load(path);
        Assert.Equal([DefaultTheme, .. builtinValues.Select(p => p.Key)], LayoutThemes.BuiltinNames());

        var neon = BuiltinPrefix + "esports_neon";
        Assert.True(LayoutThemes.IsBuiltin(neon));
        _themes.SetActive(neon);
        Assert.Equal(neon, _themes.ActiveName());
        Assert.Equal("Esports Neon", Exported("name"));
        Assert.Equal("#00e5ff", Exported("css.--general-primary-color"));
        // Kept in the file, but not as a user theme
        _themes.Load(path);
        Assert.Equal(neon, _themes.ActiveName());
        Assert.Empty(_themes.UserThemes());

        // Built-in themes can't be overwritten, and their names are taken
        foreach (var taken in new[] { neon, BuiltinPrefix + "new" })
            Assert.Throws<InvalidDataException>(() => _themes.SaveTheme(new JsonObject { ["name"] = taken, ["values"] = new JsonObject() }));
        Assert.Equal("Esports Neon (2)", _themes.UniqueName("Esports Neon"));

        // A file edited by hand can't sneak a user theme in under a built-in name
        File.WriteAllText(path, new JsonObject { ["active"] = neon, ["themes"] = new JsonObject { [neon] = new JsonObject { ["values"] = new JsonObject() } } }.ToJsonString());
        _themes.Load(path);
        Assert.Empty(_themes.UserThemes());
        Assert.Equal("#00e5ff", (string?)_themes.Active()["values"]!["general"]!["primary_color"]);
    }
}
