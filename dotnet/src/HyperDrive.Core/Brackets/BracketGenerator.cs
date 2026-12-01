using System.Globalization;
using System.Text.Json.Nodes;
using HyperDrive.Core.Tournament;
using static HyperDrive.Core.Brackets.Bracket;

namespace HyperDrive.Core.Brackets;

/// <summary>New brackets of every type, and brackets from the provider's sets (BracketModel.py).</summary>
public static class BracketGenerator
{
    // =====================================================
    // SEEDING
    // =====================================================
    public static int NextPowerOf2(int x) => x <= 1 ? 1 : 1 << (int)Math.Ceiling(Math.Log2(x));

    /// <summary>Seeds in bracket position order for a bracket of size (a power of 2) slots, so
    /// that 1 and 2 can only meet in the final: 1, 8, 4, 5, 2, 7...</summary>
    public static List<int> SeedingOrder(int size)
    {
        List<int> order = [1];
        while (order.Count < size)
        {
            var total = order.Count * 2 + 1;
            order = [.. order.SelectMany(seed => new[] { seed, total - seed })];
        }
        return order;
    }

    /// <summary>All play all with the circle method: player 1 stays in place and the rest rotate,
    /// so everyone plays once per round. The rounds, each a list of (a, b) with 1-based seeds, and
    /// the seed with the bye each round (null when the number of players is even).</summary>
    public static (List<List<(int A, int B)>> Rounds, List<int?> Byes) RoundRobinSchedule(int playerCount)
    {
        var players = Enumerable.Range(1, playerCount).Select(p => (int?)p).ToList();
        if (playerCount % 2 == 1) players.Add(null);
        var n = players.Count;
        var rounds = new List<List<(int, int)>>();
        var byes = new List<int?>();
        for (var r = 0; r < n - 1; r++)
        {
            var pairs = new List<(int, int)>();
            int? bye = null;
            for (var i = 0; i < n / 2; i++)
            {
                var (a, b) = (players[i], players[n - 1 - i]);
                if (a is null || b is null)
                {
                    bye = b is null ? a : b;
                    continue;
                }
                if (i == 0 && r % 2 == 1) (a, b) = (b, a);
                pairs.Add((a.Value, b.Value));
            }
            rounds.Add([.. pairs.OrderBy(p => Math.Min(p.Item1, p.Item2))]);
            byes.Add(bye);
            players = [players[0], players[^1], .. players[1..^1]];
        }
        return (rounds, byes);
    }

    /// <summary>Enough rounds for a single undefeated player.</summary>
    public static int SwissRoundsFor(int playerCount) => Math.Max(1, (int)Math.Ceiling(Math.Log2(Math.Max(playerCount, 2))));

    // =====================================================
    // GENERATORS
    // =====================================================
    /// <summary>
    /// Builds a new bracket for seeds (player ids, best first). Elimination brackets take any
    /// number of players: the bracket is the next power of 2 in size, and the missing seeds are
    /// byes that aren't shown. progressionsOut: how many players go on to another bracket instead
    /// of playing to a champion (for double elimination, half of them from each side).
    /// losersSeeds: double elimination only, players starting on the losers side (e.g. from pools
    /// where they lost), best first.
    /// </summary>
    public static Bracket Generate(string type, IEnumerable<int>? seeds, bool grandFinalReset = true, bool thirdPlace = false,
        int progressionsOut = 0, IEnumerable<int>? losersSeeds = null, int? swissRounds = null)
    {
        var list = seeds?.ToList() ?? [];
        switch (type)
        {
            case SingleElimination:
                return GenerateSingle(list, thirdPlace, progressionsOut);
            case DoubleElimination:
                return GenerateDouble(list, grandFinalReset, progressionsOut, losersSeeds?.ToList() ?? []);
            case RoundRobin:
            {
                var bracket = new Bracket(type, list);
                var (schedule, byes) = RoundRobinSchedule(list.Count);
                for (var r = 0; r < schedule.Count; r++)
                {
                    foreach (var (a, b) in schedule[r])
                        bracket.NewMatch(SidePool, [MatchSource.OfSeed(a), MatchSource.OfSeed(b)]).Round = r + 1;
                    bracket.Byes[(r + 1).ToString(CultureInfo.InvariantCulture)] = byes[r] is { } bye ? [list[bye - 1]] : [];
                }
                bracket.TotalRounds = schedule.Count;
                bracket.Build();
                bracket.AssignIdentifiers();
                return bracket;
            }
            case Swiss:
            {
                var bracket = new Bracket(type, list) { TotalRounds = swissRounds is > 0 ? swissRounds.Value : SwissRoundsFor(list.Count) };
                bracket.Build();
                bracket.PairNextRound();
                return bracket;
            }
        }
        throw new ArgumentException($"Unknown bracket type: {type}");
    }

