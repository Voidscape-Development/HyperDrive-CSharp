using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HyperDrive.Core.Locale;

namespace HyperDrive.Core.Helpers;

/// <summary>
/// The descriptive text (alt text) for a results image: the standings of program_state's
/// player_list, in the simple mode's options or the user's templates (AltTextHelper.py, without
/// its tooltip). Texts are translated in the "altText" context, in English without translations.
/// </summary>
public sealed partial class AltText(SettingsManager settings, StateManager? state = null, Translations? translations = null)
{
    /// <summary>Where the descriptive text options are kept in the settings.</summary>
    public const string OptionsKey = "alt_text";

    /// <summary>Options of the simple mode, and which mode is used. The header and footer text and
    /// the templates aren't here: their defaults are translated, so they come from methods.</summary>
    public static JsonObject DefaultOptions() => new()
    {
        ["mode"] = "simple",
        ["show_date"] = true,
        ["show_game"] = true,
        ["show_country"] = true,
        ["show_characters"] = true,
        ["show_variants"] = true,
        ["show_seed"] = false,
        ["show_twitter"] = false,
        ["show_pronoun"] = false,
        ["show_bracket_link"] = false,
        ["show_commentators"] = true,
    };

    /// <summary>What each template can use: {name} is replaced by the value, and a part in [[ ]]
    /// is left out when any of the values in it is empty.</summary>
    public static readonly Dictionary<string, string[]> TemplatePlaceholders = new()
    {
        ["header"] = ["tournament", "TOURNAMENT", "event", "date", "game", "entrants", "bracket_link", "commentators"],
        ["entry"] = ["placement", "team", "players", "seed"],
        ["player"] = ["name", "gamertag", "prefix", "real_name", "twitter", "pronoun", "country", "state", "characters", "characters_variants", "seed"],
        ["footer"] = ["tournament", "TOURNAMENT", "event", "date", "game", "entrants", "bracket_link", "commentators"],
    };

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\[\[(.*?)\]\]", RegexOptions.Singleline)]
    private static partial Regex Optional();

    /// <summary>An entrant of the standings.</summary>
    public sealed record Entry(string Placement, string Team, List<Dictionary<string, string>> Players, string Seed);

    string Tr(string source) => translations?.Translate("altText", source) ?? source;

    // =====================================================
    // OPTIONS AND TEMPLATES
    // =====================================================
    public string DefaultFooterText() => Tr("Stream powered by HyperDrive");

    /// <summary>Close to the simple mode's defaults, as a starting point.</summary>
    public Dictionary<string, string> DefaultTemplates() => new()
    {
        ["header"] = "{TOURNAMENT}\n{event}[[ - {date}]]\n[[" + Tr("Game:") + " {game}]]\n\n" + Tr("Standings:").ToUpperInvariant(),
        ["entry"] = "{placement}/ [[{team}: ]]{players}",
        ["player"] = "{name}[[ ({country})]][[ ({characters_variants})]]",
        ["footer"] = "[[" + Tr("Commentators:") + " {commentators}]]\n" + DefaultFooterText(),
    };

    public JsonObject LoadOptions()
    {
        var options = DefaultOptions();
        options["header_text"] = "";
        options["footer_text"] = DefaultFooterText();
        foreach (var (part, template) in DefaultTemplates()) options[$"template_{part}"] = template;
        if (settings.Get(OptionsKey, new JsonObject()) is JsonObject saved)
            foreach (var (key, value) in saved)
                if (options.ContainsKey(key)) options[key] = value?.DeepClone();
        return options;
    }

    public void SaveOptions(JsonObject options) => settings.Set(OptionsKey, options.DeepClone());

    /// <summary>Replaces {name} with values[name]. A part in [[ ]] is left out when any value in
    /// it is empty. Unknown names are left as they are, so a typo shows.</summary>
    public static string FillTemplate(string template, IReadOnlyDictionary<string, string> values)
    {
        string Value(Match m) => values.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value;
        var filled = Optional().Replace(template, m =>
        {
            var section = m.Groups[1].Value;
            var empty = Placeholder().Matches(section).Any(p => values.TryGetValue(p.Groups[1].Value, out var v) && v == "");
            return empty ? "" : Placeholder().Replace(section, Value);
        });
        return Placeholder().Replace(filled, Value);
    }

    // =====================================================
    // DATA
    // =====================================================
    /// <summary>out/program_state.json, with the latest changes.</summary>
    public JsonObject LoadProgramState()
    {
        if (state is null) return [];
        state.FlushPendingSave();
        return JsonNode.Parse(File.ReadAllText(state.StatePath)) as JsonObject ?? [];
    }

