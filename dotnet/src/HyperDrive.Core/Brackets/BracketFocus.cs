using System.Text.Json.Nodes;
using HyperDrive.Core.Tournament;

namespace HyperDrive.Core.Brackets;

/// <summary>
/// What the bracket focus layouts (layout/bracket_focus) zoom to (BracketFocusHelper.py): sets of
/// a channel's bracket (bracket.channels.&lt;channel&gt;, see docs/layout-data.md) picked by hand,
/// whole rounds, one side (winners or losers), a player's run, the set on a scoreboard or a tour of
/// every round. Brackets are ExportBracket()'s.
/// </summary>
public static class BracketFocus
{
    public const string ModeAll = "all";
    /// <summary>Sets and rounds picked by hand (Ctrl+click), even rounds alone.</summary>
    public const string ModeSets = "sets";
    /// <summary>Round mode: a round stepped to (the Round button, the arrows, "focus this round").
    /// Older saved selections of only rounds have it too.</summary>
    public const string ModeRounds = "rounds";
    public const string ModePlayer = "player";
    public const string ModeFollow = "follow";
    public const string ModeTour = "tour";
    public const string ModeSide = "side";
    public static readonly string[] Modes = [ModeAll, ModeSets, ModeRounds, ModeSide, ModePlayer, ModeFollow, ModeTour];

    // The side mode's sides, and the bracket sides each one shows: the grand final goes with the winners side
    public const string SideWinners = "winners";
    public const string SideLosers = "losers";
    public static readonly Dictionary<string, string[]> FocusSides = new()
    {
        [SideWinners] = ["winners", "grand_final"],
        [SideLosers] = ["losers"],
    };
    /// <summary>Their names, for the label, when the app doesn't give translated ones.</summary>
    public static readonly Dictionary<string, string> SideNames = new() { [SideWinners] = "Winners Side", [SideLosers] = "Losers Side" };

    /// <summary>Order the tour goes through the sides.</summary>
    public static readonly string[] TourSides = ["pool", "winners", "losers", "third_place", "grand_final"];

    /// <summary>Every layout without ?channel= shows this one.</summary>
    public const string MainChannel = "main";
    public const int MaxChannelName = 40;

    public const int DefaultInterval = 8;
    public const int MinInterval = 2;
    public const int MaxInterval = 300;

    static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;
    static JsonObject Obj(JsonNode? node) => node as JsonObject ?? [];
    static IEnumerable<JsonNode?> Arr(JsonNode? node) => node as JsonArray ?? [];
    static List<string> Strings(JsonNode? node) => [.. Arr(node).Select(Json.PyText)];
    static JsonArray ToArray(IEnumerable<string?> items) => new([.. items.Select(s => (JsonNode?)s)]);

    /// <summary>Python's int(): numbers truncated, texts of a whole number, else null.</summary>
    static int? Int(JsonNode? node) => SeedPerformance.ToInt(node);

