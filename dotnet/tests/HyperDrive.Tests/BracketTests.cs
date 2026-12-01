using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Brackets;
using HyperDrive.Core.Tournament;
using static HyperDrive.Core.Brackets.Bracket;
using static HyperDrive.Core.Brackets.BracketGenerator;

namespace HyperDrive.Tests;

// test_bracket_model.py: generated brackets of every type and size, brackets loaded from
// start.gg's sets, results, placements, editing by hand and phases linked to each other.
public class BracketModelTests
{
    /// <summary>Plays every match in play order, the better player (lower id by default) winning
    /// 2-0, until nothing is left to play.</summary>
    internal static void Play(Bracket bracket, Func<int, int, bool>? better = null)
    {
        better ??= (a, b) => a < b;
        for (var i = 0; i <= bracket.Matches.Count; i++)
        {
            var m = bracket.Order.FirstOrDefault(m => !m.Finished && !m.IsBye && !m.NotNeeded && m.Players[0] > 0 && m.Players[1] > 0);
            if (m is null) return;
            m.Score = better(m.Players[0], m.Players[1]) ? [2, 0] : [0, 2];
            m.Finished = true;
            bracket.Resolve();
        }
    }

    static List<int> Visible(Bracket bracket, string side) => [.. bracket.Columns(side).Select(c => c.Count)];
    static List<int> Range(int from, int count) => [.. Enumerable.Range(from, count)];
    static (int, int) Pair(int a, int b) => (Math.Min(a, b), Math.Max(a, b));

    [Fact]
    public void SingleEliminationSizes()
    {
        for (var n = 2; n < 40; n++)
        {
            var bracket = Generate(SingleElimination, Range(1, n));
            // One match per player knocked out
            Assert.Equal(n - 1, bracket.Matches.Values.Count(m => !m.IsBye));
            Play(bracket);
            var results = bracket.Results();
            Assert.Equal(1, results[0]);
            Assert.Equal(Range(1, n), results.Order());
            // No match against a bye is shown
            Assert.All(bracket.Columns(SideWinners).SelectMany(c => c), m => Assert.False(m.IsBye));
        }
    }

    [Fact]
    public void DoubleEliminationSizes()
    {
        for (var n = 2; n < 40; n++)
        {
            var bracket = Generate(DoubleElimination, Range(1, n));
            // Everyone but the champion loses twice, plus the grand final (reset left out)
            Assert.Equal(2 * (n - 1) + 1 - 1 + 1, bracket.Matches.Values.Count(m => !m.IsBye));
            Play(bracket);
            var results = bracket.Results();
            Assert.Equal([1, 2], results[..2]);
            Assert.Equal(Range(1, n), results.Order());
            // Grand final won by the winners side player: no reset
            Assert.True(bracket.Matches.Values.First(m => m.IsReset).NotNeeded);
        }
    }

    [Fact]
    public void DoubleEliminationNoEarlyRematches()
    {
        // Lower seeds win: nobody plays someone again before the losers final, except when the
        // losers side is too small to avoid it
        foreach (var n in new[] { 8, 16, 32, 64 })
        {
            var bracket = Generate(DoubleElimination, Range(1, n));
            Play(bracket);
            var seen = new HashSet<(int, int)>();
            foreach (var m in bracket.Order.Where(m => !m.IsBye && m.Players[0] > 0 && m.Players[1] > 0))
            {
                var pair = Pair(m.Players[0], m.Players[1]);
                Assert.False(seen.Contains(pair) && m.Side == SideLosers && m.Column < bracket.Columns(SideLosers).Count - 1,
                    $"{n}: rematch {pair} in losers round {m.Column}");
                seen.Add(pair);
            }
        }
    }

    [Fact]
    public void GrandFinalReset()
    {
        var bracket = Generate(DoubleElimination, [1, 2, 3, 4]);
        // The losers side player wins the grand final
        Play(bracket);
        var gf = bracket.Matches.Values.First(m => m.IsGrandFinal);
        var reset = bracket.Matches.Values.First(m => m.IsReset);
        Assert.Equal([1, 2], gf.Players);
        gf.Score = [1, 3];
        bracket.Resolve();
        Assert.False(reset.NotNeeded);
        Assert.Equal([1, 2], reset.Players);
        reset.Score = [3, 2];
        reset.Finished = true;
        bracket.Resolve();
        Assert.Equal([1, 2], bracket.Results()[..2]);
        Assert.Equal(1, bracket.Champion());

        // Without a reset
        bracket = Generate(DoubleElimination, [1, 2, 3, 4], grandFinalReset: false);
        Assert.DoesNotContain(bracket.Matches.Values, m => m.IsReset);
        Play(bracket, (a, b) => a > b);
        Assert.Equal([4, 3], bracket.Results()[..2]);
    }

    [Fact]
    public void Placements()
    {
        var bracket = Generate(DoubleElimination, Range(1, 16));
        Assert.Equal([2, 3, 4, 5, 7, 9, 13], bracket.Matches.Values.Select(m => m.LoserPlacement).OfType<int>().Distinct().Order());

        bracket = Generate(SingleElimination, Range(1, 8), thirdPlace: true);
        var third = bracket.Matches.Values.First(m => m.Side == SideThirdPlace);
        Play(bracket);
        Assert.Equal([3, 4], third.Players.Order());
        Assert.Equal(Range(1, 8), bracket.Results());

        // 6 players: byes don't take placements
        bracket = Generate(DoubleElimination, Range(1, 6));
        Assert.Equal([2, 3, 4, 5], bracket.Matches.Values.Where(m => !m.IsBye).Select(m => m.LoserPlacement).OfType<int>().Distinct().Order());
    }

    [Fact]
    public void TopN()
    {
        var bracket = Generate(DoubleElimination, Range(1, 32));
        // Winners semis (2) and final, losers rounds for 7th (2), 5th (2), 4th and 3rd, grand
        // final and reset
        Assert.Equal(2 + 1 + 2 + 2 + 1 + 1 + 2, bracket.Matches.Values.Count(m => bracket.InTopN(m, 8) && !m.IsBye));
    }

    [Fact]
    public void ProgressionsOut()
    {
        var bracket = Generate(DoubleElimination, Range(1, 16), progressionsOut: 4);
        Assert.DoesNotContain(bracket.Matches.Values, m => m.Side == SideGrandFinal);
        Play(bracket);
        Assert.Equal([1, 2, 3, 4], bracket.Results().Order());

        bracket = Generate(SingleElimination, Range(1, 16), progressionsOut: 4);
        Play(bracket);
        Assert.Equal([1, 2, 3, 4], bracket.Results().Order());
    }

