using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.Core;
using HyperDrive.Core.Brackets;
using HyperDrive.Core.Helpers;
using HyperDrive.Core.Tournament;
using Microsoft.Extensions.Logging;
using static HyperDrive.Core.Brackets.Bracket;

namespace HyperDrive.App.Panels;

/// <summary>
/// What the bracket panel shows and sends on stream (BracketWidget.py, without its widgets): the
/// pool of phases (built here, or start.gg phase groups loaded into it, each with its own player
/// list), the channels showing them, the start.gg phase groups to load, updating their set
/// results (by hand or every so often), and bracket.* in the state. It lives as long as the
/// program, whether the panel is shown or not; <see cref="For"/> gives the program's.
/// </summary>
public sealed partial class BracketManager
{
    public const string SavePath = "./user_data/bracket_tournament.json";
    public const string Job = "bracket_sets";
    public const string Local = "local";
    public const string AutoUpdateSetting = "general.bracket_auto_update";



    /// <summary>The program's bracket, made the first time it's asked for.</summary>
    internal static BracketManager Create(AppServices a) => new(a);

    readonly AppServices _app;
    readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    // The player lists: "local" (the phases built here) and one per start.gg phase group, by its
    // id (PlayerListWidget.py's, at bracket.rosters.<key>)
    readonly Dictionary<string, PlayerList> _rosters = [];
    // start.gg's entrants of each phase group, and those whose mains were filled in once fetched
    readonly Dictionary<string, JsonArray> _groupEntrants = [];
    readonly Dictionary<string, HashSet<int>> _mainsApplied = [];
    bool _playersPending, _loadingRoster;
    // Names and bracket type of each start.gg phase group asked for, by id, to build the bracket
    // when its data comes in
    readonly Dictionary<string, JsonObject> _phaseGroupInfo = [];
    // The phase group the Load button asked for, to show it once it's in
    string? _userLoad;

    public BracketTournament Tournament { get; private set; } = new();
    public BracketChannels Channels { get; }
    public BracketExport Export { get; }
    /// <summary>Phase groups whose results are being fetched.</summary>
    public int Fetching { get; private set; }
    /// <summary>The event's phases, each with its groups, to load from (start.gg's).</summary>
    public JsonArray Sources { get; private set; } = [];
    /// <summary>The phase picked in <see cref="Sources"/>, from 1 (0: none), and its group, from 0.</summary>
    public int SourcePhase { get; set; }
    public int SourceGroup { get; set; }

    /// <summary>The phases, their brackets or their results changed, and bracket.* was sent again.</summary>
    public event Action? Updated;
    /// <summary>The phases to load from changed, or another tournament was loaded.</summary>
    public event Action? SourcesChanged;

    BracketManager(AppServices app)
    {
        _app = app;
        Export = new BracketExport(app.State, app.Locale);
        app.State.Set("bracket", new JsonObject());
        Channels = new BracketChannels(app.State, app.Settings);
        Channels.ChannelsChanged += () =>
        {
            FixChannelPhases();
            Changed(save: false);
        };
        Channels.SettingsChanged += _ => Changed(save: false);
        _saveTimer.Tick += (_, _) => Save();

        var tdm = app.Tournament;
        tdm.TournamentPhasesUpdated += phases => Dispatcher.UIThread.Post(() => UpdatePhases(phases));
        tdm.TournamentPhaseGroupUpdated += data => Dispatcher.UIThread.Post(() => UpdatePhaseGroup(data));
        tdm.TournamentPhaseGroupSetsUpdated += update => Dispatcher.UIThread.Post(() => ApplySetsUpdate(update));
        tdm.TournamentChanged += () => Dispatcher.UIThread.Post(() => SourcesChanged?.Invoke());

        var interval = app.Settings.Get("general.bracket_auto_update_interval", Scheduler.BracketAutoUpdateDefaultIntervalSecs);
        tdm.PlayerMainsUpdated += () => Dispatcher.UIThread.Post(ApplyFetchedMains);
        app.Games.GameLoaded += () => Dispatcher.UIThread.Post(SetDefaultsFromAssets);
        app.Scheduler.Register(Job, done => Dispatcher.UIThread.Post(() => AutoUpdateSets(done)), interval * 1000,
            Scheduler.BracketAutoUpdateMinIntervalSecs * 1000);
        if (AutoUpdate) app.Scheduler.Start(Job);
        // Changes from the last second are saved on the way out
        if (Application.Current?.ApplicationLifetime is IControlledApplicationLifetime lifetime)
            lifetime.Exit += (_, _) => { if (_saveTimer.IsEnabled) Save(); };
        Load();
    }

