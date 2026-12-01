using System.Text.Json.Nodes;
using HyperDrive.App.Services;
using HyperDrive.Core;
using HyperDrive.Core.Brackets;
using HyperDrive.Core.Tournament;
using Microsoft.Extensions.Logging;
using static HyperDrive.Core.Brackets.Bracket;

namespace HyperDrive.App.Panels;

/// <summary>A seed source to pick: its text, and the source (null for a bye).</summary>
public sealed record SeedOption(string Text, JsonObject? Source)
{
    public override string ToString() => Text;
}

/// <summary>
/// Building the phases (BracketWidget.py's phases window, without its widgets): the current
/// channel's phase's name, type and options, its seeds (players of the list, or places of other
/// phases), rebuilding its bracket, and pairing a Swiss phase's rounds.
/// </summary>
public sealed partial class BracketManager
{
    public static string Ordinal(int n) => string.Format(Tr.App("#{0}"), n);

    /// <summary>Whether rebuilding the phase loses results.</summary>
    public static bool HasResults(BracketPhase phase) => phase.Bracket is { } b && b.Matches.Values.Any(m => m.Finished && !m.IsBye);

    /// <summary>A phase loaded from start.gg: its results come from there, its options can't change.</summary>
    public static bool IsLocal(BracketPhase phase) => phase.Bracket is not { FromProvider: true };

    public void RenamePhase(BracketPhase phase, string name)
    {
        name = name.Trim();
        if (name == "" || name == phase.Name) return;
        phase.Name = name;
        Changed();
    }

    /// <summary>Every seed source the phase can take: a bye, the local player list's players, and
    /// the places of the phases it doesn't feed (start.gg's have their own players).</summary>
    public List<SeedOption> SeedSourceOptions(BracketPhase phase)
    {
        var options = new List<SeedOption> { new(Tr.App("Bye"), null) };
        foreach (var p in RosterIds(Local))
        {
            var name = Export.TeamName(p, BracketExport.RosterPath(Local));
            options.Add(new(name != "" ? name : string.Format(Tr.App("Player {0}"), p), new JsonObject { ["type"] = "player", ["player"] = p }));
        }
        foreach (var other in Tournament.Phases)
        {
            if (other.Id == phase.Id || Tournament.DependsOn(other, phase) || other.Bracket is null || other.ProviderPhaseGroupId is not null) continue;
            for (var place = 1; place <= other.Bracket.Results().Count; place++)
                options.Add(new(string.Format(Tr.App(other.Bracket.ProgressionsOut > 0 ? "{0}: going on {1}" : "{0}: {1}"), other.Name, Ordinal(place)),
                    new JsonObject { ["type"] = "result", ["phase"] = other.Id, ["place"] = place }));
        }
        return options;
    }