    [Fact]
    public void LosersSeeds()
    {
        // Top 8 from pools: 4 start in winners, 4 in losers
        var bracket = Generate(DoubleElimination, [1, 2, 3, 4], losersSeeds: [5, 6, 7, 8]);
        Assert.Equal([2, 1], Visible(bracket, SideWinners));
        Assert.Equal([2, 2, 1, 1], Visible(bracket, SideLosers));
        Assert.Equal([5, 6, 7, 8], bracket.Columns(SideLosers)[0].SelectMany(m => m.Players).Order());
        Play(bracket);
        Assert.Equal([1, 2], bracket.Results()[..2]);
        Assert.Equal(Range(1, 8), bracket.Results().Order());
    }

    [Fact]
    public void RoundNames()
    {
        var bracket = Generate(DoubleElimination, Range(1, 8));
        Assert.Equal(["Winners Quarter-Final", "Winners Semi-Final", "Winners Final"],
            bracket.Columns(SideWinners).Select(c => bracket.RoundName(SideWinners, c[0].Column)));
        Assert.Equal(["Losers Quarter-Final", "Losers Semi-Final", "Losers Final"],
            bracket.Columns(SideLosers).Select(c => bracket.RoundName(SideLosers, c[0].Column)).TakeLast(3));
        Assert.Equal(["Grand Final", "Grand Final Reset"],
            bracket.Columns(SideGrandFinal, includeHidden: true).Select(c => bracket.RoundName(SideGrandFinal, c[0].Column)));

        bracket.RoundNames[RoundKey(SideWinners, 1)] = "Top 8";
        Assert.Equal("Top 8", bracket.RoundName(SideWinners, 1));

        // 5 players: the first winners round only has one real set, and losers round 1 is all
        // byes so it isn't shown or counted
        bracket = Generate(DoubleElimination, Range(1, 5));
        Assert.Contains(bracket.RoundName(SideLosers, bracket.Columns(SideLosers)[0][0].Column), new[] { "Losers Round 1", "Losers Quarter-Final" });

        // The locale's names
        var names = new Dictionary<string, string> { ["winners_final"] = "Final de ganadores", ["winners_round"] = "Ronda {0}" };
        Assert.Equal("Final de ganadores", bracket.RoundName(SideWinners, bracket.Columns(SideWinners)[^1][0].Column, names));
        Assert.Equal("Ronda 1", Generate(DoubleElimination, Range(1, 32)).RoundName(SideWinners, 1, names));
    }

    [Fact]
    public void Editing()
    {
        var bracket = Generate(SingleElimination, [1, 2, 3, 4]);
        var (a, b) = (bracket.Columns(SideWinners)[0][0], bracket.Columns(SideWinners)[0][1]);
        Assert.Equal([1, 4], a.Players);
        Assert.Equal([2, 3], b.Players);

        // Winner set by hand without a score
        bracket.SetWinner(a.Id, 1);
        var final = bracket.Columns(SideWinners)[1][0];
        Assert.Equal(4, final.Players[0]);

        // Swap two players
        bracket.SwapSlots(a.Id, 0, b.Id, 0);
        Assert.Equal([2, 4], a.Players);
        Assert.Equal([1, 3], b.Players);
        Assert.True(bracket.HasOverrides());
        bracket.ClearOverrides();
        Assert.Equal([1, 4], a.Players);

        // Put a player in by hand
        bracket.SetSlotPlayer(final.Id, 1, 3);
        Assert.Equal([4, 3], final.Players);

        // DQ loses
        bracket.SetScore(b.Id, 0, -1);
        bracket.SetFinished(b.Id, true);
        Assert.Equal(1, b.WinnerSlot);

        bracket.ClearResult(a.Id);
        Assert.Null(a.WinnerSlot);
        Assert.Equal(Pending, final.Players[0]);
    }

    [Fact]
    public void SaveAndLoad()
    {
        var bracket = Generate(DoubleElimination, Range(1, 10));
        Play(bracket);
        bracket.RoundNames["winners:1"] = "Pools";
        var copy = Bracket.FromJson((JsonObject)JsonNode.Parse(bracket.ToJson().ToJsonString())!);
        Assert.Equal(bracket.Results(), copy.Results());
        Assert.Equal(bracket.RoundNames, copy.RoundNames);
        Assert.Equal(bracket.Order.Select(m => m.Identifier), copy.Order.Select(m => m.Identifier));
    }

    // start.gg sets
    static JsonObject Seed(int player) => new() { ["prereqType"] = "seed", ["prereqId"] = $"seed{player}", ["player"] = player };
    static JsonObject Winner(string setId) => new() { ["prereqType"] = "set", ["prereqId"] = setId, ["placement"] = 1 };
    static JsonObject Loser(string setId) => new() { ["prereqType"] = "set", ["prereqId"] = setId, ["placement"] = 2 };
    static JsonObject ByeSlot() => new() { ["prereqType"] = "bye" };

    static JsonObject Set(string id, int round, string identifier, JsonObject[] slots, int?[]? score = null, bool finished = false,
        string? name = null, int? winnerSlot = null) => new()
    {
        ["id"] = id,
        ["round"] = round,
        ["identifier"] = identifier,
        ["name"] = name,
        ["slots"] = new JsonArray([.. slots]),
        ["score"] = new JsonArray([.. (score ?? [null, null]).Select(s => (JsonNode?)s)]),
        ["finished"] = finished,
        ["winnerSlot"] = winnerSlot,
    };

    // start.gg puts both grand final sets in the same round. The ids are in a different order
    // than the bracket on purpose.
    static JsonArray DoubleElim4(JsonObject? a1 = null, JsonObject? a2 = null) =>
    [
        Set("90", 1, "B", [Seed(2), Seed(3)], [0, 2], true, "Winners Semi-Final"),
        Set("95", 1, "A", [a1 ?? Seed(1), a2 ?? Seed(4)], [2, 0], true, "Winners Semi-Final"),
        Set("80", 2, "C", [Winner("95"), Winner("90")], [2, 1], true, "Winners Final"),
        Set("70", -1, "D", [Loser("95"), Loser("90")], [0, 2], true, "Losers Semi-Final"),
        Set("60", -2, "E", [Loser("80"), Winner("70")], [0, 2], true, "Losers Final"),
        Set("50", 3, "F", [Winner("80"), Winner("60")], name: "Grand Final"),
        Set("51", 3, "G", [Winner("50"), Loser("50")], name: "Grand Final Reset"),
    ];

    static BracketMatch ByProvider(Bracket bracket, string id) => bracket.Matches.Values.First(m => m.ProviderId == id);

