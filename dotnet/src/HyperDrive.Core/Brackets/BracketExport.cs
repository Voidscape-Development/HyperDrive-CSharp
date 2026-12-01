using System.Text.Json.Nodes;
using HyperDrive.Core.Locale;
using static HyperDrive.Core.Brackets.Bracket;

namespace HyperDrive.Core.Brackets;

/// <summary>
/// A bracket as the layouts get it (bracket.channels.&lt;channel&gt;.bracket, and bracket.bracket
/// for the main channel, see docs/layout-data.md) (BracketExport.py). Round names come from the
/// locale's match names, team names from the player lists kept in the state.
/// </summary>
public sealed class BracketExport(StateManager state, LocaleService? locale = null)
{
    /// <summary>Where a player list is in the state: "local" for the phases built in the bracket
    /// widget, a start.gg phase group's id for its entrants.</summary>
    public static string RosterPath(string key = "local") => $"bracket.rosters.{key}";

    /// <summary>What a slot waiting for its player says, like start.gg does (BracketView.py).</summary>
    public static string SourceText(Bracket bracket, MatchSource? source)
    {
        var other = source?.Match is { } id && bracket.Matches.TryGetValue(id, out var m) ? m : null;
        return (source?.Type, other) switch
        {
            // Same player as in the grand final
            ("slot", { } o) => SourceText(bracket, o.Sources[source!.Slot]),
            ("winner", { } o) => $"Winner of {o.Identifier}",
            ("loser", { } o) => $"Loser of {o.Identifier}",
            ("seed", _) => $"Seed {source!.Seed}",
            _ => "TBD",
        };
    }

    /// <summary>A player slot's name, from the player list kept at players (the phases built in
    /// the bracket widget's by default).</summary>
    public string TeamName(int? playerId, string? players = null)
    {
        if (playerId is not > 0) return "";
        var team = state.Get($"{players ?? RosterPath()}.slot.{playerId}") as JsonObject ?? [];
        if ((string?)team["name"] is { Length: > 0 } name) return name;
        return string.Join(" / ", (team["player"] as JsonObject ?? []).Select(p => p.Value?["name"])
            .Select(n => n is JsonValue v && v.TryGetValue(out string? s) ? s : "").Where(s => s != ""));
    }

    /// <summary>projected: the player projected into the slot while it's pending.</summary>
    static JsonObject PlayerExport(Bracket bracket, BracketMatch m, int slot, Func<int, string> teamName, int? projected = null)
    {
        var player = m.Players[slot];
        projected = player == Pending && projected is > 0 ? projected : null;
        player = projected ?? player;
        var seed = player > 0 ? bracket.SeedOf(player) : 9999;
        return new()
        {
            ["id"] = player > 0 ? player : null,
            ["seed"] = seed != 9999 ? seed : null,
            ["name"] = player > 0 ? teamName(player) : "",
            ["bye"] = player == Bye,
            ["pending"] = player == Pending,
            // What the slot waits for, e.g. "Winner of C"
            ["source"] = player == Pending ? SourceText(bracket, m.Sources[slot]) : "",
            ["manual"] = m.Override[slot] is not null,
            ["projected"] = projected is not null,
        };
    }

