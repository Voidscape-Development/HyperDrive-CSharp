using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The ways a crew battle is scored (TeamBattleModeEnum.py), in the mode list's order.</summary>
public enum TeamBattleMode
{
    /// <summary>Each player has stocks; a team scoring takes one from the other team's active
    /// player, and a player out of stocks is eliminated.</summary>
    StockPool,
    /// <summary>A team scoring wins its active player a game; reaching the "First To" amount
    /// eliminates the opposing player.</summary>
    FirstTo,
    /// <summary>The same, but only some of each team's players play: the others wait on deck
    /// until the team picks them, and a team is out once that many are eliminated.</summary>
    StockPoolLimited,
    FirstToLimited,
}

public static class TeamBattleModes
{
    /// <summary>The scoring it follows: StockPool or FirstTo.</summary>
    public static TeamBattleMode Base(this TeamBattleMode mode) => mode switch
    {
        TeamBattleMode.StockPoolLimited => TeamBattleMode.StockPool,
        TeamBattleMode.FirstToLimited => TeamBattleMode.FirstTo,
        _ => mode,
    };

    public static bool Limited(this TeamBattleMode mode) => mode is TeamBattleMode.StockPoolLimited or TeamBattleMode.FirstToLimited;

    /// <summary>The mode with the same scoring, with or without limited plays.</summary>
    public static TeamBattleMode WithLimited(this TeamBattleMode mode, bool limited) => !limited ? mode.Base()
        : mode.Base() == TeamBattleMode.FirstTo ? TeamBattleMode.FirstToLimited : TeamBattleMode.StockPoolLimited;

    /// <summary>Its name in the state: STOCK_POOL, FIRST_TO...</summary>
    public static string StateName(this TeamBattleMode mode) => mode switch
    {
        TeamBattleMode.StockPool => "STOCK_POOL",
        TeamBattleMode.FirstTo => "FIRST_TO",
        TeamBattleMode.StockPoolLimited => "STOCK_POOL_LIMITED",
        _ => "FIRST_TO_LIMITED",
    };

    public static TeamBattleMode? FromStateName(string? name) =>
        Enum.GetValues<TeamBattleMode>().Cast<TeamBattleMode?>().FirstOrDefault(m => m!.Value.StateName() == name);

    /// <summary>Its text in the mode list.</summary>
    public static string Text(this TeamBattleMode mode) => Tr.App(mode switch
    {
        TeamBattleMode.StockPool => "Stock Pool (Platformers)",
        TeamBattleMode.FirstTo => "First To (First To X Team Individuals)",
        TeamBattleMode.StockPoolLimited => "Stock Pool (Limited Plays)",
        _ => "First To (Limited Plays)",
    });
}

/// <summary>
/// A player of a team battle team (TeamPlayerWidget.py's battle part): who they are, whether
/// they're the one playing (active) or eliminated (dead), and their counter: stocks left in
/// Stock Pool, games won against the current opponent in First To. Changes go to the state and
/// come out as events, which the battle follows like the Qt checkboxes' signals.
/// </summary>
public sealed class BattlePlayer
{
    readonly AppServices _app;

    public BattlePlayer(AppServices app, int team, int index)
    {
        _app = app;
        Team = team;
        Entry = new PlayerEntry(app, $"team_battle.team.{team}.player.{index}", index);
        Set("dead", false);
    }

    public PlayerEntry Entry { get; }
    public int Team { get; }
    public string Path => Entry.Path;

    public bool IsActive { get; private set; }
    public bool IsEliminated { get; private set; }
    public int Spinner { get; private set; }
    /// <summary>The Stocks / First To amount: where Stock Pool starts, what First To reaches.</summary>
    public int Default { get; private set; }
    public TeamBattleMode Mode { get; private set; } = TeamBattleMode.StockPool;
    /// <summary>"playing", "out", "on_deck" or "unused".</summary>
    public string Status { get; private set; } = "";
    public bool StatusShown { get; private set; }

    public event Action<bool>? ActiveChanged;
    public event Action<bool>? EliminatedChanged;
    /// <summary>The counter changed (before it eliminates anyone).</summary>
    public event Action? SpinnerChanged;
    /// <summary>First To: whether the counter reached the amount, each time it changes.</summary>
    public event Action<bool>? ReachedFirstTo;
    /// <summary>Something shown changed: the status, the mode.</summary>
    public event Action? Changed;