    [Fact]
    public void ProviderDoubleElimination()
    {
        var bracket = FromProviderSets(DoubleElimination, DoubleElim4(), 4);
        Assert.True(bracket.FromProvider);
        Assert.Equal([2, 1], Visible(bracket, SideWinners));
        Assert.Equal([1, 1], Visible(bracket, SideLosers));
        // Ordered by where they lead, not by id
        Assert.Equal([[1, 4], [2, 3]], bracket.Columns(SideWinners)[0].Select(m => m.Players));
        Assert.Equal([1, 3], ByProvider(bracket, "80").Players);
        Assert.Equal([4, 2], ByProvider(bracket, "70").Players);
        Assert.Equal([3, 2], ByProvider(bracket, "60").Players);
        var gf = ByProvider(bracket, "50");
        var reset = ByProvider(bracket, "51");
        Assert.True(gf.IsGrandFinal && reset.IsReset);
        Assert.Equal([1, 2], gf.Players);
        Assert.Equal(reset.Id, gf.NextWin?.Id);
        Assert.Equal("Grand Final", bracket.RoundName(SideGrandFinal, gf.Column));
        Assert.Equal("Losers Final", bracket.RoundName(SideLosers, 2));

        gf.Score = [1, 3];
        gf.Finished = true;
        bracket.Resolve();
        Assert.Equal([1, 2], reset.Players);
        Assert.False(reset.NotNeeded);

        // Refreshing the results
        Assert.True(ApplyProviderUpdate(bracket, [new JsonObject { ["id"] = "51", ["score"] = new JsonArray(3, 0), ["finished"] = true }]));
        Assert.Equal([1, 2], bracket.Results()[..2]);
        Assert.False(ApplyProviderUpdate(bracket, [new JsonObject { ["id"] = "new", ["score"] = new JsonArray(0, 0) }]));
    }

    [Fact]
    public void ProviderByesAndMissingSets()
    {
        var bracket = FromProviderSets(DoubleElimination, DoubleElim4(a2: ByeSlot()), 3);
        Assert.Equal([1, Bye], ByProvider(bracket, "95").Players);
        Assert.Equal([Bye, 2], ByProvider(bracket, "70").Players);
        Assert.Equal([3, 2], ByProvider(bracket, "60").Players);
        Assert.Equal([1, 3], ByProvider(bracket, "80").Players);

        bracket = FromProviderSets(DoubleElimination,
            [Set("1", 1, "A", [Winner("missing"), Seed(1)]), Set("2", -1, "B", [Loser("missing"), Seed(2)])], 2);
        Assert.Equal([Pending, 1], ByProvider(bracket, "1").Players);
        Assert.Equal([Bye, 2], ByProvider(bracket, "2").Players);
    }

    [Fact]
    public void ProviderSingleEliminationThirdPlace()
    {
        var bracket = FromProviderSets(SingleElimination,
        [
            Set("1", 1, "A", [Seed(1), Seed(4)], [null, null], true, winnerSlot: 1),
            Set("2", 1, "B", [Seed(2), Seed(3)], [3, 1], true),
            Set("3", 2, "D", [Loser("1"), Loser("2")], name: "3rd Place Match"),
            Set("4", 2, "C", [Winner("1"), Winner("2")], name: "Final"),
        ], 4);
        Assert.Equal(SideThirdPlace, ByProvider(bracket, "3").Side);
        Assert.Equal([4, 2], ByProvider(bracket, "4").Players);
        Assert.Equal([1, 3], ByProvider(bracket, "3").Players);
    }

    [Fact]
    public void ProviderInvalid()
    {
        JsonArray[] invalid =
        [
            [],
            [Set("1", 0, "A", [Seed(1), Seed(2)])],
            [Set("1", 1, "A", [Winner("2"), Seed(1)]), Set("2", 1, "B", [Winner("1"), Seed(2)])],
        ];
        foreach (var sets in invalid) Assert.Throws<ArgumentException>(() => FromProviderSets(DoubleElimination, sets, 2));
    }

    // Round robin and swiss
    [Fact]
    public void RoundRobinPools()
    {
        for (var n = 2; n < 10; n++)
        {
            var bracket = Generate(RoundRobin, Range(1, n));
            var pairs = bracket.Matches.Values.Select(m => Pair(m.Players[0], m.Players[1])).ToList();
            Assert.Equal(n * (n - 1) / 2, pairs.Count);
            Assert.Equal(pairs.Count, pairs.Distinct().Count());
            Play(bracket);
            Assert.True(bracket.PoolFinished());
            Assert.Equal(Range(1, n), bracket.Results());
        }
    }

    [Fact]
    public void SwissPools()
    {
        var bracket = Generate(Swiss, Range(1, 9), swissRounds: 4);
        for (var i = 0; i < 4; i++)
        {
            Play(bracket);
            if (bracket.CanPairNextRound()) bracket.PairNextRound();
        }
        Assert.Equal(4, bracket.PoolRounds().Count);
        var pairs = bracket.Matches.Values.Select(m => Pair(m.Players[0], m.Players[1])).ToList();
        Assert.Equal(pairs.Count, pairs.Distinct().Count());
        // Each round, someone sits out
        Assert.All(bracket.Byes.Values, b => Assert.Single(b));
        Assert.Equal(1, bracket.Results()[0]);
        Assert.True(bracket.UnpairLastRound());
        Assert.Equal(3, bracket.PoolRounds().Count);
    }

    [Fact]
    public void ProviderPool()
    {
        var unpaired = new JsonObject { ["prereqType"] = "set", ["prereqId"] = null };
        JsonArray sets =
        [
            Set("1", 1, "A", [Seed(1), Seed(2)], [2, 0], true),
            Set("2", 1, "B", [Seed(3), ByeSlot()]),
            Set("3", 2, "C", [Seed(1), Seed(3)], [1, 2], true),
            Set("4", 2, "D", [unpaired, (JsonObject)unpaired.DeepClone()]),
        ];
        var bracket = FromProviderSets(Swiss, sets, 3, entrantIds: ["e1", "e2", "e3"]);
        Assert.Equal(3, bracket.Matches.Count);
        Assert.Equal(["1"], bracket.Byes.Keys);
        Assert.Equal([3], bracket.Byes["1"]);
        // Paired after being loaded
        Assert.True(ApplyProviderUpdate(bracket, [new JsonObject
        {
            ["id"] = "4",
            ["score"] = new JsonArray(0, 0),
            ["slots"] = new JsonArray(new JsonObject { ["entrantId"] = "e2" }, new JsonObject { ["entrantId"] = "e3" }),
        }]));
        Assert.Equal([2, 3], ByProvider(bracket, "4").Players);
    }