    /// <summary>Pairs size (a power of 2) bracket positions by seeding order.</summary>
    static List<BracketMatch> FirstRound(Bracket bracket, string side, int size, Func<int, MatchSource> sourceFor)
    {
        var order = SeedingOrder(size);
        return [.. Enumerable.Range(0, size / 2).Select(j => bracket.NewMatch(side, [sourceFor(order[2 * j]), sourceFor(order[2 * j + 1])]))];
    }

    static int ValidProgressions(int progressionsOut, int size, bool isDouble)
    {
        if (progressionsOut <= 0) return 0;
        if (isDouble) return Math.Min(NextPowerOf2(Math.Max(1, progressionsOut / 2)), size / 2) * 2;
        return Math.Min(NextPowerOf2(progressionsOut), size / 2);
    }

    static List<BracketMatch> NextRound(Bracket bracket, string side, List<BracketMatch> round) =>
        [.. Enumerable.Range(0, round.Count / 2).Select(j =>
            bracket.NewMatch(side, [MatchSource.WinnerOf(round[2 * j].Id), MatchSource.WinnerOf(round[2 * j + 1].Id)]))];

    static Bracket GenerateSingle(List<int> seeds, bool thirdPlace, int progressionsOut)
    {
        var bracket = new Bracket(SingleElimination, seeds);
        var size = Math.Max(2, NextPowerOf2(seeds.Count));
        progressionsOut = ValidProgressions(progressionsOut, size, false);
        bracket.ProgressionsOut = progressionsOut;

        var round = FirstRound(bracket, SideWinners, size, s => s <= seeds.Count ? MatchSource.OfSeed(s) : MatchSource.Bye);
        List<BracketMatch>? semis = null;
        while (round.Count > 1 && (progressionsOut <= 0 || round.Count > progressionsOut))
        {
            if (round.Count == 2) semis = round;
            round = NextRound(bracket, SideWinners, round);
        }
        if (thirdPlace && progressionsOut <= 0 && semis is not null)
            bracket.NewMatch(SideThirdPlace, [MatchSource.LoserOf(semis[0].Id), MatchSource.LoserOf(semis[1].Id)]);
        bracket.Build();
        bracket.AssignIdentifiers();
        return bracket;
    }

