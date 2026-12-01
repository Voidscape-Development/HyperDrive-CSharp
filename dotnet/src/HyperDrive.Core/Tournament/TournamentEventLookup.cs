using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Tournament;

/// <summary>What a pasted text points to (TournamentEventLookup.ParseTournamentInput): an event
/// that can be loaded directly (Kind "event", Url), or a tournament to pick one of its events from
/// (Kind "tournament", Slug; Short for a start.gg short link; Provider null for a bare slug;
/// EventUrl the event a link cut to its tournament pointed to).</summary>
public sealed record TournamentInput(string Kind, string? Url = null, string? Provider = null, string? Slug = null,
    bool Short = false, string? EventUrl = null)
{
    public const string EventKind = "event", TournamentKind = "tournament";
}

public sealed class TournamentLookupException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Lets a tournament link (or a start.gg short link, or a bare slug) be used where an event link
/// is expected (TournamentEventLookup.py, without parry.gg): Parse works out what the text points
/// to, and FetchTournamentEvents lists the tournament's events so one can be picked.
/// </summary>
public partial class TournamentEventLookup(string root, StartGGClient? client = null, HttpClient? http = null, ILogger? logger = null)
{
    public const double RequestTimeoutSecs = 20;

    // Errors FetchTournamentEvents can throw, so callers can show their own text
    public const string ErrorNotFound = "not_found", ErrorNoEvents = "no_events";
    // Event states, the same for every provider
    public const string StateUpcoming = "upcoming", StateActive = "active", StateCompleted = "completed";

    readonly StartGGClient _client = client ?? new StartGGClient(RequestTimeoutSecs);
    readonly HttpClient _http = http ?? StartGGHttp.Shared;
    readonly ILogger _log = logger ?? NullLogger.Instance;

    [GeneratedRegex(@"(.*start\.gg/tournament/[^/?#]*/event[s]?/[^/?#]*)")] private static partial Regex StartGGEvent();
    [GeneratedRegex(@".*start\.gg/admin/tournament/[^/?#]+/brackets/[^/?#]+")] private static partial Regex StartGGAdminEvent();
    [GeneratedRegex(@".*start\.gg/(?:admin/)?tournament/([^/?#]+)")] private static partial Regex StartGGTournament();
    [GeneratedRegex(@".*start\.gg/([^/?#]+)/?(?:[?#].*)?$")] private static partial Regex StartGGShort();
    [GeneratedRegex(@"^[A-Za-z0-9_-]+$")] private static partial Regex BareSlug();
    [GeneratedRegex(@"^tournament/[^/?#]+/event[s]?/[^/?#]+$")] private static partial Regex BareEventPath();
    [GeneratedRegex(@"^tournament/([^/?#]+)/?$")] private static partial Regex BareTournamentPath();
    [GeneratedRegex(@"/tournament/([^/?#]+)")] private static partial Regex RedirectTournament();

    // =====================================================
    // PARSING LINKS
    // =====================================================
    /// <summary>Turns any supported event URL into the form the provider loads.</summary>
    public static string NormalizeEventURL(string url)
    {
        // Some URLs have eventS, but the API doesn't work with that
        if (url.Contains("start.gg") && StartGGEvent().Match(url) is { Success: true } m)
            url = m.Value.Replace("/events/", "/event/");
        return url;
    }

    /// <summary>What the pasted text points to, or null for text HyperDrive can't load.</summary>
    public static TournamentInput? Parse(string? text)
    {
        text = (text ?? "").Trim();
        if (text == "") return null;
        if (text.Contains("start.gg"))
        {
            if (StartGGEvent().IsMatch(text) || StartGGAdminEvent().IsMatch(text))
                return new(TournamentInput.EventKind, NormalizeEventURL(text));
            if (StartGGTournament().Match(text) is { Success: true } t)
                return new(TournamentInput.TournamentKind, Provider: "startgg", Slug: t.Groups[1].Value);
            if (StartGGShort().Match(text) is { Success: true } s && s.Groups[1].Value is not ("tournament" or "admin"))
                return new(TournamentInput.TournamentKind, Provider: "startgg", Slug: s.Groups[1].Value, Short: true);
            return null;
        }
        // No site given: a bare slug or a start.gg path without the domain
        text = text.Trim('/');
        if (BareEventPath().IsMatch(text)) return new(TournamentInput.EventKind, NormalizeEventURL(StartGGHttp.SiteUrl + text));
        if (BareTournamentPath().Match(text) is { Success: true } b)
            return new(TournamentInput.TournamentKind, Provider: "startgg", Slug: b.Groups[1].Value);
        return BareSlug().IsMatch(text) ? new(TournamentInput.TournamentKind, Slug: text) : null;
    }

    /// <summary>Like Parse, but always a tournament: an event link has its end cut off, and is
    /// kept as EventUrl so the event picker can select that event.</summary>
    public static TournamentInput? ParseLink(string? text)
    {
        var parsed = Parse(text);
        if (parsed is null || parsed.Kind == TournamentInput.TournamentKind) return parsed;
        return new(TournamentInput.TournamentKind, Provider: "startgg",
            Slug: StartGGTournament().Match(parsed.Url!).Groups[1].Value, EventUrl: parsed.Url);
    }