    // Phases
    [Fact]
    public void LinkedPhases()
    {
        var tournament = new BracketTournament();
        var pools = new List<BracketPhase>();
        foreach (var (name, players) in new[] { ("A", new[] { 1, 3, 5, 7 }), ("B", new[] { 2, 4, 6, 8 }) })
        {
            var phase = new BracketPhase(tournament.NewPhaseId(), name, RoundRobin)
            {
                SeedSources = [.. players.Select(p => new JsonObject { ["type"] = "player", ["player"] = p })],
            };
            phase.Generate(players);
            tournament.AddPhase(phase);
            pools.Add(phase);
        }

        var top = new BracketPhase(tournament.NewPhaseId(), "Top 4", SingleElimination)
        {
            SeedSources = BracketTournament.SnakeSeeding([.. pools.Select(p => p.Id)], 2),
        };
        top.Generate(tournament.SeedPlayers(top));
        tournament.AddPhase(top);
        tournament.Resolve();
        Assert.Equal([Pending, Pending, Pending, Pending], top.Bracket!.Seeds);

        foreach (var pool in pools) Play(pool.Bracket!);
        tournament.Resolve();
        // 1st A, 1st B, 2nd B, 2nd A
        Assert.Equal([1, 2, 4, 3], top.Bracket.Seeds);
        Play(top.Bracket);
        Assert.Equal([1, 2], top.Bracket.Results()[..2]);

        Assert.True(tournament.DependsOn(top, pools[0]));
        Assert.False(tournament.DependsOn(pools[0], top));

        var copy = BracketTournament.FromJson((JsonObject)JsonNode.Parse(tournament.ToJson().ToJsonString())!);
        Assert.Equal([1, 2, 4, 3], copy.GetPhase(top.Id)!.Bracket!.Seeds);

        tournament.RemovePhase(pools[0].Id);
        Assert.Null(top.SeedSources[0]);
    }

    [Fact]
    public void Projected()
    {
        // Like start.gg's projected bracket: the better seed wins what's not played
        var bracket = Generate(DoubleElimination, Range(1, 8));
        var first = bracket.Order.First(m => m.Players.Order().SequenceEqual([1, 8]));
        bracket.SetWinner(first.Id, Array.IndexOf(first.Players, 8));
        bracket.Resolve(project: true);
        var final = bracket.MainFinal()!;
        var gf = bracket.ResetGrandFinal(final)!;
        // 1 loses to 8, comes back through the losers side and wins both finals
        Assert.True(gf.Projected);
        Assert.Equal([2, 1], gf.Players);
        Assert.Equal(1, gf.Winner);
        Assert.True(final.Projected && !final.NotNeeded);
        Assert.Equal(1, bracket.Champion());
        Assert.False(first.Projected);
        Assert.Equal(8, first.Winner);
        // Back to the real results
        bracket.Resolve();
        Assert.DoesNotContain(bracket.Matches.Values, m => m.Projected);
        Assert.Equal(Pending, bracket.Champion());
        Assert.Equal([Pending, Pending], gf.Players);
    }

    [Fact]
    public void SeedingAndSchedules()
    {
        Assert.Equal([1, 8, 4, 5, 2, 7, 3, 6], SeedingOrder(8));
        Assert.Equal(["A", "Z", "AA", "AB"], new[] { 0, 25, 26, 27 }.Select(Identifier));
        var (rounds, byes) = RoundRobinSchedule(5);
        Assert.Equal(5, rounds.Count);
        Assert.All(rounds, r => Assert.Equal(2, r.Count));
        Assert.Equal([1, 2, 3, 4, 5], byes.OfType<int>().Order());
        Assert.Equal(3, SwissRoundsFor(8));
        Assert.Equal(1, SwissRoundsFor(1));
    }
}

// test_seed_performance.py: the placement math behind the Upset Factor and the Seed Performance
// Rating (SPR), and how an event's bracket type is picked from its phases.
public class SeedPerformanceTests
{
    const string DE = SeedPerformance.DoubleElimination, SE = SeedPerformance.SingleElimination;

    [Fact]
    public void PlacementRounds()
    {
        // Each double elimination placement is one round below the previous one
        int[] placements = [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65];
        Assert.Equal(Enumerable.Range(0, placements.Length), placements.Select(p => SeedPerformance.PlacementRounds(DE, p)));
        // Seeds share the rounds of the placement they're expected to get
        Assert.Equal(SeedPerformance.PlacementRounds(DE, 5), SeedPerformance.PlacementRounds(DE, 6));
        Assert.Equal(SeedPerformance.PlacementRounds(DE, 9), SeedPerformance.PlacementRounds(DE, 12));
        // Single elimination: 1st, 2nd, 3rd, 5th, 9th, 17th...
        Assert.Equal([0, 0, 1, 2, 3, 4], new[] { 1, 2, 3, 5, 9, 17 }.Select(p => SeedPerformance.PlacementRounds(SE, p)));
        Assert.Equal(0, SeedPerformance.PlacementRounds("ROUND_ROBIN", 9));
    }

    [Fact]
    public void SeedPerformanceRating()
    {
        // Placing as seeded
        Assert.Equal(0, SeedPerformance.SeedPerformanceRating(DE, 1, 1));
        Assert.Equal(0, SeedPerformance.SeedPerformanceRating(DE, 6, 5));
        // 9th seed placing 5th beat their seed by two rounds (9th -> 7th -> 5th)
        Assert.Equal(2, SeedPerformance.SeedPerformanceRating(DE, 9, 5));
        // 1st seed placing 5th
        Assert.Equal(-4, SeedPerformance.SeedPerformanceRating(DE, 1, 5));
        // Single elimination counts fewer rounds
        Assert.Equal(1, SeedPerformance.SeedPerformanceRating(SE, 9, 5));
        // Unknown types fall back to double elimination
        Assert.Equal(2, SeedPerformance.SeedPerformanceRating("SWISS", 9, 5));
        Assert.Equal(2, SeedPerformance.SeedPerformanceRating(null, 9, 5));
        // Seeds and placements can come in as strings
        Assert.Equal(2, SeedPerformance.SeedPerformanceRating(DE, "9", "5"));
        // No rating without a seed or a placement
        Assert.Null(SeedPerformance.SeedPerformanceRating(DE, null, 5));
        Assert.Null(SeedPerformance.SeedPerformanceRating(DE, 0, 5));
        Assert.Null(SeedPerformance.SeedPerformanceRating(DE, 9, null));
    }

    [Fact]
    public void EventBracketType()
    {
        Assert.Equal(DE, SeedPerformance.EventBracketType(["ROUND_ROBIN", "DOUBLE_ELIMINATION"]));
        Assert.Equal(DE, SeedPerformance.EventBracketType(["SINGLE_ELIMINATION", "DOUBLE_ELIMINATION"]));
        Assert.Equal(SE, SeedPerformance.EventBracketType(["ROUND_ROBIN", "SINGLE_ELIMINATION"]));
        Assert.Equal(SE, SeedPerformance.EventBracketType(["SINGLE_ELIMINATION", null, ""]));
        Assert.Equal(DE, SeedPerformance.EventBracketType(["ROUND_ROBIN"]));
        Assert.Equal(DE, SeedPerformance.EventBracketType([]));
        Assert.Equal(DE, SeedPerformance.EventBracketType(null));
    }
}

