using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using HyperDrive.Core;

namespace HyperDrive.App.Theming;

/// <summary>A theme: its colors (window, surface, raised, border, text, muted, accent), corner
/// radius, spacing (compact, normal, comfortable) and font ("" for the default).</summary>
public sealed record ThemeData(string Name, Dictionary<string, Color> Colors, int Radius, string Spacing, string Font)
{
    public JsonObject ToJson() => new()
    {
        ["name"] = Name,
        ["colors"] = new JsonObject(Colors.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)Theme.Hex(p.Value)))),
        ["radius"] = Radius, ["spacing"] = Spacing, ["font"] = Font,
    };
}

/// <summary>
/// HyperDrive's own look (Theme.py): two built-in themes (dark and light, with a configurable
/// accent), "follow system", ready-made presets and any number of named custom themes, which can be
/// imported and exported as .json files. Settings live under "appearance". The theme is applied on
/// top of Avalonia's Fluent theme: its palette, and HyperDrive's own brushes (Hd*) for views that
/// paint themselves.
/// </summary>
public static class Theme
{
    public const string Dark = "dark", Light = "light", System = "system";
    public const string CustomPrefix = "custom:", PresetPrefix = "preset:";
    public const string DefaultAccent = "#ffb800", DefaultAccentOnLight = "#f0a500";
    public const string InfoColor = "#4f8cff", StatusOkColor = "#3fbf6f";
    public const int DefaultRadius = 6, MaxRadius = 16, DefaultUiScale = 100;
    public const string Compact = "compact", Normal = "normal", Comfortable = "comfortable";
    public static readonly int[] UiScales = [80, 90, 100, 110, 125, 150, 175, 200];
    public static readonly string[] ColorKeys = ["window", "surface", "raised", "border", "text", "muted", "accent"];

    /// <summary>Padding (vertical, horizontal) of each kind of control, per spacing.</summary>
    public static readonly Dictionary<string, Dictionary<string, (int V, int H)>> Spacings = new()
    {
        [Compact] = new() { ["button"] = (2, 8), ["input"] = (1, 5), ["tab"] = (4, 10), ["menu"] = (3, 20), ["item"] = (1, 5) },
        [Normal] = new() { ["button"] = (4, 10), ["input"] = (3, 6), ["tab"] = (6, 12), ["menu"] = (5, 24), ["item"] = (3, 6) },
        [Comfortable] = new() { ["button"] = (7, 14), ["input"] = (6, 8), ["tab"] = (8, 16), ["menu"] = (7, 28), ["item"] = (6, 8) },
    };

    static readonly Dictionary<string, string[]> Builtin = new()
    {
        [Dark] = ["#14151b", "#1c1e26", "#262935", "#353a4a", "#e9eaf0", "#9298ab"],
        [Light] = ["#f2f3f7", "#ffffff", "#e7e9f0", "#c9cdd9", "#1b1d27", "#5c6275"],
    };

    /// <summary>Ready-made themes to start from: colors (as ColorKeys), radius, spacing.</summary>
    static readonly (string Key, string Name, string[] Colors, int Radius, string Spacing)[] PresetList =
    [
        ("midnight", "Midnight", ["#0b1020", "#121a2e", "#1b2540", "#2a3658", "#e6ebf7", "#8f9bbd", "#4f8cff"], 8, Normal),
        ("graphite", "Graphite", ["#1a1a1a", "#232323", "#2e2e2e", "#3d3d3d", "#ececec", "#a3a3a3", "#ff7a1a"], 4, Normal),
        ("oled", "OLED Black", ["#000000", "#0a0a0a", "#161616", "#2a2a2a", "#f2f2f2", "#9a9a9a", DefaultAccent], DefaultRadius, Normal),
        ("synthwave", "Synthwave", ["#1a1029", "#231538", "#2f1d4a", "#4a2d6e", "#f3e8ff", "#b49ad6", "#ff4fd8"], 10, Normal),
        ("forest", "Forest", ["#0f1a14", "#15231b", "#1d3026", "#2c4638", "#e4f2e9", "#93b3a0", "#4ade80"], DefaultRadius, Normal),
        ("paper", "Paper", ["#f4efe6", "#fbf8f2", "#ebe4d6", "#d4c9b4", "#2b2620", "#665d50", "#c2410c"], DefaultRadius, Normal),
        ("soft_blue", "Soft Blue", ["#eef3fb", "#ffffff", "#e1e9f6", "#c3d0e6", "#1a2433", "#526077", "#2563eb"], 8, Normal),
        // Borders in the text color and square corners, so every control's edge stands out
        ("high_contrast_dark", "High Contrast Dark", ["#000000", "#000000", "#1a1a1a", "#ffffff", "#ffffff", "#e0e0e0", "#ffff00"], 0, Comfortable),
        ("high_contrast_light", "High Contrast Light", ["#ffffff", "#ffffff", "#f0f0f0", "#000000", "#000000", "#262626", "#0033cc"], 0, Comfortable),
    ];