    /// <summary>Compares event slugs only, as a tournament can have more than one slug.</summary>
    public static bool IsSameEvent(string? url, string? otherUrl)
    {
        static string EventSlug(string u) => u.Split('?')[0].Split('#')[0].TrimEnd('/').Split('/')[^1].ToLowerInvariant();
        return !string.IsNullOrEmpty(url) && !string.IsNullOrEmpty(otherUrl) && EventSlug(url) == EventSlug(otherUrl);
    }

    // =====================================================
    // FETCHING EVENTS
    // =====================================================
    /// <summary>The events of a tournament Parse found: {"provider", "tournamentName",
    /// "tournamentUrl", "events": [{"name", "url", "numEntrants", "game", "gameId", "startAt",
    /// "state", "location"}]}. Throws a TournamentLookupException.</summary>
    public JsonObject FetchTournamentEvents(TournamentInput parsed)
    {
        JsonObject? tournament = null;
        if (parsed.Short && ShortLinkSlug(parsed.Slug ?? "") is { } realSlug) tournament = QueryTournament(realSlug);
        tournament ??= QueryTournament(parsed.Slug ?? "");
        if (tournament is null) throw new TournamentLookupException(ErrorNotFound, $"Tournament '{parsed.Slug}' was not found");
        var result = MapStartGGTournament(tournament);
        if (result["events"] is not JsonArray { Count: > 0 })
            throw new TournamentLookupException(ErrorNoEvents, $"Tournament '{result["tournamentName"]}' has no events");
        return result;
    }

    /// <summary>The tournament a short link (start.gg/gx2) redirects to. The API also takes some
    /// short slugs as a tournament slug, but not all of them, and a short slug can be the real
    /// slug of another tournament.</summary>
    protected virtual string? ShortLinkSlug(string shortSlug)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(RequestTimeoutSecs));
            using var request = new HttpRequestMessage(HttpMethod.Get, StartGGHttp.SiteUrl + shortSlug);
            request.Headers.TryAddWithoutValidation("User-Agent", StartGGHttp.UserAgent);
            using var response = _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
            // The redirect, or where the shared client followed it to
            var location = response.Headers.Location?.ToString() ?? response.RequestMessage?.RequestUri?.ToString();
            if (location is not null && RedirectTournament().Match(location) is { Success: true } m) return m.Groups[1].Value;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            _log.LogError("start.gg short link {Slug}: {Error}", shortSlug, e.Message);
        }
        return null;
    }

    /// <summary>Through the client every start.gg request goes through: its rate limiter and its
    /// retries.</summary>
    protected virtual JsonObject? QueryTournament(string slug)
    {
        try
        {
            var data = _client.Query(StartGGHttp.GqlUrl, HttpMethod.Post, new JsonObject
            {
                ["operationName"] = "TournamentEventsQuery",
                ["variables"] = new JsonObject { ["slug"] = slug },
                ["query"] = StartGGHttp.ReadQuery(root, "TournamentEvents"),
            }, retries: 2); // Someone is waiting for the event picker
            return data["data"]?["tournament"] as JsonObject;
        }
        catch (ProviderException e)
        {
            _log.LogError("start.gg TournamentEventsQuery: {Error}", e.ToString());
            return null;
        }
    }

    static readonly Dictionary<string, string> States = new()
    {
        ["CREATED"] = StateUpcoming, ["ACTIVE"] = StateActive, ["COMPLETED"] = StateCompleted,
    };

    public static JsonObject MapStartGGTournament(JsonObject tournament)
    {
        var events = new JsonArray();
        foreach (var e in tournament["events"] as JsonArray ?? [])
        {
            if (e is not JsonObject ev) continue;
            var game = ev["videogame"] as JsonObject ?? [];
            events.Add(new JsonObject
            {
                ["name"] = ev["name"]?.DeepClone() ?? "",
                ["url"] = NormalizeEventURL(StartGGHttp.SiteUrl + ((string?)ev["slug"] ?? "")),
                ["numEntrants"] = Json.Truthy(ev["numEntrants"]) ? ev["numEntrants"]!.DeepClone() : 0,
                ["game"] = Json.Truthy(game["displayName"]) ? game["displayName"]!.DeepClone()
                    : Json.Truthy(game["name"]) ? game["name"]!.DeepClone() : "",
                ["gameId"] = game["id"]?.DeepClone(),
                ["startAt"] = ev["startAt"]?.DeepClone(),
                ["state"] = States.GetValueOrDefault(J.Str(ev["state"]) ?? "", StateUpcoming),
                ["location"] = Json.Truthy(ev["isOnline"]) ? "online" : "offline",
            });
        }
        return new JsonObject
        {
            ["provider"] = "startgg",
            ["tournamentName"] = tournament["name"]?.DeepClone() ?? "",
            ["tournamentUrl"] = StartGGHttp.SiteUrl + ((string?)tournament["slug"] ?? ""),
            ["events"] = events,
        };
    }
}