/// <summary>The sample bracket the layout previews use (scripts/previews/sample_state.json).</summary>
static class Sample
{
    public static readonly JsonObject State = JsonNode.Parse(File.ReadAllText(Path.Combine(Repo.Root, "scripts", "previews", "sample_state.json")))!.AsObject();
    public static JsonObject Bracket => (JsonObject)State["bracket"]!["bracket"]!.DeepClone();
}

// test_bracket_view.py (its logic part) and the export of the sample bracket
public class BracketExportTests
{
    static (BracketExport Export, TempDir Dir) Exporter()
    {
        var dir = new TempDir();
        var state = new StateManager(dir.Path, new SettingsManager(Path.Combine(dir.Path, "settings.json"))) { SaveDebounce = TimeSpan.FromHours(1) };
        state.Set("bracket.rosters", Sample.State["bracket"]!["rosters"]);
        return (new BracketExport(state), dir);
    }

    [Fact]
    public void Progressions()
    {
        var (export, dir) = Exporter();
        using var _ = dir;
        // Sets whose winners go on to another phase say so, with the phase taking them when there's one
        var bracket = Generate(DoubleElimination, Enumerable.Range(1, 8), progressionsOut: 2);
        Assert.Equal(2, bracket.ProgressionMatches().Count);

        bracket = Generate(SingleElimination, Enumerable.Range(1, 8), progressionsOut: 4);
        // The layouts get where each one goes with its set
        var data = export.ExportBracket(bracket, "Pools", progressions: new Dictionary<int, string> { [4] = "Top 8" });
        Assert.Equal(["", "", "", "Top 8"], bracket.ProgressionMatches().Select(m => (string?)data["sets"]![m.Id]!["progressesTo"]));

        // Without progressions out, nothing goes on
        Assert.Empty(Generate(DoubleElimination, Enumerable.Range(1, 8)).ProgressionMatches());
    }

    [Fact]
    public void SampleBracketExport()
    {
        // The sample was made by the bracket widget: 16 players, the better seed winning every set
        // but for a few upsets, until the grand final
        var (export, dir) = Exporter();
        using var _ = dir;
        var bracket = Generate(DoubleElimination, Enumerable.Range(1, 16));
        int[] upsets = [6, 11];
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var m in bracket.Order)
            {
                var (p1, p2) = (m.Players[0], m.Players[1]);
                if (m.Finished || m.IsBye || m.IsGrandFinal || p1 <= 0 || p2 <= 0) continue;
                var winner = p1 < p2 ? 0 : 1;
                if (upsets.Contains(p1 + p2)) winner = 1 - winner;
                m.Score = winner == 0 ? [3, 1] : [2, 3];
                m.Finished = true;
                bracket.Resolve();
                changed = true;
            }
        }
        var data = export.ExportBracket(bracket, "Top 16");
        // Every key the sample has (it's older than the projected bracket), the same
        static void Same(JsonNode? expected, JsonNode? actual, string path)
        {
            if (expected is JsonObject e)
                foreach (var (key, value) in e) Same(value, (actual as JsonObject)?[key], $"{path}.{key}");
            else if (expected is JsonArray a)
            {
                Assert.True(actual is JsonArray b && b.Count == a.Count, path);
                for (var i = 0; i < a.Count; i++) Same(a[i], ((JsonArray)actual!)[i], $"{path}[{i}]");
            }
            else Assert.True(Json.SameValue(expected, actual), $"{path}: {expected?.ToJsonString()} vs {actual?.ToJsonString()}");
        }
        Same(Sample.Bracket, data, "bracket");
        // What a pending slot waits for
        var reset = bracket.Matches.Values.First(m => m.IsReset);
        var gf = bracket.Matches[reset.Sources[0].Match!];
        Assert.Equal($"Winner of {bracket.Matches[gf.Sources[0].Match!].Identifier}", BracketExport.SourceText(bracket, reset.Sources[0]));
        Assert.Equal("Seed 3", BracketExport.SourceText(bracket, MatchSource.OfSeed(3)));
        Assert.Equal("TBD", BracketExport.SourceText(bracket, MatchSource.Pending));
    }

    [Fact]
    public void PoolExport()
    {
        var (export, dir) = Exporter();
        using var _ = dir;
        var bracket = Generate(Swiss, Enumerable.Range(1, 5), swissRounds: 3);
        BracketModelTests.Play(bracket);
        var data = export.ExportBracket(bracket, "Swiss", limit: 8);
        Assert.Null(data["limitExportNumber"]);
        Assert.Equal(5, data["standings"]!.AsArray().Count);
        Assert.Equal("Azure", (string?)data["standings"]![0]!["name"]);
        Assert.Equal(["playerId", "played", "wins", "draws", "losses", "points", "gameWins", "gameLosses", "gameDiff", "buchholz", "byes", "rank", "name"],
            data["standings"]![0]!.AsObject().Select(p => p.Key));
        var byes = data["byes"]!.AsObject();
        Assert.Equal("pool:1", byes.First().Key);
        Assert.Equal(5, (int)byes["pool:1"]![0]!["id"]!);
        Assert.Null(data["results"]);
    }
}

// test_bracket_focus.py: what the bracket focus layout zooms to (bracket.focus), from the sample
// bracket the layout previews use
public class BracketFocusTests
{
    static readonly JsonObject B = Sample.Bracket;
    static JsonObject R(string json) => JsonNode.Parse(json)!.AsObject();
    static List<string?> L(JsonNode? array) => [.. (array as JsonArray ?? []).Select(n => (string?)n)];

    static JsonObject Team(params string[] names)
    {
        var players = new JsonObject();
        for (var i = 0; i < names.Length; i++) players[(i + 1).ToString()] = new JsonObject { ["name"] = names[i], ["mergedName"] = names[i] };
        return new JsonObject { ["teamName"] = "", ["player"] = players };
    }

    static JsonObject Score(string a, string b, JsonNode? setId = null)
    {
        var score = new JsonObject { ["team"] = new JsonObject { ["1"] = Team(a), ["2"] = Team(b) } };
        if (setId is not null) score["set_id"] = setId;
        return score;
    }

