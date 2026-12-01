using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Locale;

/// <summary>The user's match and phase names (user_data/tournament_terms.json): names replacing
/// the built-in ones by key, and names of their own.</summary>
public sealed record TournamentTerms(
    [property: JsonPropertyName("match")] Dictionary<string, string> Match,
    [property: JsonPropertyName("phase")] Dictionary<string, string> Phase,
    [property: JsonPropertyName("custom_match")] List<string> CustomMatch,
    [property: JsonPropertyName("custom_phase")] List<string> CustomPhase)
{
    /// <summary>The terms without empty and invalid entries.</summary>
    public static TournamentTerms Normalize(JsonNode? terms)
    {
        var o = terms as JsonObject ?? [];
        Dictionary<string, string> Names(string kind) => (o[kind] as JsonObject ?? [])
            .Where(p => p.Value is JsonValue v && v.TryGetValue(out string? s) && s.Trim() != "")
            .ToDictionary(p => p.Key, p => p.Value!.GetValue<string>());
        List<string> Extras(string kind) => [.. (o[$"custom_{kind}"] as JsonArray ?? [])
            .Select(v => v is JsonValue x && x.TryGetValue(out string? s) ? s.Trim() : "")
            .Where(s => s != "").Distinct()];
        return new(Names("match"), Names("phase"), Extras("match"), Extras("phase"));
    }
}

/// <summary>
/// The program's languages and the tournament terms (LocaleHelper.py, without its Qt widgets).
/// Three locales: the program's (its text), the export's (names sent to the layouts) and the
/// fighting game terms' (round and phase names). Each is a setting, or the OS's languages.
/// </summary>
public sealed class LocaleService(string root, SettingsManager settings, ILogger? logger = null)
{
    readonly ILogger _log = logger ?? NullLogger.Instance;
    Dictionary<string, Dictionary<string, string>> _defaultNames = new() { ["match"] = [], ["phase"] = [] };

    public string ProgramLocale { get; private set; } = "en-US";
    public string ExportLocale { get; private set; } = "en-US";
    public string FgTermLocale { get; private set; } = "en-US";

