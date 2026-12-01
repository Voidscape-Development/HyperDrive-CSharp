using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HyperDrive.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace HyperDrive.Server;

/// <summary>The web dashboard's changes (WebDashboard.py's DashboardActions): what the browser needs
/// that isn't in the program state. Results follow <see cref="IWebActions"/>'s rules.</summary>
public interface IDashboardActions
{
    object? Theme();
    object? Status();
    object? TournamentEvents(string? url);
    object? UnloadTournament();
    object? RepullEntrants();
    object? CompletedSetsAuto(JsonNode? enabled);
    object? CompletedSetsPull();
    /// <summary>Adds (1) or removes (-1) a scoreboard.</summary>
    object? ScoreboardAmount(int change);
    object? ScoreboardName(string number, JsonNode? name);
    object? ScoreboardStopTracking(string number);
    object? DisplayAddGroup(JsonNode? name);
    object? DisplayRemoveGroup(string name);
    object? DisplayRefreshFolders();
    object? StreamQueueOptions();
    object? StreamQueueSetOptions(JsonObject body);
    object? StreamQueueRefresh();
    object? StreamQueueAddStream(JsonNode? name);
    object? StreamQueueRemoveStream(string name);
    object? StreamQueueSetScoreboard(string name, JsonNode? scoreboard);
    /// <summary>action with "_" for "-", as in the path</summary>
    object? StreamQueueEdit(string name, string action, JsonObject body);
    object? TournamentInfoSet(JsonObject body);
    object? TournamentInfoAction(string action);
    object? CommentaryOptions();
    object? CommentarySetOptions(JsonObject body);
    object? PlayerListOptions();
    object? PlayerListSetOptions(JsonObject body);
    object? PlayerListLoadStandings();
    object? PlayerListSetSlot(string number, JsonObject body);
    object? PlayerListSetPlayer(string number, string player, JsonObject body);
    object? PlayerListResults(string? mode);
    object? PlayerListSetResultsOptions(JsonObject body);
    object? TeamBattleOptions();
    object? TeamBattleSetOptions(JsonObject body);
    object? TeamBattleSetTeam(string team, JsonObject body);
    object? TeamBattleSetPlayer(string team, string player, JsonObject body);
    object? BracketOptions();
    object? BracketSetChannel(string name, JsonObject body);
    object? BracketUpdateSets();
    object? BracketAutoUpdate(JsonNode? enabled);
    object? BracketLoad(JsonNode? phase, JsonNode? group);
}

/// <summary>
/// A PIN that locks part of the web server (Settings > General for the dashboard). The browser
/// trades the PIN for a token, sent in a header with every request; the token changes with the PIN,
/// so changing it locks every browser out. Without a PIN, every request is let in.
/// </summary>
public sealed class PinGuard(SettingsManager settings, string setting, string salt, string header, string required)
{
    const int MaxAttempts = 5;
    static readonly TimeSpan Lockout = TimeSpan.FromSeconds(30);
    readonly Dictionary<string, (int Count, DateTime Last)> _failures = [];

    public string Pin => settings.Get(setting) is { } pin && pin.GetValueKind() != System.Text.Json.JsonValueKind.False
        ? Json.PyText(pin).Trim() : "";

