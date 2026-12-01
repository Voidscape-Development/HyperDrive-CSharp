using System.Text.Json.Nodes;
using Avalonia.Threading;
using HyperDrive.Core;
using HyperDrive.Core.Tournament;
using static HyperDrive.Core.Brackets.BracketFocus;

namespace HyperDrive.App.Panels;

/// <summary>
/// One bracket channel (BracketFocus.py's FocusChannel): the phase it shows, its top N, its focus
/// request, the tour's step and timers, and how the bracket panel's view was left on it. Layouts
/// pick their channel with ?channel=&lt;name&gt;; its bracket is bracket.channels.&lt;name&gt;
/// and what the bracket focus layout zooms to bracket.focus.&lt;name&gt;.
/// </summary>
public sealed class FocusChannel
{
    /// <summary>How often the set on the followed scoreboard is checked.</summary>
    public static readonly TimeSpan FollowInterval = TimeSpan.FromSeconds(1);

    readonly BracketChannels _owner;
    readonly DispatcherTimer _tour = new();
    readonly DispatcherTimer _follow = new() { Interval = FollowInterval };

    internal FocusChannel(BracketChannels owner, string name, JsonNode? request = null, JsonNode? phase = null, JsonNode? limit = null)
    {
        _owner = owner;
        Name = name;
        Request = NormalizeRequest(request);
        Phase = PhaseId(phase);
        Limit = NormalizeLimit(limit);
        _tour.Tick += (_, _) => NextTourStep();
        _follow.Tick += (_, _) => Refresh();
        StartTimers();
    }

    public string Name { get; internal set; }
    public JsonObject Request { get; private set; }
    /// <summary>Id of the phase shown (null: none yet).</summary>
    public string? Phase { get; internal set; }
    public int? Limit { get; private set; }
    /// <summary>Pending slots show who the seeding projects there.</summary>
    public bool Projected { get; internal set; }
    /// <summary>The panel's view of it (zoom, scroll and selection). Not saved.</summary>
    public object? ViewState { get; set; }
    public int Step { get; private set; }
    /// <summary>What's in focus, as sent to bracket.focus.&lt;name&gt;.</summary>
    public JsonObject? Focus { get; private set; }
    public string Mode => (string?)Request["mode"] ?? ModeAll;

    /// <summary>What's in focus changed.</summary>
    public event Action? Changed;

    static string? PhaseId(JsonNode? phase) => phase is null || Json.PyText(phase) == "" ? null : Json.PyText(phase);

    // =====================================================
    // PHASE AND SETTINGS
    // =====================================================
    public JsonObject Bracket() => _owner.State.Get($"bracket.channels.{Name}.bracket") as JsonObject ?? [];

    /// <summary>Shows another phase of the pool, by id.</summary>
    public void SetPhase(JsonNode? phase)
    {
        var id = PhaseId(phase);
        if (id == Phase) return;
        Phase = id;
        // Sets, rounds and players picked are the old bracket's
        if (Mode is ModeSets or ModeRounds or ModePlayer) Request = new() { ["mode"] = ModeAll };
        Step = 0;
        ViewState = null;
        StartTimers();
        SettingsChanged();
    }

    public void SetLimit(JsonNode? limit)
    {
        var value = NormalizeLimit(limit);
        if (value == Limit) return;
        Limit = value;
        SettingsChanged();
    }

    public void SetProjected(bool projected)
    {
        if (projected == Projected) return;
        Projected = projected;
        SettingsChanged();
    }

    void SettingsChanged()
    {
        _owner.Save();
        _owner.RaiseSettingsChanged(Name);
        Refresh(force: true);
    }

    // =====================================================
    // FOCUS MODES
    // =====================================================
    public void Set(JsonNode? request)
    {
        var r = NormalizeRequest(request);
        if ((string?)r["mode"] != Mode || Mode != ModeTour) Step = 0;
        Request = r;
        _owner.Save();
        StartTimers();
        Refresh();
    }

    public void ShowAll() => Set(new JsonObject { ["mode"] = ModeAll });

    /// <summary>Sets and whole rounds picked by hand: the sets mode, even with only rounds, so
    /// it's told apart from round mode.</summary>
    public void FocusSets(IEnumerable<string>? ids, IEnumerable<string>? rounds = null)
    {
        List<string> s = [.. ids ?? []], r = [.. rounds ?? []];
        if (s.Count == 0 && r.Count == 0) ShowAll();
        else Set(new JsonObject { ["mode"] = ModeSets, ["sets"] = Array(s), ["rounds"] = Array(r) });
    }

