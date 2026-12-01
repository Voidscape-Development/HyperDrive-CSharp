using System.Text.Json.Nodes;
using HyperDrive.App.Services;
using HyperDrive.Core.Tournament;
using HyperDrive.Server;

namespace HyperDrive.App.Web;

/// <summary>
/// The web server's actions (WebServerActions.py). Each panel implements its own in a part of this
/// partial class (Panels/&lt;Panel&gt;/...WebActions.cs), overriding WebActionsBase; what's here
/// needs no panel: games, characters, the player database, the tournament, countries.
/// </summary>
public sealed partial class WebActions(AppServices app) : WebActionsBase
{
    readonly TournamentEventLookup _lookup = new(app.Root, http: app.Http, logger: app.Log);

    public override int ScoreboardCount => app.Scoreboards.Count;
    public override object? GetGames() => app.Games.GetGames();
    public override object? GetCurrentGame() => app.State.Get("game");
    public override object? GetMatchNames() => new JsonObject
    {
        ["match"] = new JsonObject(app.Locale.MatchNames.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
        ["phase"] = new JsonObject(app.Locale.PhaseNames.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
    };
    public override object? GetCharacters() => app.Games.GetCharacters();
    public override object? GetVariants() => app.Games.GetVariants();
    // A copy: worker threads add players while it's encoded
    public override object? GetPlayerDb() => app.Players.Snapshot();

    public override object? LoadTournament(JsonNode? url)
    {
        var text = url is null ? "" : Core.Json.PyText(url);
        if (text == "")
        {
            _ = app.Tournament.SetTournament(null);
            return "OK";
        }
        if (TournamentEventLookup.Parse(text) is { Kind: TournamentInput.TournamentKind })
            return "ERROR: This is a tournament, not an event. Get its events from /tournament-events and load one of their URLs";
        text = TournamentEventLookup.NormalizeEventURL(text);
        app.Settings.Set("TOURNAMENT_URL", text);
        _ = app.Tournament.SetTournament(text);
        return "OK";
    }

    /// <summary>A tournament's events, so a client can pick one for load_tournament.</summary>
    public override object? GetTournamentEvents(JsonNode? url)
    {
        var parsed = TournamentEventLookup.Parse(url is null ? null : Core.Json.PyText(url));
        if (parsed is null) return new JsonObject { ["error"] = "invalid_url", ["message"] = "Not a tournament or event URL" };
        if (parsed.Kind == TournamentInput.EventKind)
            return new JsonObject { ["error"] = "is_event", ["message"] = "This is already an event URL; load it with /set-tournament", ["url"] = parsed.Url };
        try { return _lookup.FetchTournamentEvents(parsed); }
        catch (TournamentLookupException e) { return new JsonObject { ["error"] = e.Code, ["message"] = e.Message }; }
    }

    /// <summary>{"codename", "mods_active"}: loads a game's assets and waits for them (202 if
    /// they take longer than 2 minutes).</summary>
    public override object? SetGame(JsonObject body)
    {
        var codename = body["codename"] is { } c ? Core.Json.PyText(c) : null;
        if (codename is null || !app.Games.Games.ContainsKey(codename)) return $"Could not find game {codename}";
        var loading = app.Games.LoadGameAssetsAsync(codename, Panels.Py.Truthy(body["mods_active"]), modsReloadMode: true);
        return loading.Wait(TimeSpan.FromMinutes(2)) ? "OK" : new Reply("LOADING", 202);
    }

    public override object? GetStates(JsonNode? countryCode) =>
        countryCode is null || Core.Json.PyText(countryCode) == "" ? new Reply("countryCode not specified", 400)
            : app.Countries.GetStates(Core.Json.PyText(countryCode));
}

/// <summary>The web dashboard's actions (WebDashboard.py's DashboardActions), each panel's in its
/// own part, like <see cref="WebActions"/>.</summary>
public sealed partial class DashboardActions(AppServices app) : DashboardActionsBase
{
    readonly TournamentEventLookup _lookup = new(app.Root, http: app.Http, logger: app.Log);

    public override object? ScoreboardAmount(int change)
    {
        app.Scoreboards.SetAmount(app.Scoreboards.Count + change);
        return new JsonObject { ["amount"] = app.Scoreboards.Count };
    }

    public override object? ScoreboardName(string number, JsonNode? name) =>
        int.TryParse(number, out var n) && app.Scoreboards.SetName(n, name is null ? "" : Core.Json.PyText(name)) ? "OK" : new Reply("NO_SCOREBOARD", 404);

    /// <summary>The theme's colors, so the dashboard looks like the program before it's unlocked.</summary>
    public override object? Theme()
    {
        var theme = Theming.Theme.Current(app.Settings);
        return new JsonObject
        {
            ["dark"] = Theming.Theme.IsDark(theme), ["radius"] = theme.Radius,
            ["colors"] = new JsonObject(Theming.Theme.Colors(theme).Select(p => KeyValuePair.Create(p.Key, (JsonNode?)Theming.Theme.Hex(p.Value)))),
        };
    }

    /// <summary>What the dashboard's sidebar and pages show besides the program state.</summary>
    public override object? Status()
    {
        var provider = app.Tournament.Provider;
        JsonObject Job(string name) => !app.Scheduler.HasJob(name)
            ? new() { ["enabled"] = false, ["running"] = false, ["remainingMs"] = null }
            : new() { ["enabled"] = app.Scheduler.IsEnabled(name), ["running"] = app.Scheduler.IsRunning(name), ["remainingMs"] = app.Scheduler.RemainingMs(name) };
        var completed = Job(TournamentDataManager.CompletedSetsJob);
        completed["supported"] = provider is { SupportsCompletedSets: true };
        completed["autoPull"] = app.Settings.Get("general.completed_sets_auto_pull", false);
        return new JsonObject
        {
            ["tournament"] = new JsonObject
            {
                ["loaded"] = provider is not null, ["url"] = provider?.Url, ["host"] = provider?.Host, ["provider"] = provider?.Name,
            },
            ["completedSets"] = completed,
            ["scoreboards"] = new JsonArray([.. app.Scoreboards.Numbers.Select(n => (JsonNode)new JsonObject { ["number"] = n, ["name"] = app.Scoreboards.Name(n) })]),
            ["pinSet"] = app.Settings.Get("general.dashboard_pin") is { } pin && Core.Json.PyText(pin).Trim() != "",
            ["reporting"] = new JsonObject { ["pending"] = app.Reporting.PendingCount() },
        };
    }

    /// <summary>A tournament's events, from its link or an event's (the loaded event's without one).</summary>
    public override object? TournamentEvents(string? url)
    {
        if (string.IsNullOrEmpty(url)) url = app.Tournament.Provider?.Url ?? app.Settings.Get<string?>("TOURNAMENT_URL", null);
        if (TournamentEventLookup.ParseLink(url) is not { } parsed)
            return new JsonObject { ["error"] = "invalid_url", ["message"] = "Not a tournament or event link" };
        try
        {
            var result = _lookup.FetchTournamentEvents(parsed);
            result["selectedEventUrl"] = parsed.EventUrl;
            return result;
        }
        catch (TournamentLookupException e) { return new JsonObject { ["error"] = e.Code, ["message"] = e.Message }; }
    }

    public override object? CompletedSetsAuto(JsonNode? enabled)
    {
        app.Tournament.SetCompletedSetsAutoPull(Panels.Py.Truthy(enabled));
        return "OK";
    }

    public override object? CompletedSetsPull()
    {
        if (!app.Tournament.CompletedSetsSupported) return new Reply("NO_TOURNAMENT", 409);
        app.Scheduler.TriggerNow(TournamentDataManager.CompletedSetsJob);
        return "OK";
    }

    public override object? UnloadTournament()
    {
        _ = app.Tournament.SetTournament(null);
        return "OK";
    }

    public override object? RepullEntrants()
    {
        if (app.Tournament.Provider is null) return new Reply("NO_TOURNAMENT", 409);
        _ = app.Tournament.LoadEntrants();
        return "OK";
    }
}