    public string TokenFor(string pin) => Convert.ToBase64String(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(pin), Encoding.UTF8.GetBytes(salt)))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public bool Valid(string? token) => Pin is var pin && (pin == "" || (!string.IsNullOrEmpty(token)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(TokenFor(pin)))));

    public bool Valid(HttpContext context) => Valid(context.Request.Headers[header].FirstOrDefault());

    /// <summary>For the routes behind the PIN: 401 without a valid token.</summary>
    public IEndpointFilter Filter => new Required(this);

    sealed class Required(PinGuard guard) : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext ic, EndpointFilterDelegate next) =>
            guard.Valid(ic.HttpContext) ? await next(ic) : Results.Json(new { detail = guard.RequiredError }, statusCode: 401);
    }

    /// <summary>The 401's detail: PIN_REQUIRED or STATION_PIN_REQUIRED.</summary>
    public string RequiredError => required;

    /// <summary>Trades the PIN in the body for a token; wrong PINs make an address wait.</summary>
    public async Task<IResult> Unlock(HttpContext context, ILogger log)
    {
        var address = context.Connection.RemoteIpAddress?.ToString() ?? "?";
        lock (_failures)
            if (_failures.GetValueOrDefault(address) is { Count: >= MaxAttempts } f
                && Lockout - (DateTime.UtcNow - f.Last) is { TotalSeconds: > 0 } wait)
                return Results.Json(new { error = "TOO_MANY_ATTEMPTS", retryAfter = (int)Math.Round(wait.TotalSeconds) }, statusCode: 429);
        var pin = Pin;
        var given = (await HttpHelpers.Body(context))["pin"] is { } p ? Json.PyText(p).Trim() : "";
        if (pin != "" && !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(pin)))
        {
            lock (_failures)
            {
                var (count, last) = _failures.GetValueOrDefault(address);
                _failures[address] = (DateTime.UtcNow - last > Lockout ? 1 : count + 1, DateTime.UtcNow);
            }
            log.LogWarning("Wrong PIN ({Setting}) from {Address}", setting, address);
            return Results.Json(new { error = "WRONG_PIN" }, statusCode: 401);
        }
        lock (_failures) _failures.Remove(address);
        return Results.Json(new { token = pin != "" ? TokenFor(pin) : "" });
    }
}

/// <summary>The web dashboard's API under /dashboard-api (WebDashboard.py).</summary>
static class DashboardRoutes
{
    public const string TokenHeader = "X-Dashboard-Token";

    public static PinGuard Guard(SettingsManager settings) =>
        new(settings, "general.dashboard_pin", "hyperdrive-dashboard", TokenHeader, "PIN_REQUIRED");

