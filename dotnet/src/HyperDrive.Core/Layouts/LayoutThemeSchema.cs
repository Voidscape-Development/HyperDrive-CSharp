using System.Text.Json.Nodes;

namespace HyperDrive.Core.Layouts;

public enum FieldType { Checkbox, Color, Fill, Dropdown, Number, Font, Text }

/// <summary>One option of a layout theme (LayoutThemes.py's Field).</summary>
public sealed class ThemeField(string key, string label, FieldType type, JsonNode @default)
{
    public string Key { get; } = key;
    public string Label { get; } = label;
    public FieldType Type { get; } = type;
    /// <summary>A copy of the default, every time.</summary>
    public JsonNode Default => @default.DeepClone();
    /// <summary>Dropdown: (value, label).</summary>
    public IReadOnlyList<(string Value, string Label)> Options { get; init; } = [];
    public int Minimum { get; init; }
    public int Maximum { get; init; } = 100;
    public string Suffix { get; init; } = "";
    public string? Tooltip { get; init; }
    /// <summary>Key of a checkbox of the same section: the field is only editable (and only used)
    /// while it's on.</summary>
    public string? EnabledBy { get; init; }
    /// <summary>A heading the editor shows over this field and the ones after it with the same group.</summary>
    public string? Group { get; init; }
}

public sealed record ThemeSection(string Key, string Label, IReadOnlyList<ThemeField> Fields);

/// <summary>Everything a layout theme sets (LayoutThemeSchema()), and the built-in themes. Adding a
/// field here is all it takes for it to be editable, saved in themes and exported.</summary>
public static class LayoutThemeSchema
{
    public const string DefaultTheme = "default";
    /// <summary>The other built-in themes' names in the file start with this, so they can't clash
    /// with a user theme's.</summary>
    public const string BuiltinPrefix = "builtin:";
    /// <summary>Where a gradient's two colors meet half and half, in % from the first color's side.</summary>
    public const int DefaultGradientPosition = 50;

    public static readonly string[] GradientDirections =
        ["to top left", "to top", "to top right", "to left", "to right", "to bottom left", "to bottom", "to bottom right"];

    /// <summary>The schema with its labels untranslated, for what only needs its keys and defaults.</summary>
    public static readonly IReadOnlyList<ThemeSection> Default = Sections();

    public static JsonObject Fill(string color, string? color2 = null, bool gradient = false, string direction = "to right", int? position = null) => new()
    {
        ["color"] = color, ["color2"] = color2 ?? color, ["gradient"] = gradient, ["direction"] = direction,
        ["position"] = position ?? DefaultGradientPosition,
    };

    public static IEnumerable<(string Value, string Label)> GradientDirectionLabels(Func<string, string>? tr = null)
    {
        tr ??= t => t;
        string[] labels = ["Up and left", "Up", "Up and right", "Left", "Right", "Down and left", "Down", "Down and right"];
        return GradientDirections.Zip(labels, (d, l) => (d, tr(l)));
    }

    /// <summary>The bracket section's focus glow options: for each focus mode, the glow on or off,
    /// and its own color instead of the focus highlight.</summary>
    static IEnumerable<ThemeField> FocusGlowFields(Func<string, string> tr)
    {
        foreach (var (mode, name) in new[]
        {
            ("sets", "Focus glow: selection (Ctrl+click)"), ("rounds", "Focus glow: round mode"),
            ("side", "Focus glow: winners/losers side"), ("player", "Focus glow: player's run"),
            ("follow", "Focus glow: followed set"), ("tour", "Focus glow: tour"),
        })
        {
            var group = tr(name);
            yield return new($"focus_glow_{mode}", tr("Glow"), FieldType.Checkbox, true)
            {
                Tooltip = tr("The outline and glow around the sets the bracket focus layout zooms to, and their lines, in this focus mode"),
                Group = group,
            };
            yield return new($"focus_glow_custom_{mode}", tr("Own color"), FieldType.Checkbox, false)
            { Tooltip = tr("Off: the glow takes the focus highlight color"), Group = group };
            yield return new($"focus_glow_color_{mode}", tr("Color"), FieldType.Color, "#ffb800")
            { EnabledBy = $"focus_glow_custom_{mode}", Group = group };
        }
    }

