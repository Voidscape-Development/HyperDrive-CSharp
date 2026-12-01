using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using HyperDrive.App.Services;
using HyperDrive.Core.Helpers;

namespace HyperDrive.App.Panels;

/// <summary>
/// The Crew/Team Battle (TeamBattleWidget.py without its widgets): two teams of players, the
/// mode (Stock Pool or First To, every player playing or only some), who's playing, who's out,
/// and team_battle.* in the program state. A team scoring is <see cref="TeamScored"/>, undone
/// by <see cref="UndoTeamScored"/>; the web actions and the panel call the same methods.
/// <para>There's one per program, made by its panel or its web actions (<see cref="For"/>).</para>
/// </summary>
public sealed class TeamBattle
{
    public const int MaxValue = 99;
    static readonly ConditionalWeakTable<AppServices, TeamBattle> Battles = [];

    /// <summary>The program's team battle.</summary>
    public static TeamBattle For(AppServices app) => Battles.GetValue(app, a => new TeamBattle(a));

    readonly AppServices _app;
    readonly List<BattlePlayer>[] _players = [[], []];
    readonly int[] _active = [-1, -1];
    readonly int[] _score = [0, 0];
    readonly string[] _names = ["", ""], _shortNames = ["", ""], _colors = new string[2];
    readonly bool[] _sponsorsShown = [false, false];

    // Players auto advance moved away from, latest last, so undoing a stock can bring them back
    readonly Dictionary<int, List<BattlePlayer>> _advanceHistory = new() { [1] = [], [2] = [] };
    // First To: the opposing player each player eliminated by reaching the amount, until the
    // opponent's next player comes in
    Dictionary<BattlePlayer, BattlePlayer> _firstToVictims = [];
    // Each team's players in the order they came in to play, when only some play
    readonly Dictionary<int, List<BattlePlayer>> _playOrder = new() { [1] = [], [2] = [] };

    // Set while players swap places or many values change at once, so their checkboxes don't set
    // off auto advance or eliminations
    bool _swapping, _bulkUpdate;

    TeamBattle(AppServices app)
    {
        _app = app;
        app.State.Unset("team_battle");
        for (var team = 1; team <= 2; team++)
        {
            SetColor(team, app.Settings.Get($"general.team_{team}_default_color", team == 1 ? "#fe3636" : "#2e89ff"));
            TeamTotalScoreExport(team);
        }
        SetPhase("");
        SetMatch("");
        SwitchBattleMode(TeamBattleMode.StockPool);
        SetPlayersPerTeam(1);
        SetCharacterCount(1);
        // A team logo was changed in the player database
        app.Media.Changed += () => Py.OnUi(RefreshTeamLogos);
    }

    /// <summary>The players were added or removed, or an option changed.</summary>
    public event Action? Changed;

    public TeamBattleMode Mode { get; private set; } = TeamBattleMode.StockPool;
    public int PlayersPerTeam { get; private set; }
    public int CharacterCount { get; private set; }
    /// <summary>The Stocks or First To amount every player starts from.</summary>
    public int BattleValue { get; private set; }
    public int PlaysValue { get; private set; } = 1;
    public string Phase { get; private set; } = "";
    public string Match { get; private set; } = "";

    public IReadOnlyList<BattlePlayer> Players(int team) => _players[team - 1];
    public static int OtherTeam(int team) => team == 1 ? 2 : 1;
    public string TeamName(int team) => _names[team - 1];
    public string ShortName(int team) => _shortNames[team - 1];
    public string Color(int team) => _colors[team - 1];
    public int Score(int team) => _score[team - 1];
    public bool SponsorsShown(int team) => _sponsorsShown[team - 1];

    public bool AutoAdvance
    {
        get => _app.Settings.Get("team_battle.auto_advance", true);
        set => _app.Settings.Set("team_battle.auto_advance", value);
    }

    /// <summary>The setting: after a reset, each team's first player plays (Limited Plays modes).</summary>
    public bool FirstPlayerStartsOption
    {
        get => _app.Settings.Get("team_battle.first_player_starts", false);
        set => _app.Settings.Set("team_battle.first_player_starts", value);
    }

