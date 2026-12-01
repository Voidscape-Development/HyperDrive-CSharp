using System.Text.Json.Nodes;
using HyperDrive.App.Services;
using HyperDrive.Core;

namespace HyperDrive.App.Panels;

/// <summary>A slot of a player list: its place, team name, score and players (PlayerListSlotWidget.py).</summary>
public sealed class PlayerListSlot
{
    readonly AppServices _app;
    readonly PlayerList _list;
    readonly List<PlayerEntry> _players = [];

    public PlayerListSlot(AppServices app, PlayerList list, int index)
    {
        (_app, _list, Index) = (app, list, index);
        SetScore(0);
        SetName("");
    }

    public int Index { get; }
    public string Path => $"{_list.Base}.slot.{Index}";
    public string Name { get; private set; } = "";
    public int Score { get; private set; }
    public bool Collapsed { get; private set; }
    public IReadOnlyList<PlayerEntry> Players => _players;

    /// <summary>Its name, score, players or folding changed.</summary>
    public event Action? Changed;

    public void SetName(string name)
    {
        Name = name;
        _app.State.Set($"{Path}.name", name);
        Changed?.Invoke();
    }

    public void SetScore(int score)
    {
        Score = Math.Clamp(score, 0, 999999);
        _app.State.Set($"{Path}.score", Score);
        Changed?.Invoke();
    }

    /// <summary>With no team name, the players' tags hint at who is in the slot.</summary>
    public string Placeholder
    {
        get
        {
            var tags = _players.Select(p => p.Tag.Trim()).Where(t => t != "").ToList();
            return tags.Count > 0 ? string.Join(" / ", tags) : Tr.T("Form", "Team Name");
        }
    }

    /// <summary>Folds the slot to its title row, or shows its players.</summary>
    public void SetCollapsed(bool collapsed)
    {
        Collapsed = collapsed;
        Changed?.Invoke();
    }

    /// <summary>Folded or unfolded by the user: kept for next time.</summary>
    public void ToggleCollapsed()
    {
        SetCollapsed(!Collapsed);
        _list.SaveSlotCollapsed(Index, Collapsed);
    }

    public void SetPlayersPerTeam(int number)
    {
        if (number == _players.Count) return;
        using (_app.State.SaveBlock())
        {
            while (_players.Count < number)
            {
                var p = new PlayerEntry(_app, $"{Path}.player.{_players.Count + 1}", _players.Count + 1, withSeed: true);
                p.SetCharacterCount(_list.CharactersPerPlayer);
                p.Changed += () => Changed?.Invoke();
                _players.Add(p);
            }
            while (_players.Count > number)
            {
                _app.State.Unset(_players[^1].Path);
                _players.RemoveAt(_players.Count - 1);
            }
        }
        Changed?.Invoke();
    }

    public void SetCharacterNumber(int value)
    {
        using var _ = _app.State.SaveBlock();
        foreach (var p in _players) p.SetCharacterCount(value);
    }

    /// <summary>Moves a player up (-1) or down (1) in the slot.</summary>
    public void MovePlayer(PlayerEntry p, int offset) =>
        p.SwapWith(_players[Math.Clamp(_players.IndexOf(p) + offset, 0, _players.Count - 1)]);

    /// <summary>A team of the standings: its name, wins and losses, its players.</summary>
    public void SetTeamData(JsonObject? data, bool enrichBlocking = true)
    {
        data ??= [];
        using (_app.State.SaveBlock())
        {
            SetName(Json.Truthy(data["name"]) ? Core.Json.PyText(data["name"]) : "");
            _app.State.Set($"{Path}.wins", data["wins"]?.DeepClone());
            _app.State.Set($"{Path}.loses", data["losses"]?.DeepClone());
            _app.State.Set($"{Path}.winPercentage", data["winPercentage"]?.DeepClone());
            var players = data["players"] as JsonArray;
            for (var i = 0; i < _players.Count; i++)
            {
                if (players is { Count: > 0 } && i < players.Count && players[i] is JsonObject player)
                {
                    player = player.DeepClone().AsObject();
                    foreach (var key in new[] { "wins", "losses", "winPercentage" }) player[key] = data[key]?.DeepClone();
                    _players[i].SetData(player, enrichBlocking: enrichBlocking);
                }
                else _players[i].Clear();
            }
        }
        Changed?.Invoke();
    }