    /// <summary>The sections, with their labels translated by tr ("layout_themes" context).</summary>
    public static IReadOnlyList<ThemeSection> Sections(Func<string, string>? tr = null)
    {
        tr ??= t => t;
        ThemeField Check(string key, string label, bool value, string? tooltip = null) =>
            new(key, tr(label), FieldType.Checkbox, value) { Tooltip = tooltip is null ? null : tr(tooltip) };
        ThemeField Color(string key, string label, string value, string? tooltip = null) =>
            new(key, tr(label), FieldType.Color, value) { Tooltip = tooltip is null ? null : tr(tooltip) };
        ThemeField Number(string key, string label, int value, int min, int max, string suffix = "", string? tooltip = null) =>
            new(key, tr(label), FieldType.Number, value) { Minimum = min, Maximum = max, Suffix = suffix, Tooltip = tooltip is null ? null : tr(tooltip) };
        ThemeField FillField(string key, string label, JsonObject value) => new(key, tr(label), FieldType.Fill, value);

        // Colors, fonts and shapes only reach the layouts with "apply_colors" on, so the default
        // theme leaves every layout looking as it was made. Display options and animations always
        // apply (their defaults change nothing).
        return
        [
            new("general", tr("General"),
            [
                Check("apply_colors", "Use this theme's colors in layouts", false,
                    "Off: layouts keep their own colors and corners, and only this theme's display options, font and animations apply"),
                Color("primary_color", "Primary color", "#ffb800", "Highlights: winners, the current set, the selected stage"),
                Color("secondary_color", "Secondary color", "#121212", "Headers and labels behind the primary color"),
                Color("text_color", "Text color", "#ffffff"),
                FillField("background", "Background", Fill("#121212")),
                new("font_family", tr("Font"), FieldType.Font, "") { Tooltip = tr("Leave empty to use each layout's own font") },
                new("text_case", tr("Text case"), FieldType.Dropdown, "layout")
                {
                    Options = [("layout", tr("Layout default")), ("uppercase", tr("UPPERCASE")), ("none", tr("As typed"))],
                },
                Check("text_outline", "Text outline", true, "The thin contrasting outline around all text"),
                Number("border_radius", "Corner roundness", 0, 0, 64, "px"),
                Number("chip_radius", "Small corner roundness", 5, 0, 64, "px", "Badges, seeds and other small boxes"),
            ]),
            new("animation", tr("Animations"),
            [
                Check("enabled", "Animate changes", true, "Off: layouts change instantly, without fades or slides"),
                Number("speed", "Animation speed", 100, 25, 400, "%", "Higher is faster"),
            ]),
            new("teams", tr("Teams"),
            [
                Color("team1_color", "Team 1 color", "#e53935", "Used where a layout has no scoreboard team color, e.g. brackets and top 8"),
                Color("team2_color", "Team 2 color", "#1e88e5"),
                Color("team1_score_color", "Team 1 score text", "#ffffff"),
                Color("team2_score_color", "Team 2 score text", "#ffffff"),
            ]),
            new("chip", tr("Player chips"),
            [
                Check("pronouns_display", "Display player pronouns", true),
                Check("seed_display", "Display player seed number", true),
                Check("social_media_display", "Display player social media", true),
                Check("country_flag_display", "Display player country flag", true),
                Check("state_flag_display", "Display player state flag", true),
                Check("avatar_display", "Display player avatar", true),
                Check("losers_display", "Display losers [L] badge", true),
                Color("text_color", "Text color", "#ffffff"),
                FillField("background", "Background", Fill("#121212")),
            ]),
            new("bracket", tr("Bracket"),
            [
                Check("avatar_display", "Display player avatar", true),
                Check("character_display", "Display player character", true),
                Check("country_flag_display", "Display player country flag", true),
                Check("state_flag_display", "Display player state flag", true),
                Check("seed_display", "Display player seed number", true),
                Check("round_names_display", "Display round names", true),
                Check("identifier_display", "Display set letters", false, "The set's letter (A, B...) next to each set"),
                Check("pending_display", "Display where players come from", true, "Shows e.g. \"Winner of C\" in sets still waiting for a player"),
                Check("dim_losers", "Dim players who lost the set", true),
                // main.css's --bracket-score-bg
                FillField("score_background", "Score background", Fill("#26272c")),
                // None, as in the layouts
                FillField("sponsor_background", "Sponsor background", Fill("#00000000")),
                Color("winner_color", "Winner highlight", "#ffb800"),
                Color("lines_color", "Bracket lines color", "#000000"),
                Color("focus_color", "Focus highlight", "#ffb800", "Outline of the sets the bracket focus layout zooms to"),
                Number("focus_dim", "Opacity of sets out of focus", 30, 0, 100, "%", "In the bracket focus layout, while it zooms to some sets"),
                Number("focus_max_zoom", "Bracket focus maximum zoom", 200, 50, 500, "%", "How big the bracket focus layout draws a set it zooms to, at most"),
                Number("focus_time", "Bracket focus zoom time", 1000, 100, 5000, "ms",
                    "How long the bracket focus layout takes to zoom to what's in focus. Longer is smoother"),
                Check("focus_label_display", "Display what's in focus", true, "The bracket focus layout's caption, e.g. the round or the player in focus"),
                // The focus highlight's glow, per focus mode (BracketFocusHelper's modes): off, the sets
                // in focus are only zoomed to and the rest dimmed. Its color is the focus highlight's,
                // or the mode's own.
                .. FocusGlowFields(tr),
            ]),
            new("standings", tr("Standings"),
            [
                Check("game_diff_display", "Display game difference", true),
                Check("points_display", "Display points", true),
                Check("buchholz_display", "Display Buchholz (swiss)", false, "The sum of the opponents' points, used to break ties"),
                Number("highlight_top", "Highlight the top", 0, 0, 64, "", "Highlights this many players at the top, e.g. the ones going on. 0 for none"),
            ]),
            new("stage_strike", tr("Stage strike"),
            [
                Check("stage_names_display", "Display stage names", true),
                Check("striker_display", "Display who struck or picked", true),
                Color("striked_color", "Struck stage tint", "#b0000000"),
                Color("selected_color", "Selected stage outline", "#ffb800"),
            ]),
            new("stream_queue", tr("Stream queue"),
            [
                Number("sets_count", "Sets displayed", 0, 0, 20, "", "0: as many as the layout's own settings say (all by default)"),
                Check("first_set_display", "Display the first set of the queue", true, "Off: skips the set being played, which stays first in the queue"),
                Check("eta_display", "Display when sets should start", true),
                Check("station_display", "Display stations", false),
                Check("avatar_display", "Display player avatars", true),
            ]),
            new("versus", tr("Versus"),
            [
                Check("custom_sponsor_colors", "Custom sponsor colors", false, "Off: sponsors take a lighter shade of the team's color"),
                new("team1_sponsor_color", tr("Team 1 sponsor color"), FieldType.Color, "#000000") { EnabledBy = "custom_sponsor_colors" },
                new("team2_sponsor_color", tr("Team 2 sponsor color"), FieldType.Color, "#000000") { EnabledBy = "custom_sponsor_colors" },
            ]),
        ];
    }

