using System.Text.Json.Nodes;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.Core;
using HyperDrive.Core.Tournament;
using Microsoft.Extensions.Logging;

namespace HyperDrive.App.Panels;

/// <summary>
/// The stream queue (StreamQueueWidget.py without its widgets): a queue per stream of the sets it
/// will show next, from start.gg and edited here, updated on the scheduler, saved in the settings
/// and exported to the state's stream_queue. Each stream can be linked to a scoreboard, which then
/// gets the stream's next set once its set is over (see the "after a set" option). Made once, with
/// the program; the panel and the web actions use it. Used on the UI thread.
/// </summary>
public sealed class StreamQueueController
{
    public const string JobName = StreamQueueRefresh.JobName;
    public const int MaxIntervalSecs = 600;

    readonly AppServices _app;
    readonly StartGGReporter _reporter;

    public StreamQueueModel Model { get; }
    /// <summary>Updates the queues from start.gg; made again for each event.</summary>
    public StreamQueueRefresh Updater { get; private set; }
    /// <summary>start.gg's streams and stations, with their ids: {"streams", "stations"}.</summary>
    public JsonObject StreamsStations { get; private set; } = [];

    /// <summary>The streams or their queues changed: the tabs are updated.</summary>
    public event Action? Changed;
    /// <summary>The status (last update, updating, failed) changed. Raised on any thread.</summary>
    public event Action? StatusChanged;
    /// <summary>An option changed (here, or from the dashboard): the panel's controls follow.</summary>
    public event Action? OptionsChanged;

    /// <summary>Asks the user a yes/no question (title, text), for the "ask" option. Set by the
    /// panel; without one, nothing is loaded when asking.</summary>
    public Func<string, string, Task<bool>>? Confirm { get; set; }

    public StreamQueueController(AppServices app)
    {
        _app = app;
        _reporter = new StartGGReporter(app.Settings, app.Http, logger: app.Log);
        Model = StreamQueueModel.FromJson(app.Settings.Get("stream_queue") as JsonObject);
        Updater = MakeUpdater();

        // The job runs on the UI thread, where the model is used
        app.Scheduler.Register(JobName, done => Dispatcher.UIThread.Post(() => _ = Updater.Run(done)),
            Interval * 1000, StreamQueueRefresh.MinIntervalSecs * 1000);
        app.Scheduler.Tick += () => StatusChanged?.Invoke();
        app.Scheduler.JobStateChanged += name =>
        {
            if (name == JobName) StatusChanged?.Invoke();
        };
        app.Tournament.TournamentChanged += () => Dispatcher.UIThread.Post(TournamentChanged);
        app.Scoreboards.Added += ScoreboardAdded;
        app.Scoreboards.Removed += ScoreboardRemoved;
        app.Scoreboards.NamesChanged += () => Changed?.Invoke();
        foreach (var n in app.Scoreboards.Numbers) ScoreboardAdded(n);
        Export();
    }

    StreamQueueRefresh MakeUpdater()
    {
        var updater = new StreamQueueRefresh(Model, _app.Tournament, _app.Log);
        updater.Updated += () => Update(save: false);
        updater.Failed += () =>
        {
            StatusChanged?.Invoke();
            Export();
        };
        return updater;
    }

    // =====================================================
    // OPTIONS
    // =====================================================
    public bool AutoRefresh => _app.Settings.Get("stream_queue_options.auto_refresh", true);
    public int Interval => Math.Clamp(_app.Settings.Get("stream_queue_options.interval", StreamQueueRefresh.DefaultIntervalSecs),
        StreamQueueRefresh.MinIntervalSecs, MaxIntervalSecs);

    public void SetAutoRefresh(bool on)
    {
        _app.Settings.Set("stream_queue_options.auto_refresh", on);
        TournamentChanged();
        OptionsChanged?.Invoke();
    }

    public void SetInterval(int seconds)
    {
        seconds = Math.Clamp(seconds, StreamQueueRefresh.MinIntervalSecs, MaxIntervalSecs);
        _app.Settings.Set("stream_queue_options.interval", seconds);
        _app.Scheduler.SetInterval(JobName, seconds * 1000);
        OptionsChanged?.Invoke();
    }

    public void SetAutoAdd(bool on)
    {
        Model.AutoAddStreams = on;
        if (on)
            Model.SetProviderQueues(new JsonObject(Model.ProviderQueues.Select(p =>
                KeyValuePair.Create(p.Key, (JsonNode?)new JsonArray([.. p.Value.Select(s => s.DeepClone())])))));
        Update();
        OptionsChanged?.Invoke();
    }

    public void SetAfterSet(string afterSet)
    {
        if (afterSet is not (StreamQueueModel.AfterSetNothing or StreamQueueModel.AfterSetAsk or StreamQueueModel.AfterSetLoadNext)) return;
        Model.AfterSet = afterSet;
        Update();
        OptionsChanged?.Invoke();
    }