    static Bracket GenerateDouble(List<int> seeds, bool grandFinalReset, int progressionsOut, List<int> losersSeeds)
    {
        var bracket = new Bracket(DoubleElimination, [.. seeds, .. losersSeeds]);
        var winnersCount = seeds.Count;
        var size = Math.Max(2, NextPowerOf2(Math.Max(winnersCount, losersSeeds.Count)));
        progressionsOut = ValidProgressions(progressionsOut, size, true);
        bracket.ProgressionsOut = progressionsOut;
        var perSide = progressionsOut / 2;

        // Winners side, round by round
        var winners = new List<List<BracketMatch>>
        {
            FirstRound(bracket, SideWinners, size, s => s <= winnersCount ? MatchSource.OfSeed(s) : MatchSource.Bye),
        };
        while (winners[^1].Count > 1 && (perSide <= 0 || winners[^1].Count > perSide))
            winners.Add(NextRound(bracket, SideWinners, winners[^1]));

        // Seeds that can end up in each match, to keep players apart on the losers side from the
        // players they may have already played. On the losers side, each seed is weighted by the
        // winners round it dropped from: players who dropped later are more likely to still be there.
        var possible = new Dictionary<string, Dictionary<int, int>>();
        Dictionary<int, int> Possible(MatchSource source) => source.Type switch
        {
            "seed" => new() { [source.Seed] = 1 },
            "winner" or "loser" => possible.GetValueOrDefault(source.Match!) ?? [],
            _ => [],
        };
        List<BracketMatch> Track(List<BracketMatch> matches, int? dropRound = null)
        {
            foreach (var m in matches)
            {
                var merged = new Dictionary<int, int>();
                foreach (var src in m.Sources)
                    foreach (var (seed, w) in Possible(src))
                    {
                        var weight = src.Type == "loser" && dropRound is { } d ? d : w;
                        merged[seed] = Math.Max(merged.GetValueOrDefault(seed), weight);
                    }
                possible[m.Id] = merged;
            }
            return matches;
        }
        List<BracketMatch> Pair(List<MatchSource> survivors) =>
            Track([.. Enumerable.Range(0, survivors.Count / 2).Select(j => bracket.NewMatch(SideLosers, [survivors[2 * j], survivors[2 * j + 1]]))]);
        static List<MatchSource> Winners(List<BracketMatch> matches) => [.. matches.Select(m => MatchSource.WinnerOf(m.Id))];

        foreach (var round in winners) Track(round);

        // The order to drop the winners side's losers in, facing the survivors they're least
        // likely to have played already
        List<MatchSource> DropOrder(List<MatchSource> dropped, List<MatchSource> survivors)
        {
            var n = dropped.Count;
            if (n <= 1 || n != survivors.Count) return dropped;
            long Cost(List<MatchSource> order)
            {
                long total = 0;
                for (var j = 0; j < n; j++)
                {
                    var theirs = Possible(survivors[j]);
                    foreach (var seed in Possible(order[j]).Keys)
                        if (theirs.TryGetValue(seed, out var w)) total += (long)Math.Pow(16, w);
                }
                return total;
            }
            List<MatchSource>? best = null;
            long bestCost = 0;
            for (var mask = 0; mask < n; mask++)
            {
                var permuted = Enumerable.Range(0, n).Select(j => dropped[j ^ mask]).ToList();
                foreach (var candidate in new[] { Enumerable.Reverse(permuted).ToList(), permuted })
                {
                    var cost = Cost(candidate);
                    if (best is null || cost < bestCost) (best, bestCost) = (candidate, cost);
                }
            }
            return best!;
        }

        // Losers side: players still in it, waiting for their next match
        List<MatchSource> survivors;
        List<List<BracketMatch>> drops;
        if (losersSeeds.Count > 0)
        {
            var offset = winnersCount;
            survivors = Winners(Track(FirstRound(bracket, SideLosers, size,
                s => s <= losersSeeds.Count ? MatchSource.OfSeed(offset + s) : MatchSource.Bye)));
            drops = winners;
        }
        else
        {
            survivors = [.. winners[0].Select(m => MatchSource.LoserOf(m.Id))];
            drops = winners[1..];
            if (survivors.Count >= 2) survivors = Winners(Track(Pair(survivors), dropRound: 1));
        }

        foreach (var round in drops)
        {
            var dropRound = winners.IndexOf(round) + 1;
            var dropped = round.Select(m => MatchSource.LoserOf(m.Id)).ToList();
            while (survivors.Count > dropped.Count) survivors = Winners(Pair(survivors));
            if (survivors.Count == 0)
            {
                survivors = dropped;
                continue;
            }
            dropped = DropOrder(dropped, survivors);
            var current = survivors;
            survivors = Winners(Track([.. Enumerable.Range(0, dropped.Count)
                .Select(j => bracket.NewMatch(SideLosers, [dropped[j], current[j]]))], dropRound));
        }

        if (progressionsOut <= 0)
        {
            var winnersFinal = winners[^1][0];
            var losersChampion = survivors.Count > 0 ? survivors[0] : MatchSource.LoserOf(winnersFinal.Id);
            var gf = bracket.NewMatch(SideGrandFinal, [MatchSource.WinnerOf(winnersFinal.Id), losersChampion]);
            gf.IsGrandFinal = true;
            if (grandFinalReset)
                bracket.NewMatch(SideGrandFinal, [MatchSource.SlotOf(gf.Id, 0), MatchSource.SlotOf(gf.Id, 1)]).IsReset = true;
        }
        bracket.Build();
        bracket.AssignIdentifiers();
        return bracket;
    }