    static void Equal(string expected, JsonNode? actual) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual?.ToJsonString());

    [Fact]
    public void Normalize()
    {
        Equal("""{"mode":"all"}""", BracketFocus.NormalizeRequest(null));
        Equal("""{"mode":"all"}""", BracketFocus.NormalizeRequest(R("""{"mode":"nope","sets":["m1"]}""")));
        Equal("""{"mode":"sets","sets":["m1"],"rounds":[]}""", BracketFocus.NormalizeRequest(R("""{"mode":"sets","sets":["m1",null,""]}""")));
        Assert.Equal(3, (int?)BracketFocus.NormalizeRequest(R("""{"mode":"player","player":"3"}"""))["player"]);
        Assert.Null(BracketFocus.NormalizeRequest(R("""{"mode":"player","player":"x"}"""))["player"]);
        Assert.Equal(1, (int?)BracketFocus.NormalizeRequest(R("""{"mode":"follow","scoreboard":"0"}"""))["scoreboard"]);
        Assert.Equal(BracketFocus.MinInterval, (int?)BracketFocus.NormalizeRequest(R("""{"mode":"tour","interval":1}"""))["interval"]);
        Assert.Equal(BracketFocus.DefaultInterval, (int?)BracketFocus.NormalizeRequest(R("""{"mode":"tour","interval":null}"""))["interval"]);
    }

    [Fact]
    public void ChannelNames()
    {
        Assert.Equal("Losers cam", BracketFocus.NormalizeChannelName("  Losers   cam "));
        // Dots would split the state key
        Assert.Equal("stream 2", BracketFocus.NormalizeChannelName("stream.2"));
        Assert.Equal("", BracketFocus.NormalizeChannelName(" . "));
        Assert.Equal("", BracketFocus.NormalizeChannelName(null));
        Assert.Equal(BracketFocus.MaxChannelName, BracketFocus.NormalizeChannelName(new string('x', 100)).Length);
    }

    [Fact]
    public void Limit()
    {
        Assert.Null(BracketFocus.NormalizeLimit(null));
        Assert.Equal(8, BracketFocus.NormalizeLimit("8"));
        Assert.Null(BracketFocus.NormalizeLimit(1));
        Assert.Null(BracketFocus.NormalizeLimit("x"));
    }

    [Fact]
    public void All()
    {
        var focus = BracketFocus.Resolve(B, R("""{"mode":"all"}"""));
        Assert.Empty(L(focus["sets"]));
        Assert.Empty(L(focus["rounds"]));
        Assert.Equal("", (string?)focus["label"]);
        // Nothing loaded yet
        Assert.Empty(L(BracketFocus.Resolve(new JsonObject(), R("""{"mode":"rounds","rounds":["winners:1"]}"""))["sets"]));
    }

    [Fact]
    public void SetsAndRounds()
    {
        var focus = BracketFocus.Resolve(B, R("""{"mode":"sets","sets":["m9","gone","m1"]}"""));
        // Sets that aren't in the bracket are left out, the rest in its order
        Assert.Equal(["m1", "m9"], L(focus["sets"]));
        Assert.Equal("", (string?)focus["label"]);

        focus = BracketFocus.Resolve(B, R("""{"mode":"sets","sets":["m1"]}"""));
        Assert.Equal((string?)B["sets"]!["m1"]!["roundName"], (string?)focus["label"]);

        focus = BracketFocus.Resolve(B, R("""{"mode":"rounds","rounds":["winners:3","winners:4"]}"""));
        Assert.Equal(["m13", "m14", "m15"], L(focus["sets"]));
        Assert.Equal(["winners:3", "winners:4"], L(focus["rounds"]));
        Assert.Equal("Winners Semi-Final, Winners Final", (string?)focus["label"]);

        // Rounds and sets together
        focus = BracketFocus.Resolve(B, R("""{"mode":"sets","sets":["m1"],"rounds":["winners:4"]}"""));
        Assert.Equal(["m1", "m15"], L(focus["sets"]));
        Assert.Equal(["winners:4"], L(focus["rounds"]));
        // Not named after the round: there's more in focus
        Assert.Equal("", (string?)focus["label"]);
    }

    [Fact]
    public void SelectedRounds()
    {
        // Rounds picked by hand (sets mode) show the same as round mode, but the mode tells them apart
        var picked = BracketFocus.Resolve(B, R("""{"mode":"sets","rounds":["winners:3"]}"""));
        var stepped = BracketFocus.Resolve(B, R("""{"mode":"rounds","rounds":["winners:3"]}"""));
        Assert.Equal(BracketFocus.ModeSets, (string?)picked["mode"]);
        Assert.Equal(BracketFocus.ModeRounds, (string?)stepped["mode"]);
        foreach (var key in new[] { "sets", "rounds", "label" }) Assert.True(JsonNode.DeepEquals(picked[key], stepped[key]), key);
        // Deselecting keeps the mode
        Assert.Equal(BracketFocus.ModeRounds, (string?)BracketFocus.WithoutPicks(R("""{"mode":"rounds","rounds":["W1","W2"]}"""), [], ["W1"])!["mode"]);
    }

    [Fact]
    public void WithoutPicks()
    {
        var request = R("""{"mode":"sets","sets":["m1","m2"],"rounds":["W1"]}""");
        // Deselecting a set in focus takes it out
        Equal("""{"mode":"sets","sets":["m2"],"rounds":["W1"]}""", BracketFocus.WithoutPicks(request, ["m1"]));
        // The last set out leaves the rounds, still picked by hand
        Equal("""{"mode":"sets","sets":[],"rounds":["W1"]}""", BracketFocus.WithoutPicks(R("""{"mode":"sets","sets":["m1"],"rounds":["W1"]}"""), ["m1"]));
        Equal("""{"mode":"sets","sets":["m1","m2"],"rounds":[]}""", BracketFocus.WithoutPicks(request, [], ["W1"]));
        // Nothing left: the whole bracket
        Equal("""{"mode":"all"}""", BracketFocus.WithoutPicks(R("""{"mode":"sets","sets":["m1"]}"""), ["m1"]));
        Equal("""{"mode":"all"}""", BracketFocus.WithoutPicks(R("""{"mode":"rounds","rounds":["W1"]}"""), [], ["W1"]));
        // Not in focus, or the focus wasn't picked by hand: nothing changes
        Assert.Null(BracketFocus.WithoutPicks(request, ["m9"]));
        Assert.Null(BracketFocus.WithoutPicks(R("""{"mode":"follow","scoreboard":1}"""), ["m1"]));
        Assert.Null(BracketFocus.WithoutPicks(R("""{"mode":"all"}"""), ["m1"]));
    }

    [Fact]
    public void Player()
    {
        var focus = BracketFocus.Resolve(B, R("""{"mode":"player","player":1}"""));
        var sets = L(focus["sets"]);
        // Every set of the player, winners side first
        Assert.Equal("m1", sets[0]);
        Assert.All(sets, id => Assert.Contains(B["sets"]![id!]!["players"]!.AsArray(), p => (int?)p!["id"] == 1));
        Assert.Equal("Azure", (string?)focus["label"]);
        Assert.Empty(L(BracketFocus.Resolve(B, R("""{"mode":"player","player":999}"""))["sets"]));
    }

    [Fact]
    public void Follow()
    {
        var sets = B["sets"]!.AsObject();
        // By the players' names, either way round: the unfinished set first
        var score = Score("Kestrel", "Azure");
        var id = BracketFocus.FollowSet(B, score);
        Assert.NotNull(id);
        var names = sets[id!]!["players"]!.AsArray().Select(p => (string)p!["name"]!).ToHashSet();
        Assert.Equal(["Azure", "Kestrel"], names.Order());
        if (sets.Any(s => s.Value!["players"]!.AsArray().Select(p => (string)p!["name"]!).ToHashSet().SetEquals(names) && !(bool)s.Value!["completed"]!))
            Assert.False((bool)sets[id!]!["completed"]!);

        // Names are compared without case and extra spaces
        Assert.Equal(id, BracketFocus.FollowSet(B, Score(" azure ", "KESTREL")));

        // By start.gg set id first
        var bracket = (JsonObject)B.DeepClone();
        bracket["sets"]!["m1"]!["startggId"] = 12345;
        Assert.Equal("m1", BracketFocus.FollowSet(bracket, Score("Kestrel", "Azure", "12345")));

        // Not in the bracket
        Assert.Null(BracketFocus.FollowSet(B, Score("Nobody", "Azure")));
        Assert.Null(BracketFocus.FollowSet(B, new JsonObject()));

        var focus = BracketFocus.Resolve(B, R("""{"mode":"follow","scoreboard":1}"""), score);
        Assert.Equal([id], L(focus["sets"]));
        Assert.Equal(1, (int?)focus["scoreboard"]);
        Assert.Empty(L(BracketFocus.Resolve(B, R("""{"mode":"follow"}"""), new JsonObject())["sets"]));
    }

    [Fact]
    public void Tour()
    {
        var steps = BracketFocus.TourSteps(B);
        // The whole bracket, then each round: winners, losers, grand finals
        Assert.Empty(steps[0].Sets);
        var keys = steps.Skip(1).Select(s => s.Rounds[0]).ToList();
        Assert.Equal("winners:1", keys[0]);
        Assert.True(keys.IndexOf("losers:1") > keys.IndexOf("winners:4"));
        Assert.StartsWith("grand_final", keys[^1]);

        var focus = BracketFocus.Resolve(B, R("""{"mode":"tour"}"""), step: 1);
        Assert.Equal(["winners:1"], L(focus["rounds"]));
        Assert.Equal(steps.Count, (int?)focus["steps"]);
        // Goes round
        Assert.Equal(0, (int?)BracketFocus.Resolve(B, R("""{"mode":"tour"}"""), step: steps.Count)["step"]);
    }

    [Fact]
    public void Side()
    {
        Equal("""{"mode":"side","side":"losers"}""", BracketFocus.NormalizeRequest(R("""{"mode":"side","side":"losers"}""")));
        Assert.Equal(BracketFocus.SideWinners, (string?)BracketFocus.NormalizeRequest(R("""{"mode":"side","side":"nope"}"""))["side"]);
        Assert.Equal(BracketFocus.SideWinners, (string?)BracketFocus.NormalizeRequest(R("""{"mode":"side"}"""))["side"]);

        // Winners: the winners side and the grand finals
        var focus = BracketFocus.Resolve(B, R("""{"mode":"side","side":"winners"}"""));
        Assert.Equal([.. Enumerable.Range(1, 15).Select(i => $"m{i}"), "m30", "m31"], L(focus["sets"]));
        Assert.Equal([.. Enumerable.Range(1, 4).Select(i => $"winners:{i}"), "grand_final:1", "grand_final:2"], L(focus["rounds"]));
        Assert.Equal("Winners Side", (string?)focus["label"]);
        Assert.Equal(BracketFocus.SideWinners, (string?)focus["side"]);

        // Losers: only the losers side
        focus = BracketFocus.Resolve(B, R("""{"mode":"side","side":"losers"}"""));
        Assert.Equal(Enumerable.Range(16, 14).Select(i => $"m{i}"), L(focus["sets"]));
        Assert.Equal(Enumerable.Range(1, 6).Select(i => $"losers:{i}"), L(focus["rounds"]));
        Assert.Equal("Losers Side", (string?)focus["label"]);

        // Translated names
        var names = new Dictionary<string, string> { ["losers"] = "Lado de perdedores" };
        Assert.Equal("Lado de perdedores", (string?)BracketFocus.Resolve(B, R("""{"mode":"side","side":"losers"}"""), names: names)["label"]);
        Assert.Equal("Winners Side", BracketFocus.SideName("winners", names));

        // A bracket without a losers side (single elimination): the whole bracket
        var single = (JsonObject)B.DeepClone();
        single["sides"] = new JsonObject { ["winners"] = B["sides"]!["winners"]!.DeepClone() };
        Assert.True(BracketFocus.HasSide(single, BracketFocus.SideWinners));
        Assert.False(BracketFocus.HasSide(single, BracketFocus.SideLosers));
        focus = BracketFocus.Resolve(single, R("""{"mode":"side","side":"losers"}"""));
        Assert.Empty(L(focus["sets"]));
        Assert.Empty(L(focus["rounds"]));
        Assert.Equal("", (string?)focus["label"]);
        Assert.Empty(L(BracketFocus.Resolve(new JsonObject(), R("""{"mode":"side"}"""))["sets"]));

        // The arrows go from the side's first round
        focus = BracketFocus.Resolve(B, R("""{"mode":"side","side":"losers"}"""));
        Assert.Equal(["losers:2"], L(BracketFocus.NextRound(B, focus)["rounds"]));
    }

    [Fact]
    public void NextRound()
    {
        Equal("""{"mode":"rounds","rounds":["winners:1"]}""", BracketFocus.NextRound(B, R("""{"sets":[]}""")));
        Assert.Equal(["grand_final:2"], L(BracketFocus.NextRound(B, R("""{"sets":[]}"""), -1)["rounds"]));
        Assert.Equal(["winners:2"], L(BracketFocus.NextRound(B, R("""{"rounds":["winners:1"]}"""))["rounds"]));
        Assert.Equal(["grand_final:2"], L(BracketFocus.NextRound(B, R("""{"rounds":["winners:1"]}"""), -1)["rounds"]));
        // From a set, the round after its own
        Assert.Equal(["winners:4"], L(BracketFocus.NextRound(B, R("""{"sets":["m13"]}"""))["rounds"]));
        Equal("""{"mode":"all"}""", BracketFocus.NextRound(new JsonObject(), new JsonObject()));
    }
}