    // =====================================================
    // UPDATING FROM START.GG
    // =====================================================
    void TournamentChanged()
    {
        // Nothing of the last event's: how long its sets took, its streams, why it failed
        Updater = MakeUpdater();
        StreamsStations = [];
        LoadStreamsStations();
        if (_app.Tournament.Provider is not null && AutoRefresh) _app.Scheduler.Start(JobName, runNow: true);
        else _app.Scheduler.Stop(JobName);
        StatusChanged?.Invoke();
    }

    /// <summary>Updates the queues now.</summary>
    public void Refresh()
    {
        if (_app.Tournament.Provider is null) return;
        _app.Scheduler.TriggerNow(JobName);
    }

    /// <summary>"Updated 5s ago · Updating...", and why the last update failed (or null).</summary>
    public (string Text, string? Error) Status()
    {
        List<string> parts = [];
        if (Model.LastUpdated is { } updated)
            parts.Add(string.Format(Tr.App("Updated {0}s ago"), (int)(Model.Clock() - updated)));
        if (Updater.LastError is not null) parts.Add(Tr.App("Couldn't update"));
        if (_app.Scheduler.HasJob(JobName) && _app.Scheduler.IsRunning(JobName)) parts.Add(Tr.App("Updating..."));
        return (string.Join(" · ", parts), Updater.LastError);
    }

    // =====================================================
    // START.GG STREAMS AND STATIONS
    // =====================================================
    public void LoadStreamsStations()
    {
        var provider = _app.Tournament.Provider;
        if (provider is null) return;
        _ = _app.Tournament.Run((_, cancel) => provider.GetStreamsAndStations(cancel), result =>
        {
            if (ReferenceEquals(provider, _app.Tournament.Provider)) StreamsStations = result ?? [];
        }, key: "streams_stations");
    }

    /// <summary>start.gg's stream with that name, {"id", "name"}, or null.</summary>
    public JsonObject? StartggStream(string name) => (StreamsStations["streams"] as JsonArray ?? []).OfType<JsonObject>()
        .FirstOrDefault(s => string.Equals(Json.PyText(s["name"]), name, StringComparison.OrdinalIgnoreCase));

    public IEnumerable<JsonObject> StartggStations => (StreamsStations["stations"] as JsonArray ?? []).OfType<JsonObject>();

    /// <summary>Whether start.gg's actions (calling a set, assigning it) can be run for the loaded event.</summary>
    public bool SupportsSetActions => _app.Tournament.Provider is { SupportsSetActions: true };

    /// <summary>Calls a set, or assigns it to a stream or a station, on start.gg (with the API
    /// token of Settings > API Keys). Null once done, or what went wrong, for the user.</summary>
    public async Task<string?> RunStartggAction(string kind, string setId, JsonObject? variables = null)
    {
        if (!_reporter.HasToken())
            return Tr.App("Set a start.gg API token in Settings > API Keys first, from an account that's an admin of the tournament.");
        var (ok, message) = await _reporter.RunAction(kind, setId, variables);
        if (!ok) return string.Format(Tr.App("start.gg refused it: {0}"), message);
        // start.gg's queues changed
        Dispatcher.UIThread.Post(Refresh);
        return null;
    }

    // =====================================================
    // STREAMS
    // =====================================================
    public void AddStream(string name)
    {
        if (Model.AddStream(name) is null) return;
        Update();
    }

    public bool RemoveStream(string name)
    {
        if (Model.GetStream(name) is null) return false;
        Model.RemoveStream(name);
        Update();
        return true;
    }

    /// <summary>Links a stream to a scoreboard (null: none). A scoreboard shows one stream.</summary>
    public bool SetScoreboard(string name, int? number)
    {
        if (Model.GetStream(name) is not { } config) return false;
        foreach (var other in Model.Streams)
            if (other != config && number is not null && other.Scoreboard is not null && Json.PyText(other.Scoreboard) == number.ToString())
                other.Scoreboard = null;
        config.Scoreboard = number;
        Update();
        return true;
    }

    /// <summary>The scoreboard number a stream is linked to, or null.</summary>
    public static int? ScoreboardOf(StreamConfig config) => Json.Number(config.Scoreboard) is { } n ? (int)n : null;

    // =====================================================
    // SCOREBOARDS
    // =====================================================
    void ScoreboardAdded(int number)
    {
        if (_app.Scoreboards.Get(number) is { } scoreboard)
        {
            scoreboard.SetFinished += setId => ScoreboardSetFinished(number, setId);
            scoreboard.NewSetLoaded += () => Dispatcher.UIThread.Post(Export);
        }
        Changed?.Invoke();
    }

    void ScoreboardRemoved(int number)
    {
        foreach (var config in Model.Streams)
            if (config.Scoreboard is not null && Json.PyText(config.Scoreboard) == number.ToString()) config.Scoreboard = null;
        Update();
    }

    /// <summary>The set id on each linked stream's scoreboard.</summary>
    public Dictionary<string, JsonNode?> OnStream()
    {
        var result = new Dictionary<string, JsonNode?>();
        foreach (var config in Model.Streams)
            if (config.Scoreboard is not null && _app.State.Get($"score.{Json.PyText(config.Scoreboard)}.set_id") is { } setId)
                result[config.Name] = setId;
        return result;
    }