    // =====================================================
    // GENERAL
    // =====================================================
    /// <summary>The starting Stocks or First To amount set in the settings.</summary>
    public int DefaultValueForMode(TeamBattleMode? mode = null) => (mode ?? Mode).Base() == TeamBattleMode.FirstTo
        ? _app.Settings.Get("general.team_battle_default_first_to", 2)
        : _app.Settings.Get("general.team_battle_default_stocks", 3);

    public void SwitchBattleMode(TeamBattleMode mode)
    {
        var wasLimited = Mode.Limited();
        Mode = mode;
        // Starts with one player sitting out
        if (mode.Limited() && !wasLimited) PlaysValue = Math.Clamp(PlayersPerTeam - 1, 1, PlaysMax);
        // Players need the new mode before their values are reset, or they reset to the old
        // mode's starting value
        foreach (var p in AllPlayers) p.SetBattleMode(mode);
        // Layouts get the scoring mode, and whether only some players play
        _app.State.Set("team_battle.battle_mode", mode.Base().StateName());
        _app.State.Set("team_battle.limited", mode.Limited());
        SetBattleValue(DefaultValueForMode());
    }

    /// <summary>Sets the Stocks/First To amount and resets every player to it.</summary>
    public void SetBattleValue(int value)
    {
        BattleValue = Math.Clamp(value, 0, MaxValue);
        SetSpinnerForPlayers();
        TotalScoreExport();
        Changed?.Invoke();
    }

    IEnumerable<BattlePlayer> AllPlayers => _players[0].Concat(_players[1]).ToList();

    void ClearBattleTracking()
    {
        _advanceHistory[1].Clear();
        _advanceHistory[2].Clear();
        _firstToVictims = [];
        _playOrder[1].Clear();
        _playOrder[2].Clear();
    }

    void Bulk(Action fn)
    {
        _bulkUpdate = true;
        try { fn(); }
        finally { _bulkUpdate = false; }
    }

    public void ResetAllStocks() => Bulk(() =>
    {
        foreach (var p in AllPlayers) p.ResetDynamicSpinner();
        ClearBattleTracking();
    });

    /// <summary>Clears the players and starts the battle over.</summary>
    public void ResetEverything() => Bulk(() =>
    {
        foreach (var p in AllPlayers)
        {
            p.Clear();
            p.SetActiveStatus(false);
        }
        ClearBattleTracking();
        SetBattleValue(DefaultValueForMode());
        // Each team starts with their first player, or picks them
        for (var team = 1; team <= 2; team++)
            if (Players(team).Count > 0 && FirstPlayerStarts) Players(team)[0].SetActiveStatus(true);
    });

    void SetSpinnerForPlayers() => Bulk(() =>
    {
        foreach (var p in AllPlayers) p.SetDefaultSpinnerValue(BattleValue);
        ClearBattleTracking();
    });

    // =====================================================
    // PLAYERS
    // =====================================================
    public void SetCharacterCount(int value)
    {
        CharacterCount = Math.Clamp(value, 0, MaxValue);
        foreach (var p in AllPlayers) p.Entry.SetCharacterCount(CharacterCount);
        Changed?.Invoke();
    }

    void AddPlayer(int team)
    {
        var players = _players[team - 1];
        var p = new BattlePlayer(_app, team, players.Count + 1);
        p.Entry.SetCharacterCount(CharacterCount);
        p.SpinnerChanged += TotalScoreExport;
        p.ActiveChanged += active =>
        {
            PlayerActiveChanged(team, p, active);
            TeamTotalScoreExport(team);
        };
        p.EliminatedChanged += dead =>
        {
            PlayerEliminatedChanged(team, p, dead);
            TeamTotalScoreExport(team);
        };
        p.ReachedFirstTo += reached => PlayerReachedFirstTo(team, p, reached);
        players.Add(p);
        Bulk(() =>
        {
            p.SetBattleMode(Mode);
            p.SetDefaultSpinnerValue(BattleValue);
            // A team starts with their first player, or picks them
            if (players.Count == 1 && FirstPlayerStarts) p.SetActiveStatus(true);
        });
    }

    void RemoveLastPlayer(int team)
    {
        var players = _players[team - 1];
        var player = players[^1];
        if (ActivePlayer(team) == player) SetActiveIndex(team, -1);
        _app.State.Unset(player.Path);
        players.Remove(player);
        _advanceHistory[team].Remove(player);
        _playOrder[team].Remove(player);
        _firstToVictims = _firstToVictims.Where(p => p.Key != player && p.Value != player).ToDictionary();
    }

