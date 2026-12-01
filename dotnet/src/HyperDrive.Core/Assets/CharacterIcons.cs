using System.Text.Json.Nodes;

namespace HyperDrive.Core.Assets;

/// <summary>
/// Character icons when a game's icon pack doesn't have one for a character: which other installed
/// packs to take it from, and the initials a placeholder shows when none has it
/// (Helpers/CharacterIconHelper.py, without the Qt placeholder drawing).
/// </summary>
public static class CharacterIcons
{
    /// <summary>Packs that don't picture the characters themselves.</summary>
    public static readonly HashSet<string> NonCharacterTypes = ["stage_icon", "variant_icon", "stage_bg", "logo", "banner", "background"];

    /// <summary>A pack's "type", a string or a list, as a list.</summary>
    public static List<string> Types(JsonNode? asset) => asset?["type"] switch
    {
        JsonValue v when v.TryGetValue(out string? s) => s == "" ? [] : [s],
        JsonArray a => [.. a.Select(t => t is JsonValue x && x.TryGetValue(out string? s) ? s : "")],
        _ => [],
    };

    static int Rank(JsonNode? asset)
    {
        var types = Types(asset);
        if (types.Any(t => t.StartsWith("icon", StringComparison.Ordinal))) return 0;
        if (types.Contains("portrait")) return 1;
        if (types.Any(t => t.StartsWith("full", StringComparison.Ordinal))) return 2;
        return 3;
    }

    /// <summary>The packs to look for a character's icon in: the icon pack, then the other
    /// installed packs picturing characters, other icons first, then portraits, then full art.</summary>
    public static List<string> IconPackOrder(JsonObject? assets, string? primary)
    {
        assets ??= [];
        var order = primary is not null && assets.ContainsKey(primary) ? new List<string> { primary } : [];
        order.AddRange(assets
            .Where(p => p.Key != primary && p.Key != "base_files" && !Types(p.Value).Any(NonCharacterTypes.Contains))
            .OrderBy(p => Rank(p.Value)).ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => p.Key));
        return order;
    }

    /// <summary>Up to two letters standing for a character, e.g. "BL" for Baby Luigi.</summary>
    public static string Initials(string? name)
    {
        var words = (name ?? "").Replace('_', ' ').Replace('-', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length switch
        {
            0 => "?",
            1 => words[0][..Math.Min(2, words[0].Length)].ToUpperInvariant(),
            _ => $"{words[0][0]}{words[1][0]}".ToUpperInvariant(),
        };
    }
}