    /// <summary>Loads a queue's set into a scoreboard: a start.gg set is loaded and followed, one
    /// typed in by hand only gets its names.</summary>
    public void LoadEntry(QueueEntry entry, int number)
    {
        if (_app.Scoreboards.Get(number) is not { } scoreboard) return;
        var data = entry.Set;
        if (data["id"] is { } id && entry.Source != StreamQueueModel.SourceCustom)
            scoreboard.NewSetSelected(new JsonObject { ["id"] = id.DeepClone(), ["auto_update"] = "set" });
        else
        {
            scoreboard.StopAutoUpdate(clearVariables: true);
            scoreboard.CommandClearAll();
            scoreboard.ClearScore();
            var t = 0;
            foreach (var key in new[] { "1", "2" })
            {
                t++;
                var p = 0;
                foreach (var (_, player) in JsonPath.Get(data, $"team.{key}.player") as JsonObject ?? [])
                    scoreboard.ChangeSetData(new JsonObject
                    {
                        ["team"] = t, ["player"] = ++p,
                        ["data"] = new JsonObject { ["gamerTag"] = Json.PyText(player?["name"] ?? "") },
                    });
            }
            if (Truthy(data["match"])) scoreboard.ChangeSetData(new JsonObject { ["round_name"] = data["match"]!.DeepClone() });
        }
        Dispatcher.UIThread.Post(Export);
    }

    /// <summary>Loads the stream's next set into its scoreboard, asking first with ask.</summary>
    public async Task LoadNext(string name, bool ask = false)
    {
        if (Model.GetStream(name) is not { } config || ScoreboardOf(config) is not { } number) return;
        var current = _app.State.Get($"score.{number}.set_id");
        if (Model.NextEntry(name, current) is not { } entry) return;
        if (ask && (Confirm is null || !await Confirm(Tr.App("Next set"),
                string.Format(Tr.App("Load {0} into {1}?"), SetTitle(entry.Set), _app.Scoreboards.Name(number)))))
            return;
        LoadEntry(entry, number);
    }

    /// <summary>The set on a scoreboard is over (reported here or on start.gg).</summary>
    public void ScoreboardSetFinished(int number, JsonNode? setId)
    {
        Model.SetFinished(setId);
        var config = Model.StreamOfScoreboard(number);
        Update();
        if (config is null) return;
        if (Model.AfterSet == StreamQueueModel.AfterSetLoadNext) _ = LoadNext(config.Name);
        // Not from inside the event that reported it
        else if (Model.AfterSet == StreamQueueModel.AfterSetAsk) Dispatcher.UIThread.Post(() => _ = LoadNext(config.Name, ask: true));
    }

    // =====================================================
    // SAVING AND EXPORT
    // =====================================================
    /// <summary>Something changed: saved (with save), shown and exported.</summary>
    public void Update(bool save = true)
    {
        if (save) _app.Settings.Set("stream_queue", Model.ToJson());
        Changed?.Invoke();
        Export();
    }

    public void Export()
    {
        try
        {
            var data = Model.Export(OnStream(), Updater.Durations);
            data["currentStream"] = _app.Settings.Get("twitch_username");
            // The last update failed: the queues are the last ones loaded
            data["stale"] = Updater.LastError is not null;
            _app.State.Set("stream_queue", data);
        }
        catch (Exception e) { _app.Log.LogError(e, "Stream queue export"); }
    }

    // =====================================================
    // TEXT
    // =====================================================
    /// <summary>"Team A vs Team B" for a queue entry's set.</summary>
    public static string SetTitle(JsonObject? data)
    {
        var names = new List<string>();
        foreach (var key in new[] { "1", "2" })
        {
            var team = JsonPath.Get(data, $"team.{key}") as JsonObject ?? [];
            var name = Truthy(team["teamName"]) ? Json.PyText(team["teamName"]) : string.Join(" / ",
                (team["player"] as JsonObject ?? []).Select(p => p.Value?["mergedName"] is { } m && Truthy(m) ? Json.PyText(m)
                    : p.Value?["name"] is { } n && Truthy(n) ? Json.PyText(n) : "").Where(n => n != ""));
            names.Add(name != "" ? name : Tr.App("TBD"));
        }
        return string.Format(Tr.App("{0} vs {1}"), names[0], names[1]);
    }

    public static string StateText(JsonObject? data) => Json.Number(data?["state"]) switch
    {
        2 => Tr.App("In progress"),
        6 => Tr.App("Called"),
        StreamQueueModel.StateCompleted => Tr.App("Finished"),
        _ => "",
    };

    public static string EtaText(long? eta, long? minutes) => eta is null ? ""
        : minutes == 0 ? Tr.App("Now")
        : string.Format(Tr.App("~{0} min ({1})"), minutes, DateTimeOffset.FromUnixTimeSeconds(eta.Value).ToLocalTime().ToString("HH:mm"));

    /// <summary>Python's bool() of a name or a number.</summary>
    static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String => v.GetValue<string>() != "",
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.False => false,
        JsonValue v when Json.Number(v) is { } n => n != 0,
        _ => true,
    };
}