    public void SetPlayersPerTeam(int number)
    {
        number = Math.Clamp(number, 0, MaxValue);
        PlayersPerTeam = number;
        SetPlays(PlaysValue);
        while (_players[0].Count < number)
        {
            AddPlayer(1);
            AddPlayer(2);
        }
        while (_players[0].Count > number)
        {
            RemoveLastPlayer(1);
            RemoveLastPlayer(2);
        }
        for (var team = 1; team <= 2; team++)
            if (_app.State.Get($"team_battle.team.{team}.player") is JsonObject saved)
                foreach (var (k, _) in saved)
                    if (int.TryParse(k, out var n) && n > number) _app.State.Unset($"team_battle.team.{team}.player.{k}");
        TotalScoreExport();
        Changed?.Invoke();
    }

    /// <summary>Moves a player up (-1) or down (1) in their team.</summary>
    public void MovePlayer(int team, BattlePlayer p, int offset)
    {
        var players = Players(team);
        var index = Math.Clamp(players.ToList().IndexOf(p) + offset, 0, players.Count - 1);
        SwapPlayers(p, players[index]);
    }

    /// <summary>Swaps two players' data. Active and eliminated go with the data, so the tracking
    /// follows the players to their new place.</summary>
    public void SwapPlayers(BattlePlayer p, BattlePlayer other)
    {
        if (p == other) return;
        _swapping = true;
        try { p.SwapWith(other); }
        finally { _swapping = false; }

        BattlePlayer Swapped(BattlePlayer w) => w == p ? other : w == other ? p : w;
        for (var team = 1; team <= 2; team++)
        {
            _advanceHistory[team] = [.. _advanceHistory[team].Select(Swapped)];
            _playOrder[team] = [.. _playOrder[team].Select(Swapped)];
        }
        _firstToVictims = _firstToVictims.ToDictionary(e => Swapped(e.Key), e => Swapped(e.Value));
        TotalScoreExport();
    }

    // =====================================================
    // ACTIVE PLAYERS
    // =====================================================
    public int GetActiveIndex(int team) => _active[team - 1];

    public BattlePlayer? ActivePlayer(int team)
    {
        var index = GetActiveIndex(team);
        return index >= 0 && index < Players(team).Count ? Players(team)[index] : null;
    }

    void SetActiveIndex(int team, int index)
    {
        _active[team - 1] = index;
        // Exported as the player's number in team_battle.team.<team>.player
        _app.State.Set($"team_battle.team.{team}.active_player", index >= 0 ? index + 1 : null);
    }

    /// <summary>Makes the player at index (from 0) the team's active player.</summary>
    public void SetActivePlayer(int team, int index)
    {
        if (index >= 0 && index < Players(team).Count) Players(team)[index].SetActiveStatus(true);
    }

    void PlayerActiveChanged(int team, BattlePlayer p, bool active)
    {
        var players = _players[team - 1];
        if (!players.Contains(p)) return;
        if (!active)
        {
            if (ActivePlayer(team) == p) SetActiveIndex(team, -1);
            return;
        }

        var previous = ActivePlayer(team);
        var newPlayer = previous != p;
        SetActiveIndex(team, players.IndexOf(p));

        // When only some play, the team picks who replaces an eliminated player: remember who it
        // was, so undoing their last stock or game brings them back
        if (newPlayer && previous is { IsEliminated: true } && IsLimited && !_swapping && !_bulkUpdate)
            _advanceHistory[team].Add(previous);

        // A team has one active player at a time
        foreach (var other in players.ToList())
            if (other != p && other.IsActive) other.SetActiveStatus(false);

        // First To: a new player coming in starts a new matchup, so the opponents who beat the last
        // player start counting from 0 again. Swapping places doesn't bring in anyone new.
        if (newPlayer && !_swapping && !_bulkUpdate && Mode.Base() == TeamBattleMode.FirstTo) ResetFirstToWinners(OtherTeam(team));
    }

    /// <summary>Makes the next player in line who isn't eliminated active, going back to the first
    /// after the last. Whether the active player changed.</summary>
    public bool NextActivePlayer(int team)
    {
        var players = Players(team);
        if (TeamIsOut(team)) return false;
        var start = GetActiveIndex(team);
        for (var step = 1; step <= players.Count; step++)
        {
            var index = (start + step) % players.Count;
            if (players[index].IsEliminated) continue;
            if (index == start) return false;
            players[index].SetActiveStatus(true);
            return true;
        }
        return false;
    }