    public void Clear()
    {
        using (_app.State.SaveBlock())
            foreach (var p in _players) p.Clear();
        Changed?.Invoke();
    }
}

/// <summary>
/// A list of slots of players (PlayerList.py, PlayerListWidget.py's options): the player list
/// (player_list.*), and the bracket's rosters. Loads the event's standings. Which slots are
/// collapsed and which players have their details folded are kept in the settings, by place.
/// </summary>
public sealed class PlayerList
{
    public const int MaxValue = 99;
    /// <summary>The program's player list (player_list): AppServices.PlayerList.</summary>
    internal static PlayerList Create(AppServices a)
    {
        // The slots start as just their titles, so a top 8 fits on screen
        var list = new PlayerList(a, "player_list", startCollapsed: true);
        list.SetPlayersPerTeam(1);
        list.SetCharactersPerPlayer(1);
        list.SetSlotNumber(8);
        a.Games.GameLoaded += () => Py.OnUi(list.SetDefaultsFromAssets);
        return list;
    }

    readonly AppServices _app;
    readonly List<PlayerListSlot> _slots = [];
    readonly JsonObject _folds;
    readonly string _foldsKey;

    public PlayerList(AppServices app, string @base = "player_list", bool startCollapsed = false)
    {
        (_app, Base) = (app, @base);
        // A base with dots is one settings key
        _foldsKey = "player_list_folds." + @base.Replace('.', '_');
        _folds = app.Settings.Get(_foldsKey) as JsonObject ?? [];
        foreach (var key in new[] { "slots", "players" })
            if (_folds[key] is not JsonObject) _folds[key] = new JsonObject();
        if (_folds["start_collapsed"] is not JsonValue v || !v.TryGetValue(out bool _)) _folds["start_collapsed"] = startCollapsed;
        app.State.Set(@base, new JsonObject());
    }

    public string Base { get; }
    public IReadOnlyList<PlayerListSlot> Slots => _slots;
    public int PlayersPerTeam { get; private set; }
    public int CharactersPerPlayer { get; private set; }
    public bool ScoresVisible { get; private set; }

    /// <summary>Slots were added or removed, or an option changed.</summary>
    public event Action? Changed;
    /// <summary>A slot's name, score or players changed.</summary>
    public event Action? DataChanged;
    /// <summary>Standings are being loaded (done, total), or finished (null).</summary>
    public event Action<(int Done, int Total)?>? StandingsProgress;
    public bool LoadingStandings { get; private set; }

    // =====================================================
    // SIZE
    // =====================================================
    public void SetSlotNumber(int number)
    {
        number = Math.Clamp(number, 0, MaxValue);
        using (_app.State.SaveBlock())
        {
            while (_slots.Count < number)
            {
                var s = new PlayerListSlot(_app, this, _slots.Count + 1);
                s.Changed += () => DataChanged?.Invoke();
                s.SetPlayersPerTeam(PlayersPerTeam);
                s.SetCollapsed(SlotCollapsed(s.Index));
                _slots.Add(s);
            }
            while (_slots.Count > number)
            {
                _app.State.Unset(_slots[^1].Path);
                _slots.RemoveAt(_slots.Count - 1);
            }
        }
        Changed?.Invoke();
    }

    public void SetPlayersPerTeam(int number)
    {
        PlayersPerTeam = Math.Clamp(number, 0, MaxValue);
        using (_app.State.SaveBlock())
            foreach (var s in _slots) s.SetPlayersPerTeam(PlayersPerTeam);
        Changed?.Invoke();
    }

    public void SetCharactersPerPlayer(int value)
    {
        CharactersPerPlayer = Math.Clamp(value, 0, MaxValue);
        using (_app.State.SaveBlock())
            foreach (var s in _slots) s.SetCharacterNumber(CharactersPerPlayer);
        Changed?.Invoke();
    }

    public void SetScoresVisible(bool visible)
    {
        ScoresVisible = visible;
        Changed?.Invoke();
    }

