using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Locale;

/// <summary>
/// The countries and their states (CountryHelper.py, without its Qt model), from
/// assets/countries.json (made by scripts/gen_countries.py), named in the program's and the
/// export's languages. Each country is {"name", "display_name", "en_name", "code", "latitude",
/// "longitude", "states": {code: {"name", "code", "original_code", "latitude", "longitude"}}}.
/// </summary>
public sealed partial class Countries(string root, LocaleService locale, ILogger? logger = null)
{
    readonly ILogger _log = logger ?? NullLogger.Instance;

    public Dictionary<string, JsonObject> All { get; private set; } = [];

    /// <summary>{country: {normalized city: state code}}, to find a city's state.</summary>
    Dictionary<string, Dictionary<string, string>> _cities = [];

    public event Action? Updated;

    public void Load()
    {
        try
        {
            var countries = JsonNode.Parse(File.ReadAllBytes(Path.Combine(root, "assets", "countries.json")))!.AsArray();
            var all = new Dictionary<string, JsonObject>();
            var cities = new Dictionary<string, Dictionary<string, string>>();
            foreach (var c in countries.OfType<JsonObject>())
            {
                var iso2 = (string?)c["iso2"];
                if (iso2 is null) continue;
                var name = (string?)c["name"] ?? "";
                cities[iso2] = (c["cities"] as JsonObject ?? [])
                    .Where(p => p.Value is JsonValue).ToDictionary(p => p.Key, p => (string)p.Value!);
                var states = new JsonObject();
                foreach (var s in (c["states"] as JsonArray ?? []).OfType<JsonObject>())
                    if ((string?)s["iso2"] is { } code)
                        states[code] = new JsonObject
                        {
                            ["name"] = s["name"]?.DeepClone(), ["code"] = code, ["original_code"] = code,
                            ["latitude"] = s["latitude"]?.DeepClone(), ["longitude"] = s["longitude"]?.DeepClone(),
                        };
                all[iso2] = new JsonObject
                {
                    ["name"] = Translated(c, locale.ExportLocale) ?? name,
                    ["display_name"] = Translated(c, locale.ProgramLocale) ?? name,
                    ["en_name"] = name,
                    // Codes that are numbers are made from the name's initials
                    ["code"] = iso2.All(char.IsDigit) ? string.Concat(Words().Split(name).Where(w => w != "").Select(w => w[0])) : iso2,
                    ["latitude"] = c["latitude"]?.DeepClone(),
                    ["longitude"] = c["longitude"]?.DeepClone(),
                    ["states"] = states,
                };
            }
            (All, _cities) = (all, cities);
            Updated?.Invoke();
        }
        catch (Exception e) { _log.LogError(e, "Loading the countries failed"); }
    }

    [GeneratedRegex(@"\s+|-")]
    private static partial Regex Words();

    static string? Translated(JsonObject country, string locale) =>
        country["translations"] is JsonObject t
            ? (string?)t[locale.Replace('_', '-')] ?? (string?)t[locale.Split('-', '_')[0]]
            : null;

    /// <summary>A country as sent to the layouts, with its flag; {} for an unknown code.</summary>
    public JsonObject GetBasicCountryInfo(string? code)
    {
        if (code is null || !All.TryGetValue(code, out var c)) return [];
        var info = new JsonObject();
        foreach (var key in new[] { "name", "display_name", "en_name", "code", "latitude", "longitude" })
            info[key] = c[key]?.DeepClone();
        info["asset"] = $"./assets/country_flag/{code.ToLowerInvariant()}.svg";
        return info;
    }

    /// <summary>A country's states, or null for an unknown country.</summary>
    public JsonObject? GetStates(string code) => All.TryGetValue(code, out var c) ? c["states"] as JsonObject ?? [] : null;

    /// <summary>The state code in a city text ("City, ST", "City - State"), named in it or found
    /// from the city's name.</summary>
    public string? FindState(string countryCode, string city)
    {
        var parts = city.Replace(" - ", ",").Split(',').Reverse().Select(p => RemoveAccentsLower(p.Trim())).ToList();
        var states = (GetStates(countryCode) ?? []).Select(p => p.Value as JsonObject).OfType<JsonObject>().ToList();
        foreach (var part in parts)
        {
            var state = states.FirstOrDefault(s => RemoveAccentsLower((string?)s["code"] ?? "") == part)
                ?? states.FirstOrDefault(s => RemoveAccentsLower((string?)s["name"] ?? "") == part);
            if (state is not null) return (string?)state["original_code"];
        }
        var cities = _cities.GetValueOrDefault(countryCode);
        return cities is null ? null : parts.Select(cities.GetValueOrDefault).FirstOrDefault(s => s is not null);
    }

    /// <summary>The user's flags in user_data/additional_flag (names of 3 characters or more),
    /// as countries.</summary>
    public List<JsonObject> CustomFlags()
    {
        var dir = Path.Combine(root, "user_data", "additional_flag");
        if (!Directory.Exists(dir)) return [];
        return [.. Directory.GetFiles(dir).Select(Path.GetFileName).OfType<string>()
            .Where(f => Path.GetFileNameWithoutExtension(f).Length >= 3)
            .Select(f => (Name: f[..^4], File: f))
            .Select(f => new JsonObject
            {
                ["name"] = f.Name, ["display_name"] = f.Name, ["en_name"] = f.Name, ["code"] = f.Name,
                ["asset"] = $"./user_data/additional_flag/{f.File}",
            })];
    }

    public static string RemoveAccentsLower(string text) => string.Concat(text.Normalize(NormalizationForm.FormKD)
        .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)).ToLowerInvariant();
}
