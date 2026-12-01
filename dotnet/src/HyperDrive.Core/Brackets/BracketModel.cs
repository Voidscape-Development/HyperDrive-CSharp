using System.Globalization;
using System.Text.Json.Nodes;
using HyperDrive.Core.Tournament;

namespace HyperDrive.Core.Brackets;

// The bracket widget's bracket (BracketModel.py): every format is a set of matches and the links
// between them. A match's two slots each say where their player comes from (a seed, the winner or
// loser of another match, a bye...), so the same code places players, works out results, names
// rounds and ranks players for every format, whether the bracket was generated here or loaded from
// start.gg.

/// <summary>Where a slot's player comes from: "seed", "winner"/"loser" of a match, "slot" (the
/// same player as a slot of another match: grand final reset), "player", "bye" or "pending".</summary>
public sealed record MatchSource(string Type, int Seed = 0, string? Match = null, int Slot = 0, int Player = 0)
{
    public static MatchSource OfSeed(int seed) => new("seed", Seed: seed);
    public static MatchSource WinnerOf(string match) => new("winner", Match: match);
    public static MatchSource LoserOf(string match) => new("loser", Match: match);
    public static MatchSource SlotOf(string match, int slot) => new("slot", Match: match, Slot: slot);
    public static MatchSource OfPlayer(int player) => new("player", Player: player);
    public static readonly MatchSource Bye = new("bye");
    public static readonly MatchSource Pending = new("pending");

    public JsonObject ToJson() => Type switch
    {
        "seed" => new() { ["type"] = Type, ["seed"] = Seed },
        "winner" or "loser" => new() { ["type"] = Type, ["match"] = Match },
        "slot" => new() { ["type"] = Type, ["match"] = Match, ["slot"] = Slot },
        "player" => new() { ["type"] = Type, ["player"] = Player },
        _ => new() { ["type"] = Type },
    };

    public static MatchSource FromJson(JsonNode? node)
    {
        var o = node as JsonObject ?? [];
        return new((string?)o["type"] ?? "", SeedPerformance.ToInt(o["seed"]) ?? 0, o["match"] is { } m ? Json.PyText(m) : null,
            SeedPerformance.ToInt(o["slot"]) ?? 0, SeedPerformance.ToInt(o["player"]) ?? 0);
    }
}

public sealed class BracketMatch(string id, string side, IEnumerable<MatchSource>? sources = null)
{
    public string Id { get; } = id;
    public string Side { get; set; } = side;
    /// <summary>Round for pools; worked out from the links for elimination.</summary>
    public int Round { get; set; }
    public string Identifier { get; set; } = "";
    /// <summary>Round name the provider gave it.</summary>
    public string Name { get; set; } = "";
    public List<MatchSource> Sources { get; set; } = Pad(sources);
    /// <summary>Players set by hand, replacing what the sources give.</summary>
    public int?[] Override { get; set; } = [null, null];
    /// <summary>-1 is a DQ.</summary>
    public int[] Score { get; set; } = [0, 0];
    public bool Finished { get; set; }
    /// <summary>Winner set by hand or reported by the provider without a score.</summary>
    public int? WinnerOverride { get; set; }
    public string? ProviderId { get; set; }
    public bool IsGrandFinal { get; set; }
    public bool IsReset { get; set; }
    /// <summary>Round the provider put it in (abs), for its column.</summary>
    public int? ProviderRound { get; set; }

    // Worked out by Bracket.Resolve
    public int[] Players { get; set; } = [Bracket.Pending, Bracket.Pending];
    public int? WinnerSlot { get; set; }
    public int Winner { get; set; } = Bracket.Pending;
    public int Loser { get; set; } = Bracket.Pending;
    /// <summary>Has a bye: it isn't played, and isn't shown.</summary>
    public bool IsBye { get; set; }
    /// <summary>Grand final reset that isn't needed.</summary>
    public bool NotNeeded { get; set; }
    /// <summary>Undecided, its winner projected by seed (Resolve(project: true)).</summary>
    public bool Projected { get; set; }
    /// <summary>Where its winner and loser go.</summary>
    public (string Id, int Slot)? NextWin { get; set; }
    public (string Id, int Slot)? NextLose { get; set; }
    /// <summary>Placement its loser gets, when losing it ends their run.</summary>
    public int? LoserPlacement { get; set; }
    /// <summary>Layout: column within its side (1-based) and row in that column.</summary>
    public int Column { get; set; }
    public int Row { get; set; }

    static List<MatchSource> Pad(IEnumerable<MatchSource>? sources)
    {
        var list = sources?.ToList() ?? [];
        while (list.Count < 2) list.Add(MatchSource.Pending);
        return list;
    }