    // =====================================================
    // PHASES
    // =====================================================
    public FocusChannel Ch => Channels.CurrentChannel;

    /// <summary>The current channel's phase.</summary>
    public BracketPhase? CurrentPhase => Tournament.GetPhase(Ch.Phase);

    public List<BracketPhase> ProviderPhases() => [.. Tournament.Phases.Where(p => p.ProviderPhaseGroupId is not null)];

    public BracketPhase? ProviderPhase(JsonNode? id) =>
        ProviderPhases().FirstOrDefault(p => Json.PyText(p.ProviderPhaseGroupId) == Json.PyText(id));

    /// <summary>A new phase built here, from the local player list, shown on this channel.</summary>
    public BracketPhase NewPhase(string type = DoubleElimination, string? name = null)
    {
        var phase = new BracketPhase(Tournament.NewPhaseId(),
            name ?? string.Format(Tr.App("Phase {0}"), Tournament.Phases.Count + 1), type)
        {
            SeedSources = [.. RosterIds(Local).Select(p => (JsonObject?)new JsonObject { ["type"] = "player", ["player"] = p })],
        };
        phase.Generate(Tournament.SeedPlayers(phase));
        Tournament.AddPhase(phase);
        Ch.SetPhase(phase.Id);
        Changed();
        return phase;
    }

    public void RemovePhase(string id)
    {
        if (Tournament.GetPhase(id) is not { } phase) return;
        Tournament.RemovePhase(id);
        if (phase.ProviderPhaseGroupId is not null)
        {
            var key = Json.PyText(phase.ProviderPhaseGroupId);
            _rosters.Remove(key);
            _groupEntrants.Remove(key);
            _app.State.Unset(BracketExport.RosterPath(key));
        }
        Tournament.Resolve();
        if (Tournament.Phases.Count == 0) NewPhase();
        // Its channels show the first phase
        FixChannelPhases();
        Changed();
    }

    /// <summary>Channels showing a phase that isn't there show the first one.</summary>
    public void FixChannelPhases()
    {
        var ids = Tournament.Phases.Select(p => p.Id).ToList();
        foreach (var channel in Channels.All.ToList())
            if (channel.Phase is null || !ids.Contains(channel.Phase)) channel.SetPhase(ids.Count > 0 ? ids[0] : null);
    }

    /// <summary>The bracket was edited (in the view): results of this phase can be the seeds of another.</summary>
    public void Edited()
    {
        Tournament.Resolve();
        Changed();
    }

    public void ClearManualChanges()
    {
        CurrentPhase?.Bracket?.ClearOverrides();
        Changed();
    }

    /// <summary>Sends bracket.* again, saves soon and tells the panel.</summary>
    public void Changed(bool save = true)
    {
        using (_app.State.SaveBlock()) ExportBracketState();
        if (save)
        {
            _saveTimer.Stop();
            _saveTimer.Start();
        }
        Updated?.Invoke();
    }

    // =====================================================
    // SEEDS AND PROGRESSIONS
    // =====================================================
    /// <summary>{place: the name of the phase (and group) taking the phase's player going on in that place}.</summary>
    public Dictionary<int, string> ProgressionTargets(BracketPhase phase)
    {
        var targets = new Dictionary<int, string?>();
        foreach (var other in Tournament.Phases)
            foreach (var source in other.SeedSources)
                if ((string?)source?["type"] == "result" && Json.PyText(source["phase"]) == phase.Id && other.Name != "")
                    targets.TryAdd(SeedPerformance.ToInt(source["place"]) ?? 0, other.Name);
        // start.gg's phase groups: where each set's winner goes, by set
        if (phase.ProviderInfo["progressions"] is JsonObject { Count: > 0 } names && phase.Bracket is { } bracket)
        {
            var place = 0;
            foreach (var m in bracket.ProgressionMatches())
                targets.TryAdd(++place, names[m.ProviderId ?? ""] is { } n ? Json.PyText(n) : null);
        }
        return targets.Where(t => !string.IsNullOrEmpty(t.Value)).ToDictionary(t => t.Key, t => t.Value!);
    }