    public void FocusRounds(IEnumerable<string>? keys)
    {
        List<string> k = [.. keys ?? []];
        Set(k.Count > 0 ? new JsonObject { ["mode"] = ModeRounds, ["rounds"] = Array(k) } : new JsonObject { ["mode"] = ModeAll });
    }

    /// <summary>The winners side (with the grand final) or the losers side.</summary>
    public void FocusSide(string side) => Set(new JsonObject { ["mode"] = ModeSide, ["side"] = side });

    public void FocusPlayer(int? player) =>
        Set(player is > 0 ? new JsonObject { ["mode"] = ModePlayer, ["player"] = player } : new JsonObject { ["mode"] = ModeAll });

    public void Follow(int scoreboard = 1) => Set(new JsonObject { ["mode"] = ModeFollow, ["scoreboard"] = scoreboard });

    public void Tour(int? interval = null) => Set(new JsonObject
    {
        ["mode"] = ModeTour,
        ["interval"] = interval ?? SeedPerformance.ToInt(Request["interval"]) ?? _owner.Settings.Get("bracket_focus_tour_interval", DefaultInterval),
    });

    /// <summary>Follow or tour on, or back to the whole bracket when it's on.</summary>
    public void Toggle(string mode)
    {
        if (Mode == mode) ShowAll();
        else if (mode == ModeFollow) Follow(SeedPerformance.ToInt(Request["scoreboard"]) ?? 1);
        else if (mode == ModeTour) Tour();
    }

    static JsonArray Array(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode?)i)]);

    // =====================================================
    // ROUNDS AND TOUR STEPS
    // =====================================================
    /// <summary>The next (or previous) round. In a tour, its next step.</summary>
    public void MoveRound(int offset)
    {
        if (Mode == ModeTour)
        {
            NextTourStep(offset);
            _tour.Stop();
            _tour.Start();
            return;
        }
        Set(NextRound(Bracket(), Focus, offset));
    }

    public void NextTourStep(int offset = 1)
    {
        Step += offset;
        Refresh();
    }

    void StartTimers()
    {
        if (Mode == ModeTour)
        {
            var interval = SeedPerformance.ToInt(Request["interval"]) ?? DefaultInterval;
            _tour.Interval = TimeSpan.FromSeconds(interval);
            _owner.Settings.Set("bracket_focus_tour_interval", interval);
            _tour.Start();
        }
        else _tour.Stop();
        if (Mode == ModeFollow) _follow.Start();
        else _follow.Stop();
    }

    public void Stop()
    {
        _tour.Stop();
        _follow.Stop();
    }

    // =====================================================
    // REFRESHING
    // =====================================================
    /// <summary>Works out the focus again (the bracket, the scoreboard or the tour's step
    /// changed) and sends it to the layouts if it changed.</summary>
    public void Refresh(bool force = false)
    {
        var bracket = Bracket();
        var score = Mode == ModeFollow ? _owner.State.Get($"score.{SeedPerformance.ToInt(Request["scoreboard"]) ?? 1}") ?? new JsonObject() : null;
        var focus = Resolve(bracket, Request, score, Step, _owner.SideNames());
        if ((string?)focus["mode"] == ModeTour) Step = SeedPerformance.ToInt(focus["step"]) ?? 0;
        focus["phase"] = Phase;
        focus["projected"] = Projected;
        if (!force && Json.SameValue(focus, Focus)) return;
        Focus = focus;
        _owner.State.Set($"bracket.focus.{Name}", focus);
        Changed?.Invoke();
    }
}

/// <summary>
/// The bracket channels (BracketFocus.py), and the one the bracket panel shows. Each shows a phase
/// of the bracket's pool with its own top N and focus; channels on the same phase share its data.
/// Saved in the settings (bracket_focus_channels, bracket_focus_current).
/// </summary>
public sealed class BracketChannels
{
    internal StateManager State { get; }
    internal SettingsManager Settings { get; }
    readonly List<FocusChannel> _channels = [];

    /// <summary>A channel's focus changed (its name).</summary>
    public event Action<string>? Changed;
    /// <summary>Channels were added, removed or renamed, or another one was picked.</summary>
    public event Action? ChannelsChanged;
    /// <summary>A channel's phase, top N or projection changed (its name): its bracket is sent again.</summary>
    public event Action<string>? SettingsChanged;