    /// <summary>The fields that only reach the layouts with "apply_colors" on (globals.js's
    /// THEME_COLORS), as (section, field).</summary>
    public static readonly HashSet<(string Section, string Field)> ApplyColorsFields =
    [
        ("general", "primary_color"), ("general", "secondary_color"), ("general", "text_color"), ("general", "background"),
        ("general", "border_radius"), ("general", "chip_radius"),
        ("teams", "team1_color"), ("teams", "team2_color"), ("teams", "team1_score_color"), ("teams", "team2_score_color"),
        ("chip", "text_color"), ("chip", "background"),
        ("bracket", "score_background"), ("bracket", "sponsor_background"), ("bracket", "winner_color"), ("bracket", "lines_color"),
        ("stage_strike", "striked_color"), ("stage_strike", "selected_color"),
        ("versus", "custom_sponsor_colors"), ("versus", "team1_sponsor_color"), ("versus", "team2_sponsor_color"),
    ];

    /// <summary>The ready-made themes after the default one, as (name, label), in the order they're listed.</summary>
    public static IReadOnlyList<(string Name, string Label)> BuiltinThemeNames(Func<string, string>? tr = null)
    {
        tr ??= t => t;
        return
        [
            (BuiltinPrefix + "esports_neon", tr("Esports Neon")), (BuiltinPrefix + "clean_minimal", tr("Clean Minimal")),
            (BuiltinPrefix + "classic_broadcast", tr("Classic Broadcast")), (BuiltinPrefix + "daytime", tr("Daytime")),
        ];
    }