    void PlayerEliminatedChanged(int team, BattlePlayer p, bool dead)
    {
        if (_swapping || _bulkUpdate) return;
        // When only some players play, the team picks who's next from the players on deck
        if (IsLimited) return;
        if (dead && p == ActivePlayer(team) && AutoAdvance && NextActivePlayer(team)) _advanceHistory[team].Add(p);
    }

    // =====================================================
    // PLAYS: WHEN ONLY SOME OF THE PLAYERS PLAY
    // =====================================================
    int PlaysMax => Math.Max(PlayersPerTeam, 1);

    public void SetPlays(int value)
    {
        value = Math.Clamp(value, 1, PlaysMax);
        if (value == PlaysValue) return;
        PlaysValue = value;
        TotalScoreExport();
        Changed?.Invoke();
    }

    /// <summary>Only some of each team's players play (a Limited Plays mode).</summary>
    public bool IsLimited => Mode.Limited();

    /// <summary>How many of each team's players play: everyone, unless limited.</summary>
    public int Plays => IsLimited ? PlaysValue : _players[0].Count;

    /// <summary>Each team's first player plays after a reset, instead of the team picking them.</summary>
    public bool FirstPlayerStarts => IsLimited && FirstPlayerStartsOption;

    int Eliminations(int team) => Players(team).Count(p => p.IsEliminated);

    /// <summary>How many more of the team's players can still play, the one playing included.</summary>
    public int PlaysLeft(int team) => Math.Max(Plays - Eliminations(team), 0);

    public bool TeamIsOut(int team) => Players(team).Count > 0 && PlaysLeft(team) == 0;

    /// <summary>"playing", "out", "on_deck" (hasn't played yet, or waits to play again) or
    /// "unused" (the team is out without them playing).</summary>
    string PlayerStatus(int team, BattlePlayer p) =>
        p.IsEliminated ? "out" : p.IsActive ? "playing" : TeamIsOut(team) ? "unused" : "on_deck";

    /// <summary>Players come into the order when they first play, and leave it if they go back on
    /// deck without having played (a mistaken pick).</summary>
    void UpdatePlayOrder(int team)
    {
        var order = _playOrder[team].Where(p => Players(team).Contains(p) && p.HasPlayed).ToList();
        order.AddRange(Players(team).Where(p => p.HasPlayed && !order.Contains(p)));
        _playOrder[team].Clear();
        _playOrder[team].AddRange(order);
    }

    /// <summary>Every player's stocks (or games won) added up. When only some play, only the
    /// players who can still play count: the ones who played first, then the ones on deck.</summary>
    public int StocksLeft(int team)
    {
        var players = Players(team);
        if (!IsLimited) return players.Sum(p => p.Spinner);
        return players.Where(p => !p.IsEliminated).OrderBy(p => !p.HasPlayed).Take(PlaysLeft(team)).Sum(p => p.Spinner);
    }

    void ExportTeamStatus(int team)
    {
        // Halfway through a swap the players' data is half swapped: SwapPlayers exports once done
        if (_swapping) return;
        UpdatePlayOrder(team);
        var order = _playOrder[team];
        foreach (var p in Players(team))
            p.SetPlayStatus(PlayerStatus(team, p), order.Contains(p) ? order.IndexOf(p) + 1 : null, IsLimited);
        _app.State.Set($"team_battle.team.{team}.plays_left", PlaysLeft(team));
    }

    // =====================================================
    // FIRST TO
    // =====================================================
    /// <summary>Reaching the "First To" amount eliminates the opposing active player. Going back
    /// under it (an undo) brings them back.</summary>
    void PlayerReachedFirstTo(int team, BattlePlayer p, bool reached)
    {
        if (Mode.Base() != TeamBattleMode.FirstTo || _swapping || _bulkUpdate) return;
        var otherTeam = OtherTeam(team);
        if (reached)
        {
            if (_firstToVictims.ContainsKey(p)) return;
            var victim = ActivePlayer(otherTeam);
            if (victim is null || victim.IsEliminated) return;
            _firstToVictims[p] = victim;
            victim.SetEliminatedStatus(true);
        }
        else
        {
            if (!_firstToVictims.Remove(p, out var victim) || !Players(otherTeam).Contains(victim)) return;
            var history = _advanceHistory[otherTeam];
            if (history.Count > 0 && history[^1] == victim)
            {
                history.RemoveAt(history.Count - 1);
                victim.SetActiveStatus(true);
            }
            victim.SetEliminatedStatus(false);
        }
    }