    public BracketChannels(StateManager state, SettingsManager settings)
    {
        State = state;
        Settings = settings;
        if (settings.Get("bracket_focus_channels") is JsonObject saved)
            foreach (var (key, value) in saved)
            {
                var name = NormalizeChannelName(key);
                var data = value as JsonObject ?? [];
                if (name == "" || Channel(name) is not null) continue;
                Add(name, data, data["phase"], data["limit"]).Projected = BracketMatchTruthy(data["projected"]);
            }
        if (Channel(MainChannel) is null) _channels.Insert(0, Make(MainChannel));
        var current = settings.Get("bracket_focus_current", MainChannel);
        Current = Channel(current) is not null ? current : MainChannel;
    }

    static bool BracketMatchTruthy(JsonNode? node) => Py.Truthy(node);

    /// <summary>The side mode's sides' names, for its label on stream.</summary>
    public Dictionary<string, string> SideNames() => new()
    {
        [SideWinners] = Tr.App("Winners Side"),
        [SideLosers] = Tr.App("Losers Side"),
    };

    // =====================================================
    // CHANNELS
    // =====================================================
    public IReadOnlyList<FocusChannel> All => _channels;
    public IEnumerable<string> Names => _channels.Select(c => c.Name);
    /// <summary>The name of the channel the panel shows.</summary>
    public string Current { get; private set; }

    FocusChannel Make(string name, JsonNode? request = null, JsonNode? phase = null, JsonNode? limit = null)
    {
        var channel = new FocusChannel(this, name, request, phase, limit);
        channel.Changed += () => Changed?.Invoke(channel.Name);
        return channel;
    }

    FocusChannel Add(string name, JsonNode? request = null, JsonNode? phase = null, JsonNode? limit = null)
    {
        var channel = Make(name, request, phase, limit);
        _channels.Add(channel);
        return channel;
    }

    /// <summary>A channel by name (the current one without a name), or null.</summary>
    public FocusChannel? Channel(string? name = null)
    {
        if (string.IsNullOrEmpty(name)) return CurrentChannel;
        var normalized = NormalizeChannelName(name);
        return _channels.FirstOrDefault(c => c.Name == normalized);
    }

    public FocusChannel CurrentChannel => _channels.FirstOrDefault(c => c.Name == Current) ?? _channels.First(c => c.Name == MainChannel);
    public FocusChannel Main => _channels.First(c => c.Name == MainChannel);

    public void SetCurrent(string name)
    {
        if (Channel(name) is null || name == Current) return;
        Current = name;
        Save();
        ChannelsChanged?.Invoke();
    }

    /// <summary>Adds a channel showing the phase (the current channel's by default) and picks it.
    /// Its name, or null if the name can't be used.</summary>
    public string? AddChannel(string? name, string? phase = null)
    {
        name = NormalizeChannelName(name);
        if (name == "" || Taken(name)) return null;
        Add(name, phase: phase ?? CurrentChannel.Phase);
        Current = name;
        Save();
        ChannelsChanged?.Invoke();
        SettingsChanged?.Invoke(name);
        return name;
    }

    /// <summary>A channel has the name, give or take its case: "Main" would look like the main
    /// channel, which is shown as "Main".</summary>
    bool Taken(string name, string? besides = null) =>
        Names.Append(MainChannel).Any(n => n != besides && string.Equals(n, name, StringComparison.OrdinalIgnoreCase));

    public bool RemoveChannel(string name)
    {
        if (name == MainChannel || Channel(name) is not { } channel || channel.Name != name) return false;
        _channels.Remove(channel);
        channel.Stop();
        State.Unset($"bracket.focus.{name}");
        State.Unset($"bracket.channels.{name}");
        if (Current == name) Current = MainChannel;
        Save();
        ChannelsChanged?.Invoke();
        return true;
    }

    /// <summary>Renames a channel, keeping its phase and focus. The layouts showing it have to be
    /// changed to the new name.</summary>
    public string? RenameChannel(string name, string? newName)
    {
        var renamed = NormalizeChannelName(newName);
        if (name == MainChannel || _channels.FirstOrDefault(c => c.Name == name) is not { } channel || renamed == "") return null;
        if (Taken(renamed, besides: name)) return null;
        State.Unset($"bracket.focus.{name}");
        State.Unset($"bracket.channels.{name}");
        channel.Name = renamed;
        if (Current == name) Current = renamed;
        Save();
        ChannelsChanged?.Invoke();
        SettingsChanged?.Invoke(renamed);
        return renamed;
    }

