using System.Text.Json;
using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Helpers;

namespace HyperDrive.App.Panels.Stage;

/// <summary>Rulesets as Python keeps them: in the state (vars(Ruleset)), saved in
/// user_data/rulesets.json, and start.gg's (assets/rulesets.json).</summary>
public static class Rulesets
{
    public const string Neutral = "neutral", Counterpick = "counterpick", Off = "off";

    /// <summary>The usual 1, 2, 1, for a ruleset without a strike order.</summary>
    public static readonly int[] DefaultStrikeOrder = [1, 2, 1];

    public static string? Codename(JsonNode? stage) => stage is JsonObject o && o["codename"] is { } c ? Json.PyText(c) : null;

    static JsonArray Ints(IEnumerable<int> values) => [.. values.Select(v => (JsonNode)v)];

    static JsonObject Bans(Dictionary<string, int> bans) => new(bans.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value)));

    /// <summary>vars(ruleset): what score.ruleset and score.&lt;n&gt;.ruleset hold.</summary>
    public static JsonObject ToState(StageRuleset r) => new()
    {
        ["name"] = r.Name,
        ["neutralStages"] = new JsonArray([.. r.NeutralStages.Select(s => s.DeepClone())]),
        ["counterpickStages"] = new JsonArray([.. r.CounterpickStages.Select(s => s.DeepClone())]),
        ["banByMaxGames"] = Bans(r.BanByMaxGames),
        ["useDSR"] = r.UseDSR,
        ["useMDSR"] = r.UseMDSR,
        ["banCount"] = r.BanCount,
        ["strikeOrder"] = Ints(r.StrikeOrder),
        ["videogame"] = r.Videogame,
        ["errors"] = new JsonArray(),
    };

    /// <summary>As saved in user_data/rulesets.json: stages by English name.</summary>
    public static JsonObject ToSaved(StageRuleset r)
    {
        var saved = ToState(r);
        saved["neutralStages"] = new JsonArray([.. r.NeutralStages.Select(s => s["en_name"]?.DeepClone())]);
        saved["counterpickStages"] = new JsonArray([.. r.CounterpickStages.Select(s => s["en_name"]?.DeepClone())]);
        return saved;
    }

    /// <summary>What changes the stage strike rules, to tell if it must restart.</summary>
    public static string Signature(StageRuleset r) => new JsonObject
    {
        ["banByMaxGames"] = Bans(new(r.BanByMaxGames.OrderBy(p => p.Key, StringComparer.Ordinal))),
        ["banCount"] = r.BanCount,
        ["counterpick"] = new JsonArray([.. r.CounterpickStages.Select(s => (JsonNode?)Codename(s))]),
        ["neutral"] = new JsonArray([.. r.NeutralStages.Select(s => (JsonNode?)Codename(s))]),
        ["strikeOrder"] = Ints(r.StrikeOrder),
        ["useDSR"] = r.UseDSR,
        ["useMDSR"] = r.UseMDSR,
    }.ToJsonString();

    public static StageRuleset Copy(StageRuleset r) => new()
    {
        Name = r.Name, NeutralStages = [.. r.NeutralStages.Select(s => s.DeepClone().AsObject())],
        CounterpickStages = [.. r.CounterpickStages.Select(s => s.DeepClone().AsObject())],
        BanByMaxGames = new(r.BanByMaxGames), UseDSR = r.UseDSR, UseMDSR = r.UseMDSR, BanCount = r.BanCount,
        StrikeOrder = [.. r.StrikeOrder], Videogame = r.Videogame,
    };

    static int Int(JsonNode? node) => Json.Number(node) is { } n && !double.IsNaN(n) ? (int)n : 0;
    static bool Bool(JsonNode? node) => Truthy(node);

    /// <summary>Python's bool() of a JSON value.</summary>
    public static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        _ => node.GetValueKind() switch
        {
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.String => node.GetValue<string>() != "",
            JsonValueKind.Number => Json.Number(node) != 0,
            _ => true,
        },
    };

    static Dictionary<string, int> BanMap(JsonNode? node) => (node as JsonObject ?? [])
        .Where(p => Json.Number(p.Value) is not null).ToDictionary(p => p.Key, p => Int(p.Value));

    static List<int> Order(JsonNode? node) => [.. (node as JsonArray ?? []).Where(n => Json.Number(n) is not null).Select(Int)];

    /// <summary>A ruleset of user_data/rulesets.json, its stages (English names) looked up in the
    /// game's stage_to_codename; ones the game doesn't have are left out.</summary>
    public static StageRuleset FromSaved(JsonObject saved, JsonObject stages)
    {
        List<JsonObject> Stages(JsonNode? names) => [.. (names as JsonArray ?? [])
            .Select(n => n is null ? null : stages[Json.PyText(n)] as JsonObject).OfType<JsonObject>().Select(s => s.DeepClone().AsObject())];
        return new()
        {
            Name = saved["name"] is { } name ? Json.PyText(name) : "",
            NeutralStages = Stages(saved["neutralStages"]),
            CounterpickStages = Stages(saved["counterpickStages"]),
            BanByMaxGames = BanMap(saved["banByMaxGames"]),
            UseDSR = Bool(saved["useDSR"]),
            UseMDSR = Bool(saved["useMDSR"]),
            BanCount = Int(saved["banCount"]),
            StrikeOrder = Order(saved["strikeOrder"]),
            Videogame = saved["videogame"] is { } game ? Json.PyText(game) : "",
        };
    }

    /// <summary>One of start.gg's rulesets, its stages (start.gg ids) looked up in the game's
    /// stage_to_codename.</summary>
    public static StageRuleset FromStartGG(JsonObject ruleset, JsonObject stages)
    {
        var settings = ruleset["settings"] as JsonObject;
        List<JsonObject> Stages(string kind) => [.. (settings?["stages"]?[kind] as JsonArray ?? [])
            .Select(id => stages.Select(s => s.Value).OfType<JsonObject>()
                .FirstOrDefault(s => s["smashgg_id"] is { } sid && Json.PyText(sid) == Json.PyText(id)))
            .OfType<JsonObject>().Select(s => s.DeepClone().AsObject())];
        var flags = settings?["additionalFlags"] as JsonObject;
        return new()
        {
            Name = ruleset["name"] is { } name ? Json.PyText(name) : "",
            NeutralStages = Stages("neutral"),
            CounterpickStages = Stages("counterpick"),
            StrikeOrder = Order(settings?["strikeOrder"]),
            UseDSR = Bool(flags?["useDSR"]),
            UseMDSR = Bool(flags?["useMDSR"]),
            BanCount = Int(flags?["banCount"]),
            BanByMaxGames = BanMap(flags?["banCountByMaxGames"]),
        };
    }

    /// <summary>Reads a JSON list of rulesets, or an empty one.</summary>
    public static List<JsonObject> ReadList(string path)
    {
        try { return [.. (JsonNode.Parse(File.ReadAllBytes(path)) as JsonArray ?? []).OfType<JsonObject>()]; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    static readonly JsonSerializerOptions Saving = new(Json.Indented) { IndentSize = 4 };

    /// <summary>Writes the user's rulesets as Python did: keys sorted, indented by 4.</summary>
    public static void WriteList(string path, IEnumerable<JsonObject> rulesets) =>
        File.WriteAllText(path, new JsonArray([.. rulesets.Select(r => Sorted(r))]).ToJsonString(Saving));

    static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Sorted)]),
        _ => node?.DeepClone(),
    };

    // =====================================================
    // THE STRIKE ORDER
    // =====================================================
    /// <summary>What's wrong with the strike order for the neutral stages, or null. No neutral
    /// stages is not wrong: there's nothing to strike.</summary>
    public static string? StrikeIssue(IReadOnlyList<int> order, int neutralCount)
    {
        var needed = neutralCount - 1;
        var struck = order.Sum();
        if (neutralCount == 0 || struck == needed) return null;
        return struck < needed
            ? string.Format(Tr.App("Strike {0} more: {1} neutral stages need {2} strikes."), needed - struck, neutralCount, needed)
            : string.Format(Tr.App("Strike {0} fewer: {1} neutral stages need {2} strikes."), struck - needed, neutralCount, needed);
    }

    /// <summary>The neutral stages in strike order: "A" or "B" (who strikes it), "over" (a strike
    /// too many), "left" (not struck: a strike is missing) or "play" (the one played).</summary>
    public static List<string> StrikePips(IReadOnlyList<int> order, int neutralCount)
    {
        var needed = Math.Max(neutralCount - 1, 0);
        var pips = new List<string>();
        for (var i = 0; i < order.Count; i++)
            for (var n = 0; n < order[i]; n++)
                pips.Add(pips.Count < needed ? (i % 2 == 0 ? "A" : "B") : "over");
        var left = neutralCount - order.Sum();
        pips.AddRange(Enumerable.Repeat("left", Math.Max(left - 1, 0)));
        if (left >= 1) pips.Add("play");
        return pips;
    }
}