    public bool IsDraw() => Finished && WinnerSlot is null && Score[0] == Score[1] && Players[0] > 0 && Players[1] > 0;

    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["side"] = Side,
        ["round"] = Round,
        ["identifier"] = Identifier,
        ["name"] = Name,
        ["sources"] = new JsonArray([.. Sources.Select(s => s.ToJson())]),
        ["override"] = new JsonArray([.. Override.Select(o => (JsonNode?)o)]),
        ["score"] = new JsonArray([.. Score.Select(s => (JsonNode?)s)]),
        ["finished"] = Finished,
        ["winnerOverride"] = WinnerOverride,
        ["providerId"] = ProviderId,
        ["isGrandFinal"] = IsGrandFinal,
        ["isReset"] = IsReset,
        ["providerRound"] = ProviderRound,
    };

    public static BracketMatch FromJson(JsonObject data)
    {
        static int? Int(JsonNode? n) => SeedPerformance.ToInt(n);
        var m = new BracketMatch(Json.PyText(data["id"]), (string?)data["side"] ?? "",
            (data["sources"] as JsonArray)?.Select(MatchSource.FromJson))
        {
            Round = Int(data["round"]) ?? 0,
            Identifier = (string?)data["identifier"] ?? "",
            Name = (string?)data["name"] ?? "",
            Finished = Truthy(data["finished"]),
            WinnerOverride = Int(data["winnerOverride"]),
            ProviderId = data["providerId"] is { } p ? Json.PyText(p) : null,
            IsGrandFinal = Truthy(data["isGrandFinal"]),
            IsReset = Truthy(data["isReset"]),
            ProviderRound = Int(data["providerRound"]),
        };
        if (data["override"] is JsonArray o && o.Count > 0) m.Override = [.. o.Select(Int), .. Enumerable.Repeat<int?>(null, Math.Max(0, 2 - o.Count))];
        if (data["score"] is JsonArray s && s.Count > 0) m.Score = [.. s.Select(v => Int(v) ?? 0), .. Enumerable.Repeat(0, Math.Max(0, 2 - s.Count))];
        return m;
    }

    /// <summary>Python's bool() of a JSON value.</summary>
    internal static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.True => true,
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.False => false,
        JsonValue v when Json.Number(v) is { } n => n != 0,
        JsonValue v when v.TryGetValue(out string? s) => s != "",
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        _ => true,
    };
}

/// <summary>A row of a pool's standings.</summary>
public sealed class StandingRow(int playerId)
{
    public int PlayerId { get; } = playerId;
    public int Played, Wins, Draws, Losses, Points, GameWins, GameLosses, GameDiff, Buchholz, Byes, Rank;

    public JsonObject ToJson() => new()
    {
        ["playerId"] = PlayerId,
        ["played"] = Played,
        ["wins"] = Wins,
        ["draws"] = Draws,
        ["losses"] = Losses,
        ["points"] = Points,
        ["gameWins"] = GameWins,
        ["gameLosses"] = GameLosses,
        ["gameDiff"] = GameDiff,
        ["buchholz"] = Buchholz,
        ["byes"] = Byes,
        ["rank"] = Rank,
    };
}

/// <summary>
/// A bracket of any type. Seeds are the player ids of the bracket's seeds, best first: a player id
/// (&gt; 0), Bye or Pending (e.g. a player coming from another bracket that isn't decided yet).
/// </summary>
public sealed class Bracket
{
    // Player ids are 1-based indexes in the bracket widget's player list
    public const int Bye = -1;
    /// <summary>Not known yet, e.g. the winner of a match that hasn't been played.</summary>
    public const int Pending = -2;

    public const string SingleElimination = "SINGLE_ELIMINATION";
    public const string DoubleElimination = "DOUBLE_ELIMINATION";
    public const string RoundRobin = "ROUND_ROBIN";
    public const string Swiss = "SWISS";
    public static readonly string[] EliminationTypes = [SingleElimination, DoubleElimination];
    public static readonly string[] PoolTypes = [RoundRobin, Swiss];
    public static readonly string[] BracketTypes = [.. EliminationTypes, .. PoolTypes];

    public const string SideWinners = "winners";
    public const string SideLosers = "losers";
    public const string SideGrandFinal = "grand_final";
    public const string SideThirdPlace = "third_place";
    public const string SidePool = "pool";
    /// <summary>Order the sides are laid out and played in.</summary>
    public static readonly string[] Sides = [SideWinners, SideGrandFinal, SideThirdPlace, SideLosers, SidePool];

    // Standings points per set result, for round robin and swiss
    public const int PointsWin = 3;
    public const int PointsDraw = 1;
    public const int PointsLoss = 0;
    /// <summary>What PoolMatchWinner gives for a draw.</summary>
    public const int Draw = 2;

    public string Type { get; }
    public List<int> Seeds { get; set; }
    public OrderedDictionary<string, BracketMatch> Matches { get; } = [];
    /// <summary>Names typed in for rounds, by RoundKey.</summary>
    public Dictionary<string, string> RoundNames { get; set; } = [];
    /// <summary>Loaded from the provider: results come from it.</summary>
    public bool FromProvider { get; set; }
    /// <summary>Players come out of it to another bracket instead of it having a champion.</summary>
    public int ProgressionsOut { get; set; }
    /// <summary>Swiss: how many rounds will be played.</summary>
    public int TotalRounds { get; set; }
    /// <summary>Round robin and swiss: players sitting out each round, by round ("1").</summary>
    public OrderedDictionary<string, List<int>> Byes { get; set; } = [];
    /// <summary>Provider's entrant id -> seed, to place players the provider pairs after the
    /// bracket was loaded.</summary>
    public Dictionary<string, int> EntrantIndex { get; set; } = [];
    /// <summary>Play order, worked out by Build.</summary>
    public List<BracketMatch> Order { get; private set; } = [];
    internal int NextId = 1;

    public Bracket(string type = DoubleElimination, IEnumerable<int>? seeds = null)
    {
        if (!BracketTypes.Contains(type)) throw new ArgumentException($"Unknown bracket type: {type}");
        Type = type;
        Seeds = seeds?.ToList() ?? [];
    }