    /// <summary>The names in use: the built-in ones in the terms' language, with the user's on top.</summary>
    public IReadOnlyDictionary<string, string> MatchNames { get; private set; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> PhaseNames { get; private set; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, Dictionary<string, string>> DefaultNames => _defaultNames;
    public TournamentTerms CustomTerms { get; private set; } = TournamentTerms.Normalize(null);

    /// <summary>src/i18n/mapping.json: the program's languages ({code: [native name, English
    /// name]}), and the locales each asset language key is used for.</summary>
    public JsonObject Languages { get; private set; } = [];
    public JsonObject Remapping { get; private set; } = [];

    /// <summary>The match or phase names changed.</summary>
    public event Action? TermsChanged;

    Dictionary<string, (JsonNode? Languages, string Continent)> _countries = [];

    string I18n => Path.Combine(root, "src", "i18n");
    string CustomTermsFile => Path.Combine(root, "user_data", "tournament_terms.json");

    /// <summary>Loads the languages, the locales and the round names. uiLanguages are the OS's
    /// (CultureInfo.CurrentUICulture without them).</summary>
    public void Load(IReadOnlyList<string>? uiLanguages = null)
    {
        var mapping = JsonNode.Parse(File.ReadAllText(Path.Combine(I18n, "mapping.json")))!;
        Languages = mapping["languages"]?.DeepClone() as JsonObject ?? [];
        Remapping = mapping["remapping"]?.DeepClone() as JsonObject ?? [];
        var countries = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "assets", "data_countries.json")))!.AsObject();
        _countries = countries.ToDictionary(p => p.Key,
            p => (p.Value?["languages"]?.DeepClone(), p.Value?["continent"]?.GetValue<string>() ?? ""));
        LoadLocales(uiLanguages ?? [CultureInfo.CurrentUICulture.Name]);
        LoadRoundNames();
    }

    void LoadLocales(IReadOnlyList<string> uiLanguages)
    {
        string? Setting(string key) => settings.Get<string?>(key, null) is { } v && v != "default" ? v : null;
        IReadOnlyList<string> current = Setting("program_language") is { } program ? [program] : uiLanguages;
        _log.LogInformation("OS locale: {Locales}", string.Join(", ", uiLanguages));

        // The first locale with a translation, exact or by its language
        var available = ProgramLanguages();
        ProgramLocale = current.FirstOrDefault(l => available.Any(a => a == l || a == l.Split('-')[0])) ?? ProgramLocale;
        ExportLocale = Setting("game_asset_language") ?? current[0];
        FgTermLocale = Setting("fg_term_language") ?? current[0];
    }

    /// <summary>The languages the program is translated to (src/i18n/HyperDrive_&lt;lang&gt;.ts).</summary>
    public string[] ProgramLanguages() => Directory.Exists(I18n)
        ? [.. Directory.GetFiles(I18n, "HyperDrive_*.ts").Select(f => Path.GetFileNameWithoutExtension(f)["HyperDrive_".Length..])]
        : [];

    public JsonNode? GetCountrySpokenLanguages(string countryCode) =>
        _countries.TryGetValue(countryCode.ToUpperInvariant(), out var c) ? c.Languages?.DeepClone() : new JsonArray();

    public string GetCountryContinent(string countryCode) =>
        _countries.TryGetValue(countryCode.ToUpperInvariant(), out var c) ? c.Continent : "";

    /// <summary>The asset language key a locale is remapped to, if any.</summary>
    public string? GetRemaps(string language) => Remapping
        .FirstOrDefault(p => p.Value is JsonArray langs && langs.Any(l => (string?)l == language.Replace('-', '_'))).Key;

    // =====================================================
    // ROUND NAMES
    // =====================================================
    void LoadRoundNames()
    {
        try
        {
            var dir = Path.Combine(I18n, "tournament_term");
            var original = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "en.json")))!;
            JsonNode? translated = null;
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                var lang = Path.GetFileName(file).Split('.')[0];
                if (lang == FgTermLocale)
                {
                    translated = JsonNode.Parse(File.ReadAllText(file));
                    break;
                }
                // A more generic language file: good enough without a specific one
                if (lang == FgTermLocale.Split('-')[0]) translated = JsonNode.Parse(File.ReadAllText(file));
            }
            // Terms missing from the translation stay in English
            foreach (var kind in new[] { "match", "phase" })
                _defaultNames[kind] = new[] { original[kind], translated?[kind] }
                    .SelectMany(o => o as JsonObject ?? [])
                    .GroupBy(p => p.Key).ToDictionary(g => g.Key, g => (string)g.Last().Value!);
        }
        catch (Exception e) { _log.LogError(e, "Loading the round names failed"); }
        ApplyCustomTerms(LoadCustomTerms());
    }

    public TournamentTerms LoadCustomTerms()
    {
        try
        {
            return TournamentTerms.Normalize(File.Exists(CustomTermsFile) ? JsonNode.Parse(File.ReadAllText(CustomTermsFile)) : null);
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Custom Tournament Terms could not be loaded.");
            return TournamentTerms.Normalize(null);
        }
    }

    public void ApplyCustomTerms(TournamentTerms terms)
    {
        CustomTerms = terms;
        MatchNames = Merge(_defaultNames["match"], terms.Match);
        PhaseNames = Merge(_defaultNames["phase"], terms.Phase);
    }

    static Dictionary<string, string> Merge(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Concat(b).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value);

    /// <summary>Saves the user's terms and applies them right away.</summary>
    public bool SaveCustomTerms(JsonNode? terms)
    {
        var normalized = TournamentTerms.Normalize(terms);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CustomTermsFile)!);
            File.WriteAllText(CustomTermsFile, JsonSerializer.Serialize(normalized, Json.Indented));
        }
        catch (Exception e)
        {
            _log.LogError(e, "Saving the tournament terms failed");
            return false;
        }
        ApplyCustomTerms(normalized);
        TermsChanged?.Invoke();
        return true;
    }

    // =====================================================
    // NAMES TO PICK FROM
    // =====================================================
    static string Format(string text, params object[] args)
    {
        try { return string.Format(CultureInfo.InvariantCulture, text, args); }
        catch (FormatException) { return text; }
    }

    static IEnumerable<KeyValuePair<string, string>> ByName(IReadOnlyDictionary<string, string> names) =>
        names.OrderBy(p => p.Value, StringComparer.Ordinal);

    /// <summary>The phase names to pick from: the user's, then the built-in ones by name, with
    /// "{0}" ones (pools) for A to D.</summary>
    public List<string> PhaseNameOptions()
    {
        IEnumerable<string> Names() => CustomTerms.CustomPhase.Concat(ByName(PhaseNames).SelectMany(p =>
            !p.Value.Contains("{0}") ? [p.Value] : p.Key.Contains("top") ? [] : "ABCD".Select(l => Format(p.Value, l))));
        return [.. Names().Distinct()];
    }

    /// <summary>The match names to pick from: the user's, then the built-in ones by name, "{0}"
    /// ones numbered (best of 1 to 9), and the qualifier ones for the usual top N.</summary>
    public List<string> MatchNameOptions()
    {
        var names = new List<string>(CustomTerms.CustomMatch);
        void Add(string name)
        {
            if (!names.Contains(name)) names.Add(name);
        }
        foreach (var (key, name) in ByName(MatchNames))
        {
            if (name.Contains("{0}") && key.Contains("qualifier"))
            {
                // Qualifier names are added even when listed already
                string Top(int n) => Format(PhaseNames.GetValueOrDefault("top_n") ?? "", n);
                var winners = MatchNames.GetValueOrDefault("qualifier_winners_indicator") ?? "";
                var losers = MatchNames.GetValueOrDefault("qualifier_losers_indicator") ?? "";
                foreach (var n in new[] { 8, 16, 32 }) names.Add(Format(name, Top(n), winners));
                foreach (var n in new[] { 6, 8, 12, 16, 24, 32 }) names.Add(Format(name, Top(n), losers));
            }
            else if (name.Contains("{0}"))
                for (var i = 0; i < 5; i++) Add(Format(name, (key == "best_of" ? 2 * i + 1 : i + 1).ToString()));
            else if (!key.Contains("indicator")) Add(name);
        }
        return names;
    }
}