    public static void Map(WebApplication app, ServerServices s, PinGuard guard, ILogger log)
    {
        var d = s.Dashboard;
        var open = app.MapGroup("/dashboard-api");
        open.MapGet("/session", (HttpContext c) => new { pinRequired = guard.Pin != "", unlocked = guard.Valid(c) });
        open.MapPost("/unlock", (Func<HttpContext, Task<IResult>>)(c => guard.Unlock(c, log)));
        // The theme decides the page's colors before it's unlocked
        open.MapGet("/theme", () => HttpHelpers.Respond(d.Theme()));

        var api = app.MapGroup("/dashboard-api").AddEndpointFilter(guard.Filter);
        Get(api, "/status", _ => d.Status());
        Post(api, "/tournament/load", (c, b) => s.Actions.LoadTournament(F(b, "url")));
        Get(api, "/tournament/events", c => d.TournamentEvents(c.Request.Query["url"].LastOrDefault()));
        Post(api, "/tournament/unload", (c, b) => d.UnloadTournament());
        Post(api, "/tournament/repull", (c, b) => d.RepullEntrants());
        Post(api, "/game", (c, b) => s.Actions.SetGame(b));
        Post(api, "/completed-sets/auto", (c, b) => d.CompletedSetsAuto(F(b, "enabled")));
        Post(api, "/completed-sets/pull", (c, b) => d.CompletedSetsPull());
        Post(api, "/scoreboards/add", (c, b) => d.ScoreboardAmount(1));
        Post(api, "/scoreboards/remove", (c, b) => d.ScoreboardAmount(-1));
        Post(api, "/scoreboards/{number}/name", (c, b) => d.ScoreboardName(P(c, "number"), F(b, "name")));
        Post(api, "/scoreboards/{number}/stop-tracking", (c, b) => d.ScoreboardStopTracking(P(c, "number")));
        Post(api, "/display/groups", (c, b) => d.DisplayAddGroup(F(b, "name")));
        Map(api, "DELETE", "/display/groups/{name}", (c, b) => d.DisplayRemoveGroup(P(c, "name")));
        Post(api, "/display/refresh-folders", (c, b) => d.DisplayRefreshFolders());
        Get(api, "/stream-queue/options", _ => d.StreamQueueOptions());
        Post(api, "/stream-queue/options", (c, b) => d.StreamQueueSetOptions(b));
        Post(api, "/stream-queue/refresh", (c, b) => d.StreamQueueRefresh());
        Post(api, "/stream-queue/streams", (c, b) => d.StreamQueueAddStream(F(b, "name")));
        Map(api, "DELETE", "/stream-queue/streams/{name}", (c, b) => d.StreamQueueRemoveStream(P(c, "name")));
        Post(api, "/stream-queue/streams/{name}/scoreboard", (c, b) => d.StreamQueueSetScoreboard(P(c, "name"), F(b, "scoreboard")));
        Post(api, "/stream-queue/streams/{name}/{action}", (c, b) => d.StreamQueueEdit(P(c, "name"), P(c, "action").Replace('-', '_'), b));
        Post(api, "/tournament-info", (c, b) => d.TournamentInfoSet(b));
        Post(api, "/tournament-info/{action}", (c, b) => d.TournamentInfoAction(P(c, "action").Replace('-', '_')));
        Get(api, "/commentary/options", _ => d.CommentaryOptions());
        Post(api, "/commentary/options", (c, b) => d.CommentarySetOptions(b));
        Get(api, "/player-list/options", _ => d.PlayerListOptions());
        Post(api, "/player-list/options", (c, b) => d.PlayerListSetOptions(b));
        Post(api, "/player-list/load-standings", (c, b) => d.PlayerListLoadStandings());
        Post(api, "/player-list/slots/{number}", (c, b) => d.PlayerListSetSlot(P(c, "number"), b));
        Post(api, "/player-list/slots/{number}/players/{player}", (c, b) => d.PlayerListSetPlayer(P(c, "number"), P(c, "player"), b));
        Get(api, "/player-list/results", c => d.PlayerListResults(c.Request.Query["mode"].LastOrDefault()));
        Post(api, "/player-list/results", (c, b) => d.PlayerListSetResultsOptions(b));
        Get(api, "/team-battle/options", _ => d.TeamBattleOptions());
        Post(api, "/team-battle/options", (c, b) => d.TeamBattleSetOptions(b));
        Post(api, "/team-battle/teams/{team}", (c, b) => d.TeamBattleSetTeam(P(c, "team"), b));
        Post(api, "/team-battle/teams/{team}/players/{player}", (c, b) => d.TeamBattleSetPlayer(P(c, "team"), P(c, "player"), b));
        Get(api, "/bracket/options", _ => d.BracketOptions());
        Post(api, "/bracket/channels/{name}", (c, b) => d.BracketSetChannel(P(c, "name"), b));
        Post(api, "/bracket/update-sets", (c, b) => d.BracketUpdateSets());
        Post(api, "/bracket/auto-update", (c, b) => d.BracketAutoUpdate(F(b, "enabled")));
        Post(api, "/bracket/load", (c, b) => d.BracketLoad(F(b, "phase"), F(b, "group")));
    }

    internal static JsonNode? F(JsonObject body, string key) => body[key]?.DeepClone();
    internal static string P(HttpContext c, string key) => c.Request.RouteValues[key]?.ToString() ?? "";

    internal static void Get(IEndpointRouteBuilder group, string path, Func<HttpContext, object?> fn) =>
        group.MapGet(path, (HttpContext c) => HttpHelpers.Respond(fn(c)));

    internal static void Post(IEndpointRouteBuilder group, string path, Func<HttpContext, JsonObject, object?> fn) =>
        Map(group, "POST", path, fn);

    internal static void Map(IEndpointRouteBuilder group, string method, string path, Func<HttpContext, JsonObject, object?> fn) =>
        group.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(async c => HttpHelpers.Respond(fn(c, await HttpHelpers.Body(c)))));
}

