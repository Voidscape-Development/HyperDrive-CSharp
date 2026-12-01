using System.Text.Json.Nodes;
using HyperDrive.Core.Tournament;
using static HyperDrive.Core.Brackets.Bracket;

namespace HyperDrive.Core.Brackets;

/// <summary>One bracket of the tournament built in the bracket widget, e.g. pools or the top cut.
/// Its seeds can be players or results of another phase (BracketModel.py).</summary>
public sealed class BracketPhase(string id, string name = "", string type = DoubleElimination)
{
    public string Id { get; } = id;
    public string Name { get; set; } = name;
    public string Type { get; set; } = type;
    /// <summary>One per seed, best first: {"type": "player", "player": id}, {"type": "result",
    /// "phase": id, "place": n} or null for a bye. Double elimination: seeds starting on the losers
    /// side come after the winners side's, see LosersSeedCount.</summary>
    public List<JsonObject?> SeedSources { get; set; } = [];
    public int LosersSeedCount { get; set; }
    public bool GrandFinalReset { get; set; } = true;
    public bool ThirdPlace { get; set; }
    public int ProgressionsOut { get; set; }
    public int SwissRounds { get; set; }
    public Bracket? Bracket { get; set; }
    /// <summary>The provider's phase group this was loaded from, and its names and bracket type
    /// there: {"phase", "group", "bracketType"}.</summary>
    public JsonNode? ProviderPhaseGroupId { get; set; }
    public JsonObject ProviderInfo { get; set; } = [];

    public int WinnersSeedCount() => SeedSources.Count - LosersSeedCount;

    /// <summary>A new bracket for these seed player ids, losing its results.</summary>
    public void Generate(IReadOnlyList<int> seeds)
    {
        // Python's slicing: a negative count leaves that many out from the end
        var count = WinnersSeedCount();
        count = Math.Clamp(count < 0 ? seeds.Count + count : count, 0, seeds.Count);
        var winners = Type == DoubleElimination ? seeds.Take(count) : seeds;
        var losers = Type == DoubleElimination ? seeds.Skip(count) : [];
        Bracket = BracketGenerator.Generate(Type, winners, GrandFinalReset, ThirdPlace, ProgressionsOut, losers,
            SwissRounds > 0 ? SwissRounds : null);
    }

    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["name"] = Name,
        ["type"] = Type,
        ["seedSources"] = new JsonArray([.. SeedSources.Select(s => s?.DeepClone())]),
        ["losersSeedCount"] = LosersSeedCount,
        ["grandFinalReset"] = GrandFinalReset,
        ["thirdPlace"] = ThirdPlace,
        ["progressionsOut"] = ProgressionsOut,
        ["swissRounds"] = SwissRounds,
        ["bracket"] = Bracket?.ToJson(),
        ["providerPhaseGroupId"] = ProviderPhaseGroupId?.DeepClone(),
        ["providerInfo"] = ProviderInfo.DeepClone(),
    };

    public static BracketPhase FromJson(JsonObject data)
    {
        static int Int(JsonNode? n) => SeedPerformance.ToInt(n) ?? 0;
        var phase = new BracketPhase(Json.PyText(data["id"]), (string?)data["name"] ?? "",
            (string?)data["type"] is { Length: > 0 } t ? t : DoubleElimination)
        {
            SeedSources = [.. (data["seedSources"] as JsonArray ?? []).Select(s => s?.DeepClone() as JsonObject)],
            LosersSeedCount = Int(data["losersSeedCount"]),
            GrandFinalReset = !data.ContainsKey("grandFinalReset") || BracketMatch.Truthy(data["grandFinalReset"]),
            ThirdPlace = BracketMatch.Truthy(data["thirdPlace"]),
            ProgressionsOut = Int(data["progressionsOut"]),
            SwissRounds = Int(data["swissRounds"]),
            ProviderPhaseGroupId = data["providerPhaseGroupId"]?.DeepClone(),
            ProviderInfo = data["providerInfo"]?.DeepClone() as JsonObject ?? [],
        };
        if (data["bracket"] is JsonObject bracket && bracket.Count > 0) phase.Bracket = Bracket.FromJson(bracket);
        return phase;
    }
}

/// <summary>The phases of a tournament built in the bracket widget, linked by their seeds: the top
/// cut can take the pools' top players.</summary>
public sealed class BracketTournament
{
    public List<BracketPhase> Phases { get; set; } = [];
    int _nextId = 1;

    // =====================================================
    // PHASES
    // =====================================================
    public string NewPhaseId() => $"phase{_nextId++}";

