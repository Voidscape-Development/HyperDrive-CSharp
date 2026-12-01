using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.Core.Helpers;
using HyperDrive.Core.Reporting;
using HyperDrive.Core.Tournament;
using HyperDrive.Core;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>
/// A scoreboard (ScoreboardWidget.py): its two teams of players, the score, best of, phase and
/// match, the games of the set, and the set, stream or station it follows from the tournament.
/// Everything goes to score.N in the program state, with the keys Python wrote.
/// </summary>
public partial class ScoreboardView : UserControl, IScoreboard, IStationScoreboard
{
    readonly AppServices _app;
    readonly ScoreboardLists _lists;
    readonly string _autoUpdateJob;
    // The countdown to the next set: a timer, and the one that's current
    Timer? _nextSetTimer;
    int _nextSetTimerId;
    DateTime _nextSetDue;
    readonly string[] _colors = ["#fe3636", "#2e89ff"];
    readonly HashSet<string> _finishedSets = [];
    readonly Dictionary<string, bool> _shownElements = [];
    bool _compact, _waitForNextSet, _settingScore, _removed;
    int _defaultCharacters = 1;

    /// <summary>The fields the eye menu shows or hides: (name, the card's fields, setting).</summary>
    static readonly (string Name, string[] Elements, string Setting)[] DisplayElements =
    [
        ("Real Name", ["real_name"], "show_name"),
        ("Socials", ["twitter", "twitterLabel", "socials"], "show_social"),
        ("Seed", ["seed", "seedLabel"], "show_seed"),
        ("Birthday", ["birthday"], "show_birthday"),
        ("Location", ["locationLabel", "state", "country"], "show_location"),
        ("Characters", ["characters"], "show_characters"),
        ("Pronouns", ["pronoun"], "show_pronouns"),
        ("Additional information", ["custom_textbox"], "show_additional"),
    ];

    public int Number { get; }
    int IStationScoreboard.ScoreboardNumber => Number;
    public GameReport Games => GamesController.Report;

    // For the stage strike, which sets each game's stage, and the stream queue
    public void GamesEdited() => GamesController.Edited();
    void IScoreboard.CommandClearAll() => CommandClearAll();
    public ScoreboardGames GamesController { get; }
    public StatsUtil Stats { get; }
    public List<PlayerCard> Team1 { get; } = [];
    public List<PlayerCard> Team2 { get; } = [];
    public IEnumerable<PlayerCard> Players => Team1.Concat(Team2);
    public bool TeamsSwapped { get; private set; }
    /// <summary>Set while data from the provider is applied, so it isn't taken for changes made here.</summary>
    public bool ApplyingProviderData { get; private set; }

    // What's followed: the set on the scoreboard, the stream or station, the set as the bracket has it
    public JsonNode? LastSetSelected { get; private set; }
    public JsonObject? LastStationSelected { get; private set; }
    public StationQueueCache StationQueueCache { get; } = new();
    public JsonObject? TrackedSet { get; private set; }
    /// <summary>The tracked stream's or station's next set, waiting to load, and whether it's held.</summary>
    public JsonObject? NextSet { get; private set; }
    public bool NextSetHeld { get; private set; }
    /// <summary>The set (or stream/station) being kept updated.</summary>
    public JsonObject? AutoUpdateData { get; private set; }
    public string AutoUpdateJob => _autoUpdateJob;

    /// <summary>Loads a set from the provider: (set id, overwrite, no mains, when done). The
    /// tournament's by default; tests put their own.</summary>
    public Action<JsonNode?, bool, bool, Action?> LoadMatch { get; set; }

    /// <summary>A different set was loaded, so its stage strike starts over.</summary>
    public event Action? NewSetLoaded;
    /// <summary>The set on the scoreboard is over (reported, or finished on start.gg), with its id.</summary>
    public event Action<JsonNode?>? SetFinished;

    // For the designer
    public ScoreboardView() : this(null!, null!, 1) { }

    public ScoreboardView(AppServices app, ScoreboardLists lists, int number)
    {
        InitializeComponent();
        (_app, _lists, Number) = (app, lists, number);
        _autoUpdateJob = $"scoreboard_{number}_auto_update";
        LoadMatch = (id, overwrite, noMains, done) => _ = _app.Tournament.GetMatch(Number, id, UpdateSetData, overwrite, noMains, done);
        GamesController = new ScoreboardGames(app, this);
        if (app is null)
        {
            Stats = null!;
            return;
        }
        Stats = new StatsUtil(number, app.State, app.Tournament, () => PlayersPerTeam == 1);

        var state = app.State;
        using (state.SaveBlock())
        {
            state.Set(Key, new JsonObject());
            foreach (var key in new[] { "last_sets.1", "last_sets.2", "history_sets.1", "history_sets.2", "station_queue" })
                state.Set($"{Key}.{key}", new JsonObject());

            TeamLabel1.Text = Py.App("TEAM {0}", 1);
            TeamLabel2.Text = Py.App("TEAM {0}", 2);
            CommandTeamColor(0, app.Settings.Get("general.team_1_default_color", "#fe3636"));
            CommandTeamColor(1, app.Settings.Get("general.team_2_default_color", "#2e89ff"));
            for (var team = 1; team <= 2; team++)
            {
                var t = team;
                var name = TeamNameBox(t);
                OnEdited(name, () => TeamNameEdited(t));
                state.Set($"{Key}.team.{t}.teamName", "");
                LosersBox(t).IsCheckedChanged += (_, _) =>
                {
                    _app.State.Set($"{Key}.team.{t}.losers", LosersBox(t).IsChecked == true);
                    ExportLosersStatus(t);
                };
                state.Set($"{Key}.team.{t}.losers", false);
            }

            state.Unset($"{Key}.team.1.player");
            state.Unset($"{Key}.team.2.player");
            state.Unset($"{Key}.stage_strike");
            foreach (var (_, _, setting) in DisplayElements) _shownElements[setting] = app.Settings.Get($"display_options.{setting}", true);
            _compact = app.Settings.Get("display_options.compact_players", false);
            SetPlayersPerTeam(1);
            SetCharacterNumber(1);

            Phase.ItemsSource = lists.PhaseNames;
            Match.ItemsSource = lists.MatchNames;
            foreach (var (key, combo) in new[] { ("phase", Phase), ("match", Match) })
            {
                OnEdited(combo, () => _app.State.Set($"{Key}.{key}", combo.Text ?? ""));
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedItem is string text)
                    {
                        combo.Text = text;
                        _app.State.Set($"{Key}.{key}", text);
                    }
                };
                state.Set($"{Key}.{key}", "");
            }

