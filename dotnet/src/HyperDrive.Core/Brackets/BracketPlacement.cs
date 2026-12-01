using System.Text.Json.Nodes;

namespace HyperDrive.Core.Brackets;

/// <summary>
/// Where the bracket focus layouts place a channel's bracket (an ExportBracket(), see
/// docs/layout-data.md), in world pixels before zooming (BracketPlacement.py): each set, round name
/// and pool round's byes, the lines from each set to where its winner goes, and the world's size.
/// Exported with each channel (bracket.channels.&lt;channel&gt;.placement) for layout/bracket_focus
/// and the OBS plugin's native bracket focus source.
/// </summary>
public static class BracketPlacement
{
    public const int PlayerH = 40;
    public const int SetGap = 2;
    public const int SetW = 380;
    public const int SetH = PlayerH * 2 + SetGap;
    public const int ColumnGap = 100;
    public const int RowGap = 24;
    public const int HeaderH = 56;
    public const int SectionGap = 90;
    public const int Margin = 40;
    /// <summary>Between an arrow out of the phase and where it goes.</summary>
    public const int LabelGap = 10;
    public const int StandingsW = 800;
    static readonly string[] PoolTypes = ["ROUND_ROBIN", "SWISS"];

    sealed record Box(double X, double Y, double W, double? H = null)
    {
        public JsonObject ToJson()
        {
            var o = new JsonObject { ["x"] = Num(X), ["y"] = Num(Y), ["w"] = Num(W) };
            if (H is { } h) o["h"] = Num(h);
            return o;
        }
        public double Bottom => Y + (H ?? 0);
    }

    /// <summary>Whole numbers as ints, like Python's (where nothing was divided).</summary>
    static JsonNode Num(double v) => v == Math.Floor(v) && Math.Abs(v) < 1e15 ? JsonValue.Create((long)v) : JsonValue.Create(v);

    sealed record Column(string Key, string Side, List<string> Sets);

    static JsonObject Obj(JsonNode? node) => node as JsonObject ?? [];

    static List<Column> Columns(JsonObject bracket, string side) =>
        [.. (Obj(bracket["sides"])[side] as JsonArray ?? []).OfType<JsonObject>()
            .Select(c => new Column(Json.PyText(c["key"]), side, [.. (c["sets"] as JsonArray ?? []).Select(Json.PyText)]))];

    /// <summary>Columns of the upper part (winners, grand finals) and lower part (losers, then the
    /// 3rd place match, which goes on top without losers).</summary>
    static (List<Column> Upper, List<Column> Lower) Areas(JsonObject bracket)
    {
        var upper = Columns(bracket, "winners").Concat(Columns(bracket, "grand_final")).ToList();
        var losers = Columns(bracket, "losers");
        var third = Columns(bracket, "third_place");
        return losers.Count == 0 ? ([.. upper, .. third], []) : (upper, [.. losers, .. third]);
    }

    // Every set, but a grand final reset only when it's needed
    static bool Shown(JsonObject? set) =>
        set is { Count: > 0 } && !(BracketMatch.Truthy(set["isReset"]) && set["resetNeeded"] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.False);

    static (string Set, int Slot)? NextWin(JsonObject? set) =>
        set?["nextWin"] is JsonObject n && n.Count > 0 ? (Json.PyText(n["set"]), (int)(Json.Number(n["slot"]) ?? 0)) : null;

    sealed class Result
    {
        public Dictionary<string, Box> Sets = [];
        public Dictionary<string, Box> Headers = [];
        public Dictionary<string, Box> Byes = [];
        public Box? Standings;
    }