    public static int CalculatePlacementMath(int x, string bracketType = "DOUBLE_ELIMINATION")
    {
        // Due to how the logs work, if the player is first seed the value is always 0
        if (x <= 1) return 0;
        var singleElim = (int)Math.Floor(Math.Log2(x - 1));
        var doubleElim = (int)Math.Ceiling(Math.Log2(2.0 * x / 3));
        return bracketType switch
        {
            "DOUBLE_ELIMINATION" => singleElim + doubleElim,
            "SINGLE_ELIMINATION" => singleElim,
            _ => 0,
        };
    }

    public static int CalculatePlacement(int x, string bracketType = "DOUBLE_ELIMINATION")
    {
        // Python loops forever below 1
        if (x <= 4) return x;
        var placementMath = CalculatePlacementMath(x, bracketType);
        var change = x;
        while (CalculatePlacementMath(change, bracketType) == placementMath) change--;
        return change + 1;
    }

    public static string FormatTwitter(JsonNode? handle)
    {
        var text = Str(handle).Trim().TrimStart('@');
        return text != "" ? "@" + text : "";
    }

    public static string FormatSeed(JsonNode? seed)
    {
        if (!Json.Truthy(seed)) return "";
        int? value = Json.Number(seed) is { } n ? (int)n
            : seed is JsonValue v && v.TryGetValue(out string? s) && int.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i) ? i
            : seed is JsonValue b && b.TryGetValue(out bool t) ? (t ? 1 : 0) : null;
        return value > 0 ? value.Value.ToString(CultureInfo.InvariantCulture) : "";
    }

    // Python's str(value or "")
    static string Str(JsonNode? node) => Json.Truthy(node) ? Json.PyText(node) : "";

    /// <summary>The values the text is made of, from program_state.json's data.</summary>
    public static (Dictionary<string, string> General, List<Entry> Entries) CollectData(
        JsonObject data, string bracketLink = "", string bracketType = "DOUBLE_ELIMINATION")
    {
        var info = data["tournamentInfo"] as JsonObject ?? [];
        var commentators = (data["commentary"] as JsonObject ?? [])
            .Select(c => (c.Value as JsonObject)?["mergedName"]).Where(Json.Truthy).Select(Json.PyText);
        var tournament = Str(info["tournamentName"]);
        if (bracketLink == "" && Json.Truthy(info["shortLink"])) bracketLink = $"https://start.gg/{Json.PyText(info["shortLink"])}";

        var general = new Dictionary<string, string>
        {
            ["tournament"] = tournament,
            ["TOURNAMENT"] = tournament.ToUpperInvariant(),
            ["event"] = Str(info["eventName"]),
            ["date"] = Str(info["startAt"]),
            ["game"] = Str((data["game"] as JsonObject)?["name"]),
            ["entrants"] = Str(info["numEntrants"]),
            ["bracket_link"] = bracketLink,
            ["commentators"] = string.Join(" / ", commentators),
        };

        List<Entry> entries = [];
        foreach (var (slotId, slotNode) in (data["player_list"] as JsonObject)?["slot"] as JsonObject ?? [])
        {
            var slot = slotNode as JsonObject ?? [];
            List<Dictionary<string, string>> players = [];
            foreach (var (_, playerNode) in slot["player"] as JsonObject ?? [])
            {
                var player = playerNode as JsonObject ?? [];
                if (!Json.Truthy(player["mergedName"])) continue;
                List<string> characters = [], variants = [];
                foreach (var (_, character) in player["character"] as JsonObject ?? [])
                {
                    var name = (character as JsonObject)?["name"];
                    if (!Json.Truthy(name)) continue;
                    characters.Add(Json.PyText(name));
                    var variant = ((character as JsonObject)?["variant"] as JsonObject)?["name"];
                    variants.Add(Json.Truthy(variant) ? $"{Json.PyText(name)} - {Json.PyText(variant)}" : Json.PyText(name));
                }
                players.Add(new()
                {
                    ["name"] = Str(player["mergedName"]),
                    ["gamertag"] = Str(player["name"]),
                    ["prefix"] = Str(player["team"]),
                    ["real_name"] = Str(player["real_name"]),
                    ["twitter"] = FormatTwitter(player["twitter"]),
                    ["pronoun"] = Str(player["pronoun"]),
                    ["country"] = Str((player["country"] as JsonObject)?["code"]),
                    ["state"] = Str((player["state"] as JsonObject)?["code"]),
                    ["characters"] = string.Join(" / ", characters),
                    ["characters_variants"] = string.Join(" / ", variants),
                    ["seed"] = FormatSeed(player["seed"]),
                });
            }
            // An empty slot
            if (players.Count == 0 && !Json.Truthy(slot["name"])) continue;
            var placement = int.TryParse(slotId.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id)
                ? CalculatePlacement(id, bracketType).ToString(CultureInfo.InvariantCulture) : slotId;
            // The entrant's seed, from its first player that has one
            entries.Add(new(placement, Str(slot["name"]), players, players.Select(p => p["seed"]).FirstOrDefault(s => s != "") ?? ""));
        }
        return (general, entries);
    }

    // =====================================================
    // RENDERING
    // =====================================================
    public string RenderSimple(Dictionary<string, string> general, List<Entry> entries, JsonObject options)
    {
        bool On(string key) => Json.Truthy(options[key]);
        string Text(string key) => Str(options[key]);
        List<string> lines = [];
        if (On("header_text")) lines.Add(Text("header_text"));
        if (general["TOURNAMENT"] != "") lines.Add(general["TOURNAMENT"]);
        var eventLine = general["event"];
        if (On("show_date") && general["date"] != "") eventLine = eventLine != "" ? $"{eventLine} - {general["date"]}" : general["date"];
        if (eventLine != "") lines.Add(eventLine);
        if (On("show_game") && general["game"] != "") lines.Add(Tr("Game:") + " " + general["game"]);
        if (On("show_bracket_link") && general["bracket_link"] != "") lines.Add(Tr("Bracket:") + " " + general["bracket_link"]);
        lines.Add("");
        lines.Add(Tr("Standings:").ToUpperInvariant());

        foreach (var entry in entries)
        {
            var players = string.Join(" / ", entry.Players.Select(player =>
            {
                var text = player["name"];
                if (On("show_twitter") && player["twitter"] != "") text += $" {player["twitter"]}";
                if (On("show_pronoun") && player["pronoun"] != "") text += $" ({player["pronoun"]})";
                List<string> details = [];
                if (On("show_country") && player["country"] != "") details.Add(player["country"]);
                if (On("show_characters"))
                {
                    var characters = player[On("show_variants") ? "characters_variants" : "characters"];
                    if (characters != "") details.Add(characters);
                }
                return details.Count > 0 ? $"{text} ({string.Join(", ", details)})" : text;
            }));
            var line = entry.Team != "" ? $"{entry.Placement}/ {entry.Team} [{players}]" : $"{entry.Placement}/ {players}";
            if (On("show_seed") && entry.Seed != "") line += " - " + Tr("Seed {0}").Replace("{0}", entry.Seed);
            lines.Add(line);
        }

        List<string> footer = [];
        if (On("show_commentators") && general["commentators"] != "") footer.Add(Tr("Commentators:") + " " + general["commentators"]);
        if (On("footer_text")) footer.Add(Text("footer_text"));
        if (footer.Count > 0)
        {
            lines.Add("");
            lines.Add("");
            lines.AddRange(footer);
        }
        return string.Join("\n", lines);
    }

    public string RenderTemplate(Dictionary<string, string> general, List<Entry> entries, JsonObject options)
    {
        var templates = DefaultTemplates();
        foreach (var part in templates.Keys.ToList())
            if (options[$"template_{part}"] is JsonValue v && v.TryGetValue(out string? template)) templates[part] = template;

        var entryLines = entries.Select(entry => FillTemplate(templates["entry"], new Dictionary<string, string>
        {
            ["placement"] = entry.Placement,
            ["team"] = entry.Team,
            ["players"] = string.Join(" / ", entry.Players.Select(p => FillTemplate(templates["player"], p))),
            ["seed"] = entry.Seed,
        }));
        string[] parts = [FillTemplate(templates["header"], general), string.Join("\n", entryLines), FillTemplate(templates["footer"], general)];
        return string.Join("\n\n", parts.Where(p => p.Trim() != "").Select(p => p.Trim('\n')));
    }

    public string Generate(JsonObject data, JsonObject? options = null, string bracketLink = "", string bracketType = "DOUBLE_ELIMINATION")
    {
        options ??= LoadOptions();
        var (general, entries) = CollectData(data, bracketLink, bracketType);
        var text = options["mode"] is JsonValue mode && mode.TryGetValue(out string? m) && m == "template"
            ? RenderTemplate(general, entries, options)
            : RenderSimple(general, entries, options);
        return text.Trim('\n');
    }

    /// <summary>The text for the standings in program_state.json, with the tournament's link.</summary>
    public string GenerateTopN(string bracketType = "DOUBLE_ELIMINATION", JsonObject? options = null) =>
        Generate(LoadProgramState(), options, Str(settings.Get("TOURNAMENT_URL")), bracketType);
}