    static int SideIndex(string side) => Array.IndexOf(Sides, side) is var i and >= 0 ? i : 99;

    // =====================================================
    // BUILDING
    // =====================================================
    public bool IsPool() => PoolTypes.Contains(Type);

    public BracketMatch NewMatch(string side, IEnumerable<MatchSource> sources)
    {
        var m = new BracketMatch($"m{NextId++}", side, sources);
        Matches[m.Id] = m;
        return m;
    }

    public int SeedCount() => Seeds.Count;

    BracketMatch? Find(string? id) => id is not null && Matches.TryGetValue(id, out var m) ? m : null;

    /// <summary>Works out the links between matches, the play order and the layout. Called once
    /// the matches are all there.</summary>
    internal void Build()
    {
        foreach (var m in Matches.Values) m.NextWin = m.NextLose = null;
        foreach (var m in Matches.Values)
            for (var slot = 0; slot < m.Sources.Count; slot++)
            {
                var source = m.Sources[slot];
                if (Find(source.Match) is not { } target) continue;
                if (source.Type == "winner") target.NextWin = (m.Id, slot);
                else if (source.Type == "loser") target.NextLose = (m.Id, slot);
                // Grand final into its reset
                else if (source.Type == "slot" && target.NextWin is null) target.NextWin = (m.Id, slot);
            }

        // Play order: every match after the ones feeding it
        var incoming = Matches.Keys.ToDictionary(id => id, _ => 0);
        var consumers = Matches.Keys.ToDictionary(id => id, _ => new List<string>());
        foreach (var m in Matches.Values)
            foreach (var prereq in Prereqs(m))
            {
                incoming[m.Id]++;
                consumers[prereq].Add(m.Id);
            }
        var ready = SortIds(incoming.Where(p => p.Value == 0).Select(p => p.Key));
        var order = new List<BracketMatch>();
        while (ready.Count > 0)
        {
            var id = ready[0];
            ready.RemoveAt(0);
            order.Add(Matches[id]);
            foreach (var c in consumers[id])
                if (--incoming[c] == 0) ready.Add(c);
            ready = SortIds(ready);
        }
        if (order.Count != Matches.Count) throw new ArgumentException("Bracket has a cycle");
        Order = order;

        if (IsPool())
        {
            var rounds = Matches.Values.Select(m => m.Round).Distinct().Order().ToList();
            foreach (var m in Matches.Values) m.Column = rounds.IndexOf(m.Round) + 1;
            foreach (var r in rounds)
            {
                var i = 0;
                foreach (var m in order.Where(m => m.Round == r)) m.Row = i++;
            }
        }
        else LayOut();
        Resolve();
    }

    IEnumerable<string> Prereqs(BracketMatch m) =>
        m.Sources.Where(s => s.Type is "winner" or "loser" or "slot" && s.Match is not null && Matches.ContainsKey(s.Match))
            .Select(s => s.Match!);

    // Only breaks ties, so it doesn't depend on anything Build works out
    List<string> SortIds(IEnumerable<string> ids) => [.. ids
        .OrderBy(id => SideIndex(Matches[id].Side)).ThenBy(id => IsPool() ? Matches[id].Round : 0)
        .ThenBy(id => id.Length).ThenBy(id => id, StringComparer.Ordinal)];

    void LayOut()
    {
        // Column: matches come after the matches of the same side that feed them. Grand finals
        // and the third place match get their own columns after the winners side.
        var depth = new Dictionary<string, int>();
        foreach (var m in Order)
        {
            var d = 1;
            foreach (var prereq in Prereqs(m))
                if (Matches[prereq].Side == m.Side) d = Math.Max(d, depth[prereq] + 1);
            depth[m.Id] = d;
        }
        foreach (var side in Sides)
        {
            var ids = Order.Where(m => m.Side == side).Select(m => m.Id).ToList();
            // start.gg's own rounds, so each column is one of its rounds (byes can make a set's
            // links say otherwise)
            var key = FromProvider && side is SideWinners or SideLosers
                ? ids.ToDictionary(id => id, id => Matches[id].ProviderRound is { } r and not 0 ? r : depth[id])
                : depth;
            var used = ids.Select(id => key[id]).Distinct().Order().ToList();
            foreach (var id in ids) Matches[id].Column = used.IndexOf(key[id]) + 1;
        }

        // Rows: walk back from the last column of each side, so the matches feeding a match are
        // next to it
        static List<BracketMatch> ByIdentifier(IEnumerable<BracketMatch> ms) => [.. ms
            .OrderBy(m => m.Identifier.Length).ThenBy(m => m.Identifier, StringComparer.Ordinal).ThenBy(m => m.Id, StringComparer.Ordinal)];
        foreach (var side in Sides)
        {
            var sideMatches = Order.Where(m => m.Side == side).ToList();
            if (sideMatches.Count == 0) continue;
            var columns = sideMatches.GroupBy(m => m.Column).ToDictionary(g => g.Key, g => g.ToList());
            var keys = columns.Keys.Order().ToList();
            var ordered = new Dictionary<int, List<BracketMatch>> { [keys[^1]] = ByIdentifier(columns[keys[^1]]) };
            foreach (var k in keys[..^1].AsEnumerable().Reverse())
            {
                var result = new List<BracketMatch>();
                var seen = new HashSet<string>();
                foreach (var consumer in ordered.GetValueOrDefault(k + 1) ?? [])
                    foreach (var prereq in Prereqs(consumer))
                    {
                        var p = Matches[prereq];
                        if (p.Side == side && p.Column == k && seen.Add(p.Id)) result.Add(p);
                    }
                result.AddRange(ByIdentifier(columns[k].Where(m => !seen.Contains(m.Id))));
                ordered[k] = result;
            }
            foreach (var ms in ordered.Values)
                for (var row = 0; row < ms.Count; row++) ms[row].Row = row;
            foreach (var m in sideMatches) m.Round = m.Column;
        }
    }