    // =====================================================
    // PROVIDER BRACKETS
    // =====================================================
    /// <summary>
    /// Builds the bracket from the provider's sets: [{"id", "round" (&gt; 0 winners, &lt; 0
    /// losers), "identifier", "name", "score": [a, b], "finished", "winnerSlot", "slots":
    /// [{"prereqType": "seed"|"set"|"bye"|..., "prereqId", "placement": 1 (winner)|2 (loser),
    /// "player": 1-based seed, "entrantId"}]}].
    /// </summary>
    public static Bracket FromProviderSets(string type, JsonArray? sets, int seedCount, IEnumerable<JsonNode?>? entrantIds = null, int progressionsOut = 0)
    {
        var list = (sets ?? []).OfType<JsonObject>().ToList();
        if (list.Count == 0) throw new ArgumentException("The bracket has no sets");
        if (!BracketTypes.Contains(type)) type = DoubleElimination;
        var elimination = EliminationTypes.Contains(type);
        var bracket = new Bracket(type, Enumerable.Range(1, seedCount))
        {
            FromProvider = true,
            // Players going on to another phase group: no champion
            ProgressionsOut = elimination ? progressionsOut : 0,
        };
        var i = 0;
        foreach (var id in entrantIds ?? [])
        {
            i++;
            if (id is not null) bracket.EntrantIndex[Json.PyText(id)] = i;
        }
        var byId = new HashSet<string>(list.Select(s => Json.PyText(s["id"])));

        MatchSource SourceFor(JsonObject slot)
        {
            var prereqId = slot["prereqId"];
            var player = SeedPerformance.ToInt(slot["player"]) is { } p and not 0 ? p : (int?)null;
            if (player is null && slot["entrantId"] is { } entrant)
                player = bracket.EntrantIndex.TryGetValue(Json.PyText(entrant), out var seed) ? seed : null;
            var prereqType = (string?)slot["prereqType"];
            var placement = SeedPerformance.ToInt(slot["placement"]) is { } pl and not 0 ? pl : 1;
            if (prereqType == "set" && prereqId is not null && byId.Contains(Json.PyText(prereqId)))
                return placement == 2 ? MatchSource.LoserOf($"p{Json.PyText(prereqId)}") : MatchSource.WinnerOf($"p{Json.PyText(prereqId)}");
            if (player is { } pl2) return MatchSource.OfSeed(pl2);
            if (prereqType == "bye") return MatchSource.Bye;
            // Winner of a set we don't have (or a pool slot not paired yet) is still to be
            // decided; its loser never comes here
            if (prereqType == "set") return placement == 2 && elimination ? MatchSource.Bye : MatchSource.Pending;
            return elimination ? MatchSource.Bye : MatchSource.Pending;
        }

        foreach (var s in list)
        {
            var round = SeedPerformance.ToInt(s["round"]) ?? 0;
            if (round == 0) throw new ArgumentException($"Set {Json.PyText(s["id"])} has no round");
            var side = !elimination ? SidePool : round > 0 ? SideWinners : SideLosers;
            var slots = (s["slots"] as JsonArray ?? []).Take(2).Select(x => x as JsonObject ?? []).ToList();
            while (slots.Count < 2) slots.Add([]);
            var id = Json.PyText(s["id"]);
            var m = new BracketMatch($"p{id}", side, slots.Select(SourceFor))
            {
                Round = Math.Abs(round),
                ProviderRound = Math.Abs(round),
                Identifier = (string?)s["identifier"] ?? "",
                Name = (string?)s["name"] ?? "",
                ProviderId = id,
            };
            ApplyProviderResult(m, s);
            bracket.Matches[m.Id] = m;
        }

        if (!elimination)
        {
            // Sets against a bye only say who sits out
            foreach (var m in bracket.Matches.Values.ToList())
            {
                if (!m.Sources.Any(src => src.Type == "bye")) continue;
                foreach (var src in m.Sources.Where(src => src.Type == "seed"))
                {
                    var key = m.Round.ToString(CultureInfo.InvariantCulture);
                    if (!bracket.Byes.TryGetValue(key, out var byes)) bracket.Byes[key] = byes = [];
                    byes.Add(src.Seed);
                }
                bracket.Matches.Remove(m.Id);
            }
            var rounds = bracket.Matches.Values.Select(m => m.Round).Distinct().Order().ToList();
            foreach (var m in bracket.Matches.Values) m.Round = rounds.IndexOf(m.Round) + 1;
            var renumbered = new OrderedDictionary<string, List<int>>();
            foreach (var (r, v) in bracket.Byes)
                if (rounds.IndexOf(int.Parse(r, CultureInfo.InvariantCulture)) is var index and >= 0)
                    renumbered[(index + 1).ToString(CultureInfo.InvariantCulture)] = v;
            bracket.Byes = renumbered;
            bracket.TotalRounds = rounds.Count;
        }
        else MarkGrandFinals(bracket);

        bracket.Build();
        return bracket;
    }