/// <summary>Reporting sets to start.gg from the web pages (WebReporting.py).</summary>
public interface IReporting
{
    object? Sets(bool refresh);
    object? SetDetail(string setId);
    object? Action(string setId, string action, JsonObject data, string by);
    /// <summary>The submissions with that status, or all of them for null.</summary>
    JsonNode? Submissions(string? status);
    object? Approve(string id, JsonObject data, string by);
    object? Reject(string id, JsonNode? reason, string by);
    JsonNode? Log();
    object? StationSets();
    object? Submit(JsonObject data, string address);
}

/// <summary>Reporting can't be done now (no start.gg event loaded, no token...): answered with
/// {"error": code, "message"} and status. An ArgumentException is answered as BAD_REQUEST (400).</summary>
public sealed class ReportingError(string code, string message, int status = 409) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}

static class ReportingRoutes
{
    public static void Map(WebApplication app, ServerServices s, PinGuard dashboard, ILogger log)
    {
        var r = s.Reporting;
        var station = new PinGuard(s.Settings, "web_reporting.station_pin", "hyperdrive-reporting-station",
            "X-Station-Token", "STATION_PIN_REQUIRED");

        var admin = app.MapGroup("/dashboard-api/reporting").AddEndpointFilter(dashboard.Filter);
        DashboardRoutes.Get(admin, "/sets", c => Run(() => r.Sets(c.Request.Query["refresh"] == "1")));
        DashboardRoutes.Get(admin, "/sets/{setId}", c => Run(() => r.SetDetail(DashboardRoutes.P(c, "setId"))));
        DashboardRoutes.Post(admin, "/sets/{setId}/{action}", (c, b) =>
            Run(() => r.Action(DashboardRoutes.P(c, "setId"), DashboardRoutes.P(c, "action").Replace('-', '_'), b, By(c))));
        DashboardRoutes.Get(admin, "/submissions", c => Run(() =>
        {
            var status = c.Request.Query["status"].LastOrDefault() is { Length: > 0 } st ? st : "pending";
            return new JsonObject { ["submissions"] = r.Submissions(status == "all" ? null : status) };
        }));
        DashboardRoutes.Post(admin, "/submissions/{id}/approve", (c, b) => Run(() => r.Approve(DashboardRoutes.P(c, "id"), b, By(c))));
        DashboardRoutes.Post(admin, "/submissions/{id}/reject", (c, b) =>
            Run(() => r.Reject(DashboardRoutes.P(c, "id"), DashboardRoutes.F(b, "reason"), By(c))));
        DashboardRoutes.Get(admin, "/log", _ => new JsonObject { ["log"] = r.Log() });
        // The station page inside the dashboard, behind the dashboard's PIN
        DashboardRoutes.Get(admin, "/station/sets", _ => Run(r.StationSets));
        DashboardRoutes.Post(admin, "/station/submissions", (c, b) => Run(() => r.Submit(b, Address(c))));

        var open = app.MapGroup("/reporting-api");
        open.MapGet("/session", (HttpContext c) => new
        {
            pinRequired = station.Pin != "", unlocked = station.Valid(c),
            enabled = s.Settings.Get("web_reporting.stations_enabled", true),
        });
        open.MapPost("/unlock", (Func<HttpContext, Task<IResult>>)(c => station.Unlock(c, log)));

        var stations = app.MapGroup("/reporting-api").AddEndpointFilter(station.Filter);
        DashboardRoutes.Get(stations, "/sets", _ => Run(r.StationSets));
        DashboardRoutes.Post(stations, "/submissions", (c, b) => Run(() => r.Submit(b, Address(c))));
    }

    static object? Run(Func<object?> fn)
    {
        try { return fn(); }
        catch (ReportingError e) { return Fail(e.Code, e.Message, e.Status); }
        catch (ArgumentException e) { return Fail("BAD_REQUEST", e.Message, 400); }
    }

    static Reply Fail(string code, string message, int status) =>
        new(new JsonObject { ["error"] = code, ["message"] = message }, status);

    static string Address(HttpContext c) => c.Connection.RemoteIpAddress?.ToString() ?? "";
    static string By(HttpContext c, string who = "Admin") => Address(c) is { Length: > 0 } a ? $"{who} ({a})" : who;
}