    // =====================================================
    // PLAYER LISTS
    // =====================================================
    // The phases built here share one, each start.gg phase group has its own
    public static string RosterKey(BracketPhase? phase) =>
        phase?.ProviderPhaseGroupId is { } id ? Json.PyText(id) : Local;

    public string CurrentRosterPath => BracketExport.RosterPath(RosterKey(CurrentPhase));

    public List<int> RosterIds(string? key = null) =>
        [.. Enumerable.Range(1, (_rosters.GetValueOrDefault(key ?? RosterKey(CurrentPhase)) ?? Roster(Local)).Slots.Count)];

    /// <summary>A player name in the current channel's player list.</summary>
    public string PlayerName(int player) => Export.TeamName(player, CurrentRosterPath);

    /// <summary>The player list of a key ("local", or a start.gg phase group's id), made the first
    /// time: the local one has 8 slots of one player, a phase group's the characters of the local one.</summary>
    public PlayerList Roster(string key)
    {
        if (_rosters.TryGetValue(key, out var roster)) return roster;
        roster = new PlayerList(_app, BracketExport.RosterPath(key));
        _rosters[key] = roster;
        if (key == Local)
        {
            roster.SetSlotNumber(8);
            roster.SetPlayersPerTeam(1);
            roster.SetCharactersPerPlayer(1);
        }
        else roster.SetCharactersPerPlayer(Roster(Local).CharactersPerPlayer);
        roster.Changed += PlayersChanged;
        roster.DataChanged += PlayersChanged;
        return roster;
    }

    /// <summary>The player lists, local first.</summary>
    public IEnumerable<(string Key, PlayerList List)> Rosters => _rosters.OrderBy(r => r.Key != Local).Select(r => (r.Key, r.Value));

