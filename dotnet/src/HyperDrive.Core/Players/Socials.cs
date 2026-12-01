using System.Text.Json.Nodes;

namespace HyperDrive.Core.Players;

/// <summary>
/// A player's social media accounts (SocialsHelper.py): {platform: handle} under the player's
/// "socials", e.g. {"twitter": "beast", "twitch": "beasttv"}. "twitter" is also kept in the
/// player's own "twitter" field, which the layouts have always used.
/// </summary>
public static class Socials
{
    /// <summary>Platform key, label and profile URL ({0} is the handle). start.gg's come as the
    /// lowercase AuthorizationType; others are typed in. Keys not listed are kept too.</summary>
    public static readonly (string Key, string Label, string? Url)[] Platforms =
    [
        ("twitter", "Twitter", "https://x.com/{0}"),
        ("bluesky", "Bluesky", "https://bsky.app/profile/{0}"),
        ("twitch", "Twitch", "https://twitch.tv/{0}"),
        ("youtube", "YouTube", "https://youtube.com/@{0}"),
        ("instagram", "Instagram", "https://instagram.com/{0}"),
        ("tiktok", "TikTok", "https://tiktok.com/@{0}"),
        ("kick", "Kick", "https://kick.com/{0}"),
        ("discord", "Discord", null),
        ("xbox", "Xbox", null),
        ("steam", "Steam", null),
    ];

    // Old start.gg link types that no longer point anywhere
    static readonly HashSet<string> Ignored = ["mixer"];

    /// <summary>The handle without surrounding spaces; a leading @ is kept (the layouts handle it).</summary>
    public static string CleanHandle(JsonNode? handle) => handle is null ? "" : Json.PyText(handle).Trim();

    public static string Label(string platform) =>
        Platforms.FirstOrDefault(p => p.Key == platform).Label
        ?? (platform == "" ? "" : char.ToUpperInvariant(platform[0]) + platform[1..].ToLowerInvariant());

    /// <summary>The profile URL of a handle, or null when the platform has none.</summary>
    public static string? Url(string platform, string? handle)
    {
        var h = (handle ?? "").Trim().TrimStart('@');
        var url = Platforms.FirstOrDefault(p => p.Key == platform).Url;
        return url is not null && h != "" ? string.Format(url, h) : null;
    }

    /// <summary>{platform: handle} without empty handles, the known platforms first in order.</summary>
    public static JsonObject Clean(JsonNode? socials)
    {
        var cleaned = new Dictionary<string, string>();
        foreach (var (platform, handle) in socials as JsonObject ?? [])
        {
            var key = platform.Trim().ToLowerInvariant();
            var value = CleanHandle(handle);
            if (key != "" && value != "") cleaned[key] = value;
        }
        var known = Platforms.Select(p => p.Key).Where(cleaned.ContainsKey);
        return new(known.Concat(cleaned.Keys.Except(known).ToList())
            .Select(k => KeyValuePair.Create(k, (JsonNode?)cleaned[k])));
    }

    /// <summary>From a start.gg user's authorizations ([{type, externalUsername}]); the first
    /// account of each type is kept.</summary>
    public static JsonObject FromStartGG(JsonNode? authorizations)
    {
        var socials = new JsonObject();
        foreach (var auth in (authorizations as JsonArray ?? []).OfType<JsonObject>())
        {
            var platform = (auth["type"] is { } t ? Json.PyText(t) : "").ToLowerInvariant();
            var handle = CleanHandle(auth["externalUsername"]);
            if (platform != "" && handle != "" && !Ignored.Contains(platform) && !socials.ContainsKey(platform))
                socials[platform] = handle;
        }
        return Clean(socials);
    }

    /// <summary>A player's socials. Their twitter field, when they have one, wins over
    /// socials["twitter"]: an emptied twitter field removes the account.</summary>
    public static JsonObject Get(JsonObject? player)
    {
        var socials = Clean(player?["socials"]);
        if (player?.ContainsKey("twitter") == true)
        {
            var twitter = CleanHandle(player["twitter"]);
            if (twitter != "") socials["twitter"] = twitter;
            else socials.Remove("twitter");
        }
        return Clean(socials);
    }

    /// <summary>Keeps the player's "socials" and "twitter" in step, in place.</summary>
    public static JsonObject Normalize(JsonObject player)
    {
        if (!player.ContainsKey("socials") && !player.ContainsKey("twitter")) return player;
        var socials = Get(player);
        player["twitter"] = (string?)socials["twitter"] ?? "";
        player["socials"] = socials;
        return player;
    }

    /// <summary>base's socials updated with incoming's, so an account only base has is kept.</summary>
    public static JsonObject Merge(JsonNode? @base, JsonNode? incoming)
    {
        var merged = Clean(@base);
        foreach (var (k, v) in Clean(incoming)) merged[k] = v?.DeepClone();
        return Clean(merged);
    }
}

/// <summary>Player keys (PlayerDBModels.py).</summary>
public static class Tags
{
    /// <summary>The key a player is saved under: prefix + " " + gamerTag, or just gamerTag.</summary>
    public static string MakeTag(string? prefix, string? gamerTag)
    {
        var p = (prefix ?? "").Trim();
        var g = (gamerTag ?? "").Trim();
        return p != "" ? p + " " + g : g;
    }
}
