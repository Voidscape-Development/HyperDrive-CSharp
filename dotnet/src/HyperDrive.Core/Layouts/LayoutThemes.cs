using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HyperDrive.Core.Locale;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static HyperDrive.Core.Layouts.LayoutThemeSchema;

namespace HyperDrive.Core.Layouts;

/// <summary>A color as Qt's QColor reads and writes it: #rgb, #rrggbb, #aarrggbb (alpha first) or an
/// SVG color name.</summary>
public readonly record struct ThemeColor(byte A, byte R, byte G, byte B)
{
    public static ThemeColor? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (text[0] == '#')
        {
            var hex = text[1..];
            if (!hex.All(Uri.IsHexDigit)) return null;
            byte H(int start, int length) => (byte)(Convert.ToInt32(hex.Substring(start, length), 16) * (length == 1 ? 17 : 1));
            return hex.Length switch
            {
                3 => new ThemeColor(255, H(0, 1), H(1, 1), H(2, 1)),
                6 => new ThemeColor(255, H(0, 2), H(2, 2), H(4, 2)),
                8 => new ThemeColor(H(0, 2), H(2, 2), H(4, 2), H(6, 2)),
                _ => null,
            };
        }
        // Names are matched without spaces, in any case, as Qt does
        var name = text.Replace(" ", "").ToLowerInvariant();
        if (name == "transparent") return new ThemeColor(0, 0, 0, 0);
        var known = System.Drawing.Color.FromName(name);
        return known.IsKnownColor && !known.IsSystemColor ? new ThemeColor(known.A, known.R, known.G, known.B) : null;
    }

    /// <summary>QColor.name(): #rrggbb, or #aarrggbb when it isn't opaque (as ColorButton saves).</summary>
    public string Name => A < 255 ? $"#{A:x2}{R:x2}{G:x2}{B:x2}" : $"#{R:x2}{G:x2}{B:x2}";

    /// <summary>As CSS: Qt writes alpha first (#AARRGGBB), CSS last; rgba() reads the same in both.</summary>
    public string Css => A < 255 ? $"rgba({R}, {G}, {B}, {PyFloat(Math.Round(A / 255.0, 3))})" : Name;

    static string PyFloat(double value)
    {
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return text.Contains('.') || text.Contains('E') ? text : text + ".0";
    }
}

/// <summary>
/// Layout themes (LayoutThemes.py): the colors, fonts and display options the stream layouts use,
/// so a whole look can be switched or shared without editing the layouts. A theme is
/// {"name", "values": {section: {field: value}}} with a value for each field of the schema. The
/// theme in use is exported to the program state as "layout_theme": its values, plus ready to use
/// CSS custom properties ("css" and "stylesheet") for layouts.
/// </summary>
public static class LayoutTheme
{
    public const int FileVersion = 1;

    // =====================================================
    // NORMALIZING VALUES
    // =====================================================
    static string? Str(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    static JsonValueKind Kind(JsonNode? node) => node?.GetValueKind() ?? JsonValueKind.Null;

    static string NormalizeColor(JsonNode? value, string fallback) => ThemeColor.Parse(Str(value)?.Trim())?.Name ?? fallback;

    /// <summary>The value checked against the field, or the field's default.</summary>
    public static JsonNode NormalizeValue(ThemeField field, JsonNode? value)
    {
        switch (field.Type)
        {
            case FieldType.Checkbox:
                return Kind(value) is JsonValueKind.True or JsonValueKind.False ? value!.DeepClone() : field.Default;
            case FieldType.Color:
                return NormalizeColor(value, (string)field.Default!);
            case FieldType.Fill:
            {
                var fallback = (JsonObject)field.Default;
                if (Str(value) is not null)
                {
                    // A plain color
                    var color = NormalizeColor(value, (string)fallback["color"]!);
                    return Fill(color, color);
                }
                if (value is not JsonObject fill) return fallback;
                // Themes from before it: an even blend
                var position = Kind(fill["position"]) == JsonValueKind.Number && Json.Number(fill["position"]) is { } p && double.IsFinite(p)
                    ? p : DefaultGradientPosition;
                var direction = Str(fill["direction"]);
                return new JsonObject
                {
                    ["color"] = NormalizeColor(fill["color"], (string)fallback["color"]!),
                    ["color2"] = NormalizeColor(fill["color2"], (string)fallback["color2"]!),
                    ["gradient"] = Kind(fill["gradient"]) is JsonValueKind.True or JsonValueKind.False ? fill["gradient"]!.DeepClone() : fallback["gradient"]!.DeepClone(),
                    ["direction"] = direction is not null && GradientDirections.Contains(direction) ? direction : fallback["direction"]!.DeepClone(),
                    ["position"] = (int)Math.Clamp(Math.Round(position, MidpointRounding.ToEven), 0, 100),
                };
            }
            case FieldType.Dropdown:
                return Str(value) is { } choice && field.Options.Any(o => o.Value == choice) ? choice : field.Default;
            case FieldType.Number:
                // Python's int(): numbers are truncated, text is read as a whole number, booleans aren't numbers
                double? number = Kind(value) switch
                {
                    JsonValueKind.Number => Json.Number(value) is { } d && double.IsFinite(d) ? Math.Truncate(d) : null,
                    JsonValueKind.String when Regex.IsMatch(Str(value)!, @"^\s*[+-]?\d+(_\d+)*\s*$") =>
                        double.Parse(Str(value)!.Replace("_", "").Trim(), CultureInfo.InvariantCulture),
                    _ => null,
                };
                return number is { } n ? (int)Math.Clamp(n, field.Minimum, field.Maximum) : field.Default;
            case FieldType.Font:
            case FieldType.Text:
                return Str(value)?.Trim() ?? field.Default;
            default:
                return field.Default;
        }
    }

    static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        _ => node.GetValueKind() switch
        {
            JsonValueKind.String => node.GetValue<string>() != "",
            JsonValueKind.Number => Json.Number(node) != 0,
            JsonValueKind.True => true,
            _ => false,
        },
    };