    /// <summary>Players were edited: the bracket shows their names, once the edits are in.</summary>
    void PlayersChanged()
    {
        if (_playersPending || _loadingRoster) return;
        _playersPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _playersPending = false;
            Changed();
        });
    }

    /// <summary>
    /// Puts teams in a player list (bracket.rosters.&lt;key&gt;.slot.&lt;n&gt;), as start.gg's phase
    /// groups give them (or as saved): {"name", "players": [{"gamerTag", "prefix", "name",
    /// "country_code", "state_code", "pronoun", "mains"...}]}, with at least size slots. The
    /// player list loads them as the player list panel loads standings: what the player database
    /// has on them, their mains in the characters.
    /// </summary>
    public void WriteRoster(string key, IReadOnlyList<JsonNode?> teams, int? size = null)
    {
        var roster = Roster(key);
        _loadingRoster = true;
        try
        {
            using var _ = _app.State.SaveBlock();
            if (teams.Count > 0)
            {
                roster.LoadFromStandings(new JsonArray([.. teams.Select(t => t?.DeepClone())]), enrichBlocking: false);
                // A team has a player at least
                roster.SetPlayersPerTeam(Math.Max(1, teams.Max(t => (t?["players"] as JsonArray)?.Count ?? 0)));
            }
            roster.SetSlotNumber(Math.Max(size ?? teams.Count, teams.Count));
        }
        finally { _loadingRoster = false; }
        PlayersChanged();
    }

    /// <summary>A player list as it's saved: the teams WriteRoster takes back.</summary>
    public JsonArray RosterSnapshot(string key)
    {
        var roster = new JsonArray();
        for (var i = 1; i <= (_rosters.GetValueOrDefault(key)?.Slots.Count ?? 0); i++)
        {
            var slot = _app.State.Get($"{BracketExport.RosterPath(key)}.slot.{i}") as JsonObject ?? [];
            var players = new JsonArray();
            foreach (var (_, node) in slot["player"] as JsonObject ?? [])
            {
                var p = node as JsonObject ?? [];
                static JsonNode Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : "";
                players.Add(new JsonObject
                {
                    ["gamerTag"] = Text(p["name"]),
                    ["prefix"] = Text(p["team"]),
                    ["name"] = Text(p["real_name"]),
                    ["country_code"] = (p["country"] as JsonObject)?["code"]?.DeepClone(),
                    ["state_code"] = (p["state"] as JsonObject)?["code"]?.DeepClone(),
                    ["pronoun"] = Text(p["pronoun"]),
                });
            }
            roster.Add(new JsonObject { ["name"] = (string?)slot["name"] ?? "", ["players"] = players });
        }
        return roster;
    }

    /// <summary>The players of start.gg's phase groups whose mains came in after they were loaded:
    /// loaded again, with them.</summary>
    void ApplyFetchedMains()
    {
        if (_app.Tournament.Provider is not { } provider) return;
        foreach (var (id, entrants) in _groupEntrants)
        {
            if (!_rosters.TryGetValue(id, out var roster)) continue;
            var applied = _mainsApplied.TryGetValue(id, out var a) ? a : _mainsApplied[id] = [];
            var update = Enumerable.Range(0, Math.Min(entrants.Count, roster.Slots.Count)).Where(i => !applied.Contains(i)
                && (entrants[i]?["players"] as JsonArray ?? []).OfType<JsonObject>().Any(p => !Py.Truthy(p["mains"]) && provider.GetCachedMains(p) is not null)).ToList();
            if (update.Count == 0) continue;
            applied.UnionWith(update);
            _loadingRoster = true;
            try
            {
                using var _ = _app.State.SaveBlock();
                foreach (var i in update) roster.Slots[i].SetTeamData(entrants[i] as JsonObject, enrichBlocking: false);
            }
            finally { _loadingRoster = false; }
        }
        Changed();
    }

    /// <summary>A game was loaded: the local player list takes its team sizes, every list its characters.</summary>
    void SetDefaultsFromAssets()
    {
        var local = Roster(Local);
        local.SetDefaultsFromAssets();
        foreach (var (key, roster) in _rosters)
            if (key != Local && roster.CharactersPerPlayer != local.CharactersPerPlayer) roster.SetCharactersPerPlayer(local.CharactersPerPlayer);
    }

    /// <summary>Characters per player, for every player list.</summary>
    public void SetCharactersPerPlayer(int value)
    {
        foreach (var (_, roster) in _rosters) roster.SetCharactersPerPlayer(value);
    }

    /// <summary>bracket.players is the main channel's player list, for layouts reading it.</summary>
    void MirrorPlayers()
    {
        var players = _app.State.Get(BracketExport.RosterPath(RosterKey(Tournament.GetPhase(Channels.Main.Phase)))) ?? new JsonObject();
        if (!Json.SameValue(players, _app.State.Get("bracket.players") ?? new JsonObject())) _app.State.Set("bracket.players", players);
    }

    // =====================================================
    // EXPORTS
    // =====================================================
    JsonObject ChannelExport(BracketPhase? phase, int? limit, Dictionary<(string, int?, bool), (JsonObject Bracket, JsonObject? Placement)> cache, bool projected)
    {
        if (phase is null)
            return new()
            {
                ["bracket"] = new JsonObject(),
                ["phase"] = "",
                ["phaseGroup"] = "",
                ["phaseId"] = null,
                ["playersPath"] = BracketExport.RosterPath(),
                ["placement"] = null,
            };
        var path = BracketExport.RosterPath(RosterKey(phase));
        var key = (phase.Id, limit, projected);
        if (!cache.TryGetValue(key, out var export))
        {
            var bracket = phase.Bracket is { } b ? Export.ExportBracket(b, phase.Name, limit, path, ProgressionTargets(phase), projected) : [];
            cache[key] = export = (bracket, BracketPlacement.Place(bracket));
        }
        var provider = phase.ProviderPhaseGroupId is not null;
        var info = phase.ProviderInfo;
        static bool Truthy(JsonNode? n) => Py.Truthy(n);
        return new()
        {
            ["bracket"] = export.Bracket.DeepClone(),
            ["phase"] = provider && Truthy(info["phase"]) ? info["phase"]!.DeepClone() : phase.Name,
            ["phaseGroup"] = provider && Truthy(info["group"]) ? info["group"]!.DeepClone() : "",
            ["phaseId"] = phase.Id,
            ["playersPath"] = path,
            ["placement"] = export.Placement?.DeepClone(),
        };
    }

    void ExportBracketState()
    {
        var state = _app.State;
        var main = Channels.Main;
        state.Set("bracket.phases", new JsonArray([.. Tournament.Phases.Select(p => (JsonNode?)new JsonObject
        {
            ["id"] = p.Id,
            ["name"] = p.Name,
            ["type"] = p.Type,
            ["source"] = p.ProviderPhaseGroupId is not null ? "startgg" : "local",
            ["phaseGroupId"] = p.ProviderPhaseGroupId?.DeepClone(),
            ["channels"] = new JsonArray([.. Channels.ChannelsOn(p.Id).Select(n => (JsonNode?)n)]),
            ["current"] = p.Id == main.Phase,
        })]));

        var cache = new Dictionary<(string, int?, bool), (JsonObject, JsonObject?)>();
        var channels = new JsonObject();
        foreach (var c in Channels.All)
            channels[c.Name] = ChannelExport(Tournament.GetPhase(c.Phase), c.Limit, cache, c.Projected);
        state.Set("bracket.channels", channels);

        // The main channel's, as the layouts always had it
        var mainExport = channels[BracketFocus.MainChannel]!;
        state.Set("bracket.bracket", mainExport["bracket"]);
        state.Set("bracket.phase", mainExport["phase"]);
        state.Set("bracket.phaseGroup", mainExport["phaseGroup"]);
        MirrorPlayers();
        // What the bracket focus layout shows can change with the bracket
        Channels.Refresh();
    }

    // =====================================================
    // PROVIDER PHASES
    // =====================================================
    // start.gg: phase groups are loaded into the phases, each with its own player list. Loading
    // one again reloads it.
    public void UpdatePhases(JsonArray phases)
    {
        Sources = phases;
        SourcePhase = 0;
        SourceGroup = 0;
        SourcesChanged?.Invoke();
    }

    /// <summary>Picks a phase (from 1) and its group (from 0) to load, as the web dashboard does.</summary>
    public void SelectSource(int phase, int group)
    {
        (SourcePhase, SourceGroup) = (phase, group);
        SourcesChanged?.Invoke();
    }

    /// <summary>The groups of the phase picked in <see cref="Sources"/>.</summary>
    public List<JsonObject> SourceGroups() =>
        SourcePhase >= 1 && SourcePhase <= Sources.Count ? [.. (Sources[SourcePhase - 1]?["groups"] as JsonArray ?? []).OfType<JsonObject>()] : [];

    /// <summary>The provider can draw the group's bracket (start.gg's custom schedules can't be).</summary>
    public bool CanLoad(JsonObject? group) =>
        group is not null && _app.Tournament.Provider is { SupportsBrackets: true } && BracketTypes.Contains((string?)group["bracketType"]);

    /// <summary>Loads the picked phase group and shows it on this channel once it's in.</summary>
    public void LoadPhaseGroup()
    {
        var groups = SourceGroups();
        if (SourceGroup < 0 || SourceGroup >= groups.Count || _app.Tournament.Provider is null) return;
        var group = groups[SourceGroup];
        var phase = Sources[SourcePhase - 1] as JsonObject ?? [];
        var id = Json.PyText(group["id"]);
        SetPhaseGroupInfo(id, phase, group);
        _userLoad = id;
        _ = _app.Tournament.GetTournamentPhaseGroup(group["id"]!.DeepClone());
    }

    /// <summary>The names and bracket type of a phase group about to be loaded.</summary>
    public void SetPhaseGroupInfo(string id, JsonObject? phase, JsonObject group)
    {
        var groups = phase?["groups"] as JsonArray ?? [];
        _phaseGroupInfo[id] = new JsonObject
        {
            ["phase"] = (string?)phase?["name"] ?? "",
            ["group"] = groups.Count > 1 ? (string?)group["name"] ?? "" : "",
            ["bracketType"] = group["bracketType"]?.DeepClone(),
        };
    }

    public void UpdatePhaseGroup(JsonObject? data)
    {
        if (data is null || data.Count == 0) return;
        var id = Json.PyText(data["phaseGroupId"]);
        var entrants = data["entrants"] as JsonArray ?? [];
        if (entrants.Count == 0 || data["sets"] is not JsonArray { Count: > 0 } sets)
        {
            _app.Log.LogWarning("Phase group fetch looks partial (no entrants or no sets); bracket left as is");
            return;
        }

        var existing = ProviderPhase(id);
        var info = (JsonObject)(existing?.ProviderInfo ?? []).DeepClone();
        if (_phaseGroupInfo.TryGetValue(id, out var asked))
            foreach (var (key, value) in asked) info[key] = value?.DeepClone();
        info["progressions"] = data["progressions"] is JsonObject progressions ? progressions.DeepClone() : new JsonObject();
        Bracket bracket;
        try
        {
            var type = (string?)info["bracketType"] is { Length: > 0 } t ? t : existing?.Type ?? DoubleElimination;
            bracket = BracketGenerator.FromProviderSets(type, sets, entrants.Count, data["entrantIds"] as JsonArray,
                SeedPerformance.ToInt(data["progressionsOut"]) ?? 0);
        }
        catch (Exception e)
        {
            _app.Log.LogError(e, "Couldn't build the bracket from start.gg's sets");
            return;
        }
        // The same phase group again: keep the names typed in for its rounds
        if (existing?.Bracket is { } old) bracket.RoundNames = old.RoundNames;

        using (_app.State.SaveBlock())
        {
            _groupEntrants[id] = (JsonArray)entrants.DeepClone();
            _mainsApplied[id] = [];
            WriteRoster(id, [.. entrants]);
            var phase = existing;
            if (phase is not null) phase.Type = bracket.Type;
            else
            {
                var name = string.Join(" - ", new[] { (string?)info["phase"], (string?)info["group"] }.Where(n => !string.IsNullOrEmpty(n)));
                phase = new BracketPhase(Tournament.NewPhaseId(), name != "" ? name : Tr.App("start.gg"), bracket.Type) { ProviderPhaseGroupId = id };
                Tournament.AddPhase(phase);
            }
            phase.Bracket = bracket;
            phase.ProviderInfo = info;
            phase.SeedSources = [.. Enumerable.Range(1, entrants.Count).Select(p => (JsonObject?)new JsonObject { ["type"] = "player", ["player"] = p })];

            // Loaded from here: shown on this channel
            if (_userLoad == id)
            {
                _userLoad = null;
                if (Ch.Phase != phase.Id)
                {
                    Ch.SetPhase(phase.Id);
                    Changed();
                    return;
                }
            }
            Changed();
        }
    }

    // =====================================================
    // PROVIDER SETS
    // =====================================================
    /// <summary>Updates the set results of the loaded phase groups. What it did, for the web
    /// server's update-bracket-sets.</summary>
    public string RefreshSets()
    {
        if (ProviderPhases().Count == 0)
        {
            var groups = SourceGroups();
            if (SourceGroup < 0 || SourceGroup >= groups.Count || groups[SourceGroup]["id"] is null) return "NO_PHASE_GROUP";
            LoadPhaseGroup();
            return "RELOADING_PHASE_GROUP";
        }
        if (Fetching > 0) return "ALREADY_UPDATING";
        FetchSets();
        return "OK";
    }

    /// <summary>Fetches the results of every phase group loaded.</summary>
    public void FetchSets(Action? onFinished = null)
    {
        var ids = ProviderPhases().Select(p => p.ProviderPhaseGroupId!.DeepClone()).ToList();
        if (ids.Count == 0)
        {
            onFinished?.Invoke();
            return;
        }
        // Manual and automatic updates can't overlap
        Fetching = ids.Count;
        Updated?.Invoke();
        void Finished() => Dispatcher.UIThread.Post(() =>
        {
            if (--Fetching > 0) return;
            Updated?.Invoke();
            onFinished?.Invoke();
        });
        foreach (var id in ids) _ = _app.Tournament.GetTournamentPhaseGroupSets(id, Finished);
    }

    void AutoUpdateSets(Action done)
    {
        // Nothing to update without a phase group loaded, or while a manual update still runs
        if (ProviderPhases().Count == 0 || _app.Tournament.Provider is null || Fetching > 0) done();
        else FetchSets(done);
    }

    public bool AutoUpdate => _app.Settings.Get(AutoUpdateSetting, false);

    public void SetAutoUpdate(bool enabled)
    {
        if (enabled == AutoUpdate) return;
        _app.Settings.Set(AutoUpdateSetting, enabled);
        if (enabled) _app.Scheduler.Start(Job, runNow: true);
        else _app.Scheduler.Stop(Job);
        Updated?.Invoke();
    }

    public void ApplySetsUpdate(JsonObject update)
    {
        var id = update["phaseGroupId"];
        if (ProviderPhase(id) is not { Bracket: { } bracket }) return;
        if ((update["data"] as JsonObject)?["sets"] is not JsonArray { Count: > 0 } sets)
        {
            _app.Log.LogWarning("Got no sets for the phase group; bracket left as is");
            return;
        }
        try
        {
            if (!BracketGenerator.ApplyProviderUpdate(bracket, sets))
            {
                _app.Log.LogInformation("The phase group's sets changed since it was loaded; reloading it");
                _ = _app.Tournament.GetTournamentPhaseGroup(id!.DeepClone());
                return;
            }
            Changed();
        }
        catch (Exception e) { _app.Log.LogError(e, "Couldn't update the bracket's sets"); }
    }

    // =====================================================
    // SAVING
    // =====================================================
    // So a tournament run here survives a restart. The channels are saved in the settings.
    string FullSavePath => Path.Combine(_app.Root, SavePath);

    public void Save()
    {
        _saveTimer.Stop();
        try
        {
            var rosters = new JsonObject();
            foreach (var key in _rosters.Keys) rosters[key] = RosterSnapshot(key);
            var data = new JsonObject { ["tournament"] = Tournament.ToJson(), ["rosters"] = rosters };
            Directory.CreateDirectory(Path.GetDirectoryName(FullSavePath)!);
            File.WriteAllText(FullSavePath + ".tmp", Json.Serialize(data));
            File.Move(FullSavePath + ".tmp", FullSavePath, overwrite: true);
        }
        catch (Exception e) { _app.Log.LogError(e, "Couldn't save the bracket"); }
    }

    void Load()
    {
        JsonObject? data = null;
        try
        {
            if (File.Exists(FullSavePath)) data = Json.ParseObject(File.ReadAllText(FullSavePath));
        }
        catch (Exception e) { _app.Log.LogError(e, "Couldn't read {Path}", SavePath); }

        using (_app.State.SaveBlock())
        {
            WriteRoster(Local, [], 8);
            if (data is { Count: > 0 })
            {
                try
                {
                    Tournament = BracketTournament.FromJson(data["tournament"] as JsonObject);
                    var rosters = data["rosters"] as JsonObject;
                    if (rosters is null)
                    {
                        // Saved before channels: one player list, the loaded phase group's if
                        // there was one, and the phase shown
                        var group = data["loadedPhaseGroupId"];
                        var key = Py.Truthy(group) && ProviderPhase(group) is not null ? Json.PyText(group) : Local;
                        rosters = new JsonObject { [key] = data["roster"]?.DeepClone() ?? new JsonArray() };
                        if (Channels.Main.Phase is null && Py.Truthy(data["currentPhase"]))
                            Channels.Main.Phase = Json.PyText(data["currentPhase"]);
                    }
                    if (rosters[Local] is JsonArray { Count: > 0 } local) WriteRoster(Local, [.. local], Math.Max(2, local.Count));
                    foreach (var (key, roster) in rosters)
                        if (key != Local && ProviderPhase(key) is not null) WriteRoster(key, [.. roster as JsonArray ?? []]);
                }
                catch (Exception e)
                {
                    _app.Log.LogError(e, "Couldn't load the bracket");
                    Tournament = new BracketTournament();
                }
            }
            if (Tournament.Phases.Count == 0) NewPhase();
            FixChannelPhases();
            Changed(save: false);
        }
    }
}