    /// <summary>The game's players per team and characters per player, once a game is loaded.</summary>
    public void SetDefaultsFromAssets()
    {
        var defaults = _app.State.Get("game.defaults") as JsonObject;
        var players = Json.Truthy(defaults) ? Py.Int(defaults!["players_per_team"]) ?? 1 : 1;
        var characters = Json.Truthy(defaults) ? Py.Int(defaults!["characters_per_player"]) ?? 1 : 1;
        if (players != PlayersPerTeam) SetPlayersPerTeam(players);
        if (characters != CharactersPerPlayer) SetCharactersPerPlayer(characters);
    }

    // =====================================================
    // STANDINGS
    // =====================================================
    /// <summary>Loads the event's top (as many as there are slots). False without an event.</summary>
    public bool LoadStandings()
    {
        if (_app.Tournament.Provider is null || LoadingStandings) return false;
        LoadingStandings = true;
        StandingsProgress?.Invoke((0, 0));
        _ = _app.Tournament.GetStandings(_slots.Count,
            data => Py.OnUi(() => LoadFromStandings(data, enrichBlocking: false)),
            onProgress: (done, total) => Py.OnUi(() => StandingsProgress?.Invoke((done, total))),
            onFinished: () => Py.OnUi(() =>
            {
                LoadingStandings = false;
                StandingsProgress?.Invoke(null);
            }));
        return true;
    }

    /// <summary>The standings' teams in the slots, as many slots as teams. Provider lookups for
    /// missing details (mains) happen in the background without enrichBlocking.</summary>
    public void LoadFromStandings(JsonArray? data, bool enrichBlocking = true)
    {
        if (data is not { Count: > 0 }) return;
        using var _ = _app.State.SaveBlock();
        SetSlotNumber(data.Count);
        SetPlayersPerTeam((data[0]?["players"] as JsonArray)?.Count ?? 0);
        for (var i = 0; i < _slots.Count && i < data.Count; i++) _slots[i].SetTeamData(data[i] as JsonObject, enrichBlocking);
    }

    // =====================================================
    // FOLDING
    // =====================================================
    void SaveFolds() => _app.Settings.Set(_foldsKey, _folds.DeepClone());

    JsonObject FoldsOf(string key) => (JsonObject)_folds[key]!;

    /// <summary>Slots start collapsed to their title when the program opens.</summary>
    public bool StartCollapsed => _folds["start_collapsed"] is JsonValue v && v.TryGetValue(out bool b) && b;

    public void SetStartCollapsed(bool value)
    {
        _folds["start_collapsed"] = value;
        SaveFolds();
    }

    /// <summary>Every player's details folded away, keeping their tag, sponsor and characters.</summary>
    public bool CompactPlayers => _folds["compact_players"] is JsonValue v && v.TryGetValue(out bool b) && b;

    /// <summary>How a slot starts: collapsed with "start slots collapsed", else as it was left.</summary>
    public bool SlotCollapsed(int slot) => StartCollapsed || FoldsOf("slots")[slot.ToString()] is JsonValue v && v.TryGetValue(out bool b) && b;

    public void SaveSlotCollapsed(int slot, bool collapsed)
    {
        FoldsOf("slots")[slot.ToString()] = collapsed;
        SaveFolds();
    }

    public void SetAllCollapsed(bool collapsed)
    {
        foreach (var s in _slots)
        {
            s.SetCollapsed(collapsed);
            FoldsOf("slots")[s.Index.ToString()] = collapsed;
        }
        SaveFolds();
    }

    public bool PlayerDetailsShown(int slot, int player) =>
        FoldsOf("players")[$"{slot}-{player}"] is JsonValue v && v.TryGetValue(out bool shown) ? shown : !CompactPlayers;

    public void SavePlayerDetailsShown(int slot, int player, bool shown)
    {
        FoldsOf("players")[$"{slot}-{player}"] = shown;
        SaveFolds();
    }

    /// <summary>Folds every player's details away, or shows them all.</summary>
    public void SetCompactPlayers(bool compact)
    {
        _folds["compact_players"] = compact;
        foreach (var s in _slots)
            foreach (var p in s.Players) FoldsOf("players")[$"{s.Index}-{p.Index}"] = !compact;
        SaveFolds();
        Changed?.Invoke();
    }
}
