using System.Text.Json.Nodes;
using Avalonia.Threading;
using HyperDrive.App.Panels;
using HyperDrive.Core;
using HyperDrive.Core.Tournament;
using HyperDrive.Server;

namespace HyperDrive.App.Web;

// The bracket's web actions (WebServerActions.py's BRACKET and BRACKET FOCUS)
public sealed partial class WebActions
{
    BracketManager Bracket => BracketManager.For(app);

    /// <summary>Loads the main channel's start.gg phase group again (the first one of the event
    /// when it shows none). Runs in a worker thread: the provider's requests take a while; only
    /// showing the result is done on the UI thread.</summary>
    public override object? UpdateBracket()
    {
        var provider = app.Tournament.Provider;
        if (provider is null) return new Reply("NO_TOURNAMENT", 409);
        var phaseName = app.State.Get("bracket.phase");
        var groupName = app.State.Get("bracket.phaseGroup");
        var phases = provider.GetTournamentPhases();

        JsonObject? selectedPhase = null, selectedGroup = null;
        if (phaseName is null || Json.PyText(phaseName) == "")
            // Retaining old functionality just in case someone needs it
            selectedGroup = (phases.FirstOrDefault()?["groups"] as JsonArray)?.FirstOrDefault() as JsonObject;
        else
        {
            selectedPhase = phases.OfType<JsonObject>().FirstOrDefault(p => Json.SameValue(p["name"], phaseName));
            if (selectedPhase is null) return "NO_PHASE_GROUP";
            var groups = (selectedPhase["groups"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            // Phases with only one group can end up with '' as the phase group
            selectedGroup = groups.Count == 1 ? groups[0] : groups.FirstOrDefault(g => Json.SameValue(g["name"], groupName));
        }
        if (selectedGroup?["id"] is not { } id) return "NO_PHASE_GROUP";

        var data = provider.GetTournamentPhaseGroup(id);
        // So the bracket knows which phase group (its names and bracket type, e.g. round robin) it's loading
        if (data.Count > 0) data["phaseGroupId"] = id.DeepClone();
        Dispatcher.UIThread.Post(() =>
        {
            if (data.Count > 0) Bracket.SetPhaseGroupInfo(Json.PyText(id), selectedPhase, selectedGroup);
            app.Tournament.PhaseGroupLoaded(data);
        });
        return "OK";
    }

    /// <summary>Only the set results of the loaded phase groups, without reloading their players.
    /// The sets are fetched in the background, so this returns once the update has started.</summary>
    public override object? UpdateBracketSets() => Bracket.RefreshSets();

    /// <summary>A focus channel's state, "main" by default.</summary>
    public override object? BracketFocus(JsonNode? channel)
    {
        var name = Name(channel);
        return Bracket.Channels.Channel(name) is null ? new Reply("NO_CHANNEL", 404) : Bracket.Channels.StateOf(name);
    }

    static string Name(JsonNode? channel) => channel is null || Json.PyText(channel) == "" ? Core.Brackets.BracketFocus.MainChannel : Json.PyText(channel);

    /// <summary>A focus request: {"move": 1} for the next round (-1: previous), {"phase": id} for
    /// the phase it shows, {"projected": true, false or "toggle"}, or a mode, for a channel
    /// ("channel" in the request, "main" by default).</summary>
    public override object? BracketFocusSet(JsonObject body, JsonNode? channel)
    {
        var channels = Bracket.Channels;
        var name = Name(channel is not null && Json.PyText(channel) != "" ? channel : body["channel"]);
        if (channels.Channel(name) is not { } target) return new Reply("NO_CHANNEL", 404);
        if (body.ContainsKey("phase"))
        {
            if (!channels.HasPhase(body["phase"])) return new Reply("NO_PHASE", 404);
            target.SetPhase(body["phase"]);
        }
        else if (body.ContainsKey("projected"))
        {
            var on = body["projected"];
            var text = on is null ? "" : Json.PyText(on);
            var toggle = text is "" or "toggle";
            target.SetProjected(toggle ? !target.Projected : text.ToLowerInvariant() is "1" or "true" or "on");
        }
        else if (body.ContainsKey("move"))
        {
            if (SeedPerformance.ToInt(body["move"]) is not { } move) return new Reply("BAD_MOVE", 400);
            target.MoveRound(move >= 0 ? 1 : -1);
        }
        else target.Set(body);
        return channels.StateOf(target.Name);
    }
}

// The bracket's dashboard actions (WebDashboard.py's Bracket), on the UI thread
public sealed partial class DashboardActions
{
    BracketManager Bracket => BracketManager.For(app);

    object? OnUi(Func<object?> fn) => app.Ui.Invoke(fn, ActionRegistry.GuiTimeout);

    public override object? BracketOptions() => OnUi(() =>
    {
        var bracket = Bracket;
        var scheduler = app.Scheduler;
        var hasJob = scheduler.HasJob(BracketManager.Job);
        return new JsonObject
        {
            ["channels"] = new JsonArray([.. bracket.Channels.All.Select(c => (JsonNode?)new JsonObject
            {
                ["name"] = c.Name, ["phase"] = c.Phase, ["limit"] = c.Limit, ["projected"] = c.Projected,
            })]),
            ["phases"] = new JsonArray([.. bracket.Tournament.Phases.Select(p => (JsonNode?)new JsonObject
            {
                ["id"] = p.Id, ["name"] = p.Name, ["type"] = p.Type, ["fromProvider"] = p.ProviderPhaseGroupId is not null,
            })]),
            ["sources"] = new JsonArray([.. bracket.Sources.Select((phase, i) => (JsonNode?)new JsonObject
            {
                ["index"] = i + 1,
                ["name"] = (string?)phase?["name"] ?? "",
                ["groups"] = new JsonArray([.. (phase?["groups"] as JsonArray ?? []).Select((group, g) => (JsonNode?)new JsonObject
                {
                    ["index"] = g, ["name"] = (string?)group?["name"] ?? "", ["bracketType"] = group?["bracketType"]?.DeepClone(),
                })]),
            })]),
            ["loaded"] = bracket.ProviderPhases().Count > 0,
            ["fetching"] = bracket.Fetching > 0,
            ["autoUpdate"] = new JsonObject
            {
                ["enabled"] = bracket.AutoUpdate,
                ["running"] = hasJob && scheduler.IsRunning(BracketManager.Job),
                ["remainingMs"] = hasJob ? scheduler.RemainingMs(BracketManager.Job) : null,
            },
        };
    });

    public override object? BracketSetChannel(string name, JsonObject body) => OnUi(() =>
    {
        var channels = Bracket.Channels;
        if (channels.Channel(name) is not { } channel || name == "") return new Reply("NO_CHANNEL", 404);
        if (body.ContainsKey("phase"))
        {
            if (!channels.HasPhase(body["phase"])) return new Reply("NO_PHASE", 404);
            channel.SetPhase(body["phase"]);
        }
        if (body.ContainsKey("limit")) channel.SetLimit(SeedPerformance.ToInt(body["limit"]) is > 0 and var limit ? limit : null);
        if (body.ContainsKey("projected")) channel.SetProjected(Py.Truthy(body["projected"]));
        return "OK";
    });

    public override object? BracketUpdateSets() => OnUi(() => Bracket.RefreshSets());

    public override object? BracketAutoUpdate(JsonNode? enabled) => OnUi(() =>
    {
        Bracket.SetAutoUpdate(Py.Truthy(enabled));
        return "OK";
    });

    /// <summary>Loads a phase group from start.gg into the current channel, like the source flyout's Load.</summary>
    public override object? BracketLoad(JsonNode? phase, JsonNode? group) => OnUi(() =>
    {
        var bracket = Bracket;
        if (app.Tournament.Provider is null) return new Reply("NO_TOURNAMENT", 409);
        if (SeedPerformance.ToInt(phase) is not { } phaseIndex || phaseIndex < 1 || phaseIndex > bracket.Sources.Count) return new Reply("NO_PHASE", 404);
        bracket.SelectSource(phaseIndex, 0);
        if (SeedPerformance.ToInt(group) is not { } groupIndex || groupIndex < 0 || groupIndex >= bracket.SourceGroups().Count) return new Reply("NO_PHASE_GROUP", 404);
        bracket.SelectSource(phaseIndex, groupIndex);
        bracket.LoadPhaseGroup();
        return "OK";
    });
}