    /// <summary>The built-in themes' values, over the defaults (a copy). They only change how the
    /// layouts look (colors, fonts, corners, animations), never what they show. Their fonts are
    /// ones layout/main.css loads, so they work without being installed.</summary>
    public static JsonObject BuiltinValues() => new()
    {
        [BuiltinPrefix + "esports_neon"] = new JsonObject
        {
            ["general"] = new JsonObject
            {
                ["apply_colors"] = true, ["primary_color"] = "#00e5ff", ["secondary_color"] = "#0a0618", ["text_color"] = "#ffffff",
                ["background"] = Fill("#0a0618", "#1a0b3a", true, "to bottom right"), ["text_case"] = "uppercase",
                ["border_radius"] = 0, ["chip_radius"] = 2,
            },
            ["animation"] = new JsonObject { ["speed"] = 150 },
            ["teams"] = new JsonObject
            {
                ["team1_color"] = "#ff2bd6", ["team2_color"] = "#00e5ff", ["team1_score_color"] = "#ffffff", ["team2_score_color"] = "#0a0618",
            },
            ["chip"] = new JsonObject { ["text_color"] = "#ffffff", ["background"] = Fill("#1a0b3a", "#0a0618", true, "to right") },
            ["bracket"] = new JsonObject
            {
                ["score_background"] = Fill("#ff2bd6", "#7a00ff", true, "to right"), ["sponsor_background"] = Fill("#7a00ff", "#0a0618", true, "to right"),
                ["winner_color"] = "#00e5ff", ["lines_color"] = "#ff2bd6", ["focus_color"] = "#00e5ff",
            },
            ["stage_strike"] = new JsonObject { ["striked_color"] = "#c00a0618", ["selected_color"] = "#00e5ff" },
        },
        [BuiltinPrefix + "clean_minimal"] = new JsonObject
        {
            ["general"] = new JsonObject
            {
                ["apply_colors"] = true, ["primary_color"] = "#a5b4fc", ["secondary_color"] = "#1e293b", ["text_color"] = "#f1f5f9",
                ["background"] = Fill("#0f172a"), ["font_family"] = "NotoSans", ["text_case"] = "none", ["text_outline"] = false,
                ["border_radius"] = 12, ["chip_radius"] = 8,
            },
            ["animation"] = new JsonObject { ["speed"] = 85 },
            ["teams"] = new JsonObject
            {
                ["team1_color"] = "#f87171", ["team2_color"] = "#60a5fa", ["team1_score_color"] = "#0f172a", ["team2_score_color"] = "#0f172a",
            },
            ["chip"] = new JsonObject { ["text_color"] = "#f1f5f9", ["background"] = Fill("#1e293b") },
            ["bracket"] = new JsonObject
            {
                ["score_background"] = Fill("#334155"), ["sponsor_background"] = Fill("#475569"),
                ["winner_color"] = "#a5b4fc", ["lines_color"] = "#475569", ["focus_color"] = "#a5b4fc",
            },
            ["stage_strike"] = new JsonObject { ["striked_color"] = "#b30f172a", ["selected_color"] = "#a5b4fc" },
        },
        [BuiltinPrefix + "classic_broadcast"] = new JsonObject
        {
            ["general"] = new JsonObject
            {
                ["apply_colors"] = true, ["primary_color"] = "#d4a017", ["secondary_color"] = "#0b1f3a", ["text_color"] = "#ffffff",
                ["background"] = Fill("#132f57", "#0b1f3a", true, "to bottom"), ["font_family"] = "RobotoCondensed",
                ["text_case"] = "uppercase", ["border_radius"] = 2, ["chip_radius"] = 2,
            },
            ["teams"] = new JsonObject
            {
                ["team1_color"] = "#c8102e", ["team2_color"] = "#1d4ed8", ["team1_score_color"] = "#ffffff", ["team2_score_color"] = "#ffffff",
            },
            ["chip"] = new JsonObject { ["text_color"] = "#ffffff", ["background"] = Fill("#132f57", "#0b1f3a", true, "to bottom") },
            ["bracket"] = new JsonObject
            {
                ["score_background"] = Fill("#d4a017", "#a87c0c", true, "to bottom"), ["sponsor_background"] = Fill("#132f57"),
                ["winner_color"] = "#d4a017", ["lines_color"] = "#3a5a85", ["focus_color"] = "#d4a017",
            },
            ["stage_strike"] = new JsonObject { ["striked_color"] = "#c00b1f3a", ["selected_color"] = "#d4a017" },
        },
        [BuiltinPrefix + "daytime"] = new JsonObject
        {
            ["general"] = new JsonObject
            {
                ["apply_colors"] = true, ["primary_color"] = "#2563eb", ["secondary_color"] = "#e2e8f0", ["text_color"] = "#0f172a",
                ["background"] = Fill("#ffffff", "#f1f5f9", true, "to bottom"), ["font_family"] = "NotoSans", ["text_outline"] = false,
                ["border_radius"] = 8, ["chip_radius"] = 6,
            },
            ["teams"] = new JsonObject
            {
                ["team1_color"] = "#dc2626", ["team2_color"] = "#2563eb", ["team1_score_color"] = "#ffffff", ["team2_score_color"] = "#ffffff",
            },
            ["chip"] = new JsonObject { ["text_color"] = "#0f172a", ["background"] = Fill("#ffffff") },
            ["bracket"] = new JsonObject
            {
                ["score_background"] = Fill("#2563eb"), ["sponsor_background"] = Fill("#e2e8f0"),
                ["winner_color"] = "#f59e0b", ["lines_color"] = "#94a3b8", ["focus_color"] = "#2563eb",
            },
            ["stage_strike"] = new JsonObject { ["striked_color"] = "#b3ffffff", ["selected_color"] = "#2563eb" },
        },
    };

    public static JsonObject DefaultValues(IReadOnlyList<ThemeSection>? schema = null) =>
        new((schema ?? Default).Select(s => KeyValuePair.Create(s.Key,
            (JsonNode?)new JsonObject(s.Fields.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)f.Default))))));
}