// test_bracket_placement.py: where the bracket focus layouts place a bracket
// (bracket.channels.<channel>.placement), from the sample bracket the layout previews use
public class BracketPlacementTests
{
    static double N(JsonNode? node) => Json.Number(node)!.Value;
    static (double X, double Y, double W, double H) Box(JsonNode? b) => (N(b!["x"]), N(b["y"]), N(b["w"]), b["h"] is { } h ? N(h) : 0);

    [Fact]
    public void None()
    {
        Assert.Null(BracketPlacement.Place(null));
        Assert.Null(BracketPlacement.Place(new JsonObject()));
    }

    [Fact]
    public void Elimination()
    {
        var bracket = Sample.Bracket;
        var placed = BracketPlacement.Place(bracket)!;
        var sets = bracket["sets"]!.AsObject();
        var placedSets = placed["sets"]!.AsObject();
        Assert.Equal(sets.Where(s => s.Value!["resetNeeded"] is not JsonValue v || v.GetValue<bool>()).Select(s => s.Key).Order(),
            placedSets.Select(s => s.Key).Order());
        foreach (var (i, node) in placedSets)
        {
            var box = Box(node);
            Assert.Equal((BracketPlacement.SetW, BracketPlacement.SetH), ((int)box.W, (int)box.H));
            // Level with the sets feeding it, when they're in its column's side
            var fed = sets.Where(s => (string?)s.Value!["nextWin"]?["set"] == i && placedSets.ContainsKey(s.Key)
                && (string?)s.Value["side"] == (string?)sets[i]!["side"]).Select(s => Box(placedSets[s.Key])).ToList();
            if (fed.Count == 2) Assert.Equal(Math.Max(BracketPlacement.Margin + BracketPlacement.HeaderH, fed.Average(b => b.Y)), box.Y);
        }
        // Every column has its round name above it
        foreach (var column in bracket["sides"]!.AsObject().SelectMany(s => s.Value!.AsArray()))
        {
            var header = Box(placed["headers"]![(string)column!["key"]!]);
            var first = Box(placedSets[(string)column["sets"]![0]!]);
            Assert.Equal(first.X, header.X);
            Assert.True(header.Y + BracketPlacement.HeaderH <= first.Y + 1);
        }
        // The world holds everything
        foreach (var box in placedSets.Concat(placed["headers"]!.AsObject()).Select(p => Box(p.Value)))
            Assert.True(box.X + box.W <= N(placed["width"]) && box.Y + box.H <= N(placed["height"]));
    }