    /// <summary>A, B, ..., Z, AA, AB, ... like start.gg.</summary>
    public static string Identifier(int index)
    {
        var result = "";
        index++;
        while (index > 0)
        {
            var rem = (index - 1) % 26;
            index = (index - 1) / 26;
            result = (char)('A' + rem) + result;
        }
        return result;
    }

    /// <summary>Letters in play order, like start.gg. Provider brackets keep their own.</summary>
    public void AssignIdentifiers()
    {
        var order = Order.Where(m => !m.IsBye)
            .OrderBy(m => m.Column + (m.Side is SideGrandFinal or SideThirdPlace ? 1000 : 0))
            .ThenBy(m => m.Side is SideWinners or SidePool ? 0 : 1).ThenBy(m => m.Row).ToList();
        for (var i = 0; i < order.Count; i++) order[i].Identifier = Identifier(i);
        foreach (var m in Order.Where(m => m.IsBye)) m.Identifier = "";
    }

    // =====================================================
    // RESULTS
    // =====================================================
    int SourcePlayer(MatchSource source)
    {
        switch (source.Type)
        {
            case "seed":
                return source.Seed >= 1 && source.Seed <= Seeds.Count ? Seeds[source.Seed - 1] : Bye;
            case "player":
                return source.Player != 0 ? source.Player : Pending;
            case "bye":
                return Bye;
        }
        if (Find(source.Match) is not { } m) return Pending;
        return source.Type switch
        {
            "winner" => m.Winner,
            "loser" => m.Loser,
            "slot" => m.Players[source.Slot],
            _ => Pending,
        };
    }

    /// <summary>Places players and works out every match's result. project: like start.gg's
    /// projected bracket, undecided matches go to the better seed (elimination only).</summary>
    public void Resolve(bool project = false)
    {
        project = project && !IsPool();
        foreach (var m in Order)
        {
            int[] players = [.. Enumerable.Range(0, 2).Select(slot => m.Override[slot] ?? SourcePlayer(m.Sources[slot]))];
            m.Players = players;
            m.NotNeeded = false;
            m.Projected = false;
            var (p1, p2) = (players[0], players[1]);
            m.IsBye = p1 == Bye || p2 == Bye;
            m.WinnerSlot = null;

            if (p1 == Bye && p2 == Bye) (m.Winner, m.Loser) = (Bye, Bye);
            else if (p2 == Bye)
            {
                m.WinnerSlot = 0;
                (m.Winner, m.Loser) = (p1, Bye);
            }
            else if (p1 == Bye)
            {
                m.WinnerSlot = 1;
                (m.Winner, m.Loser) = (p2, Bye);
            }
            else
            {
                if (m.IsReset && ResetGrandFinal(m) is { WinnerSlot: { } slot } gf && slot == WinnersSideSlot(gf))
                    m.NotNeeded = true;
                var winner = p1 > 0 && p2 > 0 ? DecideWinner(m) : null;
                if (winner is null && project && p1 > 0 && p2 > 0 && !m.NotNeeded)
                {
                    m.Projected = true;
                    winner = SeedOf(p1) <= SeedOf(p2) ? 0 : 1;
                }
                if (winner is null || m.NotNeeded) (m.Winner, m.Loser) = (Pending, Pending);
                else
                {
                    m.WinnerSlot = winner;
                    (m.Winner, m.Loser) = (players[winner.Value], players[1 - winner.Value]);
                }
            }
        }
        if (!IsPool()) Placements();
    }

    /// <summary>0 or 1 for the slot that won, null if undecided or a draw.</summary>
    public static int? DecideWinner(BracketMatch m)
    {
        if (!m.Finished) return null;
        if (m.WinnerOverride is 0 or 1) return m.WinnerOverride;
        var (s1, s2) = (m.Score[0], m.Score[1]);
        // A DQ loses
        if (s1 == -1 && s2 != -1) return 1;
        if (s2 == -1 && s1 != -1) return 0;
        if (s1 != s2) return s1 > s2 ? 0 : 1;
        return null;
    }

    public BracketMatch? ResetGrandFinal(BracketMatch m) => m.Sources.Select(s => Find(s.Match)).FirstOrDefault(gf => gf is not null);

    /// <summary>The slot of the grand final's player from the winners side.</summary>
    int WinnersSideSlot(BracketMatch gf)
    {
        for (var slot = 0; slot < gf.Sources.Count; slot++)
            if (Find(gf.Sources[slot].Match) is { Side: SideWinners } && gf.Sources[slot].Type == "winner") return slot;
        return 0;
    }