    /// <summary>Checks a layout theme (from the themes file or a shared file) and fills in what's
    /// missing with the defaults. Throws InvalidDataException if it isn't a layout theme.</summary>
    public static JsonObject Normalize(JsonNode? data, string? name = null, IReadOnlyList<ThemeSection>? schema = null)
    {
        if (data is not JsonObject theme || (theme.TryGetPropertyValue("values", out var v) && v is not JsonObject))
            throw new InvalidDataException("Not a HyperDrive layout theme");
        var stored = theme["values"] as JsonObject ?? [];
        var rawName = !string.IsNullOrEmpty(name) ? name : Truthy(theme["name"]) ? Json.PyText(theme["name"]) : "";
        var values = new JsonObject();
        foreach (var section in schema ?? Default)
        {
            var fields = stored[section.Key] as JsonObject ?? [];
            values[section.Key] = new JsonObject(section.Fields.Select(f => KeyValuePair.Create(f.Key,
                (JsonNode?)NormalizeValue(f, fields.TryGetPropertyValue(f.Key, out var value) ? value : f.Default))));
        }
        return new JsonObject { ["name"] = rawName.Trim(), ["values"] = values };
    }

    // =====================================================
    // CSS
    // =====================================================
    public static string CssColor(string? color) => ThemeColor.Parse(color)?.Css ?? "transparent";

    /// <summary>The value as a CSS property value, or null if it isn't one.</summary>
    public static string? CssValue(ThemeField field, JsonNode? value) => field.Type switch
    {
        FieldType.Color => CssColor(Str(value)),
        FieldType.Fill when value?["gradient"]?.GetValueKind() == JsonValueKind.True => Gradient(value),
        FieldType.Fill => CssColor(Str(value?["color"])),
        FieldType.Number => Json.PyText(value) + field.Suffix,
        FieldType.Font => Str(value) is { Length: > 0 } font ? "\"" + font.Replace("\"", "").Replace("\\", "") + "\"" : "inherit",
        _ => null,
    };

    static string Gradient(JsonNode fill)
    {
        var colors = new List<string> { CssColor(Str(fill["color"])), CssColor(Str(fill["color2"])) };
        var position = Json.Number(fill["position"]) ?? DefaultGradientPosition;
        // A color hint moves where they meet; an even blend needs none
        if (position != DefaultGradientPosition) colors.Insert(1, $"{Json.PyText(fill["position"])}%");
        return $"linear-gradient({Str(fill["direction"])}, {string.Join(", ", colors)})";
    }

    /// <summary>--&lt;section&gt;-&lt;field&gt; custom properties, with underscores as dashes.</summary>
    public static JsonObject CssVariables(JsonObject theme, IReadOnlyList<ThemeSection>? schema = null)
    {
        var css = new JsonObject();
        foreach (var section in schema ?? Default)
            foreach (var field in section.Fields)
                if (CssValue(field, theme["values"]![section.Key]![field.Key]) is { } value)
                    css[$"--{section.Key}-{field.Key}".Replace('_', '-')] = value;
        return css;
    }