    /// <summary>Places one part's columns from top, each set level with the sets feeding it.
    /// Returns the part's bottom.</summary>
    static double PlaceArea(List<Column> columns, JsonObject sets, double top, Result result)
    {
        var bottom = top;
        double lastX = Margin;
        JsonObject? Set(string id) => sets[id] as JsonObject;
        var feeders = new Dictionary<string, List<string>>();
        foreach (var i in columns.SelectMany(c => c.Sets).Distinct())
            if (NextWin(Set(i)) is { } next)
            {
                if (!feeders.TryGetValue(next.Set, out var list)) feeders[next.Set] = list = [];
                list.Add(i);
            }

        var shown = new List<(Column Column, List<string> Ids, double X)>();
        var third = new List<Column>();
        foreach (var column in columns)
        {
            if (column.Side == "third_place")
            {
                third.Add(column);
                continue;
            }
            var ids = column.Sets.Where(i => Shown(Set(i))).ToList();
            if (ids.Count > 0)
            {
                lastX = Margin + shown.Count * (SetW + ColumnGap);
                shown.Add((column, ids, lastX));
            }
        }

        // Play-in rounds (fewer sets than the round after them) are placed last, each set level
        // with the slot its winner goes to
        var playIns = 0;
        while (playIns + 1 < shown.Count && shown[playIns].Column.Side == shown[playIns + 1].Column.Side
            && shown[playIns].Ids.Count < shown[playIns + 1].Ids.Count)
            playIns++;
        var order = shown[playIns..].Concat(Enumerable.Reverse(shown[..playIns])).ToList();

        double? lastGrandFinal = null;
        for (var n = 0; n < order.Count; n++)
        {
            var (column, ids, x) = order[n];
            var playIn = n >= shown.Count - playIns;
            var cursor = top + HeaderH;
            double? firstY = null;
            foreach (var i in ids)
            {
                var fed = (feeders.GetValueOrDefault(i) ?? []).Where(result.Sets.ContainsKey).ToList();
                var next = NextWin(Set(i));
                var target = playIn && next is { } nw ? result.Sets.GetValueOrDefault(nw.Set) : null;
                var y = cursor;
                if (target is not null)
                    // Centered on the slot's row, the top or bottom half of the set
                    y = Math.Max(cursor, target.Y + (next!.Value.Slot * 2 - 1) * SetH / 4.0);
                else if (fed.Count > 0) y = Math.Max(cursor, fed.Sum(f => result.Sets[f].Y) / fed.Count);
                // The reset, level with the grand final
                else if (column.Side == "grand_final" && lastGrandFinal is { } gf) y = Math.Max(cursor, gf);
                if (column.Side == "grand_final") lastGrandFinal = y;
                firstY ??= y;
                result.Sets[i] = new Box(x, y, SetW, SetH);
                cursor = y + SetH + RowGap;
                bottom = Math.Max(bottom, cursor);
            }
            // Grand finals have their name just above them
            var headerY = column.Side == "grand_final" ? firstY!.Value - HeaderH : top;
            result.Headers[column.Key] = new Box(x, headerY, SetW, HeaderH - 12);
        }

        // The 3rd place match under the last column
        foreach (var column in third)
        {
            var ids = column.Sets.Where(i => Shown(Set(i))).ToList();
            if (ids.Count == 0) continue;
            var y = bottom + RowGap;
            result.Headers[column.Key] = new Box(lastX, y, SetW, HeaderH - 12);
            y += HeaderH;
            foreach (var i in ids)
            {
                result.Sets[i] = new Box(lastX, y, SetW, SetH);
                y += SetH + RowGap;
            }
            bottom = y;
        }
        return bottom;
    }

    /// <summary>Round robin and swiss: a column per round, the standings after them.</summary>
    static double PlacePool(JsonObject bracket, Result result)
    {
        var sets = Obj(bracket["sets"]);
        double bottom = Margin, x = Margin;
        foreach (var column in Columns(bracket, "pool"))
        {
            result.Headers[column.Key] = new Box(x, Margin, SetW, HeaderH - 12);
            double y = Margin + HeaderH;
            foreach (var i in column.Sets.Where(sets.ContainsKey))
            {
                result.Sets[i] = new Box(x, y, SetW, SetH);
                y += SetH + RowGap;
            }
            result.Byes[column.Key] = new Box(x, y, SetW);
            bottom = Math.Max(bottom, y + 40);
            x += SetW + ColumnGap;
        }
        result.Standings = new Box(x, Margin, StandingsW);
        return bottom;
    }

    static JsonArray Point(double x, double y) => [Num(x), Num(y)];

