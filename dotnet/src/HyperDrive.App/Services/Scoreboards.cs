using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Reporting;

namespace HyperDrive.App.Services;

/// <summary>A scoreboard, as the other panels and the web actions use it. The scoreboard panel
/// implements it; members are added here as the other panels need them.</summary>
public interface IScoreboard
{
    /// <summary>Its number, from 1 (its key in the state: score.&lt;number&gt;).</summary>
    int Number { get; }

    /// <summary>The games of its set: who won each, on which stage, with which characters.</summary>
    GameReport Games { get; }

    /// <summary>Loads a set, as ScoreboardWidget's NewSetSelected signal does: {"id": start.gg set
    /// id, "auto_update": "set"} loads that set and follows it.</summary>
    void NewSetSelected(JsonObject data);

    /// <summary>Stops following a set, stream or station (ScoreboardWidget.StopAutoUpdate);
    /// clearVariables also forgets what was followed.</summary>
    void StopAutoUpdate(bool clearVariables = false);

    /// <summary>Clears the players, teams and set (ScoreboardWidget.CommandClearAll).</summary>
    void CommandClearAll();

    /// <summary>Resets both teams' scores to 0 (ScoreboardWidget.ClearScore).</summary>
    void ClearScore();

    /// <summary>Changes the set's data, as ScoreboardWidget's ChangeSetData signal does: e.g.
    /// {"team": 1, "player": 1, "data": {"gamerTag": "..."}} or {"round_name": "..."}.</summary>
    void ChangeSetData(JsonObject data);

    /// <summary>The set on it is over, reported here or finished on start.gg: its set id
    /// (ScoreboardWidget's SetFinished signal). Raised on the UI thread.</summary>
    event Action<JsonNode?>? SetFinished;

    /// <summary>Another set was loaded into it (ScoreboardWidget's NewSetLoaded signal).</summary>
    event Action? NewSetLoaded;
}

/// <summary>
/// The scoreboards (the registry half of ScoreboardManager.py; its tabs are the scoreboard panel's):
/// how many there are, their names, and each one by number. The scoreboard panel sets
/// <see cref="Create"/>; the program starts with one scoreboard.
/// </summary>
public sealed class Scoreboards(StateManager state)
{
    public const int Max = 10;

    readonly List<IScoreboard> _all = [];
    readonly Dictionary<int, string> _names = [];

    /// <summary>Makes scoreboard n (the scoreboard panel's).</summary>
    public Func<int, IScoreboard>? Create { get; set; }

    public event Action<int>? Added;
    public event Action<int>? Removed;
    public event Action? NamesChanged;

    public int Count => _all.Count;
    public IReadOnlyList<int> Numbers => [.. Enumerable.Range(1, _all.Count)];

    /// <summary>Scoreboard n (from 1), or null when there's none.</summary>
    public IScoreboard? Get(int number) => number >= 1 && number <= _all.Count ? _all[number - 1] : null;

    /// <summary>Adds or removes scoreboards at the end until there are amount (1 to Max).</summary>
    public void SetAmount(int amount)
    {
        amount = Math.Clamp(amount, 1, Max);
        while (_all.Count < amount && Create is not null)
        {
            _all.Add(Create(_all.Count + 1));
            Added?.Invoke(_all.Count);
        }
        while (_all.Count > amount)
        {
            var number = _all.Count;
            _all.RemoveAt(number - 1);
            _names.Remove(number);
            state.Unset($"score.{number}");
            Removed?.Invoke(number);
        }
    }

    /// <summary>Its tab's name: the user's, or "Scoreboard n".</summary>
    public string Name(int number) => _names.GetValueOrDefault(number) ?? $"{Tr.App("Scoreboard")} {number}";

    /// <summary>Renames a scoreboard's tab; an empty name gives it its number back.</summary>
    public bool SetName(int number, string? name)
    {
        if (Get(number) is null) return false;
        if (string.IsNullOrWhiteSpace(name)) _names.Remove(number);
        else _names[number] = name.Trim();
        NamesChanged?.Invoke();
        return true;
    }
}