            ExportBestOf(0);
            ScoreChanged(0, 0);
            ScoreChanged(1, 0);
            ExportTeamLogo(1);
            ExportTeamLogo(2);
            ExportLosersStatus(1);
            ExportLosersStatus(2);
        }

        CharNumber.ValueChanged += (_, _) => SetCharacterNumber(CharactersPerPlayer);
        PlayerNumber.ValueChanged += (_, _) => SetPlayersPerTeam(PlayersPerTeam);
        BestOf.ValueChanged += (_, _) => ExportBestOf((int)(BestOf.Value ?? 0));
        ScoreLeft.ValueChanged += (_, _) => ScoreChanged(0, (int)(ScoreLeft.Value ?? 0));
        ScoreRight.ValueChanged += (_, _) => ScoreChanged(1, (int)(ScoreRight.Value ?? 0));
        ResetScoreButton.Click += (_, _) => ResetScore();
        SwapButton.Click += (_, _) => SwapTeams();
        ClearAllButton.Click += async (_, _) =>
        {
            if (await Confirm(Tr.App("Clear All"), Tr.App("Clear the players, scores, phase and match of this scoreboard, and unlink the loaded set?")))
                ClearAll();
        };
        ColorButton1.Click += (_, _) => ColorMenu(0).ShowAt(ColorButton1);
        ColorButton2.Click += (_, _) => ColorMenu(1).ShowAt(ColorButton2);
        EyeButton.Click += (_, _) => EyeMenu().ShowAt(EyeButton);
        SelectSetButton.Click += (_, _) => OpenSetSelection();
        StationButton.Click += (_, _) => OpenStationSelection();

        // The games of the set
        GamesController.ScoreChanged += StageResultsToScore;
        GamesController.GamesChanged += UpdateGamesTracker;
        Tracker.Tooltip = GamesController.GameTooltip;
        Tracker.TeamName = GamesController.TeamName;
        Tracker.WinnerPicked += GamesController.SetWinner;
        Tracker.GameClicked += index => OpenGame(index);
        GamesButton.Click += (_, _) => OpenGames();
        GamesController.SetReported += id => SetOver(id);
        GamesController.StatusChanged += UpdateReportStatus;
        GamesController.Confirm = Confirm;
        GamesController.Tell = Tell;
        UpdateGamesTracker();

        // Following a set, a stream or a station
        Tracking.ChangeClicked += ChangeTracking;
        Tracking.StopClicked += () => StopAutoUpdate(clearVariables: true);
        Tracking.LoadNowClicked += LoadNextSet;
        Tracking.HoldClicked += HoldNextSet;
        app.Scheduler.Register(_autoUpdateJob, done => Dispatcher.UIThread.Post(() => RunAutoUpdate(done)),
            app.Settings.Get("general.scoreboard_auto_update_interval", Scheduler.ScoreboardAutoUpdateDefaultIntervalSecs) * 1000,
            Scheduler.ScoreboardAutoUpdateMinIntervalSecs * 1000, Scheduler.ScoreboardAutoUpdateGroup);
        app.Scheduler.JobStateChanged += JobStateChanged;
        app.Scheduler.Tick += SchedulerTick;
        app.Tournament.TournamentChanged += TournamentChanged;
        app.Games.GameLoaded += GameLoaded;
        app.Media.Changed += MediaChanged;
        lists.Changed += ListChanged;
        UpdateBottomButtons();

        var address = $"http://{LocalAddress()}:{app.Settings.Get("general.webserver_port", 5500)}/scoreboard";
        var parts = Tr.App("Open {0} in a browser to edit the scoreboard remotely.").Split("{0}");
        RemoteText.Text = parts[0].TrimEnd();
        RemoteTextAfter.Text = parts.Length > 1 ? parts[1].TrimStart() : "";
        RemoteLink.Content = address;
        RemoteLink.NavigateUri = new Uri(address);
    }

    string Key => $"score.{Number}";

    void JobStateChanged(string name)
    {
        if (name == _autoUpdateJob) Dispatcher.UIThread.Post(UpdateTimeLeftTimer);
    }

    void SchedulerTick() => Dispatcher.UIThread.Post(UpdateTimeLeftTimer);
    void TournamentChanged() => Dispatcher.UIThread.Post(UpdateBottomButtons);
    void GameLoaded() => Dispatcher.UIThread.Post(SetDefaultsFromAssets);
    void MediaChanged() => Dispatcher.UIThread.Post(RefreshTeamLogos);

    void ListChanged(string list)
    {
        if (list == nameof(ScoreboardLists.PhaseNames))
        {
            // The match and phase names were edited in the settings: what's typed stays
            var (phase, match) = (Phase.Text, Match.Text);
            Phase.ItemsSource = _lists.PhaseNames;
            Match.ItemsSource = _lists.MatchNames;
            (Phase.Text, Match.Text) = (phase, match);
        }
    }

    /// <summary>Before the scoreboard is removed, so nothing keeps running for it.</summary>
    public void Remove()
    {
        _removed = true;
        AutoUpdateData = null;
        StopNextSetTimer();
        _app.Scheduler.JobStateChanged -= JobStateChanged;
        _app.Scheduler.Tick -= SchedulerTick;
        _app.Scheduler.Unregister(_autoUpdateJob);
        _app.Tournament.TournamentChanged -= TournamentChanged;
        _app.Games.GameLoaded -= GameLoaded;
        _app.Media.Changed -= MediaChanged;
        _lists.Changed -= ListChanged;
        foreach (var card in Players) card.Detach();
        GamesController.Dispose();
    }

    static void OnEdited(Control field, Action done)
    {
        field.LostFocus += (_, _) => done();
        field.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Avalonia.Input.Key.Enter or Avalonia.Input.Key.Return) done();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    TextBox TeamNameBox(int team) => team == 1 ? TeamName1 : TeamName2;
    CheckBox LosersBox(int team) => team == 1 ? Losers1 : Losers2;
    List<PlayerCard> TeamCards(int team) => team == 1 ? Team1 : Team2;
    StackPanel TeamPanel(int team) => team == 1 ? Team1Players : Team2Players;

    public int PlayersPerTeam => (int)(PlayerNumber.Value ?? 0);
    public int CharactersPerPlayer => (int)(CharNumber.Value ?? 0);
    public int BestOfValue => (int)(BestOf.Value ?? 0);
    public (int Left, int Right) Score => ((int)(ScoreLeft.Value ?? 0), (int)(ScoreRight.Value ?? 0));
    public string PhaseText => Phase.Text ?? "";
    public string MatchText => Match.Text ?? "";
    public string TeamName(int team) => TeamNameBox(team).Text ?? "";
    public bool Losers(int team) => LosersBox(team).IsChecked == true;
    public string TeamColor(int team) => _colors[team - 1];
    public TrackingBar TrackingBar => Tracking;
    public GamesTracker GamesTracker => Tracker;

    void TeamNameEdited(int team)
    {
        _app.State.Set($"{Key}.team.{team}.teamName", TeamName(team));
        ExportTeamLogo(team);
        ExportLosersStatus(team);
    }

    /// <summary>Types a team's name, as the user does.</summary>
    public void SetTeamName(int team, string? name)
    {
        TeamNameBox(team).Text = name ?? "";
        TeamNameEdited(team);
    }

    public void SetLosers(int team, bool losers) => LosersBox(team).IsChecked = losers;

    /// <summary>Types the phase or match ("phase", "match").</summary>
    public void SetPhaseOrMatch(string key, string? text)
    {
        var combo = key == "phase" ? Phase : Match;
        combo.Text = text ?? "";
        _app.State.Set($"{Key}.{key}", combo.Text);
    }

    public void SetBestOf(int value) => BestOf.Value = Math.Clamp(value, 0, 99);
    public void SetPlayerCount(int value) => PlayerNumber.Value = Math.Clamp(value, 0, 99);
    public void SetCharacterCount(int value) => CharNumber.Value = Math.Clamp(value, 0, 99);
    public void SetScore(int left, int right)
    {
        ScoreLeft.Value = Math.Clamp(left, 0, 99);
        ScoreRight.Value = Math.Clamp(right, 0, 99);
    }

    // =====================================================
    // SETUP
    // =====================================================
    void SetDefaultsFromAssets()
    {
        if (_removed) return;
        var defaults = _app.State.Get("game.defaults");
        var players = Json.Truthy(defaults) ? Py.Int(defaults?["players_per_team"]) ?? 1 : 1;
        _defaultCharacters = Json.Truthy(defaults) ? Py.Int(defaults?["characters_per_player"]) ?? 1 : 1;
        // Players now and characters on the next pass, so loading a game doesn't hold the window
        // for both at once. Each in a save block, so the cards' fields are exported once
        using (_app.State.SaveBlock()) SetPlayerCount(players);
        Dispatcher.UIThread.Post(() =>
        {
            if (_removed) return;
            using (_app.State.SaveBlock()) SetCharacterCount(_defaultCharacters);
            ExportBestOf(BestOfValue);
        });
    }

    void UpdateBottomButtons()
    {
        var provider = _app.Tournament.Provider;
        var loaded = provider is not null && !string.IsNullOrEmpty(provider.Url);
        SelectSetButton.IsEnabled = StationButton.IsEnabled = loaded;
        ToolTip.SetTip(SelectSetButton, loaded ? Py.App("Load set from {0}", provider!.Url) : null);
    }

    static string LocalAddress()
    {
        try
        {
            // Doesn't even have to be reachable
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect("10.255.255.255", 1);
            return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "127.0.0.1";
        }
        catch (SocketException) { return "127.0.0.1"; }
    }

    // =====================================================
    // PLAYERS
    // =====================================================
    public void SetPlayersPerTeam(int number)
    {
        number = Math.Max(0, number);
        while (Team1.Count < number)
            foreach (var team in new[] { 1, 2 })
            {
                var cards = TeamCards(team);
                var card = new PlayerCard(_app, _lists, $"{Key}.team.{team}.player.{cards.Count + 1}", cards.Count + 1, team);
                TeamPanel(team).Children.Add(card);
                card.SetCharactersPerPlayer(CharactersPerPlayer);
                card.SetDetailsShown(!_compact);
                card.MoveUpClicked += () => card.SwapWith(cards[Math.Max(0, cards.IndexOf(card) - 1)]);
                card.MoveDownClicked += () => card.SwapWith(cards[Math.Min(cards.Count - 1, cards.IndexOf(card) + 1)]);
                card.IdChanged += () =>
                {
                    Stats.GetRecentSets();
                    Stats.GetLastSets(team);
                    Stats.GetPlayerHistoryStandings(team);
                };
                card.SeedChanged += Stats.GetSetUpsetFactor;
                card.NameEdited += () => ExportLosersStatus(team);
                card.Dropped += Dropped;
                cards.Add(card);
            }
        while (Team1.Count > number)
            foreach (var team in new[] { 1, 2 })
            {
                var cards = TeamCards(team);
                var card = cards[^1];
                _app.State.Unset(card.Path);
                card.Detach();
                TeamPanel(team).Children.Remove(card);
                cards.Remove(card);
            }
        foreach (var team in new[] { 1, 2 })
            foreach (var (key, _) in _app.State.Get($"{Key}.team.{team}.player") as JsonObject ?? [])
                if (int.TryParse(key, out var n) && n > number) _app.State.Unset($"{Key}.team.{team}.player.{key}");

        foreach (var team in new[] { 1, 2 })
        {
            var named = number > 1;
            TeamNameBox(team).IsVisible = named;
            (team == 1 ? TeamLabel1 : TeamLabel2).IsVisible = !named;
            if (!named) SetTeamName(team, "");
        }
        ApplyElements();
    }

    public void SetCharacterNumber(int value)
    {
        foreach (var card in Players) card.SetCharactersPerPlayer(value);
    }

    /// <summary>Loads a player of the database on team (1 or 2, as shown) and player (from 1).</summary>
    public bool LoadPlayerFromTag(string tag, int team, int player, bool noMains = false)
    {
        List<List<PlayerCard>> teams = TeamsSwapped ? [Team2, Team1] : [Team1, Team2];
        if (team < 1 || team > 2 || player < 1 || player > teams[team - 1].Count) return false;
        if (_app.Players.GetPlayerFromTag(tag) is not { } data) return false;
        teams[team - 1][player - 1].SetData(data, false, true, noMains);
        return true;
    }

    /// <summary>A card's grip was let go over another card: the player moves there.</summary>
    void Dropped(PlayerCard source, Point point)
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        var target = Players.FirstOrDefault(c => c != source && c.TranslatePoint(new Point(), top) is { } at
            && new Rect(at, c.Bounds.Size).Contains(point));
        if (target is not null) MovePlayer(source, target);
    }

    /// <summary>The swaps, in order, that move source to target's place: across the teams it's one
    /// swap, in a team the player moves one place at a time, pushing the others back (PlayerDrag.py).</summary>
    public static List<(T, T)> MovePairs<T>(IReadOnlyList<IReadOnlyList<T>> groups, T source, T target) where T : class
    {
        (int Group, int Index)? Find(T card)
        {
            for (var g = 0; g < groups.Count; g++)
                for (var i = 0; i < groups[g].Count; i++)
                    if (ReferenceEquals(groups[g][i], card)) return (g, i);
            return null;
        }
        if (ReferenceEquals(source, target) || Find(source) is not { } from || Find(target) is not { } to) return [];
        if (from.Group != to.Group) return [(source, target)];
        var group = groups[from.Group];
        var step = to.Index > from.Index ? 1 : -1;
        var pairs = new List<(T, T)>();
        for (var k = from.Index; k != to.Index; k += step) pairs.Add((group[k], group[k + step]));
        return pairs;
    }

    public void MovePlayer(PlayerCard source, PlayerCard target)
    {
        var pairs = MovePairs<PlayerCard>([Team1, Team2], source, target);
        if (pairs.Count == 0) return;
        var affected = pairs.SelectMany(p => new[] { p.Item1, p.Item2 }).Distinct().ToList();
        var ids = affected.ToDictionary(c => c, c => _app.State.Get($"{c.Path}.id"));
        using (_app.State.SaveBlock())
            foreach (var (a, b) in pairs) a.SwapWith(b, emitIdChanged: false);
        // Once at the end: each asks for the player's stats
        foreach (var card in affected)
            if (!Py.Same(_app.State.Get($"{card.Path}.id"), ids[card])) card.EmitIdChanged();
    }

    public void SwapTeams()
    {
        using (_app.State.SaveBlock())
            try
            {
                // The stats are swapped below instead of being fetched again for both players
                for (var i = 0; i < Math.Min(Team1.Count, Team2.Count); i++) Team1[i].SwapWith(Team2[i], emitIdChanged: false);
                SwapStats();
                // The games are swapped as they are, not made again from the score
                var (left, right) = Score;
                StageResultsToScore(right, left);
                var losers = Losers(1);
                SetLosers(1, Losers(2));
                SetLosers(2, losers);
                var name = TeamName(1);
                SetTeamName(1, TeamName(2));
                SetTeamName(2, name);
                GamesController.Swap();
                TeamsSwapped = !TeamsSwapped;
            }
            finally { _app.State.Set($"{Key}.teamsSwapped", TeamsSwapped); }
    }

    /// <summary>The teams' player stats swap with them. Head to head sets are from team 1's side:
    /// they're mirrored.</summary>
    void SwapStats()
    {
        foreach (var key in new[] { "last_sets", "history_sets" })
        {
            var (stats1, stats2) = (_app.State.Get($"{Key}.{key}.1"), _app.State.Get($"{Key}.{key}.2"));
            if (stats1 is null && stats2 is null) continue;
            foreach (var (team, stats) in new[] { ("1", stats2), ("2", stats1) })
                if (stats is null) _app.State.Unset($"{Key}.{key}.{team}");
                else _app.State.Set($"{Key}.{key}.{team}", stats);
        }
        if (_app.State.Get($"{Key}.recent_sets") is not JsonObject recent) return;
        if (Py.Str(recent["state"]) != "done")
        {
            // Still loading for the old order: asked again for the new one
            Stats.GetRecentSets();
            return;
        }
        var sets = new JsonArray();
        foreach (var node in recent["sets"] as JsonArray ?? [])
        {
            if (node is not JsonObject s)
            {
                sets.Add(node?.DeepClone());
                continue;
            }
            s = s.DeepClone().AsObject();
            if (s["score"] is JsonArray score) s["score"] = new JsonArray([.. score.Reverse().Select(v => v?.DeepClone())]);
            if (Py.Int(s["winner"]) is 0 or 1 && s["winner"] is JsonValue) s["winner"] = 1 - Py.Int(s["winner"])!.Value;
            if (s.ContainsKey("p1_char") || s.ContainsKey("p2_char"))
                (s["p1_char"], s["p2_char"]) = (s["p2_char"]?.DeepClone(), s["p1_char"]?.DeepClone());
            sets.Add(s);
        }
        recent["sets"] = sets;
        _app.State.Set($"{Key}.recent_sets", recent);
    }

    // =====================================================
    // DISPLAY OPTIONS
    // =====================================================
    void ApplyElements()
    {
        foreach (var (_, elements, setting) in DisplayElements)
            foreach (var card in Players)
                foreach (var element in elements) card.SetElementVisible(element, _shownElements[setting]);
    }

    public void SetElementShown(string setting, bool shown)
    {
        _shownElements[setting] = shown;
        ApplyElements();
    }

    public void SetCompactPlayers(bool compact)
    {
        _compact = compact;
        foreach (var card in Players) card.SetDetailsShown(!compact);
    }

    MenuFlyout EyeMenu()
    {
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuItem { Header = Tr.App("Players"), IsEnabled = false });
        foreach (var (name, _, setting) in DisplayElements)
        {
            var item = new MenuItem { Header = Tr.App(name), ToggleType = MenuItemToggleType.CheckBox, IsChecked = _shownElements[setting] };
            item.Click += (_, _) => SetElementShown(setting, !_shownElements[setting]);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var compact = new MenuItem { Header = Tr.App("Compact player cards"), ToggleType = MenuItemToggleType.CheckBox, IsChecked = _compact };
        compact.Click += (_, _) => SetCompactPlayers(!_compact);
        menu.Items.Add(compact);
        return menu;
    }

    // =====================================================
    // SCORE
    // =====================================================
    void ScoreChanged(int team, int value)
    {
        if (_settingScore) return;
        _app.State.Set($"{Key}.team.{team + 1}.score", value);
        GamesController.ScoreboardScoreChanged(team, value);
    }

    public void ResetScore() => SetScore(0, 0);

    public void ClearScore()
    {
        SetPhaseOrMatch("phase", "");
        SetPhaseOrMatch("match", "");
        SetScore(0, 0);
        SetLosers(1, false);
        SetLosers(2, false);
    }

    /// <summary>Back to an empty scoreboard. Team names and colors are kept.</summary>
    public void ClearAll()
    {
        using (_app.State.SaveBlock())
        {
            StopAutoUpdate(clearVariables: true);
            CommandClearAll();
            ClearScore();
            _app.State.Unset($"{Key}.stage_strike");
        }
    }

    /// <summary>The score from the games, which doesn't change them again.</summary>
    void StageResultsToScore(int team1, int team2)
    {
        _settingScore = true;
        try
        {
            ScoreLeft.Value = team1;
            ScoreRight.Value = team2;
        }
        finally { _settingScore = false; }
        _app.State.Set($"{Key}.team.1.score", team1);
        _app.State.Set($"{Key}.team.2.score", team2);
    }

    void UpdateGamesTracker()
    {
        Tracker.SetColors(Color.Parse(_colors[0]), Color.Parse(_colors[1]));
        Tracker.SetGames(Games.Games, Games.CurrentGameIndex());
    }

    // =====================================================
    // GAMES POP-UPS AND REPORTING
    // =====================================================
    Flyout? _gamesFlyout;

    /// <summary>The games pop-up open (GamePopup or GamesSheetPopup), if any.</summary>
    public GamesPopupBase? GamesPopup { get; private set; }

    void ShowGamesPopup(Control anchor, GamesPopupBase popup)
    {
        _gamesFlyout?.Hide();
        GamesPopup = popup;
        _gamesFlyout = GamesPopupBase.Show(anchor, popup);
        _gamesFlyout.Closed += (_, _) =>
        {
            if (GamesPopup == popup) GamesPopup = null;
        };
    }

    /// <summary>Every game of the set, under the Games button.</summary>
    public void OpenGames() => ShowGamesPopup(GamesButton, new GamesSheetPopup(GamesController, _lists));

    /// <summary>A game, under the games tracker.</summary>
    public void OpenGame(int index) => ShowGamesPopup(Tracker, new GamePopup(GamesController, _lists, index, _app.Games.StageItems));

    /// <summary>What's being sent to start.gg, in the tracking bar and on the Games button.</summary>
    void UpdateReportStatus()
    {
        var (text, kind) = GamesController.Reporting ? GamesController.Status() : ("", ScoreboardGames.StatusKindNone);
        Tracking.SetReportStatus(text, GamesPopupBase.StatusBrush(kind));
        ToolTip.SetTip(GamesButton, text != "" ? text : Tr.App("Who won each game of the set and with which characters, and reporting it"));
    }

    async Task Tell(string title, string text)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var window = new Window
        {
            Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, MaxWidth = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var ok = new Button { Content = Tr.App("OK"), IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        ok.Click += (_, _) => window.Close();
        window.Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 12,
            Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, ok },
        };
        await window.ShowDialog(owner);
    }

    async Task<bool> Confirm(string title, string text)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return true;
        var result = false;
        var window = new Window
        {
            Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, MaxWidth = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var yes = new Button { Content = Tr.App("Yes"), Classes = { "accent" } };
        var no = new Button { Content = Tr.App("No"), IsCancel = true, IsDefault = true };
        yes.Click += (_, _) => { result = true; window.Close(); };
        no.Click += (_, _) => window.Close();
        window.Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 12,
            Children =
            {
                new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, yes } },
            },
        };
        await window.ShowDialog(owner);
        return result;
    }

    // =====================================================
    // LOADING SETS
    // =====================================================
    public void OpenSetSelection()
    {
        var window = new SelectSetWindow(_app, this);
        window.LoadSets();
        if (TopLevel.GetTopLevel(this) is Window owner) window.Show(owner);
        else window.Show();
    }

    public void OpenStationSelection()
    {
        var window = new SelectStationWindow(_app, this);
        window.LoadStations();
        if (TopLevel.GetTopLevel(this) is Window owner) window.Show(owner);
        else window.Show();
    }

    /// <summary>Starts following a stream or station ({"id", "identifier", "type", "wait_for_next"}).</summary>
    public void LoadStationSets(JsonObject station)
    {
        LastSetSelected = null;
        LastStationSelected = station.DeepClone().AsObject();
        _waitForNextSet = Json.Truthy(station["wait_for_next"]);
        TrackedSet = null;
        ClearNextSet();
        // The queue of what was tracked before isn't this one's
        _app.State.Set($"{Key}.station_queue", new JsonObject());
        StationQueueCache.UpdateQueue([]);
        _ = _app.Tournament.LoadStationSets(this);
    }

    public void StationSetsLoaded(JsonObject queue) => _app.State.Set($"{Key}.station_queue", queue);

    // A tracked stream's or station's next set loads after a countdown in the tracking bar, so the
    // set on the scoreboard can be held there a while
    /// <summary>Whether data, a tracked stream's or station's set, waits before it loads. Starts or
    /// keeps the countdown.</summary>
    bool WaitToSwitch(JsonObject data)
    {
        if (Py.Str(data["auto_update"]) is not (SetInfo.ModeStream or SetInfo.ModeStation) || Json.Truthy(data["load_now"])
            || data["id"] is null || Py.Same(data["id"], LastSetSelected))
        {
            // Picked by hand, the countdown is over, nothing came up, or the set on the scoreboard is back on top
            ClearNextSet();
            return false;
        }
        var delay = Core.Json.Number(_app.Settings.Get("general.tracking_next_set_delay")) ?? Scheduler.TrackingNextSetDefaultDelaySecs;
        // The first set of a stream or station loads at once
        if (TrackedSet is null || delay <= 0) return false;
        if (NextSet is null || !Py.SameText(NextSet["id"], data["id"]))
            if (!NextSetHeld)
            {
                StartNextSetTimer(TimeSpan.FromSeconds(delay));
            }
        NextSet = data;
        ShowNextSet();
        return true;
    }

    public bool NextSetCounting => _nextSetTimer is not null;
    long NextSetRemainingMs => NextSetCounting ? Math.Max(0, (long)(_nextSetDue - DateTime.UtcNow).TotalMilliseconds) : 0;

    void StartNextSetTimer(TimeSpan delay)
    {
        StopNextSetTimer();
        var id = _nextSetTimerId;
        _nextSetDue = DateTime.UtcNow + delay;
        _nextSetTimer = new Timer(_ => Dispatcher.UIThread.Post(() =>
        {
            // Not for a countdown that was stopped or started again since
            if (id != _nextSetTimerId || _removed) return;
            StopNextSetTimer();
            LoadNextSet();
        }), null, delay, Timeout.InfiniteTimeSpan);
    }

    void StopNextSetTimer()
    {
        _nextSetTimer?.Dispose();
        _nextSetTimer = null;
        _nextSetTimerId++;
    }

    void ShowNextSet()
    {
        if (NextSet is not null) Tracking.ShowNextSet(NextSet, NextSetRemainingMs, NextSetHeld);
    }

    public void LoadNextSet()
    {
        var data = NextSet;
        ClearNextSet();
        if (data is null) return;
        data = data.DeepClone().AsObject();
        data["load_now"] = true;
        NewSetSelected(data);
    }

    public void HoldNextSet()
    {
        NextSetHeld = true;
        StopNextSetTimer();
        ShowNextSet();
    }

    void ClearNextSet()
    {
        StopNextSetTimer();
        NextSet = null;
        NextSetHeld = false;
        Tracking.HideNextSet();
    }

    /// <summary>A set was picked: in the set list, from the web, or a tracked stream's or station's.</summary>
    public void NewSetSelected(JsonObject data)
    {
        var mode = Py.Str(data["auto_update"]);
        if (_waitForNextSet && mode is SetInfo.ModeStream or SetInfo.ModeStation)
        {
            // The first look at the stream or station: its set now counts as loaded, so the next one is what loads
            _waitForNextSet = false;
            LastSetSelected = data["id"]?.DeepClone();
            TrackedSet = null;
        }
        if (WaitToSwitch(data)) return;

        // A set picked in the set list says whether to keep it updated; otherwise the setting decides
        bool autoUpdate;
        if (data["keep_updated"] is null) autoUpdate = !_app.Settings.Get("general.disable_autoupdate", false);
        else if (!Json.Truthy(data["keep_updated"]))
        {
            autoUpdate = false;
            // Or the previous set's updates would go on
            StopAutoUpdate();
        }
        else autoUpdate = true;

        var id = data["id"];
        var isNew = id is not null && !Py.Same(id, LastSetSelected);
        if (autoUpdate)
        {
            AutoUpdateData = data;
            // Updates start once the new set has loaded, so they can't overlap its first load.
            // Otherwise it restarts the countdown.
            if (isNew) _app.Scheduler.Stop(_autoUpdateJob);
            else _app.Scheduler.Start(_autoUpdateJob);
            if (mode is SetInfo.ModeStream or SetInfo.ModeStation)
                Tracking.SetTracking(mode, Py.Str(LastStationSelected?["identifier"]));
            else Tracking.SetTracking(SetInfo.ModeSet);
            Tracking.IsVisible = true;
        }

        if (isNew)
            using (_app.State.SaveBlock())
            {
                var noMains = Py.Bool(data["no_mains"]) ?? _app.Settings.Get("general.force_no_mains_on_new_set_loads", false);
                // Scores of 0 don't update the scoreboard: an offline set that's only updated
                // once it's over would reset it to 0-0 all the time
                CommandClearAll(noMains);
                ClearScore();
                LastSetSelected = id!.DeepClone();
                TrackedSet = data;
                _app.State.Unset($"{Key}.stage_strike");
                _app.State.Set($"{Key}.set_id", id.DeepClone());
                GamesController.NewSet(id);
                _app.State.Set($"{Key}.auto_update", data["auto_update"]?.DeepClone());
                _app.State.Set($"{Key}.station", LastStationSelected?["identifier"]?.DeepClone());
                LoadMatch(id, true, noMains, autoUpdate ? () => StartAutoUpdateAfterLoad(data) : null);
            }

        RefreshTrackingBar();
        if (isNew) NewSetLoaded?.Invoke();
    }

    /// <summary>Changes the set's data. team1/team2 values (scores, losers) are the set's entrants,
    /// so they go to the opposite sides while the teams are swapped, unless "as_displayed" (sent by
    /// hand from the web) says they're in on-screen order.</summary>
    public void ChangeSetData(JsonObject data)
    {
        var asDisplayed = Json.Truthy(data["as_displayed"]);
        var reverse = TeamsSwapped && !asDisplayed;
        using var block = _app.State.SaveBlock();

        _app.State.Set($"{Key}.phase_size", data["numSeeds"]?.DeepClone());
        _app.State.Set($"{Key}.num_groups", data["groupCount"]?.DeepClone());
        _app.State.Set($"{Key}.round", data["round"]?.DeepClone());

        if (Json.Truthy(data["round_name"])) SetPhaseOrMatch("match", Py.Str(data["round_name"]));

        if (Json.Truthy(data["tournament_phase"]))
        {
            var phase = Py.Str(data["tournament_phase"]);
            var division = Py.Int(data["roundDivision"]) ?? 0;
            // Top 16 - Top 128 brackets that aren't pools: "Top N"
            if (division != 0 && (!data.ContainsKey("isPools") || data["isPools"] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.False))
            {
                var original = phase.Split(" - ");
                var top = Py.Format(_app.Locale.PhaseNames.GetValueOrDefault("top_n") ?? "Top {0}", division > 4 ? division : 4);
                phase = original.Length > 1 ? $"{original[0]} - {top}" : !phase.Contains("Top") ? $"{phase} - {top}" : top;
            }
            SetPhaseOrMatch("phase", phase);
        }

        NumericUpDown[] scores = reverse ? [ScoreRight, ScoreLeft] : [ScoreLeft, ScoreRight];
        if (Json.Truthy(data["reset_score"]))
            foreach (var score in scores) score.Value = 0;
        // The setting only turns off automatic updates, not scores set by hand
        if (asDisplayed || !_app.Settings.Get("general.disable_scoreupdate", false))
            for (var t = 0; t < 2; t++)
                if (Py.Int(data[$"team{t + 1}score"]) is { } value) scores[t].Value = Math.Clamp(value, 0, 99);

        if (Json.Truthy(data["bestOf"])) SetBestOf(Py.Int(data["bestOf"]) ?? 0);
        // start.gg has no best-of for offline events yet: only when the set first loads, so one changed by hand stays
        else if (Json.Truthy(data["overwrite"]) && UsesDefaultBestOf()) SetBestOf(_app.Settings.Get("general.startgg_default_best_of", 0));

        int[] losersTeams = reverse ? [2, 1] : [1, 2];
        for (var t = 0; t < 2; t++)
            if (Py.Bool(data[$"team{t + 1}losers"]) is { } losers) SetLosers(losersTeams[t], losers);

        if (data["entrants"] is JsonArray { Count: > 0 } entrants)
        {
            SetPlayerCount(entrants.Max(e => (e as JsonArray)?.Count ?? 0));
            List<List<PlayerCard>> teams = TeamsSwapped ? [Team2, Team1] : [Team1, Team2];
            JsonNode?[] teamNames = TeamsSwapped ? [data["p2_name"], data["p1_name"]] : [data["p1_name"], data["p2_name"]];
            for (var t = 0; t < Math.Min(entrants.Count, 2); t++)
            {
                var team = entrants[t] as JsonArray ?? [];
                if (team.Count > 1) SetTeamName(t + 1, Py.Str(teamNames[t]));
                for (var p = 0; p < Math.Min(team.Count, teams[t].Count); p++)
                {
                    if (team[p] is not JsonObject player) continue;
                    if (Json.Truthy(data["overwrite"])) teams[t][p].SetData(player, false, true, Py.Bool(data["no_mains"]) == true);
                    if (Json.Truthy(data["has_selection_data"]) && Py.Bool(data["no_mains"]) != true)
                        teams[t][p].SetData(new JsonObject { ["mains"] = player["mains"]?.DeepClone() }, true, false);
                }
            }
        }
        else
        {
            if (!Json.Truthy(data["team"]) || !Json.Truthy(data["player"])) return;
            var (team, player) = ((Py.Int(data["team"]) ?? 0) - 1, (Py.Int(data["player"]) ?? 0) - 1);
            List<PlayerCard>[] teams = [Team1, Team2];
            if (team < 0 || team >= 2 || player < 0 || player >= teams[team].Count) return;
            if (data["data"] is not JsonObject playerData) return;
            teams[team][player].SetData(playerData, false, false);
            if (Json.Truthy(playerData["savePlayerToDb"])) teams[team][player].SavePlayerToDb();
        }

        if (Json.Truthy(data["stage_strike"]))
        {
            _app.State.Set($"{Key}.stage_strike", data["stage_strike"]!.DeepClone());
            _app.State.Set($"{Key}.ruleset", data["ruleset"]?.DeepClone());
            if (Number == 1) _app.State.Set("score.ruleset", data["ruleset"]?.DeepClone());
        }
        if (Json.Truthy(data["bracket_type"]))
        {
            _app.State.Set("score.bracket_type", data["bracket_type"]!.DeepClone());
            Stats.GetSetUpsetFactor();
        }
        if (Json.Truthy(data["top_n"])) _app.State.Set($"{Key}.top_n", data["top_n"]!.DeepClone());
    }

    /// <summary>Whether sets that load without a best-of get the setting's.</summary>
    public bool UsesDefaultBestOf() =>
        _app.Tournament.Provider is { Name: "StartGG" } && _app.Settings.Get("general.startgg_default_best_of", 0) > 0;

    /// <summary>The set's data from the provider, for the set on the scoreboard.</summary>
    public void UpdateSetData(JsonObject? data)
    {
        // Not on empty data, nor on an answer for the set that was here before
        if (data is not { Count: > 0 } || data["id"] is null || !Py.SameText(data["id"], LastSetSelected)) return;
        TrackedSet = data;
        RefreshTrackingBar();
        if (GamesController.HoldProviderResults())
        {
            data = data.DeepClone().AsObject();
            data.Remove("team1score");
            data.Remove("team2score");
        }
        ApplyingProviderData = true;
        try
        {
            ChangeSetData(data);
            GamesController.ApplySetData(data);
        }
        finally { ApplyingProviderData = false; }
        // Finished on start.gg
        if (Py.Int(data["state"]) == 3) SetOver(data["id"]);
    }

    void SetOver(JsonNode? setId)
    {
        if (setId is null || !_finishedSets.Add(Py.Str(setId))) return;
        SetFinished?.Invoke(setId);
    }

    // =====================================================
    // AUTO UPDATE
    // =====================================================
    void RunAutoUpdate(Action done)
    {
        var data = AutoUpdateData ?? [];
        // done() once every request started here has finished, so the next update can't start
        // while this one is still loading. Starts at 1 so one finishing at once can't call it early.
        var pending = 1;
        void Finished()
        {
            if (--pending == 0) done();
        }
        Action Track()
        {
            pending++;
            return () => Dispatcher.UIThread.Post(Finished);
        }
        LoadMatch(data["id"], false, false, Track());
        if (Py.Str(data["auto_update"]) is SetInfo.ModeStream or SetInfo.ModeStation) _ = _app.Tournament.LoadStationSets(this, Track());
        Finished();
    }

    void StartAutoUpdateAfterLoad(JsonObject data)
    {
        // Unless another set was selected or auto update was stopped meanwhile
        if (ReferenceEquals(AutoUpdateData, data)) _app.Scheduler.Start(_autoUpdateJob);
    }

    public void StopAutoUpdate(bool clearVariables = false)
    {
        AutoUpdateData = null;
        _app.Scheduler.Stop(_autoUpdateJob);
        ClearNextSet();
        if (clearVariables)
        {
            LastSetSelected = null;
            LastStationSelected = null;
            _waitForNextSet = false;
            TrackedSet = null;
            _app.State.Set($"{Key}.auto_update", null);
            _app.State.Set($"{Key}.set_id", null);
            _app.State.Set($"{Key}.station", null);
            GamesController.NewSet(null);
        }
        Tracking.IsVisible = false;
    }

    void UpdateTimeLeftTimer()
    {
        if (_removed || !Tracking.IsVisible) return;
        // Null while an update or a newly selected set is loading
        Tracking.SetCountdown(_app.Scheduler.RemainingMs(_autoUpdateJob));
        // The next set can change with the stream queue, refreshed on its own
        RefreshTrackingBar();
        ShowNextSet();
    }

    /// <summary>The tracking bar's set now and next.</summary>
    public void RefreshTrackingBar()
    {
        if (!Tracking.IsVisible) return;
        var mode = Tracking.Mode;
        var queue = SetInfo.QueueOf(mode, Py.Str(LastStationSelected?["identifier"]),
            _app.State.Get("stream_queue.byName") as JsonObject, _app.State.Get($"{Key}.station_queue"));
        Tracking.SetSets(TrackedSet, SetInfo.NextQueued(queue, LastSetSelected), waiting: mode != SetInfo.ModeSet);
    }

    void ChangeTracking()
    {
        // Picking another of what's tracked: a set, or a stream or station
        if (Tracking.Mode == SetInfo.ModeSet) OpenSetSelection();
        else OpenStationSelection();
    }

    // =====================================================
    // REMOTE COMMANDS
    // =====================================================
    /// <summary>Changes team's (0 or 1, the side on screen) score by change.</summary>
    public void CommandScoreChange(int team, int change)
    {
        if (team is not (0 or 1)) return;
        var score = team == 0 ? ScoreLeft : ScoreRight;
        score.Value = Math.Clamp((int)(score.Value ?? 0) + change, 0, 99);
    }

    public void CommandClearAll(bool noMains = false)
    {
        foreach (var card in Players) card.Clear(noMains);
        LastSetSelected = null;
    }

    /// <summary>Sets a team's (0 or 1, the side on screen) name, losers state and color:
    /// {"name"?, "losers"?, "color"?}.</summary>
    public void CommandTeamInfo(int team, JsonObject data)
    {
        if (team is not (0 or 1)) return;
        if (data["name"] is { } name) SetTeamName(team + 1, Py.Str(name));
        if (data["losers"] is { } losers) SetLosers(team + 1, Json.Truthy(losers));
        if (Json.Truthy(data["color"])) CommandTeamColor(team, data["color"]);
    }

    /// <summary>A team's (0 or 1) color: "#rrggbb", or the number of one of the game's colors (from
    /// 1), whose opponent's color with forceOpponent.</summary>
    public void CommandTeamColor(int team, JsonNode? color, bool forceOpponent = false)
    {
        if (!Json.Truthy(color)) return;
        string? value = null;
        if (color is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String) value = v.GetValue<string>();
        else if (Py.Int(color) is int index && index > 0 && index <= _app.Games.ColorItems.Count)
        {
            var item = _app.Games.ColorItems[index - 1].Data;
            var hex = forceOpponent ? item["force_opponent"] : item["value"];
            value = Json.Truthy(hex) ? "#" + Py.Str(hex) : null;
        }
        if (string.IsNullOrEmpty(value) || team is not (0 or 1)) return;
        _colors[team] = value;
        var swatch = team == 0 ? Swatch1 : Swatch2;
        swatch.Background = Color.TryParse(value, out var parsed) ? new SolidColorBrush(parsed) : Brushes.Transparent;
        _app.State.Set($"{Key}.team.{team + 1}.color", value);
        if (Tracker is not null && GamesController is not null) UpdateGamesTracker();
    }

    public void CommandTeamColor(int team, string color) => CommandTeamColor(team, (JsonNode)color);

    Flyout ColorMenu(int team)
    {
        var flyout = new Flyout();
        var panel = new StackPanel { Spacing = 8, Width = 260 };
        Button Swatch(string color, string? tip, Action pick)
        {
            var button = new Button
            {
                Width = 26, Height = 26, Padding = new Thickness(0), Margin = new Thickness(2),
                Background = Color.TryParse(color, out var c) ? new SolidColorBrush(c) : Brushes.Transparent,
            };
            ToolTip.SetTip(button, tip ?? color);
            button.Click += (_, _) =>
            {
                pick();
                flyout.Hide();
            };
            return button;
        }
        var games = _app.Games.ColorItems;
        if (games.Count > 0)
        {
            panel.Children.Add(new TextBlock { Text = Tr.App("The game's colors"), Classes = { "muted" } });
            var wrap = new WrapPanel();
            for (var i = 0; i < games.Count; i++)
            {
                var index = i + 1;
                // The other team takes the color's opponent
                wrap.Children.Add(Swatch("#" + Py.Str(games[i].Data["value"]), games[i].Text, () =>
                {
                    CommandTeamColor(team, index);
                    CommandTeamColor(1 - team, index, forceOpponent: true);
                }));
            }
            panel.Children.Add(wrap);
        }
        var presets = new WrapPanel();
        foreach (var color in new[] { "#fe3636", "#2e89ff", "#36c25b", "#f5c400", "#ff8a00", "#a24bff", "#ff4fb3", "#ffffff", "#7f7f7f", "#111111" })
            presets.Children.Add(Swatch(color, null, () => CommandTeamColor(team, color)));
        panel.Children.Add(presets);
        var hex = new TextBox { Text = _colors[team], PlaceholderText = "#rrggbb" };
        var apply = new Button { Content = Tr.App("OK") };
        apply.Click += (_, _) =>
        {
            if (Color.TryParse(hex.Text, out _)) CommandTeamColor(team, hex.Text!.Trim());
            flyout.Hide();
        };
        panel.Children.Add(new DockPanel { Children = { apply, hex } });
        DockPanel.SetDock(apply, Avalonia.Controls.Dock.Right);
        flyout.Content = panel;
        return flyout;
    }

    // =====================================================
    // EXPORTS
    // =====================================================
    void ExportBestOf(int value)
    {
        using (_app.State.SaveBlock())
        {
            var firstTo = (value + 1) / 2;
            string Name(string key) => _app.Locale.MatchNames.GetValueOrDefault(key) ?? "";
            _app.State.Set($"{Key}.best_of", value);
            _app.State.Set($"{Key}.best_of_short_text", $"BO{value}");
            _app.State.Set($"{Key}.best_of_text", value > 0 ? Py.Format(Name("best_of"), value) : "");
            _app.State.Set($"{Key}.first_to", firstTo);
            _app.State.Set($"{Key}.first_to_short_text", $"FT{firstTo}");
            _app.State.Set($"{Key}.first_to_text", value > 0 ? Py.Format(Name("first_to"), firstTo) : "");
            GamesController.SetBestOf(value);
        }
    }

    void ExportTeamLogo(int team)
    {
        var logo = MediaHelper.TeamLogoPath(TeamName(team));
        _app.State.Set($"{Key}.team.{team}.logo", File.Exists(_app.Media.Full(logo)) ? logo : null);
    }

    /// <summary>After a team logo is changed in the player database.</summary>
    void RefreshTeamLogos()
    {
        if (_removed) return;
        ExportTeamLogo(1);
        ExportTeamLogo(2);
    }

    /// <summary>The team's name for the layouts: the one typed, else its players', with [L] in losers.</summary>
    void ExportLosersStatus(int team)
    {
        var merged = TeamName(team);
        if (merged == "")
        {
            var players = (_app.State.Get($"{Key}.team.{team}.player") as JsonObject ?? []).Select(p => p.Value as JsonObject ?? [])
                .Where(p => Json.Truthy(p["name"])).ToList();
            var withSponsors = players.Select(p => Json.Truthy(p["team"]) ? $"{Py.Str(p["team"])} | {Py.Str(p["name"])}" : Py.Str(p["name"])).ToList();
            // With 2 players or more, only the players' names
            merged = withSponsors.Count >= 2 ? string.Join(" / ", players.Select(p => Py.Str(p["name"]))) : string.Join(" / ", withSponsors);
        }
        var indicator = Losers(team) ? "[L]" : "";
        if (indicator != "") merged += " " + indicator;
        _app.State.Set($"{Key}.team.{team}.mergedTeamName", merged);
        _app.State.Set($"{Key}.team.{team}.losersIndicator", indicator);
    }
}
