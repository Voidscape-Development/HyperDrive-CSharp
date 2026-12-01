using System.Globalization;
using System.Text.Json.Nodes;
using HyperDrive.Core.Players;

namespace HyperDrive.Core.Tournament;

/// <summary>
/// Placement math shared by the Upset Factor and the Seed Performance Rating (SeedPerformance.py).
/// Both count the "placement rounds" a seed or placement is worth: the distinct placements above
/// it (in double elimination 1st, 2nd, 3rd, 4th, 5th, 7th, 9th, 13th... are 0, 1, 2, 3, 4, 5, 6, 7...).
/// </summary>
public static class SeedPerformance
{
    public const string SingleElimination = "SINGLE_ELIMINATION";
    public const string DoubleElimination = "DOUBLE_ELIMINATION";

    /// <summary>Placement rounds above seed or placement x (0 for types the math doesn't cover).</summary>
    public static int PlacementRounds(string? bracketType, int x)
    {
        if (x <= 1) return 0;
        var single = (int)Math.Floor(Math.Log2(x - 1));
        return bracketType switch
        {
            DoubleElimination => single + (int)Math.Ceiling(Math.Log2(2.0 * x / 3)),
            SingleElimination => single,
            _ => 0,
        };
    }

    /// <summary>The type to rate an event's placements with: double elimination if any phase is
    /// (or none is single elimination), single elimination otherwise.</summary>
    public static string EventBracketType(IEnumerable<string?>? phaseTypes)
    {
        var types = (phaseTypes ?? []).ToList();
        return !types.Contains(DoubleElimination) && types.Contains(SingleElimination) ? SingleElimination : DoubleElimination;
    }

    /// <summary>Placement rounds better (positive) or worse than the seed, or null without both.</summary>
    public static int? SeedPerformanceRating(string? bracketType, JsonNode? seed, JsonNode? placement)
    {
        if (ToInt(seed) is not { } s || ToInt(placement) is not { } p || s < 1 || p < 1) return null;
        if (bracketType is not (SingleElimination or DoubleElimination)) bracketType = DoubleElimination;
        return PlacementRounds(bracketType, s) - PlacementRounds(bracketType, p);
    }

    /// <summary>Python's int(): whole numbers, numbers truncated, texts of a whole number.</summary>
    public static int? ToInt(JsonNode? value) => value switch
    {
        JsonValue v when Json.Number(v) is { } n => (int)n,
        JsonValue v when v.TryGetValue(out string? s) && int.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) => n,
        _ => null,
    };
}

/// <summary>
/// Finishes the sets the providers return for completed_sets (CompletedSetsHelper.py). Each player
/// of a set's winner_team/loser_team comes with its raw "country_code", "state_code" and
/// "character_keys" (in order of first use); they become country/state objects with flags (from
/// the local player database when the provider has none) and characters with assets, and each set
/// gets its upset_factor.
/// </summary>
public static class CompletedSets
{
    /// <summary>Placement rounds the winner was expected to finish below the loser (0 when the
    /// better or an equal seed won, or the seeds are unknown).</summary>
    public static int UpsetFactor(string? bracketType, JsonNode? winnerSeed, JsonNode? loserSeed)
    {
        if (SeedPerformance.ToInt(winnerSeed) is not { } w || SeedPerformance.ToInt(loserSeed) is not { } l
            || w <= 0 || l <= 0 || w <= l) return 0;
        var type = bracketType == SeedPerformance.SingleElimination ? bracketType : SeedPerformance.DoubleElimination;
        return Math.Max(0, SeedPerformance.PlacementRounds(type, w) - SeedPerformance.PlacementRounds(type, l));
    }

    /// <summary>Adds a character key to a player's list, keeping first-use order.</summary>
    public static void AddCharacterKey(List<string> keys, string? key)
    {
        if (!string.IsNullOrEmpty(key) && !keys.Contains(key)) keys.Add(key);
    }

    /// <summary>location(prefix, gamertag, country code, state code) gives the player's country
    /// and state, character(key) a character or null.</summary>
    public static JsonObject FinishPlayer(JsonObject player, Func<string?, string?, string?, string?, (JsonObject, JsonObject)> location,
        Func<string, JsonObject?> character)
    {
        string? Take(string key)
        {
            var value = (string?)player[key];
            player.Remove(key);
            return value;
        }
        var (country, state) = location((string?)player["sponsor"], (string?)player["gamertag"], Take("country_code"), Take("state_code"));
        player["country"] = country;
        player["state"] = state;
        var keys = player["character_keys"] as JsonArray ?? [];
        player.Remove("character_keys");
        var characters = new JsonObject();
        foreach (var data in keys.Select(k => (string?)k).OfType<string>().Select(character).OfType<JsonObject>())
            characters[(characters.Count + 1).ToString()] = data;
        player["characters"] = characters;
        return player;
    }

    public static JsonArray FinishSets(JsonArray sets, Func<string?, string?, string?, string?, (JsonObject, JsonObject)> location,
        Func<string, JsonObject?> character)
    {
        foreach (var set in sets.OfType<JsonObject>())
        {
            var type = set["bracket_type"] is JsonValue t && (string?)t is { Length: > 0 } s ? s : SeedPerformance.DoubleElimination;
            set["bracket_type"] = type;
            set["upset_factor"] = UpsetFactor(type, set["winner_seed"], set["loser_seed"]);
            foreach (var side in new[] { "winner_team", "loser_team" })
                foreach (var player in (set[side] as JsonObject ?? []).Select(p => p.Value).OfType<JsonObject>())
                    FinishPlayer(player, location, character);
        }
        return sets;
    }

    /// <summary>The provider's location, or the local player database's when it has no country.</summary>
    public static (JsonObject Country, JsonObject State) Location(IProviderContext context,
        string? prefix, string? gamertag, string? countryCode, string? stateCode)
    {
        if (string.IsNullOrEmpty(countryCode))
        {
            var saved = context.GetSavedPlayer(Tags.MakeTag(prefix, gamertag));
            countryCode = (string?)saved?["country_code"];
            stateCode = (string?)saved?["state_code"];
        }
        if (string.IsNullOrEmpty(countryCode)) return ([], []);
        var country = context.Countries.GetBasicCountryInfo(countryCode);
        var state = new JsonObject();
        if (stateCode is not null && context.Countries.GetStates(countryCode)?[stateCode] is JsonObject s)
        {
            state = (JsonObject)s.DeepClone();
            // Windows can't have a file named CON.png
            var path = $"./assets/state_flag/{countryCode}/{(stateCode == "CON" ? "_CON" : stateCode)}.png";
            state["asset"] = File.Exists(Path.Combine(context.Root, path)) ? path : null;
        }
        return (country, state);
    }

    /// <summary>A character of the loaded game by its key, as the layouts get it.</summary>
    public static JsonObject? Character(IGameAssets games, string key)
    {
        if (games.Characters[key] is not JsonObject info) return null;
        var codename = (string?)info["codename"] ?? key;
        return new JsonObject
        {
            ["name"] = info["display_name"]?.DeepClone() ?? codename,
            ["en_name"] = key,
            ["codename"] = codename,
            ["assets"] = games.GetCharacterAssets(codename, 0),
        };
    }

    public static JsonArray Finish(JsonArray sets, IProviderContext context) =>
        FinishSets(sets, (p, g, c, s) => Location(context, p, g, c, s), key => Character(context.Games, key));
}