    static void ApplyProviderResult(BracketMatch m, JsonObject s)
    {
        var score = (s["score"] as JsonArray ?? []).Take(2).Select(v => SeedPerformance.ToInt(v) ?? 0).ToList();
        while (score.Count < 2) score.Add(0);
        m.Score = [.. score];
        m.Finished = BracketMatch.Truthy(s["finished"]);
        m.WinnerOverride = Json.Number(s["winnerSlot"]) is 0 or 1 ? (int)Json.Number(s["winnerSlot"])! : null;
    }

    /// <summary>start.gg puts grand finals in the winners side's last round: the grand final is
    /// the winners side match fed by the losers side, and its reset the match fed only by the
    /// grand final.</summary>
    static void MarkGrandFinals(Bracket bracket)
    {
        var matches = bracket.Matches;
        BracketMatch? Get(string? id) => id is not null && matches.TryGetValue(id, out var m) ? m : null;
        foreach (var m in matches.Values.Where(m => m.Side == SideWinners))
            if (m.Sources.Any(src => Get(src.Match) is { Side: SideLosers }))
            {
                m.IsGrandFinal = true;
                m.Side = SideGrandFinal;
            }
        foreach (var m in matches.Values)
        {
            var prereqs = m.Sources.Where(src => Get(src.Match) is not null).Select(src => src.Match!).Distinct().ToList();
            if (prereqs.Count == 1 && matches[prereqs[0]].IsGrandFinal && m.Sources.All(src => src.Type is "winner" or "loser"))
            {
                m.IsReset = true;
                m.Side = SideGrandFinal;
                // Keep each player on the side they were on in the grand final
                m.Sources = [MatchSource.SlotOf(prereqs[0], 0), MatchSource.SlotOf(prereqs[0], 1)];
            }
        }
        // Single elimination third place match: both players lost a semi final
        foreach (var m in matches.Values)
            if (m.Side == SideWinners && bracket.Type == SingleElimination && m.Sources.All(src => src.Type == "loser"))
                m.Side = SideThirdPlace;
    }

    /// <summary>Refreshes results from the provider. False if the provider has sets the bracket
    /// doesn't (it changed, so it has to be loaded again).</summary>
    public static bool ApplyProviderUpdate(Bracket bracket, JsonArray? sets)
    {
        var byProvider = new Dictionary<string, BracketMatch>();
        foreach (var m in bracket.Matches.Values)
            if (!string.IsNullOrEmpty(m.ProviderId)) byProvider[m.ProviderId] = m;
        foreach (var s in (sets ?? []).OfType<JsonObject>())
        {
            var slots = (s["slots"] as JsonArray ?? []).Select(x => x as JsonObject ?? []).ToList();
            if (!byProvider.TryGetValue(Json.PyText(s["id"]), out var m))
            {
                if (bracket.IsPool() && slots.Any(slot => (string?)slot["prereqType"] == "bye")) continue;
                return false;
            }
            ApplyProviderResult(m, s);
            if (bracket.IsPool())
                // Swiss rounds get their players after the pool was loaded
                for (var slot = 0; slot < Math.Min(2, slots.Count); slot++)
                {
                    var player = SeedPerformance.ToInt(slots[slot]["player"]) is { } p and not 0 ? p
                        : bracket.EntrantIndex.TryGetValue(Json.PyText(slots[slot]["entrantId"]), out var seed) ? seed : 0;
                    if (player != 0) m.Sources[slot] = MatchSource.OfSeed(player);
                }
        }
        bracket.Resolve();
        return true;
    }
}