    /// <summary>The bracket's export. limit: only its top N (elimination); players: where its
    /// player list is in the state; progressions: {place: where the player going on in that place
    /// goes}; projected: pending slots show who the seeding projects there, like start.gg's
    /// projected bracket.</summary>
    public JsonObject ExportBracket(Bracket bracket, string name, int? limit = null, string? players = null,
        IReadOnlyDictionary<int, string>? progressions = null, bool projected = false)
    {
        players ??= RosterPath();
        var names = locale?.MatchNames;
        // Projected players by match, then the real results back
        var projection = new Dictionary<string, (int[] Players, bool Projected, bool NotNeeded, int? WinnerSlot)>();
        if (projected && !bracket.IsPool())
        {
            bracket.Resolve(project: true);
            foreach (var (id, m) in bracket.Matches) projection[id] = ([.. m.Players], m.Projected, m.NotNeeded, m.WinnerSlot);
            bracket.Resolve();
        }
        string Team(int p) => TeamName(p, players);

        limit = bracket.IsPool() ? null : limit;
        var included = bracket.Matches.Values.Where(m => !m.IsBye && (limit is null || bracket.InTopN(m, limit))).Select(m => m.Id).ToHashSet();
        JsonObject? Next((string Id, int Slot)? link) =>
            link is { } l && included.Contains(l.Id) ? new() { ["set"] = l.Id, ["slot"] = l.Slot } : null;

        var sets = new JsonObject();
        foreach (var m in bracket.Matches.Values.Where(m => included.Contains(m.Id)))
        {
            JsonNode? winner = m.WinnerSlot is { } w && m.Finished ? w : m.IsDraw() ? "draw" : null;
            var shown = projection.TryGetValue(m.Id, out var p) ? p : (Players: new int[] { 0, 0 }, Projected: false, NotNeeded: false, WinnerSlot: (int?)null);
            sets[m.Id] = new JsonObject
            {
                ["id"] = m.Id,
                ["identifier"] = m.Identifier,
                ["side"] = m.Side,
                ["column"] = m.Column,
                ["row"] = m.Row,
                ["roundName"] = bracket.RoundName(m.Side, m.Column, names),
                ["players"] = new JsonArray([.. Enumerable.Range(0, 2).Select(slot => PlayerExport(bracket, m, slot, Team, shown.Players[slot]))]),
                ["score"] = new JsonArray([.. m.Score.Select(s => (JsonNode?)s)]),
                ["completed"] = m.Finished,
                // Undecided, its winner projected by seed
                ["projected"] = shown.Projected,
                // Its projected winner's slot, 0 or 1
                ["projectedWinner"] = shown.Projected ? shown.WinnerSlot : null,
                // 0 or 1 for the slot that won, "draw" or null
                ["winner"] = winner,
                ["nextWin"] = Next(m.NextWin),
                ["nextLose"] = Next(m.NextLose),
                ["loserPlacement"] = bracket.IsPool() ? null : bracket.LoserPlacementOf(m),
                ["isGrandFinal"] = m.IsGrandFinal,
                ["isReset"] = m.IsReset,
                ["resetNeeded"] = !(m.NotNeeded || shown.NotNeeded),
                ["startggId"] = m.ProviderId,
            };
        }

        // Where each set's winner goes on to, out of the phase
        var place = 0;
        foreach (var m in bracket.ProgressionMatches())
        {
            place++;
            if (sets[m.Id] is JsonObject set) set["progressesTo"] = progressions?.GetValueOrDefault(place) ?? "";
        }

        var sides = new JsonObject();
        foreach (var side in Sides)
        {
            var columns = new JsonArray();
            foreach (var column in bracket.Columns(side, includeHidden: side == SideGrandFinal))
            {
                var ids = column.Where(m => included.Contains(m.Id)).Select(m => (JsonNode?)m.Id).ToArray();
                if (ids.Length == 0) continue;
                columns.Add(new JsonObject
                {
                    ["key"] = RoundKey(side, column[0].Column),
                    ["name"] = bracket.RoundName(side, column[0].Column, names),
                    ["sets"] = new JsonArray(ids),
                });
            }
            if (columns.Count > 0) sides[side] = columns;
        }

        var data = new JsonObject
        {
            ["type"] = bracket.Type,
            ["name"] = name,
            ["fromStartgg"] = bracket.FromProvider,
            ["progressionsOut"] = bracket.ProgressionsOut,
            ["limitExportNumber"] = limit,
            ["sides"] = sides,
            ["sets"] = sets,
        };

        if (bracket.IsPool())
        {
            data["standings"] = new JsonArray([.. bracket.GetStandings().Select(row =>
            {
                var o = row.ToJson();
                o["name"] = Team(row.PlayerId);
                return o;
            })]);
            data["totalRounds"] = bracket.TotalRounds;
            var byes = new JsonObject();
            foreach (var (round, out_) in bracket.Byes)
                byes[RoundKey(SidePool, int.Parse(round, System.Globalization.CultureInfo.InvariantCulture))] =
                    new JsonArray([.. out_.Select(p => new JsonObject { ["id"] = p, ["name"] = Team(p) })]);
            data["byes"] = byes;
        }
        else
            data["results"] = new JsonArray([.. bracket.Results().Select((player, i) => (player, i))
                .Where(x => x.player > 0).Select(x => new JsonObject { ["order"] = x.i + 1, ["id"] = x.player, ["name"] = Team(x.player) })]);
        return data;
    }
}