    [Fact]
    public void Lines()
    {
        var placed = BracketPlacement.Place(Sample.Bracket)!;
        var lines = placed["lines"]!.AsArray();
        Assert.NotEmpty(lines);
        foreach (var line in lines)
        {
            var (a, b) = (Box(placed["sets"]![(string)line!["from"]!]), Box(placed["sets"]![(string)line["to"]!]));
            var points = line["points"]!.AsArray().Select(p => (X: N(p![0]), Y: N(p[1]))).ToList();
            Assert.Equal((a.X + a.W, a.Y + a.H / 2), points[0]);
            Assert.Equal((b.X, b.Y + b.H / 2), points[^1]);
            // Only across, then down or up, then across
            foreach (var (p, q) in points.Zip(points.Skip(1))) Assert.True(p.X == q.X || p.Y == q.Y);
        }
    }

    [Fact]
    public void Arrows()
    {
        var bracket = Sample.Bracket;
        bracket["progressionsOut"] = 2;
        var sets = bracket["sets"]!.AsObject();
        var last = sets.Where(s => (string?)s.Value!["side"] == "winners" && s.Value["nextWin"] is null).Select(s => s.Key).ToList();
        if (last.Count == 0)
        {
            // The winners final goes to the grand final: cut it off
            var final = (string)bracket["sides"]!["winners"]!.AsArray()[^1]!["sets"]![0]!;
            sets[final]!["nextWin"] = null;
            last = [final];
        }
        var arrows = BracketPlacement.Place(bracket)!["lines"]!.AsArray().Where(l => l!["arrow"] is not null).ToList();
        Assert.Superset(last.ToHashSet(), arrows.Select(l => (string)l!["from"]!).ToHashSet());
        foreach (var line in arrows)
        {
            Assert.Null(line!["to"]);
            Assert.Equal(45, N(line["points"]![1]![0]) - N(line["points"]![0]![0]));
            Assert.Equal("", (string?)line["label"]);
        }

        // Where they go, after the arrows: the world is wide enough for it
        foreach (var i in last) sets[i]!["progressesTo"] = "R2 Pools - B2";
        var placed = BracketPlacement.Place(bracket)!;
        var labeled = placed["lines"]!.AsArray().Where(l => (string?)l!["label"] is { Length: > 0 }).ToList();
        Assert.Equal(last.Order(), labeled.Select(l => (string)l!["from"]!).Order());
        var end = labeled.Max(l => N(l!["points"]!.AsArray()[^1]![0]));
        Assert.True(N(placed["width"]) >= end + BracketPlacement.LabelGap + "R2 Pools - B2".Length * 12 + 24 + BracketPlacement.Margin);
    }

    [Fact]
    public void Pool()
    {
        var bracket = JsonNode.Parse("""
            {"type": "ROUND_ROBIN",
             "sides": {"pool": [{"key": "pool:1", "name": "Round 1", "sets": ["a", "b"]},
                                {"key": "pool:2", "name": "Round 2", "sets": ["c"]}]},
             "sets": {"a": {"id": "a", "players": []}, "b": {"id": "b", "players": []}, "c": {"id": "c", "players": []}}}
            """)!;
        var placed = BracketPlacement.Place(bracket)!;
        var (a, b, c) = (Box(placed["sets"]!["a"]), Box(placed["sets"]!["b"]), Box(placed["sets"]!["c"]));
        Assert.Equal(a.Y + BracketPlacement.SetH + BracketPlacement.RowGap, b.Y);
        Assert.Equal(BracketPlacement.Margin + BracketPlacement.SetW + BracketPlacement.ColumnGap, c.X);
        Assert.True(JsonNode.DeepEquals(new JsonObject
        {
            ["x"] = BracketPlacement.Margin,
            ["y"] = (long)(b.Y + BracketPlacement.SetH + BracketPlacement.RowGap),
            ["w"] = BracketPlacement.SetW,
        }, placed["byes"]!["pool:1"]), placed["byes"]!["pool:1"]!.ToJsonString());
        Assert.Equal(BracketPlacement.Margin + 2 * (BracketPlacement.SetW + BracketPlacement.ColumnGap), N(placed["standings"]!["x"]));
        Assert.Empty(placed["lines"]!.AsArray());
    }
}