    void ResetFirstToWinners(int team)
    {
        foreach (var p in Players(team).ToList())
            // Forget the win first, so going back to 0 doesn't undo it
            if (_firstToVictims.Remove(p)) p.ResetDynamicSpinner();
    }

    // =====================================================
    // SCORING
    // =====================================================
    /// <summary>A team scored: in Stock Pool the other team's active player loses a stock, in
    /// First To the team's active player wins a game.</summary>
    public void TeamScored(int team)
    {
        var target = Mode.Base() == TeamBattleMode.StockPool ? ActivePlayer(OtherTeam(team)) : ActivePlayer(team);
        target?.IncreaseCall();
    }

    public void UndoTeamScored(int team)
    {
        BattlePlayer? target;
        if (Mode.Base() == TeamBattleMode.StockPool)
        {
            var otherTeam = OtherTeam(team);
            target = ActivePlayer(otherTeam);
            var history = _advanceHistory[otherTeam];
            // If the active player hasn't lost a stock yet, the last stock taken was from the
            // player auto advance moved away from
            if (history.Count > 0 && (target is null || target.Spinner >= BattleValue))
            {
                var previous = history[^1];
                history.RemoveAt(history.Count - 1);
                if (Players(otherTeam).Contains(previous))
                {
                    previous.SetActiveStatus(true);
                    target = previous;
                }
            }
        }
        else target = ActivePlayer(team);
        target?.DecreaseCall();
    }

    // =====================================================
    // TEAMS
    // =====================================================
    public void SetColor(int team, string color)
    {
        _colors[team - 1] = color;
        _app.State.Set($"team_battle.team.{team}.color", color);
        Changed?.Invoke();
    }

    public void SetTeamName(int team, string name)
    {
        _names[team - 1] = name;
        var path = $"team_battle.team.{team}";
        _app.State.Set(path + ".sponsor", name);
        _app.Sponsors.ExportValidSponsors(name, path);
        ExportTeamLogo(team, name);
        Changed?.Invoke();
    }

    public void SetShortName(int team, string name)
    {
        _shortNames[team - 1] = name.Trim();
        _app.State.Set($"team_battle.team.{team}.short_name", name.Trim());
        Changed?.Invoke();
    }

    public void SetScore(int team, int score)
    {
        _score[team - 1] = Math.Clamp(score, 0, MaxValue);
        TeamTotalScoreExport(team);
        Changed?.Invoke();
    }

    /// <summary>Shows the players' sponsor field.</summary>
    public void SetSponsorsShown(int team, bool shown)
    {
        _sponsorsShown[team - 1] = shown;
        Changed?.Invoke();
    }

    void ExportTeamLogo(int team, string name)
    {
        var logo = name != "" ? MediaHelper.TeamLogoPath(name) : null;
        _app.State.Set($"team_battle.team.{team}.logo", logo is not null && File.Exists(_app.Media.Full(logo)) ? logo : null);
    }

    public void RefreshTeamLogos()
    {
        for (var team = 1; team <= 2; team++) ExportTeamLogo(team, TeamName(team));
    }

    public void SetPhase(string phase)
    {
        Phase = phase;
        _app.State.Set("team_battle.phase", phase);
    }

    public void SetMatch(string match)
    {
        Match = match;
        _app.State.Set("team_battle.match", match);
    }

    // =====================================================
    // EXPORTS
    // =====================================================
    void TotalScoreExport()
    {
        // The Stocks or First To amount every player starts from
        _app.State.Set("team_battle.battle_value", BattleValue);
        _app.State.Set("team_battle.plays", Plays);
        TeamTotalScoreExport(1);
        TeamTotalScoreExport(2);
    }

    void TeamTotalScoreExport(int team)
    {
        _app.State.Set($"team_battle.team{team}_spinner-total", StocksLeft(team));
        _app.State.Set($"team_battle.team{team}_total-score", Score(team));
        ExportTeamStatus(team);
    }
}
