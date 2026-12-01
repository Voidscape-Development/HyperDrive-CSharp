using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HyperDrive.Core.Locale;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Helpers;

/// <summary>
/// Censors bad words in names (BadWordFilter.py), with the lists in assets/ngword/&lt;language&gt;.txt
/// (UTF-16, a regex per line) for the common words, the program's language and the languages
/// spoken in the player's country, and user_data/badword_whitelist.txt and badword_blacklist.txt.
/// </summary>
public sealed partial class BadWordFilter(string root, SettingsManager settings, LocaleService locale, ILogger? logger = null)
{
    public const string Setting = "general.profanity_filter";
    static readonly char[] Dividers = [' ', '_', ',', '.', '/', '-', '\\', '*'];
    static readonly Dictionary<char, string> LeetMap = new()
    {
        ['a'] = "(a|4|@)",
        ['i'] = "(i|1|l|!)",
        ['l'] = "(l|1|i|!)",
        ['u'] = "(u|v)",
        ['v'] = "(v|u)",
        ['o'] = "(o|0|@)",
        ['e'] = "(e|3)",
        ['s'] = @"(s|\$|5)",
        ['t'] = "(t|7)",
    };

    readonly ILogger _log = logger ?? NullLogger.Instance;
    // Language ("en", "en-americas", "common") -> its words as one pattern. Replaced whole once loaded.
    volatile Dictionary<string, Regex> _patterns = [];

    public HashSet<string> WhiteList { get; private set; } = [];
    public HashSet<string> BlackList { get; private set; } = [];
    public IReadOnlyDictionary<string, Regex> Patterns => _patterns;

    // =====================================================
    // WORD LISTS
    // =====================================================
    /// <summary>Loads the word lists. Python loads the patterns on a thread: run this in a Task
    /// to do the same; until it's done, only the white and black lists apply.</summary>
    public void Load()
    {
        WhiteList = LoadWordList("badword_whitelist.txt");
        BlackList = LoadWordList("badword_blacklist.txt");
        Dictionary<string, Regex> patterns = [];
        try
        {
            foreach (var file in Directory.GetFiles(Path.Combine(root, "assets", "ngword"), "*.txt"))
            {
                var lang = Path.GetFileName(file).Split('.')[0];
                var words = SplitLines(File.ReadAllText(file, Encoding.Unicode)).Select(ApplyLeet).Distinct();
                try
                {
                    // re.match: only matches at the start of the word
                    patterns[lang] = new Regex(@"\G(?:" + string.Join("|", words) + ")", RegexOptions.ExplicitCapture);
                }
                catch (ArgumentException e) { _log.LogError(e, "Could not read the bad words of {Language}", lang); }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogError(e, "Could not read the bad words"); }
        _patterns = patterns;
    }

    HashSet<string> LoadWordList(string file)
    {
        var path = Path.Combine(root, "user_data", file);
        try
        {
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "");
            }
            return [.. SplitLines(File.ReadAllText(path, Encoding.UTF8)).Where(w => w.Length > 0).Select(Countries.RemoveAccentsLower)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogError(e, "Could not read {File}", path);
            return [];
        }
    }

    // str.splitlines: no empty line after the last line break
    static string[] SplitLines(string text)
    {
        var lines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        return lines[^1] == "" ? lines[..^1] : lines;
    }

    [GeneratedRegex("[ailuvoest]")]
    private static partial Regex LeetCharacters();

    static string ApplyLeet(string word) => LeetCharacters().Replace(word, m => LeetMap[m.Value[0]]);

    // =====================================================
    // CENSORING
    // =====================================================
    bool Enabled() => settings.Get(Setting, true);

    /// <summary>The value censored when the filter is on: a text, or each text in an object
    /// (changed in place).</summary>
    public JsonNode? Censor(JsonNode? value, string? countryCode2 = null)
    {
        if (!Enabled() || value is null) return value;
        if (value is JsonValue v && v.TryGetValue(out string? text)) return CensorString(text, countryCode2);
        if (value is JsonObject o) CensorDict(o);
        return value;
    }

    public string? Censor(string? value, string? countryCode2 = null) =>
        !Enabled() || value is null ? value : CensorString(value, countryCode2);

    public void CensorDict(JsonObject dictionary)
    {
        foreach (var (key, value) in dictionary.ToList())
        {
            if (value is JsonObject o) CensorDict(o);
            else if (value is JsonValue v && v.TryGetValue(out string? text)) dictionary[key] = CensorString(text);
        }
    }

    /// <summary>The filters for a player of this country: the common words, the program's language
    /// and the languages spoken there, by language and country, continent or language alone.</summary>
    public HashSet<string> Languages(string? playerCountry)
    {
        var patterns = _patterns;
        HashSet<string> langTests = ["common"];
        // Extra languages as (language, country)
        HashSet<(string Lang, string? Country)> extra = [];

        var userLocale = locale.ProgramLocale.ToLowerInvariant();
        extra.Add(userLocale.Contains('-') ? (userLocale.Split('-')[0], userLocale.Split('-')[^1]) : (userLocale, null));

        // Languages spoken in the player's country
        if (playerCountry is not null)
            foreach (var lang in (locale.GetCountrySpokenLanguages(playerCountry.ToUpperInvariant()) as JsonArray ?? []))
                if ((string?)lang is { } l) extra.Add((l, playerCountry));

        foreach (var (language, place) in extra)
        {
            var lang = language.ToLowerInvariant();
            if (place is not null)
            {
                var country = place.ToLowerInvariant();
                var canonical = $"{lang}-{country}";
                if (patterns.ContainsKey(canonical))
                {
                    langTests.Add(canonical);
                    continue;
                }
                if (country != "" && locale.GetCountryContinent(country) is ("NA" or "SA") && patterns.ContainsKey($"{lang}-americas"))
                {
                    langTests.Add($"{lang}-americas");
                    continue;
                }
            }
            if (patterns.ContainsKey(lang)) langTests.Add(lang);
        }
        return langTests;
    }

    public string CensorString(string value, string? playerCountry = null)
    {
        var patterns = _patterns;
        var langTests = Languages(playerCountry);
        _log.LogInformation("BadWordFilter: using filters [{Filters}]", string.Join(", ", langTests));

        var testString = Countries.RemoveAccentsLower(value);
        var result = new StringBuilder();
        var start = 0;

        bool Matches(string word) => BlackList.Contains(word)
            || (!WhiteList.Contains(word) && langTests.Any(l => patterns.TryGetValue(l, out var p) && p.IsMatch(word)));

        // The original text of a word, or *** for a bad one. Removing accents can change the
        // length, then the positions are the tested text's, as in Python.
        void Word(int end, bool last)
        {
            if (end <= start) return;
            if (Matches(testString[start..end])) result.Append("***");
            else result.Append(start >= value.Length ? "" : last ? value[start..] : value[start..Math.Min(end, value.Length)]);
        }

        for (var i = 0; i < testString.Length; i++)
            if (Dividers.Contains(testString[i]))
            {
                Word(i, false);
                result.Append(testString[i]);
                start = i + 1;
            }
        Word(testString.Length, true);

        var censored = result.ToString();
        if (value != censored) _log.LogInformation("{Value} -> {Censored}", value, censored);
        return censored;
    }
}