    /// <summary>The match deciding the champion, or null with progressions out.</summary>
    public BracketMatch? MainFinal()
    {
        if (IsPool() || ProgressionsOut > 0) return null;
        if (Matches.Values.FirstOrDefault(m => m.IsReset) is { } reset) return reset;
        var candidates = Order.Where(m => m.NextWin is null && m.Side != SideThirdPlace).ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    public int Champion()
    {
        if (MainFinal() is not { } final) return Pending;
        return final.IsReset && final.NotNeeded ? ResetGrandFinal(final)!.Winner : final.Winner;
    }

    // =====================================================
    // PLACEMENTS
    // =====================================================
    /// <summary>Matches whose loser is out, grouped by round, from the last round played to the first.</summary>
    List<List<BracketMatch>> EliminationGroups()
    {
        // Longest path to the end of the bracket, so later rounds come first
        var distance = new Dictionary<string, int>();
        foreach (var m in Enumerable.Reverse(Order))
        {
            var d = 0;
            foreach (var next in new[] { m.NextWin, m.NextLose })
                if (next is { } n) d = Math.Max(d, distance[n.Id] + 1);
            distance[m.Id] = d;
        }
        var hasReset = Matches.Values.Any(r => r.IsReset);
        return [.. Order
            // A grand final's loser goes to the reset (or comes 2nd without one)
            .Where(m => m.NextLose is null && m.Side != SideThirdPlace && !(m.IsGrandFinal && hasReset))
            .GroupBy(m => (Distance: distance[m.Id], m.Side, m.Column))
            .OrderBy(g => g.Key.Distance).ThenBy(g => SideIndex(g.Key.Side)).ThenBy(g => -g.Key.Column)
            .Select(g => g.ToList())];
    }

    void Placements()
    {
        foreach (var m in Matches.Values) m.LoserPlacement = null;
        var groups = EliminationGroups();
        // With progressions out, the winners of the last matches go on and rank above everyone
        // eliminated here
        var ahead = ProgressionsOut > 0 ? ProgressionsOut : 1;
        var third = Matches.Values.Where(m => m.Side == SideThirdPlace).ToList();
        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var real = group.Count(m => !m.IsBye);
            if (i == 0 && third.Count > 0 && ProgressionsOut <= 0)
            {
                // Final, then 3rd and 4th from the third place match
                foreach (var m in group) m.LoserPlacement = ahead + 1;
                ahead += real + 2;
                foreach (var m in third) m.LoserPlacement = 4;
                continue;
            }
            foreach (var m in group) m.LoserPlacement = ahead + 1;
            ahead += real;
        }
        // A grand final without a reset needed: its loser comes 2nd
        foreach (var m in Matches.Values)
            if (m.IsGrandFinal && m.LoserPlacement is null) m.LoserPlacement = 2;
    }

    /// <summary>Placement the match's loser gets if they lose their next match: the match's own
    /// when it knocks them out, otherwise the one of the match they drop to (skipping byes, which
    /// they go straight through).</summary>
    public int? LoserPlacementOf(BracketMatch? m)
    {
        var seen = new HashSet<string>();
        while (m is not null && seen.Add(m.Id))
        {
            if (m.NextLose is null || m.IsGrandFinal) return m.LoserPlacement;
            m = Find(m.NextLose.Value.Id);
            while (m is not null && m.IsBye && seen.Add(m.Id))
                m = m.NextWin is { } next ? Find(next.Id) : null;
        }
        return null;
    }

    /// <summary>For exporting only the end of the bracket: the match's loser can still place in
    /// the top n.</summary>
    public bool InTopN(BracketMatch m, int? n)
    {
        if (n is null or <= 0 || m.IsGrandFinal || m.IsReset) return true;
        return LoserPlacementOf(m) is { } placement && placement <= n;
    }

    /// <summary>With progressions out, the matches whose winners go on to another bracket, in the
    /// order of Results() (winners side first): the nth one's winner goes on nth.</summary>
    public List<BracketMatch> ProgressionMatches()
    {
        if (IsPool() || ProgressionsOut <= 0) return [];
        return [.. Order.Where(m => m.NextWin is null && !m.IsBye && m.Side != SideThirdPlace)
            .OrderBy(m => SideIndex(m.Side)).ThenBy(m => m.Row)];
    }

    /// <summary>The bracket's players in finishing order (Pending where not decided yet). With
    /// progressions out, the players going on, winners side first.</summary>
    public List<int> Results()
    {
        if (IsPool())
        {
            var finished = PoolFinished();
            return [.. GetStandings().Select(row => finished ? row.PlayerId : Pending)];
        }
        if (ProgressionsOut > 0) return [.. ProgressionMatches().Select(m => m.Winner)];

        var results = new List<int> { Champion() };
        var final = MainFinal();
        if (final is not null)
            results.Add(final.IsReset && final.NotNeeded ? ResetGrandFinal(final)!.Loser : final.Loser);
        foreach (var m in Matches.Values.Where(m => m.Side == SideThirdPlace))
        {
            results.Add(m.Winner);
            results.Add(m.Loser);
        }
        // Everyone else by the round they were knocked out in, then by seed
        results.AddRange(Matches.Values
            .Where(m => m.Side != SideThirdPlace && !m.IsBye && m != final && m.NextLose is null && !m.IsGrandFinal && !m.IsReset)
            .Select(m => (Place: m.LoserPlacement ?? 9999, Seed: SeedOf(m.Loser), Player: m.Loser))
            .Order().Select(p => p.Player));
        return results;
    }