    /// <summary>The seeds' labels: 1, 2... then L1, L2... for those starting on the losers side.</summary>
    public static List<string> SeedLabels(BracketPhase phase)
    {
        var winners = phase.Type == DoubleElimination ? phase.WinnersSeedCount() : phase.SeedSources.Count;
        return [.. phase.SeedSources.Select((_, i) => i < winners ? (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : string.Format(Tr.App("L{0}"), i - winners + 1))];
    }

    /// <summary>Who plays changed, not the bracket itself: its results are kept.</summary>
    public void SetSeedSource(BracketPhase phase, int row, JsonObject? source)
    {
        if (row < 0 || row >= phase.SeedSources.Count) return;
        phase.SeedSources[row] = source?.DeepClone().AsObject();
        Tournament.Resolve();
        Changed();
    }

    public bool MoveSeed(BracketPhase phase, int row, int offset)
    {
        var target = row + offset;
        if (row < 0 || target < 0 || row >= phase.SeedSources.Count || target >= phase.SeedSources.Count) return false;
        (phase.SeedSources[row], phase.SeedSources[target]) = (phase.SeedSources[target], phase.SeedSources[row]);
        Tournament.Resolve();
        Changed();
        return true;
    }

    /// <summary>The player list's players, in its order (then rebuilt).</summary>
    public void SeedFromPlayerList(BracketPhase phase)
    {
        var players = RosterIds(Local);
        phase.SeedSources = [.. players.Select(p => (JsonObject?)new JsonObject { ["type"] = "player", ["player"] = p })];
        phase.LosersSeedCount = Math.Min(phase.LosersSeedCount, Math.Max(0, players.Count - 2));
    }

    /// <summary>The phases the phase can take its players from (built here, not fed by it).</summary>
    public List<BracketPhase> SeedablePhases(BracketPhase phase) =>
        [.. Tournament.Phases.Where(p => p.Id != phase.Id && !Tournament.DependsOn(p, phase) && p.Bracket is not null && p.ProviderPhaseGroupId is null)];

    /// <summary>The top perPhase of each phase, spread out so players of the same pool don't meet
    /// early; with losers (double elimination), each phase's winner starts in winners, the others
    /// in losers. Then rebuilt.</summary>
    public void SeedFromPhases(BracketPhase phase, IReadOnlyList<string> phaseIds, int perPhase, bool losers)
    {
        if (phaseIds.Count == 0) return;
        var sources = BracketTournament.SnakeSeeding(phaseIds, perPhase);
        phase.LosersSeedCount = 0;
        if (losers && phase.Type == DoubleElimination && perPhase > 1)
        {
            var rest = sources.Where(s => SeedPerformance.ToInt(s!["place"]) > 1).ToList();
            sources = [.. sources.Where(s => SeedPerformance.ToInt(s!["place"]) == 1), .. rest];
            phase.LosersSeedCount = rest.Count;
        }
        phase.SeedSources = sources;
    }

    /// <summary>As many seeds as count: the list's next players are added, the last ones go.</summary>
    public void SetSeedCount(BracketPhase phase, int count)
    {
        var sources = phase.SeedSources;
        var used = sources.Where(s => (string?)s?["type"] == "player").Select(s => SeedPerformance.ToInt(s!["player"])).ToHashSet();
        while (sources.Count < count)
        {
            var next = RosterIds(Local).Cast<int?>().FirstOrDefault(p => !used.Contains(p));
            sources.Add(next is { } n ? new JsonObject { ["type"] = "player", ["player"] = n } : null);
            if (next is not null) used.Add(next);
        }
        if (sources.Count > count) sources.RemoveRange(count, sources.Count - count);
        phase.LosersSeedCount = Math.Min(phase.LosersSeedCount, Math.Max(0, count - 2));
    }

    /// <summary>The phase's type and bracket options (then rebuilt).</summary>
    public static void SetStructure(BracketPhase phase, string type, int losersSeedCount, bool grandFinalReset, bool thirdPlace, int progressionsOut)
    {
        phase.Type = type;
        phase.LosersSeedCount = type == DoubleElimination ? losersSeedCount : 0;
        phase.GrandFinalReset = grandFinalReset;
        phase.ThirdPlace = thirdPlace;
        phase.ProgressionsOut = progressionsOut;
    }

    public void SetSwissRounds(BracketPhase phase, int rounds)
    {
        if (phase.Bracket is not { } bracket) return;
        phase.SwissRounds = rounds;
        bracket.TotalRounds = Math.Max(rounds, bracket.PoolRounds().Count);
        Changed();
    }

    public void PairNextRound(BracketPhase phase)
    {
        if (phase.Bracket is { } b && b.CanPairNextRound() && b.PairNextRound()) Changed();
    }

    public void UnpairLastRound(BracketPhase phase)
    {
        if (phase.Bracket is { } b && b.UnpairLastRound()) Changed();
    }

    /// <summary>Builds the phase's bracket again from its options and seeds, keeping its round names.</summary>
    public void Rebuild(BracketPhase phase)
    {
        var roundNames = phase.Bracket?.RoundNames ?? [];
        try
        {
            phase.Generate(Tournament.SeedPlayers(phase));
            if (phase.Bracket!.Type == phase.Type) phase.Bracket.RoundNames = roundNames;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            _app.Log.LogError(e, "Couldn't build the bracket");
        }
        Tournament.Resolve();
        Changed();
    }
}