    public BracketPhase? GetPhase(string? id) => Phases.FirstOrDefault(p => p.Id == id);

    public void AddPhase(BracketPhase phase) => Phases.Add(phase);

    static bool IsResult(JsonObject? source) => (string?)source?["type"] == "result";
    static string? PhaseOf(JsonObject? source) => source?["phase"] is { } p ? Json.PyText(p) : null;

    public void RemovePhase(string id)
    {
        Phases = [.. Phases.Where(p => p.Id != id)];
        // Seeds taken from it are left empty
        foreach (var p in Phases)
            p.SeedSources = [.. p.SeedSources.Select(s => IsResult(s) && PhaseOf(s) == id ? null : s)];
    }

    /// <summary>The phase takes seeds from other, directly or not.</summary>
    public bool DependsOn(BracketPhase phase, BracketPhase other)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<BracketPhase>([phase]);
        while (stack.TryPop(out var p))
            foreach (var s in p.SeedSources.Where(IsResult))
            {
                if (GetPhase(PhaseOf(s)) is not { } source || seen.Contains(source.Id)) continue;
                if (source.Id == other.Id) return true;
                seen.Add(source.Id);
                stack.Push(source);
            }
        return false;
    }

    List<BracketPhase> PhaseOrder()
    {
        var order = new List<BracketPhase>();
        var visiting = new HashSet<string>();
        void Visit(BracketPhase p)
        {
            if (order.Contains(p) || !visiting.Add(p.Id)) return;
            foreach (var s in p.SeedSources.Where(IsResult))
                if (GetPhase(PhaseOf(s)) is { } source) Visit(source);
            visiting.Remove(p.Id);
            order.Add(p);
        }
        foreach (var p in Phases) Visit(p);
        return order;
    }

    // =====================================================
    // SEEDING
    // =====================================================
    /// <summary>The player ids of the phase's seeds, from its seed sources.</summary>
    public List<int> SeedPlayers(BracketPhase phase)
    {
        var players = new List<int>();
        foreach (var s in phase.SeedSources)
        {
            var type = (string?)s?["type"];
            if (type == "player") players.Add(SeedPerformance.ToInt(s!["player"]) ?? Pending);
            else if (type == "result")
            {
                var place = SeedPerformance.ToInt(s!["place"]) ?? 0;
                if (GetPhase(PhaseOf(s))?.Bracket is not { } bracket)
                {
                    players.Add(Pending);
                    continue;
                }
                var results = bracket.Results();
                players.Add(place >= 1 && place <= results.Count ? results[place - 1] : Pending);
            }
            else players.Add(Bye);
        }
        return players;
    }

    /// <summary>Fills in every phase's seeds from the phases they come from.</summary>
    public void Resolve()
    {
        foreach (var phase in PhaseOrder())
        {
            if (phase.Bracket is not { FromProvider: false } bracket) continue;
            var seeds = SeedPlayers(phase);
            if (!bracket.Seeds.SequenceEqual(seeds))
            {
                bracket.Seeds = seeds;
                bracket.Resolve();
            }
        }
    }

    // =====================================================
    // SAVING
    // =====================================================
    public JsonObject ToJson() => new()
    {
        ["phases"] = new JsonArray([.. Phases.Select(p => p.ToJson())]),
        ["nextId"] = _nextId,
    };

    public static BracketTournament FromJson(JsonObject? data)
    {
        var tournament = new BracketTournament();
        foreach (var pd in (data?["phases"] as JsonArray ?? []).OfType<JsonObject>())
        {
            try { tournament.Phases.Add(BracketPhase.FromJson(pd)); }
            catch (Exception) { }
        }
        tournament._nextId = SeedPerformance.ToInt(data?["nextId"]) is { } next and not 0 ? next : tournament.Phases.Count + 1;
        tournament.Resolve();
        return tournament;
    }

    /// <summary>Seed sources taking the top perPhase of each phase, in snake order (1st of A, 1st
    /// of B, 2nd of B, 2nd of A...), so players from the same pool are spread out.</summary>
    public static List<JsonObject?> SnakeSeeding(IReadOnlyList<string> phaseIds, int perPhase)
    {
        var sources = new List<JsonObject?>();
        for (var place = 1; place <= perPhase; place++)
            foreach (var id in place % 2 == 1 ? phaseIds : phaseIds.Reverse())
                sources.Add(new JsonObject { ["type"] = "result", ["phase"] = id, ["place"] = place });
        return sources;
    }
}