    /// <summary>What the program state's "layout_theme" holds.</summary>
    public static JsonObject StateExport(JsonObject theme, IReadOnlyList<ThemeSection>? schema = null)
    {
        var css = CssVariables(theme, schema);
        return new JsonObject
        {
            ["name"] = theme["name"]?.DeepClone(),
            ["values"] = theme["values"]?.DeepClone(),
            ["css"] = css,
            ["stylesheet"] = ":root {\n" + string.Concat(css.Select(p => $"  {p.Key}: {(string)p.Value!};\n")) + "}\n",
        };
    }

    // =====================================================
    // THEME FILES
    // =====================================================
    public static void Export(JsonObject theme, string path)
    {
        var data = new JsonObject { ["hyperdrive_layout_theme"] = FileVersion };
        foreach (var (key, value) in Normalize(theme)) data[key] = value?.DeepClone();
        // json.dump(indent=2) in a file opened as text
        File.WriteAllText(path, PyJsonDump(data).Replace("\n", Environment.NewLine));
    }

    /// <summary>Reads a layout theme file. Throws InvalidDataException if it isn't one.</summary>
    public static JsonObject Import(string path)
    {
        JsonNode? data;
        try { data = JsonNode.Parse(File.ReadAllText(path, new UTF8Encoding(false, true))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException or ArgumentException)
        {
            throw new InvalidDataException(e.Message, e);
        }
        // Files exported before the rename to HyperDrive have the old key
        if (data is not JsonObject o || !(o.ContainsKey("hyperdrive_layout_theme") || o.ContainsKey("tsh_layout_theme")))
            throw new InvalidDataException("Not a HyperDrive layout theme");
        var name = Truthy(o["name"]) ? Json.PyText(o["name"]) : Path.GetFileNameWithoutExtension(path);
        return Normalize(o, name);
    }

    /// <summary>Python's json.dumps(indent=2): ASCII only, "key": value.</summary>
    static string PyJsonDump(JsonNode? node, int depth = 0)
    {
        var pad = new string(' ', 2 * (depth + 1));
        var end = "\n" + new string(' ', 2 * depth);
        return node switch
        {
            null => "null",
            JsonObject { Count: 0 } => "{}",
            JsonArray { Count: 0 } => "[]",
            JsonObject o => "{\n" + string.Join(",\n", o.Select(p => pad + PyString(p.Key) + ": " + PyJsonDump(p.Value, depth + 1))) + end + "}",
            JsonArray a => "[\n" + string.Join(",\n", a.Select(v => pad + PyJsonDump(v, depth + 1))) + end + "]",
            _ => node.GetValueKind() switch
            {
                JsonValueKind.String => PyString(node.GetValue<string>()),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => Json.PyText(node),
            },
        };
    }

    static string PyString(string s)
    {
        var b = new StringBuilder("\"");
        foreach (var c in s)
            b.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\b' => "\\b",
                '\f' => "\\f",
                < ' ' or > '~' => $"\\u{(int)c:x4}",
                _ => c.ToString(),
            });
        return b.Append('"').ToString();
    }
}

/// <summary>
/// The user's layout themes and which one is in use (LayoutThemes.py's LayoutThemes), kept in
/// user_data/layout_themes.json: {"active": name, "themes": {name: {"values": {...}}}}. The theme
/// in use is sent to the program state as "layout_theme".
/// </summary>
public sealed class LayoutThemes
{
    readonly string _root;
    readonly StateManager _state;
    readonly ILogger _log;
    readonly Func<string, string> _tr;

    /// <summary>The schema with its labels in the program's language.</summary>
    public IReadOnlyList<ThemeSection> Schema { get; }
    public JsonObject Data { get; private set; } = new() { ["active"] = DefaultTheme, ["themes"] = new JsonObject() };
    public string FilePath { get; private set; }

    public LayoutThemes(string root, StateManager state, Translations? translations = null, ILogger? logger = null)
    {
        _root = root;
        _state = state;
        _log = logger ?? NullLogger.Instance;
        _tr = t => translations?.Translate("layout_themes", t) ?? t;
        Schema = Sections(_tr);
        FilePath = Path.Combine(root, "user_data", "layout_themes.json");
    }

    JsonObject Themes => (JsonObject)Data["themes"]!;

    // =====================================================
    // SAVED THEMES
    // =====================================================
    public void Load(string? path = null)
    {
        FilePath = path ?? Path.Combine(_root, "user_data", "layout_themes.json");
        JsonObject data;
        try { data = JsonNode.Parse(File.ReadAllBytes(FilePath)) as JsonObject ?? throw new InvalidDataException("Not a layout themes file"); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { data = []; }
        catch (Exception e)
        {
            _log.LogError("Could not read {Path}: {Error}", FilePath, e.Message);
            data = [];
        }
        var themes = data["themes"] as JsonObject;
        data.Remove("themes");
        Data = new JsonObject
        {
            ["active"] = data["active"] is JsonValue a && a.GetValueKind() == JsonValueKind.String ? a.GetValue<string>() : DefaultTheme,
            ["themes"] = themes ?? [],
        };
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
            File.WriteAllText(FilePath, Data.ToJsonString(Json.Indented));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogError("Could not save {Path}: {Error}", FilePath, e.Message);
        }
    }