    public int SeedOf(int player) => Seeds.IndexOf(player) is var i and >= 0 ? i + 1 : 9999;

    // =====================================================
    // EDITING BY HAND
    // =====================================================
    public void SetScore(string matchId, int slot, int value)
    {
        Matches[matchId].Score[slot] = value;
        Resolve();
    }

    public void SetFinished(string matchId, bool finished)
    {
        Matches[matchId].Finished = finished;
        Resolve();
    }

    /// <summary>Sets who won by hand (null to go by the score again).</summary>
    public void SetWinner(string matchId, int? slot)
    {
        var m = Matches[matchId];
        m.WinnerOverride = slot;
        if (slot is not null) m.Finished = true;
        Resolve();
    }

    public void ClearResult(string matchId)
    {
        var m = Matches[matchId];
        m.Score = [0, 0];
        m.Finished = false;
        m.WinnerOverride = null;
        Resolve();
    }

    /// <summary>Puts a player in a slot by hand (null to go back to whoever the bracket gives it).</summary>
    public void SetSlotPlayer(string matchId, int slot, int? player)
    {
        Matches[matchId].Override[slot] = player;
        Resolve();
    }

    public void SwapSlots(string matchA, int slotA, string matchB, int slotB)
    {
        var (a, b) = (Matches[matchA], Matches[matchB]);
        var (playerA, playerB) = (a.Players[slotA], b.Players[slotB]);
        a.Override[slotA] = playerB;
        b.Override[slotB] = playerA;
        Resolve();
    }

    public void ClearOverrides()
    {
        foreach (var m in Matches.Values) m.Override = [null, null];
        Resolve();
    }

    public bool HasOverrides() => Matches.Values.Any(m => m.Override.Any(o => o is not null));

    // =====================================================
    // ROUNDS
    // =====================================================
    /// <summary>The side's columns, each a list of matches top to bottom. Matches against a bye
    /// (and columns left empty) are left out unless includeHidden.</summary>
    public List<List<BracketMatch>> Columns(string side, bool includeHidden = false)
    {
        var result = new List<List<BracketMatch>>();
        foreach (var column in Matches.Values.Where(m => m.Side == side).GroupBy(m => m.Column).OrderBy(g => g.Key))
        {
            var ms = column.OrderBy(m => m.Row).Where(m => includeHidden || !m.IsBye).ToList();
            if (ms.Count > 0) result.Add(ms);
        }
        return result;
    }

    public static string RoundKey(string side, int column) => $"{side}:{column}";

    /// <summary>Name typed in, then the provider's, then a default one. names: the match names
    /// (LocaleService.MatchNames), English without them.</summary>
    public string RoundName(string side, int column, IReadOnlyDictionary<string, string>? names = null)
    {
        if (RoundNames.GetValueOrDefault(RoundKey(side, column)) is { Length: > 0 } typed) return typed;
        return Matches.Values.FirstOrDefault(m => m.Side == side && m.Column == column && m.Name != "")?.Name
            ?? DefaultRoundName(side, column, names);
    }

    public string DefaultRoundName(string side, int column, IReadOnlyDictionary<string, string>? names = null)
    {
        string Name(string key, string fallback, params object[] args)
        {
            var text = names?.GetValueOrDefault(key) is { Length: > 0 } n ? n : fallback;
            try { return string.Format(CultureInfo.InvariantCulture, text, args); }
            catch (FormatException) { return text; }
        }

        if (side == SidePool) return Name("round", "Round {0}", column);
        if (side == SideThirdPlace) return Name("third_place", "3rd Place Match");
        if (side == SideGrandFinal)
            return Matches.Values.Any(m => m.Side == side && m.Column == column && m.IsReset)
                ? Name("grand_final_reset", "Grand Final Reset") : Name("grand_final", "Grand Final");

        var visible = Columns(side).Select(c => c[0].Column).ToList();
        int number = column;
        int? fromEnd = null;
        if (visible.IndexOf(column) is var index and >= 0)
        {
            number = index + 1;
            fromEnd = visible.Count - index;
        }
        if (ProgressionsOut > 0) fromEnd = null;

        if (side == SideWinners && Type == SingleElimination)
            return fromEnd switch
            {
                1 => Name("single_elim_final", "Final"),
                2 => Name("single_elim_semi_final", "Semi-Final"),
                3 => Name("single_elim_quarter_final", "Quarter-Final"),
                _ => Name("round", "Round {0}", number),
            };
        if (side == SideWinners)
            return fromEnd switch
            {
                1 => Name("winners_final", "Winners Final"),
                2 => Name("winners_semi_final", "Winners Semi-Final"),
                3 => Name("winners_quarter_final", "Winners Quarter-Final"),
                _ => Name("winners_round", "Winners Round {0}", number),
            };
        if (side == SideLosers)
            return fromEnd switch
            {
                1 => Name("losers_final", "Losers Final"),
                2 => Name("losers_semi_final", "Losers Semi-Final"),
                3 => Name("losers_quarter_final", "Losers Quarter-Final"),
                _ => Name("losers_round", "Losers Round {0}", number),
            };
        return Name("round", "Round {0}", column);
    }

    // =====================================================
    // POOLS
    // =====================================================
    public List<int> PoolRounds() => [.. Matches.Values.Select(m => m.Round).Distinct().Order()];