    /// <summary>Names of the channels showing a phase.</summary>
    public List<string> ChannelsOn(string? phase) => [.. _channels.Where(c => c.Phase == phase).Select(c => c.Name)];

    public bool HasPhase(JsonNode? phase)
    {
        var id = phase is null ? "None" : Json.PyText(phase);
        return (State.Get("bracket.phases") as JsonArray ?? []).Any(p => Json.PyText(p?["id"]) == id);
    }

    public void Save()
    {
        var saved = new JsonObject();
        foreach (var c in _channels)
        {
            var data = (JsonObject)c.Request.DeepClone();
            data["phase"] = c.Phase;
            data["limit"] = c.Limit;
            data["projected"] = c.Projected;
            saved[c.Name] = data;
        }
        Settings.Set("bracket_focus_channels", saved);
        Settings.Set("bracket_focus_current", Current);
    }

    internal void RaiseSettingsChanged(string name) => SettingsChanged?.Invoke(name);

    // =====================================================
    // FOCUS STATE
    // =====================================================
    public void Refresh()
    {
        foreach (var channel in _channels.ToList()) channel.Refresh();
    }

    /// <summary>What's in focus on a channel and what can be picked, for the web page.</summary>
    public JsonObject StateOf(string? name = null)
    {
        var channel = Channel(name) ?? CurrentChannel;
        var bracket = channel.Bracket();
        var sets = bracket["sets"] as JsonObject ?? [];
        var players = new Dictionary<string, JsonObject>();
        foreach (var (_, set) in sets)
            foreach (var p in set?["players"] as JsonArray ?? [])
                if (BracketMatchTruthy(p?["id"]) && BracketMatchTruthy(p?["name"]))
                    players[Json.PyText(p!["id"])] = new JsonObject { ["id"] = p["id"]!.DeepClone(), ["name"] = p["name"]!.DeepClone(), ["seed"] = p["seed"]?.DeepClone() };
        return new JsonObject
        {
            ["channel"] = channel.Name,
            ["channels"] = new JsonArray([.. Names.Select(n => (JsonNode?)n)]),
            ["phase"] = channel.Phase,
            ["projected"] = channel.Projected,
            // The pool: [{value, label, section}], section "local" or "startgg"
            ["phases"] = new JsonArray([.. (State.Get("bracket.phases") as JsonArray ?? []).Select(p => (JsonNode?)new JsonObject
            {
                ["value"] = p?["id"]?.DeepClone(),
                ["label"] = BracketMatchTruthy(p?["name"]) ? p!["name"]!.DeepClone() : "",
                ["section"] = BracketMatchTruthy(p?["source"]) ? p!["source"]!.DeepClone() : "local",
            })]),
            ["focus"] = channel.Focus?.DeepClone() ?? Resolve(bracket, channel.Request, names: SideNames()),
            ["name"] = bracket["name"]?.DeepClone() ?? "",
            ["rounds"] = new JsonArray([.. Columns(bracket).Select(c => (JsonNode?)new JsonObject
            {
                ["key"] = c["key"]?.DeepClone(),
                ["name"] = c["name"]?.DeepClone(),
                ["sets"] = new JsonArray([.. (c["sets"] as JsonArray ?? []).Select(Json.PyText).Where(sets.ContainsKey).Select(id => (JsonNode?)new JsonObject
                {
                    ["id"] = id,
                    ["identifier"] = sets[id]!["identifier"]?.DeepClone(),
                    ["players"] = new JsonArray([.. (sets[id]!["players"] as JsonArray ?? []).Select(p => (JsonNode?)(BracketMatchTruthy(p?["name"]) ? p!["name"]!.DeepClone() : ""))]),
                    ["completed"] = sets[id]!["completed"]?.DeepClone(),
                })]),
            })]),
            ["players"] = new JsonArray([.. players.Values
                .OrderBy(p => SeedPerformance.ToInt(p["seed"]) is { } s and not 0 ? s : 9999).ThenBy(p => (string?)p["name"], StringComparer.Ordinal)
                .Select(p => (JsonNode?)p)]),
        };
    }
}

/// <summary>Python's bool() of a JSON value.</summary>
internal static class Py
{
    public static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.True => true,
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.False => false,
        JsonValue v when Json.Number(v) is { } n => n != 0,
        JsonValue v when v.TryGetValue(out string? s) => s != "",
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        _ => true,
    };
}