    void Set(string key, bool value) => _app.State.Set($"{Path}.{key}", value);

    public void SetActiveStatus(bool active)
    {
        var changed = IsActive != active;
        IsActive = active;
        Set("active", active);
        if (changed) ActiveChanged?.Invoke(active);
    }

    public void SetEliminatedStatus(bool dead)
    {
        var changed = IsEliminated != dead;
        IsEliminated = dead;
        Set("dead", dead);
        if (changed) EliminatedChanged?.Invoke(dead);
    }

    /// <summary>The counter, kept from 0 to the amount.</summary>
    public void SetSpinner(int value)
    {
        value = Math.Clamp(value, 0, Math.Max(Default, 0));
        if (value == Spinner) return;
        Spinner = value;
        SpinnerChanged?.Invoke();
        _app.State.Set($"{Path}.dynamic_spinner", value);
        if (Mode == TeamBattleMode.StockPool) SetEliminatedStatus(value <= 0);
        // Without a "First To" amount there's nothing to reach
        else ReachedFirstTo?.Invoke(Default > 0 && value >= Default);
    }

    /// <summary>Players only follow the scoring: Stock Pool or First To.</summary>
    public void SetBattleMode(TeamBattleMode mode)
    {
        Mode = mode.Base();
        Changed?.Invoke();
    }

    public void SetDefaultSpinnerValue(int value)
    {
        Default = value;
        // The counter's maximum
        SetSpinner(Spinner);
        ResetDynamicSpinner();
    }

    public void ResetDynamicSpinner()
    {
        SetSpinner(Mode == TeamBattleMode.StockPool ? Default : 0);
        SetEliminatedStatus(false);
    }

    /// <summary>The team scored (Stock Pool: against this player).</summary>
    public void IncreaseCall()
    {
        if (Mode == TeamBattleMode.StockPool)
        {
            if (Spinner > 0) SetSpinner(Spinner - 1);
        }
        else if (Spinner < Default) SetSpinner(Spinner + 1);
    }

    public void DecreaseCall()
    {
        if (Mode == TeamBattleMode.StockPool)
        {
            if (Spinner < Default) SetSpinner(Spinner + 1);
        }
        else if (Spinner > 0) SetSpinner(Spinner - 1);
    }

    /// <summary>Playing or has played: active, eliminated, or with stocks lost or games won.</summary>
    public bool HasPlayed => IsActive || IsEliminated || Spinner != (Mode == TeamBattleMode.StockPool ? Default : 0);

    /// <summary>Its status and place in the order the team's players came in; the window shows
    /// "on deck" and "didn't play" when only some of the team play.</summary>
    public void SetPlayStatus(string status, int? order, bool limited)
    {
        _app.State.Set($"{Path}.status", status);
        _app.State.Set($"{Path}.play_order", order);
        var shown = limited && status is "on_deck" or "unused";
        if (Status == status && StatusShown == shown) return;
        (Status, StatusShown) = (status, shown);
        Changed?.Invoke();
    }

    public string StatusText => !StatusShown ? "" : Status == "on_deck" ? Tr.App("ON DECK") : Tr.App("DIDN'T PLAY");

    /// <summary>Empties the player; their counter goes back to the start unless keepBattleValues.</summary>
    public void Clear(bool keepBattleValues = false)
    {
        Entry.Clear();
        if (!keepBattleValues) ResetDynamicSpinner();
    }

    /// <summary>Swaps who's here, active, eliminated and their counter with other.</summary>
    public void SwapWith(BattlePlayer other)
    {
        if (other == this) return;
        using var _ = _app.State.SaveBlock();
        (bool Active, bool Dead, int Spinner)[] values = [(IsActive, IsEliminated, Spinner), (other.IsActive, other.IsEliminated, other.Spinner)];
        Entry.SwapWith(other.Entry);
        foreach (var (player, (active, dead, spinner)) in new[] { (other, values[0]), (this, values[1]) })
        {
            player.SetSpinner(spinner);
            player.SetEliminatedStatus(dead);
            player.SetActiveStatus(active);
        }
    }
}