    /// <summary>0 or 1 for the slot that won, Draw, or null if undecided.</summary>
    public static int? PoolMatchWinner(BracketMatch m)
    {
        if (m.Players[0] <= 0 || m.Players[1] <= 0 || !m.Finished) return null;
        return DecideWinner(m) ?? Draw;
    }

    public bool PoolFinished()
    {
        if (Matches.Count == 0) return false;
        if (Type == Swiss && PoolRounds().Count < TotalRounds) return false;
        return Matches.Values.All(m => PoolMatchWinner(m) is not null);
    }

    bool PoolRoundFinished(int round) => Matches.Values.Where(m => m.Round == round).All(m => PoolMatchWinner(m) is not null);

    /// <summary>The players ranked, best first.</summary>
    public List<StandingRow> GetStandings()
    {
        var rows = new Dictionary<int, StandingRow>();
        foreach (var p in Seeds.Where(p => p > 0)) rows.TryAdd(p, new StandingRow(p));
        var opponents = rows.Keys.ToDictionary(p => p, _ => new List<int>());
        var results = new List<(int Winner, int Loser)>();

        foreach (var m in Matches.Values)
        {
            if (PoolMatchWinner(m) is not { } winner) continue;
            var (p1, p2) = (m.Players[0], m.Players[1]);
            if (!rows.ContainsKey(p1) || !rows.ContainsKey(p2)) continue;
            opponents[p1].Add(p2);
            opponents[p2].Add(p1);
            for (var slot = 0; slot < 2; slot++)
            {
                var row = rows[m.Players[slot]];
                row.Played++;
                row.GameWins += Math.Max(m.Score[slot], 0);
                row.GameLosses += Math.Max(m.Score[1 - slot], 0);
                if (winner == Draw) row.Draws++;
                else if (winner == slot) row.Wins++;
                else row.Losses++;
            }
            if (winner != Draw) results.Add((m.Players[winner], m.Players[1 - winner]));
        }

        // A bye counts as a win in swiss, so the player isn't penalized for it
        if (Type == Swiss)
            foreach (var (round, byes) in Byes)
                foreach (var p in byes)
                    if (rows.TryGetValue(p, out var row) && PoolRoundFinished(int.Parse(round, CultureInfo.InvariantCulture)))
                    {
                        row.Byes++;
                        row.Wins++;
                    }

        foreach (var row in rows.Values)
        {
            row.Points = row.Wins * PointsWin + row.Draws * PointsDraw + row.Losses * PointsLoss;
            row.GameDiff = row.GameWins - row.GameLosses;
        }
        foreach (var (p, row) in rows) row.Buchholz = opponents[p].Sum(o => rows[o].Points);

        IOrderedEnumerable<StandingRow> Ranked(IOrderedEnumerable<StandingRow> rs)
        {
            rs = rs.ThenBy(r => -r.Points);
            if (Type == Swiss) rs = rs.ThenBy(r => -r.Buchholz);
            return rs.ThenBy(r => -r.GameDiff).ThenBy(r => -r.GameWins).ThenBy(r => SeedOf(r.PlayerId));
        }
        var ranked = Ranked(rows.Values.OrderBy(_ => 0)).ToList();

        // Round robin: players tied on points are split by the sets they played against each other first
        if (Type == RoundRobin)
            ranked = [.. ranked.GroupBy(r => r.Points).SelectMany(group =>
            {
                var tied = group.Select(r => r.PlayerId).ToHashSet();
                return Ranked(group.OrderBy(r => -results.Count(x => x.Winner == r.PlayerId && tied.Contains(x.Loser))));
            })];

        for (var i = 0; i < ranked.Count; i++)
        {
            var (prev, row) = (i > 0 ? ranked[i - 1] : null, ranked[i]);
            var same = prev is not null && prev.Points == row.Points && prev.GameDiff == row.GameDiff && prev.GameWins == row.GameWins
                && (Type != Swiss || prev.Buchholz == row.Buchholz) && prev.Played == row.Played;
            row.Rank = same ? prev!.Rank : i + 1;
        }
        return ranked;
    }

    public HashSet<(int, int)> PoolOpponents() =>
    [
        .. Matches.Values.Where(m => m.Players[0] > 0 && m.Players[1] > 0)
            .Select(m => Pair(m.Players[0], m.Players[1])),
    ];

    internal static (int, int) Pair(int a, int b) => a < b ? (a, b) : (b, a);

    // =====================================================
    // SWISS
    // =====================================================
    /// <summary>Swiss only: there are rounds left and the last one is done.</summary>
    public bool CanPairNextRound()
    {
        if (Type != Swiss || FromProvider) return false;
        var rounds = PoolRounds();
        var last = rounds.Count > 0 ? rounds[^1] : 0;
        if (last >= TotalRounds) return false;
        return last == 0 || PoolRoundFinished(last);
    }

    internal void AddPoolRound(int round, IEnumerable<(int, int)> pairs, int? bye = null)
    {
        foreach (var (p1, p2) in pairs) NewMatch(SidePool, [MatchSource.OfPlayer(p1), MatchSource.OfPlayer(p2)]).Round = round;
        Byes[round.ToString(CultureInfo.InvariantCulture)] = bye is { } b and not 0 ? [b] : [];
    }