    /// <summary>Each set's line to where its winner goes, in its part of the bracket, and arrows
    /// out of it for players going on to another phase: [{from, to (null for an arrow), points}].</summary>
    static JsonArray Lines(JsonObject bracket, List<List<Column>> areas, Dictionary<string, Box> placed)
    {
        var sets = Obj(bracket["sets"]);
        var lines = new JsonArray();
        foreach (var columns in areas)
        {
            var area = columns.SelectMany(c => c.Sets).Distinct().ToList();
            foreach (var i in area)
            {
                if (sets[i] is not JsonObject { Count: > 0 } set || !placed.TryGetValue(i, out var a)) continue;
                var start = (X: a.X + a.W, Y: a.Y + a.H!.Value / 2);
                var next = NextWin(set);
                var b = next is { } n && area.Contains(n.Set) ? placed.GetValueOrDefault(n.Set) : null;
                if (b is not null)
                {
                    if (b.X > a.X)
                    {
                        // To the middle of the set, so the two feeding it share one line in
                        var end = (X: b.X, Y: b.Y + b.H!.Value / 2);
                        var mid = start.X + (end.X - start.X) / 2;
                        lines.Add(new JsonObject
                        {
                            ["from"] = i,
                            ["to"] = next!.Value.Set,
                            ["points"] = new JsonArray(Point(start.X, start.Y), Point(mid, start.Y), Point(mid, end.Y), Point(end.X, end.Y)),
                        });
                    }
                }
                else if (next is null && (Json.Number(bracket["progressionsOut"]) ?? 0) > 0 && (string?)set["side"] is "winners" or "losers")
                    lines.Add(new JsonObject
                    {
                        ["from"] = i,
                        ["to"] = null,
                        ["points"] = new JsonArray(Point(start.X, start.Y), Point(start.X + 45, start.Y)),
                        ["arrow"] = true,
                        ["label"] = set["progressesTo"] is JsonValue v && v.TryGetValue(out string? s) ? s : "",
                    });
            }
        }
        return lines;
    }

    /// <summary>The bracket's placement: {sets, headers, byes: {key: {x, y, w(, h)}}, standings
    /// ({x, y, w}, pools), lines, width, height}. Null without one.</summary>
    public static JsonObject? Place(JsonNode? bracketNode)
    {
        if (bracketNode is not JsonObject bracket || !BracketMatch.Truthy(bracket["sides"])) return null;
        var result = new Result();
        var sets = Obj(bracket["sets"]);
        double bottom;
        List<List<Column>> areas;
        if (PoolTypes.Contains((string?)bracket["type"]))
        {
            bottom = PlacePool(bracket, result);
            areas = [];
        }
        else
        {
            var (upper, lower) = Areas(bracket);
            areas = [upper, lower];
            bottom = PlaceArea(upper, sets, Margin, result);
            if (lower.Count > 0) bottom = PlaceArea(lower, sets, bottom + SectionGap, result);
        }
        var boxes = result.Sets.Values.Concat(result.Headers.Values).ToList();
        var lines = Lines(bracket, areas, result.Sets);
        // Room for where the players going on go, after their arrows (20px text, about 12px a
        // letter, in a chip)
        var labels = lines.OfType<JsonObject>().Where(l => (string?)l["label"] is { Length: > 0 })
            .Select(l => Json.Number(((JsonArray)l["points"]!)[^1]![0])!.Value + LabelGap + ((string)l["label"]!).Length * 12 + 24);

        JsonObject Boxes(Dictionary<string, Box> boxes)
        {
            var o = new JsonObject();
            foreach (var (key, box) in boxes) o[key] = box.ToJson();
            return o;
        }
        return new JsonObject
        {
            ["sets"] = Boxes(result.Sets),
            ["headers"] = Boxes(result.Headers),
            ["byes"] = Boxes(result.Byes),
            ["standings"] = result.Standings?.ToJson(),
            ["lines"] = lines,
            ["width"] = Num(boxes.Select(b => b.X + b.W).Concat(labels).Prepend(0).Max() + Margin),
            ["height"] = Num(boxes.Select(b => b.Bottom).Prepend(bottom).Max() + Margin),
        };
    }
}