    /// <summary>The presets' keys and (translated) names, in the order they're listed.</summary>
    public static IEnumerable<(string Key, string Name)> Presets => PresetList.Select(p => (p.Key, Tr.T("settings.appearance", p.Name)));

    // =====================================================
    // COLORS
    // =====================================================
    public static string Hex(Color c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";

    static Color? ParseColor(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue(out string? s) && Color.TryParse(s.Trim(), out var c) ? Color.FromRgb(c.R, c.G, c.B) : null;

    /// <summary>a mixed with amount of b.</summary>
    public static Color Blend(Color a, Color b, double amount) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * amount), (byte)Math.Round(a.G + (b.G - a.G) * amount), (byte)Math.Round(a.B + (b.B - a.B) * amount));

    /// <summary>WCAG relative luminance.</summary>
    public static double Luminance(Color c)
    {
        static double Channel(byte value) => value / 255.0 is var v && v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    /// <summary>WCAG contrast ratio, from 1 to 21.</summary>
    public static double Contrast(Color a, Color b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>Qt's QColor.lighter/darker: the HSV value times factor; past white, less saturated.</summary>
    public static Color Lighter(Color c, double factor)
    {
        var hsv = c.ToHsv();
        var v = hsv.V * factor;
        var s = hsv.S;
        if (v > 1)
        {
            s = Math.Max(0, s - (v - 1));
            v = 1;
        }
        var result = HsvColor.ToRgb(hsv.H, s, v);
        return Color.FromRgb(result.R, result.G, result.B);
    }

    /// <summary>The HSL lightness Qt's lightnessF gives.</summary>
    public static double Lightness(Color c) => (Math.Max(c.R, Math.Max(c.G, c.B)) + Math.Min(c.R, Math.Min(c.G, c.B))) / 510.0;

    /// <summary>color, made darker or lighter until it reads as text on background.</summary>
    public static Color ReadableOn(Color background, Color color, double ratio = 4.5)
    {
        var lighten = Luminance(background) < 0.18;
        for (var i = 0; i < 20 && Contrast(color, background) < ratio; i++)
            color = Lighter(color, lighten ? 1.12 : 1 / 1.12);
        return color;
    }

    // =====================================================
    // THEMES
    // =====================================================
    public static ThemeData BuiltinTheme(string mode, string? accent = DefaultAccent)
    {
        var colors = ColorKeys[..^1].Zip(Builtin[mode]).ToDictionary(p => p.First, p => Color.Parse(p.Second));
        var hex = accent is not null && Color.TryParse(accent, out var a) ? Hex(a) : DefaultAccent;
        if (mode == Light && hex == DefaultAccent) hex = DefaultAccentOnLight;
        colors["accent"] = Color.Parse(hex);
        return new(Tr.T("settings.appearance", mode == Dark ? "Dark" : "Light"), colors, DefaultRadius, Normal, "");
    }

    public static ThemeData PresetTheme(string key)
    {
        var p = PresetList.First(p => p.Key == key);
        return new(Tr.T("settings.appearance", p.Name), ColorKeys.Zip(p.Colors).ToDictionary(x => x.First, x => Color.Parse(x.Second)),
            p.Radius, p.Spacing, "");
    }

    /// <summary>The built-in theme a set of colors is closest to, judged by its background.</summary>
    public static string ClosestBuiltinMode(JsonNode? colors) =>
        ParseColor(colors?["window"]) is { } w && Lightness(w) >= 0.5 ? Light : Dark;

    /// <summary>A theme from settings or a file, with what's missing filled in. Throws
    /// FormatException if it isn't a theme.</summary>
    public static ThemeData Normalize(JsonNode? data, string? name = null)
    {
        if (data is not JsonObject o || (o["colors"] is { } c && c is not JsonObject))
            throw new FormatException("Not a HyperDrive theme");
        var colors = o["colors"] as JsonObject ?? [];
        if (!ColorKeys.Any(colors.ContainsKey)) throw new FormatException("The theme has no colors");
        // Missing colors come from the built-in theme closest to it
        var @base = BuiltinTheme(ClosestBuiltinMode(colors));
        var radius = Json.Number(o["radius"]) is { } r ? (int)r : DefaultRadius;
        var spacing = (string?)(o["spacing"] as JsonValue) is { } s && Spacings.ContainsKey(s) ? s : Normal;
        var font = o["font"] is JsonValue f && f.TryGetValue(out string? fs) ? fs.Trim() : "";
        return new((name ?? (string?)(o["name"] as JsonValue) ?? "").Trim(),
            ColorKeys.ToDictionary(k => k, k => ParseColor(colors[k]) ?? @base.Colors[k]),
            Math.Clamp(radius, 0, MaxRadius), spacing, font);
    }

    public static void Export(ThemeData theme, string path)
    {
        var data = new JsonObject { ["hyperdrive_theme"] = 1 };
        foreach (var (k, v) in theme.ToJson()) data[k] = v?.DeepClone();
        File.WriteAllText(path, data.ToJsonString(Json.Indented));
    }

    /// <summary>Reads a theme file; throws FormatException if it isn't a HyperDrive theme.</summary>
    public static ThemeData Import(string path)
    {
        JsonNode? data;
        try { data = JsonNode.Parse(File.ReadAllText(path)); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { throw new FormatException(e.Message); }
        // Files exported before the rename to HyperDrive have the old key
        if (data is not JsonObject o || !(o.ContainsKey("hyperdrive_theme") || o.ContainsKey("tsh_theme")))
            throw new FormatException("Not a HyperDrive theme");
        return Normalize(o, (string?)(o["name"] as JsonValue) is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(path));
    }

    // =====================================================
    // THE THEME IN USE
    // =====================================================
    public static Dictionary<string, ThemeData> CustomThemes(SettingsManager settings)
    {
        var themes = new Dictionary<string, ThemeData>();
        foreach (var (name, data) in settings.Get("appearance.custom_themes") as JsonObject ?? [])
            try { themes[name] = Normalize(data, name); }
            catch (FormatException) { }
        return themes;
    }

    public static void SaveCustomTheme(SettingsManager settings, ThemeData theme, string? oldName = null)
    {
        var themes = settings.Get("appearance.custom_themes") as JsonObject ?? [];
        if (oldName is not null && oldName != theme.Name) themes.Remove(oldName);
        themes[theme.Name] = theme.ToJson();
        settings.Set("appearance.custom_themes", themes);
    }

    public static void DeleteCustomTheme(SettingsManager settings, string name)
    {
        var themes = settings.Get("appearance.custom_themes") as JsonObject ?? [];
        themes.Remove(name);
        settings.Set("appearance.custom_themes", themes);
    }

    public static string UniqueName(SettingsManager settings, string? name)
    {
        name = string.IsNullOrWhiteSpace(name) ? Tr.T("settings.appearance", "Custom theme") : name.Trim();
        var existing = CustomThemes(settings);
        if (!existing.ContainsKey(name)) return name;
        var i = 2;
        while (existing.ContainsKey($"{name} ({i})")) i++;
        return $"{name} ({i})";
    }

    /// <summary>The theme the user picked: dark, light, system, preset:&lt;key&gt; or custom:&lt;name&gt;.</summary>
    public static string Mode(SettingsManager settings)
    {
        var mode = settings.Get<string?>("appearance.theme", null);
        if (mode is Dark or Light or System) return mode;
        if (mode?.StartsWith(PresetPrefix) == true && PresetList.Any(p => p.Key == mode[PresetPrefix.Length..])) return mode;
        if (mode?.StartsWith(CustomPrefix) == true && CustomThemes(settings).ContainsKey(mode[CustomPrefix.Length..])) return mode;
        // Before the Appearance settings, light mode was a menu toggle
        return settings.Get("light_mode", false) ? Light : Dark;
    }

    /// <summary>The theme in use; systemIsDark answers "follow system".</summary>
    public static ThemeData Current(SettingsManager settings, bool systemIsDark = true)
    {
        var mode = Mode(settings);
        if (mode.StartsWith(CustomPrefix)) return CustomThemes(settings)[mode[CustomPrefix.Length..]];
        if (mode.StartsWith(PresetPrefix)) return PresetTheme(mode[PresetPrefix.Length..]);
        if (mode == System) mode = systemIsDark ? Dark : Light;
        return BuiltinTheme(mode, settings.Get<string?>("appearance.accent_color", DefaultAccent));
    }

    public static bool IsDark(ThemeData theme) => Lightness(theme.Colors["window"]) < 0.5;

    /// <summary>The theme's colors with the shades worked out from them, for views that paint
    /// or style themselves.</summary>
    public static Dictionary<string, Color> Colors(ThemeData theme)
    {
        var c = new Dictionary<string, Color>(theme.Colors);
        var accent = c["accent"];
        c["raisedHover"] = Blend(c["raised"], c["text"], 0.08);
        c["disabled"] = Blend(c["muted"], c["window"], 0.45);
        c["accentHover"] = Lighter(accent, 1.15);
        // White or black, whichever reads better on the accent
        c["onAccent"] = Contrast(accent, Avalonia.Media.Colors.White) >= Contrast(accent, Color.Parse("#111111"))
            ? Avalonia.Media.Colors.White : Color.Parse("#111111");
        c["accentSoft"] = Blend(c["surface"], accent, 0.22);
        // Notices that aren't warnings (the settings' restart banner)
        c["info"] = Blend(c["border"], Color.Parse(InfoColor), 0.55);
        c["infoSoft"] = Blend(c["surface"], Color.Parse(InfoColor), 0.12);
        c["statusOk"] = Color.Parse(StatusOkColor);
        // The accent readable as text on the window (a light accent is darkened on a light theme)
        c["accentText"] = ReadableOn(c["window"], IsDark(theme) ? Blend(accent, c["text"], 0.25) : accent);
        return c;
    }

    // =====================================================
    // APPLYING
    // =====================================================
    /// <summary>Applies the theme in use to the application: Fluent's palette and variant, the Hd*
    /// brushes (HdWindow, HdAccent, HdOnAccent...), the corner radius, padding and font.</summary>
    public static void Apply(Application app, SettingsManager settings)
    {
        var systemDark = app.PlatformSettings?.GetColorValues().ThemeVariant != PlatformThemeVariant.Light;
        var theme = Current(settings, systemDark);
        var c = Colors(theme);
        var dark = IsDark(theme);
        static Color A(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

        ColorPaletteResources Palette() => new()
        {
            Accent = c["accent"], RegionColor = c["window"],
            AltHigh = c["window"], AltMediumHigh = A(c["window"], 0xcc), AltMedium = c["surface"], AltMediumLow = A(c["surface"], 0x66), AltLow = A(c["surface"], 0x33),
            BaseHigh = c["text"], BaseMediumHigh = A(c["text"], 0xcc), BaseMedium = c["muted"], BaseMediumLow = A(c["muted"], 0x66), BaseLow = c["border"],
            ChromeLow = c["surface"], ChromeMediumLow = c["surface"], ChromeMedium = c["raised"], ChromeHigh = c["border"],
            ChromeAltLow = c["text"], ChromeGray = c["muted"], ChromeDisabledLow = c["disabled"], ChromeDisabledHigh = c["border"],
            ListLow = c["raisedHover"], ListMedium = c["accentSoft"], ErrorText = Color.Parse("#ff6b6b"),
        };
        if (app.Styles.OfType<FluentTheme>().FirstOrDefault() is { } fluent)
        {
            // One palette for both: the theme decides light or dark, not the variant
            fluent.Palettes[ThemeVariant.Dark] = Palette();
            fluent.Palettes[ThemeVariant.Light] = Palette();
        }
        app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;

        foreach (var (key, color) in c)
            app.Resources["Hd" + char.ToUpperInvariant(key[0]) + key[1..]] = new SolidColorBrush(color);
        // Dock's own brushes (Dock.Avalonia.Themes.Fluent), from the same colors
        foreach (var (keys, color) in new (string[], Color)[]
        {
            (["DockThemeAccentBrush", "DockTabActiveIndicatorBrush", "DockTargetIndicatorBrush", "DockSplitterDragBrush"], c["accent"]),
            (["DockApplicationAccentForegroundBrush"], c["onAccent"]),
            (["DockThemeBackgroundBrush", "DockSurfaceWorkbenchBrush", "DockSurfaceSidebarBrush", "DockTabBackgroundBrush",
              "DockDocumentTabStripBackgroundBrush", "DockWindowChromeBackgroundBrush"], c["window"]),
            (["DockSurfacePanelBrush", "DockSurfaceEditorBrush", "DockSurfaceHeaderBrush", "DockThemeControlBackgroundBrush",
              "DockTabActiveBackgroundBrush", "DockWindowChromeTitleBarBackgroundBrush"], c["surface"]),
            (["DockSurfaceHeaderActiveBrush", "DockTabHoverBackgroundBrush", "DockChromeButtonHoverBackgroundBrush",
              "DockTabCloseHoverBackgroundBrush", "DockChromeButtonPressedBackgroundBrush"], c["raisedHover"]),
            (["DockThemeForegroundBrush", "DockTabActiveForegroundBrush", "DockTabSelectedForegroundBrush", "DockDocumentTabSelectedForegroundBrush",
              "DockDocumentTabPointerOverForegroundBrush", "DockWindowChromeForegroundBrush", "DockDocumentTabCloseSelectedForegroundBrush"], c["text"]),
            (["DockTabForegroundBrush", "DockChromeButtonForegroundBrush", "DockToolChromeIconBrush", "DockChromeGripBrush",
              "DockDocumentTabClosePointerOverForegroundBrush"], c["muted"]),
            (["DockThemeBorderLowBrush", "DockBorderSubtleBrush", "DockBorderStrongBrush", "DockSeparatorBrush", "DockSplitterIdleBrush",
              "DockDocumentContentBorderBrush", "DockWindowChromeBorderBrush"], c["border"]),
            (["DockSplitterHoverBrush"], c["accentSoft"]),
        })
            foreach (var key in keys) app.Resources[key] = new SolidColorBrush(color);
        app.Resources["HdAccentColor"] = c["accent"];
        app.Resources["SystemAccentColor"] = c["accent"];
        app.Resources["ControlCornerRadius"] = new CornerRadius(theme.Radius);
        app.Resources["OverlayCornerRadius"] = new CornerRadius(theme.Radius);
        var (bv, bh) = Spacings[theme.Spacing]["button"];
        var (iv, ih) = Spacings[theme.Spacing]["input"];
        app.Resources["ButtonPadding"] = new Thickness(bh, bv);
        app.Resources["TextControlThemePadding"] = new Thickness(ih, iv);
        app.Resources["HdFont"] = theme.Font != "" ? new FontFamily(theme.Font) : FontFamily.Default;
    }

    /// <summary>The UI scale (appearance.ui_scale, in percent), or 1.</summary>
    public static double UiScale(SettingsManager settings) =>
        settings.Get("appearance.ui_scale", DefaultUiScale) is var s && UiScales.Contains(s) ? s / 100.0 : 1;
}