    /// <summary>Swiss: pairs the next round from the standings so far. Players are matched with
    /// someone on the same score where possible, never with someone they already played unless
    /// there's no other way.</summary>
    public bool PairNextRound()
    {
        if (Type != Swiss) return false;
        var rounds = PoolRounds();
        var round = (rounds.Count > 0 ? rounds[^1] : 0) + 1;
        var players = Seeds.Where(p => p > 0).ToList();
        if (round == 1)
        {
            // Top half against bottom half by seed: 1 v n/2+1, 2 v n/2+2...
            int? bye = null;
            if (players.Count % 2 == 1)
            {
                bye = players[^1];
                players.RemoveAt(players.Count - 1);
            }
            var half = players.Count / 2;
            AddPoolRound(round, Enumerable.Range(0, half).Select(i => (players[i], players[i + half])), bye);
        }
        else
        {
            var order = GetStandings().Select(row => row.PlayerId).ToList();
            int? bye = null;
            if (order.Count % 2 == 1)
            {
                var hadBye = Byes.Values.SelectMany(b => b).ToHashSet();
                var b = Enumerable.Reverse(order).Where(p => !hadBye.Contains(p)).Select(p => (int?)p).FirstOrDefault() ?? order[^1];
                order.Remove(b);
                bye = b;
            }
            var pairs = PairAvoidingRematches(order, PoolOpponents())
                ?? [.. Enumerable.Range(0, order.Count / 2).Select(i => (order[2 * i], order[2 * i + 1]))];
            AddPoolRound(round, pairs, bye);
        }
        Build();
        AssignIdentifiers();
        return true;
    }

    /// <summary>Pairs players in standings order, each with the next best player they haven't
    /// played. Backtracks when that leaves someone with nobody to play. Null if there's no way to
    /// avoid a rematch (or it takes too long to find one).</summary>
    internal static List<(int, int)>? PairAvoidingRematches(List<int> order, HashSet<(int, int)> played, int maxSteps = 20000)
    {
        var steps = 0;
        List<(int, int)>? Pair(List<int> remaining)
        {
            if (remaining.Count == 0) return [];
            if (++steps > maxSteps) return null;
            var first = remaining[0];
            for (var i = 1; i < remaining.Count; i++)
            {
                var other = remaining[i];
                if (played.Contains(Bracket.Pair(first, other))) continue;
                if (Pair([.. remaining[1..i], .. remaining[(i + 1)..]]) is { } rest) return [(first, other), .. rest];
            }
            return null;
        }
        return Pair(order);
    }

    /// <summary>Swiss: removes the last round so it can be paired again, unless it's the only one.</summary>
    public bool UnpairLastRound()
    {
        if (Type != Swiss || FromProvider) return false;
        var rounds = PoolRounds();
        if (rounds.Count <= 1) return false;
        var last = rounds[^1];
        foreach (var id in Matches.Where(p => p.Value.Round == last).Select(p => p.Key).ToList()) Matches.Remove(id);
        Byes.Remove(last.ToString(CultureInfo.InvariantCulture));
        RoundNames.Remove(RoundKey(SidePool, rounds.Count));
        Build();
        return true;
    }

    // =====================================================
    // SAVING
    // =====================================================
    public JsonObject ToJson()
    {
        var byes = new JsonObject();
        foreach (var (round, players) in Byes) byes[round] = new JsonArray([.. players.Select(p => (JsonNode?)p)]);
        var names = new JsonObject();
        foreach (var (key, name) in RoundNames) names[key] = name;
        var entrants = new JsonObject();
        foreach (var (key, seed) in EntrantIndex) entrants[key] = seed;
        return new()
        {
            ["type"] = Type,
            ["seeds"] = new JsonArray([.. Seeds.Select(s => (JsonNode?)s)]),
            ["matches"] = new JsonArray([.. Matches.Values.Select(m => m.ToJson())]),
            ["roundNames"] = names,
            ["fromProvider"] = FromProvider,
            ["progressionsOut"] = ProgressionsOut,
            ["totalRounds"] = TotalRounds,
            ["byes"] = byes,
            ["nextId"] = NextId,
            // Provider brackets: slot of each entrant, to apply updates
            ["entrantIndex"] = entrants,
        };
    }

    public static Bracket FromJson(JsonObject data)
    {
        static int? Int(JsonNode? n) => SeedPerformance.ToInt(n);
        var bracket = new Bracket((string?)data["type"] ?? DoubleElimination,
            (data["seeds"] as JsonArray ?? []).Select(s => Int(s) ?? Bye));
        foreach (var md in (data["matches"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var m = BracketMatch.FromJson(md);
            bracket.Matches[m.Id] = m;
        }
        foreach (var (key, name) in data["roundNames"] as JsonObject ?? []) bracket.RoundNames[key] = Json.PyText(name);
        bracket.FromProvider = BracketMatch.Truthy(data["fromProvider"]);
        bracket.ProgressionsOut = Int(data["progressionsOut"]) ?? 0;
        bracket.TotalRounds = Int(data["totalRounds"]) ?? 0;
        foreach (var (round, players) in data["byes"] as JsonObject ?? [])
            bracket.Byes[round] = [.. (players as JsonArray ?? []).Select(p => Int(p)).OfType<int>()];
        bracket.NextId = Int(data["nextId"]) is { } next and not 0 ? next : bracket.Matches.Count + 1;
        foreach (var (key, seed) in data["entrantIndex"] as JsonObject ?? [])
            if (Int(seed) is { } s) bracket.EntrantIndex[key] = s;
        bracket.Build();
        return bracket;
    }
}