    /// <summary>The user's themes, normalized, in the file's order.</summary>
    public OrderedDictionary<string, JsonObject> UserThemes()
    {
        var themes = new OrderedDictionary<string, JsonObject>();
        foreach (var (name, data) in Themes)
        {
            if (IsBuiltin(name) || name.StartsWith(BuiltinPrefix)) continue;
            try { themes[name] = LayoutTheme.Normalize(data, name); }
            catch (InvalidDataException) { }
        }
        return themes;
    }

    /// <summary>Saves a user theme (renaming oldName to it), and sends it to the layouts if it's in
    /// use. Returns it normalized. Throws InvalidDataException for a name that can't be saved.</summary>
    public JsonObject SaveTheme(JsonObject theme, string? oldName = null)
    {
        theme = LayoutTheme.Normalize(theme);
        var name = (string)theme["name"]!;
        if (name is "" or DefaultTheme) throw new InvalidDataException("A layout theme needs a name");
        if (name.StartsWith(BuiltinPrefix)) throw new InvalidDataException("Built-in layout themes can't be changed");
        if (!string.IsNullOrEmpty(oldName) && oldName != name)
        {
            Themes.Remove(oldName);
            if (ActiveRaw == oldName) Data["active"] = name;
        }
        Themes[name] = new JsonObject { ["values"] = theme["values"]!.DeepClone() };
        Save();
        if (ActiveName() == name) ExportToState();
        return theme;
    }

    public void DeleteTheme(string name)
    {
        Themes.Remove(name);
        if (ActiveRaw == name) Data["active"] = DefaultTheme;
        Save();
        ExportToState();
    }

    /// <summary>name, or name (2), (3)... if a theme has it.</summary>
    public string UniqueName(string? name)
    {
        name = name?.Trim() is { Length: > 0 } trimmed ? trimmed : _tr("Custom theme");
        var taken = new HashSet<string>(UserThemes().Keys);
        foreach (var builtin in BuiltinNames())
        {
            taken.Add(builtin);
            taken.Add(DisplayName(builtin));
        }
        if (!taken.Contains(name)) return name;
        var i = 2;
        while (taken.Contains($"{name} ({i})")) i++;
        return $"{name} ({i})";
    }

    // =====================================================
    // BUILT-IN THEMES
    // =====================================================
    public JsonObject DefaultThemeData() => new() { ["name"] = DefaultTheme, ["values"] = DefaultValues() };

    /// <summary>The default theme and the ready-made ones, in the order they're listed.</summary>
    public static IReadOnlyList<string> BuiltinNames() => [DefaultTheme, .. BuiltinThemeNames().Select(b => b.Name)];

    public JsonObject BuiltinTheme(string name) =>
        name == DefaultTheme ? DefaultThemeData() : LayoutTheme.Normalize(new JsonObject { ["values"] = BuiltinValues()[name]!.DeepClone() }, name);

    public string DisplayName(string name) => name == DefaultTheme ? _tr("Default")
        : BuiltinThemeNames(_tr).FirstOrDefault(b => b.Name == name).Label ?? name;

    static readonly HashSet<string> Builtins = [.. BuiltinNames()];

    public static bool IsBuiltin(string? name) => name is not null && Builtins.Contains(name);

    // =====================================================
    // ACTIVE THEME
    // =====================================================
    string? ActiveRaw => Data["active"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    public string ActiveName()
    {
        var active = ActiveRaw;
        return active is not null && (IsBuiltin(active) || UserThemes().ContainsKey(active)) ? active : DefaultTheme;
    }

    /// <summary>The theme in use.</summary>
    public JsonObject Active()
    {
        var name = ActiveName();
        return IsBuiltin(name) ? BuiltinTheme(name) : UserThemes()[name];
    }

    public void SetActive(string name)
    {
        Data["active"] = IsBuiltin(name) || UserThemes().ContainsKey(name) ? name : DefaultTheme;
        Save();
        ExportToState();
    }

    public void ExportToState()
    {
        var theme = Active();
        theme["name"] = DisplayName((string)theme["name"]!);
        _state.Set("layout_theme", LayoutTheme.StateExport(theme));
    }
}
