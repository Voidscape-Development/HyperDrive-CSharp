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

    public override object? GetStates(JsonNode? countryCode) =>
        countryCode is null || Core.Json.PyText(countryCode) == "" ? new Reply("countryCode not specified", 400)
            : app.Countries.GetStates(Core.Json.PyText(countryCode));
}

/// <summary>The web dashboard's actions (WebDashboard.py's DashboardActions), each panel's in its
/// own part, like <see cref="WebActions"/>.</summary>
public sealed partial class DashboardActions(AppServices app) : DashboardActionsBase
{
    public override object? ScoreboardAmount(int change)
    {
        app.Scoreboards.SetAmount(app.Scoreboards.Count + change);
        return new JsonObject { ["amount"] = app.Scoreboards.Count };
    }

    public override object? ScoreboardName(string number, JsonNode? name) =>
        int.TryParse(number, out var n) && app.Scoreboards.SetName(n, name is null ? "" : Core.Json.PyText(name)) ? "OK" : new Reply("NO_SCOREBOARD", 404);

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