    // =====================================================
    // NORMALIZING REQUESTS
    // =====================================================
    /// <summary>A channel's name as it's kept: its key in bracket.focus and the layouts'
    /// ?channel=, so without dots (they separate state keys) or extra spaces. Empty if there's
    /// nothing left.</summary>
    public static string NormalizeChannelName(string? name)
    {
        name = string.Join(' ', (name ?? "").Replace('.', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return name[..Math.Min(name.Length, MaxChannelName)].Trim();
    }

    /// <summary>A channel's "only show the top N": null (everything) or 2 and up.</summary>
    public static int? NormalizeLimit(JsonNode? limit) => Int(limit) is { } n && n >= 2 ? n : null;

    /// <summary>A focus request from the app or the web page, with only the keys its mode uses
    /// and sane values.</summary>
    public static JsonObject NormalizeRequest(JsonNode? request)
    {
        var r = Obj(request);
        var mode = Text(r["mode"]) is { } m && Modes.Contains(m) ? m : ModeAll;
        var result = new JsonObject { ["mode"] = mode };
        static bool Picked(JsonNode? s) => s is not null && !(s is JsonValue v && v.TryGetValue(out string? t) && t == "");
        switch (mode)
        {
            case ModeSets or ModeRounds:
                // Sets, rounds or both
                result["sets"] = ToArray(Arr(r["sets"]).Where(Picked).Select(Json.PyText));
                result["rounds"] = ToArray(Arr(r["rounds"]).Where(Picked).Select(Json.PyText));
                break;
            case ModeSide:
                result["side"] = Text(r["side"]) is { } side && FocusSides.ContainsKey(side) ? side : SideWinners;
                break;
            case ModePlayer:
                result["player"] = Int(r["player"]);
                break;
            case ModeFollow:
                result["scoreboard"] = Math.Max(1, BracketMatch.Truthy(r["scoreboard"]) ? Int(r["scoreboard"]) ?? 1 : 1);
                break;
            case ModeTour:
                var interval = BracketMatch.Truthy(r["interval"]) ? Int(r["interval"]) ?? DefaultInterval : DefaultInterval;
                result["interval"] = Math.Clamp(interval, MinInterval, MaxInterval);
                break;
        }
        return result;
    }

    /// <summary>A request of sets or rounds with these sets and rounds taken out of it
    /// (deselected in the bracket widget), in the same mode, the whole bracket once nothing is
    /// left, or null if they weren't in it or it isn't one.</summary>
    public static JsonObject? WithoutPicks(JsonNode? request, IEnumerable<string>? sets = null, IEnumerable<string>? rounds = null)
    {
        var r = NormalizeRequest(request);
        var mode = (string)r["mode"]!;
        if (mode is not (ModeSets or ModeRounds)) return null;
        var (dropSets, dropRounds) = ((sets ?? []).ToHashSet(), (rounds ?? []).ToHashSet());
        var (allSets, allRounds) = (Strings(r["sets"]), Strings(r["rounds"]));
        var keptSets = allSets.Where(s => !dropSets.Contains(s)).ToList();
        var keptRounds = allRounds.Where(s => !dropRounds.Contains(s)).ToList();
        if (keptSets.Count == allSets.Count && keptRounds.Count == allRounds.Count) return null;
        if (keptSets.Count == 0 && keptRounds.Count == 0) return new() { ["mode"] = ModeAll };
        return new() { ["mode"] = mode, ["sets"] = ToArray(keptSets), ["rounds"] = ToArray(keptRounds) };
    }

    // =====================================================
    // BRACKET LOOKUPS
    // =====================================================
    /// <summary>Every column of the bracket, in tour order.</summary>
    public static List<JsonObject> Columns(JsonNode? bracket)
    {
        var sides = Obj(Obj(bracket)["sides"]);
        return [.. TourSides.SelectMany(side => Arr(sides[side]).OfType<JsonObject>())];
    }

    static List<string> SetsOf(JsonObject column) => Strings(column["sets"]);

    /// <summary>The columns of a side of the side mode (winners or losers) that have sets, in tour order.</summary>
    public static List<JsonObject> SideColumns(JsonNode? bracket, string side)
    {
        var sides = FocusSides.GetValueOrDefault(side) ?? [];
        var all = Obj(Obj(bracket)["sides"]);
        return [.. TourSides.Where(sides.Contains).SelectMany(name => Arr(all[name]).OfType<JsonObject>()).Where(c => SetsOf(c).Count > 0)];
    }

    /// <summary>The bracket has sets on the side, e.g. no losers side in single elimination.</summary>
    public static bool HasSide(JsonNode? bracket, string side) => SideColumns(bracket, side).Count > 0;

    /// <summary>The side's name: names[side], else in English.</summary>
    public static string SideName(string side, IReadOnlyDictionary<string, string>? names = null) =>
        names?.GetValueOrDefault(side) is { Length: > 0 } name ? name : SideNames.GetValueOrDefault(side) ?? "";

    /// <summary>The sets of the rounds with these keys, and the keys that exist.</summary>
    public static (List<string> Sets, List<string> Found) RoundSets(JsonNode? bracket, IEnumerable<string>? keys)
    {
        var wanted = (keys ?? []).ToHashSet();
        var (sets, found) = (new List<string>(), new List<string>());
        foreach (var column in Columns(bracket))
            if (Text(column["key"]) is { } key && wanted.Contains(key))
            {
                found.Add(key);
                sets.AddRange(SetsOf(column));
            }
        return (sets, found);
    }

    static bool IsPlayer(JsonNode? p, int? player) => player is not null && Json.Number(Obj(p)["id"]) == player;

    /// <summary>The sets a player (slot in bracket.players.slot) plays in, in the order they're
    /// played: by side then column.</summary>
    public static List<string> PlayerSets(JsonNode? bracket, int? player)
    {
        if (player is null or 0) return [];
        var sets = Obj(Obj(bracket)["sets"]);
        return [.. Columns(bracket).SelectMany(SetsOf).Where(id => Arr(Obj(sets[id])["players"]).Any(p => IsPlayer(p, player)))];
    }

    public static string PlayerName(JsonNode? bracket, int? player) =>
        Obj(Obj(bracket)["sets"]).SelectMany(s => Arr(Obj(s.Value)["players"]))
            .Where(p => IsPlayer(p, player) && Text(p!["name"]) is { Length: > 0 }).Select(p => Text(p!["name"])!).FirstOrDefault() ?? "";

    static string Normalize(JsonNode? name) =>
        string.Join(' ', (name is null ? "" : Json.PyText(name)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    /// <summary>Names a scoreboard team (score.N.team.T) can go by in the bracket: its team name,
    /// its players' names (with and without sponsor), and its players' names together.</summary>
    public static HashSet<string> TeamNames(JsonNode? team)
    {
        var t = Obj(team);
        var names = new HashSet<string>();
        foreach (var key in new[] { "teamName", "mergedTeamName" })
            if (BracketMatch.Truthy(t[key])) names.Add(Normalize(t[key]));
        var players = Obj(t["player"]).Select(p => p.Value).OfType<JsonObject>().ToList();
        foreach (var p in players)
            foreach (var key in new[] { "name", "mergedName" })
                if (BracketMatch.Truthy(p[key])) names.Add(Normalize(p[key]));
        var together = players.Where(p => BracketMatch.Truthy(p["name"])).Select(p => Json.PyText(p["name"])).ToList();
        if (together.Count > 0) names.Add(Normalize(string.Join(" / ", together)));
        names.Remove("");
        return names;
    }

    // =====================================================
    // FOLLOW AND TOUR MODES
    // =====================================================
    /// <summary>The set of the bracket a scoreboard (score.N) shows: the one with its start.gg
    /// set id, else the one between its two teams (an unfinished one first). Null if there's none.</summary>
    public static string? FollowSet(JsonNode? bracket, JsonNode? score)
    {
        var s = Obj(score);
        var sets = Obj(Obj(bracket)["sets"]);
        static bool Empty(JsonNode? n) => n is null || Text(n) == "";

        if (!Empty(s["set_id"]))
        {
            var setId = Json.PyText(s["set_id"]);
            foreach (var (id, set) in sets)
                if (!Empty(Obj(set)["startggId"]) && Json.PyText(Obj(set)["startggId"]) == setId) return id;
        }

        var teams = Obj(s["team"]);
        var (names1, names2) = (TeamNames(teams["1"]), TeamNames(teams["2"]));
        if (names1.Count == 0 || names2.Count == 0) return null;

        var found = new List<(bool Completed, string Id)>();
        foreach (var id in Columns(bracket).SelectMany(SetsOf))
        {
            var set = Obj(sets[id]);
            var players = Arr(set["players"]).ToList();
            if (players.Count < 2 || !players.All(p => BracketMatch.Truthy(Obj(p)["id"]))) continue;
            var (a, b) = (Normalize(players[0]!["name"]), Normalize(players[1]!["name"]));
            if ((names1.Contains(a) && names2.Contains(b)) || (names2.Contains(a) && names1.Contains(b)))
                found.Add((BracketMatch.Truthy(set["completed"]), id));
        }
        if (found.Count == 0) return null;
        // An unfinished set first; of finished ones (e.g. a grand final and its reset), the last
        return found.Where(f => !f.Completed).Select(f => f.Id).FirstOrDefault() ?? found[^1].Id;
    }

    /// <summary>The tour's steps: the whole bracket, then each round.</summary>
    public static List<(string Label, List<string> Rounds, List<string> Sets)> TourSteps(JsonNode? bracket) =>
    [
        ("", [], []),
        .. Columns(bracket).Where(c => SetsOf(c).Count > 0)
            .Select(c => (Text(c["name"]) ?? "", new List<string> { Json.PyText(c["key"]) }, SetsOf(c))),
    ];

    // =====================================================
    // RESOLVING A REQUEST
    // =====================================================
    /// <summary>What the layouts show for a request: bracket.focus. "sets" are the sets to zoom
    /// to and highlight (none: the whole bracket), "rounds" the rounds to highlight, "label" says
    /// what it is. names: the sides' names ({side: name}), translated.</summary>
    public static JsonObject Resolve(JsonNode? bracket, JsonNode? request, JsonNode? score = null, int step = 0,
        IReadOnlyDictionary<string, string>? names = null)
    {
        var r = NormalizeRequest(request);
        var mode = (string)r["mode"]!;
        var allSets = Obj(Obj(bracket)["sets"]);

        var focus = (JsonObject)r.DeepClone();
        List<string> sets = [], rounds = [];
        var label = "";

        switch (mode)
        {
            case ModeSets or ModeRounds:
            {
                var (roundSets, found) = RoundSets(bracket, Strings(r["rounds"]));
                var picked = roundSets.Concat(Strings(r["sets"])).ToHashSet();
                // In the bracket's order
                sets = [.. Columns(bracket).SelectMany(SetsOf).Where(id => picked.Contains(id) && allSets.ContainsKey(id))];
                rounds = found;
                if (found.Count > 0 && sets.All(roundSets.Contains))
                    label = string.Join(", ", Columns(bracket).Where(c => found.Contains(Json.PyText(c["key"]))).Select(c => Text(c["name"]) ?? ""));
                else if (sets.Count > 0 && sets.Select(id => Json.PyText(Obj(allSets[id])["roundName"])).Distinct().Count() == 1)
                    label = Text(Obj(allSets[sets[0]])["roundName"]) ?? "";
                break;
            }
            case ModeSide:
            {
                var columns = SideColumns(bracket, (string)r["side"]!);
                sets = [.. columns.SelectMany(SetsOf).Where(allSets.ContainsKey)];
                if (sets.Count > 0)
                {
                    rounds = [.. columns.Select(c => Json.PyText(c["key"]))];
                    label = SideName((string)r["side"]!, names);
                }
                break;
            }
            case ModePlayer:
            {
                var player = Int(r["player"]);
                sets = [.. PlayerSets(bracket, player).Where(allSets.ContainsKey)];
                label = sets.Count > 0 ? PlayerName(bracket, player) : "";
                break;
            }
            case ModeFollow:
                if (FollowSet(bracket, score) is { } id)
                {
                    sets = [id];
                    label = Text(Obj(allSets[id])["roundName"]) ?? "";
                }
                break;
            case ModeTour:
            {
                var steps = TourSteps(bracket);
                step = ((step % steps.Count) + steps.Count) % steps.Count;
                focus["sets"] = null;
                focus["rounds"] = null;
                focus["label"] = null;
                focus["step"] = step;
                focus["steps"] = steps.Count;
                sets = [.. steps[step].Sets.Where(allSets.ContainsKey)];
                rounds = steps[step].Rounds;
                label = steps[step].Label;
                break;
            }
        }
        focus["sets"] = ToArray(sets);
        focus["rounds"] = ToArray(rounds);
        focus["label"] = label;
        return focus;
    }

    // =====================================================
    // ROUND NAVIGATION
    // =====================================================
    /// <summary>The round after (or before, with a negative offset) the one in focus, as a rounds
    /// request. From the whole bracket, the first round (or the last one going back).</summary>
    public static JsonObject NextRound(JsonNode? bracket, JsonNode? focus, int offset = 1)
    {
        var columns = Columns(bracket).Where(c => SetsOf(c).Count > 0).ToList();
        var keys = columns.Select(c => Json.PyText(c["key"])).ToList();
        if (keys.Count == 0) return new() { ["mode"] = ModeAll };
        var f = Obj(focus);
        int? current = null;
        if (Strings(f["rounds"]) is [var round, ..])
            current = keys.IndexOf(round) is var i and >= 0 ? i : null;
        else if (Strings(f["sets"]) is [var set, ..])
            // The round of the first set in focus
            current = columns.FindIndex(c => SetsOf(c).Contains(set)) is var i and >= 0 ? i : null;
        var index = current is { } c ? (((c + offset) % keys.Count) + keys.Count) % keys.Count : offset > 0 ? 0 : keys.Count - 1;
        return new() { ["mode"] = ModeRounds, ["rounds"] = ToArray([keys[index]]) };
    }
}
