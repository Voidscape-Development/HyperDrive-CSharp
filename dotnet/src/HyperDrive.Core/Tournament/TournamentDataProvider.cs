using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Tournament;

/// <summary>
/// What every tournament data provider can be asked (TournamentDataProvider.py, without Qt). The
/// results' shapes are in ResultTypes. The methods block: callers run them off the UI thread
/// (Task.Run), with a CancellationToken and a progress callback (done, total) where they take one.
/// Python's methods that emitted their result to a callback (GetLastSets...) return it.
/// <para>Making a provider asks nothing of the network: Connect does, before anything else is
/// asked of it.</para>
/// <para>A method that can't get its answer (the network, the API key, an event that isn't there)
/// throws a ProviderException when it's called inside ProviderErrors.Raise(): something empty then
/// always means the provider said there's nothing. Called directly, it logs the error and returns
/// something empty.</para>
/// </summary>
public abstract class TournamentDataProvider(string url, IProviderContext context, ILogger? logger = null)
{
    // Where an event is played, as tournamentInfo.locationType has it
    public const string LocationOffline = "offline", LocationOnline = "online", LocationHybrid = "hybrid";

    /// <summary>The city and state of a tournament's venue together ("Springfield, IL"), for
    /// layouts that don't show the whole address; either alone when the other is missing.</summary>
    public static string CityState(string? city, string? state) =>
        string.Join(", ", new[] { city, state }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    /// <summary>A hashtag without its "#", as the layouts get it.</summary>
    public static string Hashtag(string? text) => (text ?? "").Trim().TrimStart('#').Trim();

    protected readonly ILogger Log = logger ?? NullLogger.Instance;

    // =====================================================
    // WHAT THE PROVIDER IS
    // =====================================================
    /// <summary>Its name, as the logs and the players' data have it.</summary>
    public abstract string Name { get; }
    /// <summary>Event links on this host are for this provider (see Providers).</summary>
    public abstract string Host { get; }
    /// <summary>The setting with the API key it needs, null if it needs none; the text shown when
    /// it isn't set, and where keys are made.</summary>
    public virtual string? ApiKeySetting => null;
    public virtual string? ApiKeyMissing => null;
    public virtual string? ApiKeyUrl => null;
    /// <summary>What its videogame ids are: "startgg" or "igdb".</summary>
    public abstract string GameIdKind { get; }
    /// <summary>Its icon in assets/icons, and whether it follows the theme's colors.</summary>
    public virtual string? Icon => null;
    public virtual bool IconThemed => false;
    /// <summary>The completed sets button's text (translated in the "app" context).</summary>
    public virtual string? CompletedSetsButton => null;

    // =====================================================
    // WHAT THE PROVIDER CAN DO
    // =====================================================
    /// <summary>GetTournamentPhaseGroup gives sets and how they connect, for the bracket.</summary>
    public virtual bool SupportsBrackets => false;
    /// <summary>Players' stats: GetLastSets, GetPlayerHistoryStandings, GetRecentSets.</summary>
    public virtual bool SupportsStats => false;
    public virtual bool SupportsCompletedSets => false;
    /// <summary>Calling a set, or assigning it to a stream or a station (StartGGReporter.RunAction).</summary>
    public virtual bool SupportsSetActions => false;
    /// <summary>MainsKey, IsMainsCached and FetchMains, to fetch players' mains in the background.</summary>
    public virtual bool SupportsMainsPrefetch => false;
    /// <summary>Its background requests are spaced out by the provider itself.</summary>
    public virtual bool PacesBackgroundRequests => false;

    /// <summary>What it needs from the app.</summary>
    public IProviderContext Context { get; } = context;
    public string Url { get; protected set; } = url;
    public JsonNode? Videogame { get; protected set; }
    /// <summary>The game GetTournamentData found, for the manager to load (null when it found none;
    /// the manager clears it before asking).</summary>
    public JsonNode? VideogameFound { get; set; }

    // =====================================================
    // TOURNAMENT
    // =====================================================
    /// <summary>What the provider has to ask before it can be used: the event's real link (from a
    /// short or admin link)... Returns the event's URL to keep, also in Url. Throws a
    /// ProviderException when the event can't be loaded.</summary>
    public virtual string Connect(CancellationToken cancel = default) => GetRealEventURL(Url);

    /// <summary>using (provider.BackgroundRequests()): the requests made inside aren't ones the user
    /// is waiting for (mains fetched ahead of time), and leave room for those that are.</summary>
    public virtual IDisposable BackgroundRequests() => NoScope.Instance;

    /// <summary>The event's URL to keep, from the one given (which may be a short or admin link).</summary>
    public virtual string GetRealEventURL(string url) => Url = url;

    public abstract string? GetIconURL();
    public abstract JsonObject GetTournamentData(CancellationToken cancel = default);

    // =====================================================
    // PHASES AND BRACKETS
    // =====================================================
    public abstract JsonArray GetTournamentPhases(CancellationToken cancel = default);
    /// <summary>The phase group's entrants (by seed) and its sets.</summary>
    public abstract JsonObject GetTournamentPhaseGroup(JsonNode id, CancellationToken cancel = default);
    /// <summary>Just the results of the phase group's sets, to refresh a bracket already loaded.
    /// By default, the whole phase group, whose sets have the results too.</summary>
    public virtual JsonObject GetTournamentPhaseGroupSets(JsonNode id, CancellationToken cancel = default) => GetTournamentPhaseGroup(id, cancel);

    // =====================================================
    // SETS
    // =====================================================
    /// <summary>A set, to load into a scoreboard.</summary>
    public abstract JsonObject? GetMatch(JsonNode? setId, CancellationToken cancel = default);
    /// <summary>The event's sets to pick one from: the ones not finished, or all.</summary>
    public abstract JsonArray GetMatches(bool getFinished = false, Action<int, int>? progress = null, CancellationToken cancel = default);

    // =====================================================
    // FUTURE SETS
    // =====================================================
    /// <summary>A set in a queue, {} if it can't be found.</summary>
    public abstract JsonObject GetFutureMatch(JsonNode? matchId, CancellationToken cancel = default);
    /// <summary>GetFutureMatch of each set ({"id": ...}), as {"1": set, "2": ...} in the same
    /// order, null for a set that couldn't be fetched.</summary>
    public abstract JsonObject GetFutureMatchesList(IReadOnlyList<JsonObject> sets, CancellationToken cancel = default);

    // =====================================================
    // STREAMS AND STATIONS
    // =====================================================
    /// <summary>The stations and streams sets can be loaded from.</summary>
    public abstract JsonArray GetStations(CancellationToken cancel = default);
    /// <summary>Each stream's queue: {stream name: {"1": set, "2": ...}}.</summary>
    public abstract JsonObject GetStreamQueue(CancellationToken cancel = default);
    /// <summary>The set on a stream now, null if none. station is what GetStations gives, or
    /// just its identifier.</summary>
    public abstract JsonNode? GetStreamMatchId(JsonNode? station);
    /// <summary>A station's sets (each with an "id"). The first one is loaded, the others go in its queue.</summary>
    public abstract JsonArray? GetStationMatchsId(JsonNode? stationId);
    /// <summary>The first of GetStationMatchsId, null if the station has no set.</summary>
    public virtual JsonNode? GetStationMatchId(JsonNode? stationId) => GetStationMatchsId(stationId) is { Count: > 0 } sets ? sets[0] : null;
    /// <summary>The streams and stations sets can be assigned to; null if the provider can't.</summary>
    public virtual JsonObject? GetStreamsAndStations(CancellationToken cancel = default) => null;

    // =====================================================
    // SET HISTORY
    // =====================================================
    /// <summary>The sets the two players (ids as in Player.id) played against each other: a RecentSets (null once cancelled).</summary>
    public abstract JsonObject? GetRecentSets(JsonNode id1, JsonNode id2, JsonNode? videogame, JsonNode? requestTime, CancellationToken cancel = default);
    /// <summary>The player's last sets in the event: a LastSets.</summary>
    public abstract JsonObject GetLastSets(JsonNode? playerID, JsonNode? playerNumber, CancellationToken cancel = default);
    /// <summary>The event's last completed sets, most recent first.</summary>
    public abstract JsonArray GetCompletedSets(CancellationToken cancel = default);
    /// <summary>The player's placements in past events: a HistorySets.</summary>
    public abstract JsonObject GetPlayerHistoryStandings(JsonNode? playerID, JsonNode? playerNumber, JsonNode? gameType, CancellationToken cancel = default);
    /// <summary>The event's last completed sets, for how long sets take.</summary>
    public virtual JsonArray? GetSetDurations(int count = 40, CancellationToken cancel = default) => null;

    // =====================================================
    // ENTRANTS AND PLAYERS
    // =====================================================
    /// <summary>The event's entrants, as the player database takes players.</summary>
    public virtual JsonArray FetchEntrants(Action<int, int>? progress = null, CancellationToken cancel = default) => [];

    /// <summary>Fills in fields when a player is loaded into a slot. Without blocking, no requests:
    /// only what's cached.</summary>
    public virtual JsonObject EnrichPlayerData(JsonObject playerData, bool blocking = true) => playerData;
    /// <summary>What the player's mains are cached by, null if they can't be looked up.</summary>
    public virtual object? MainsKey(JsonObject? playerData) => null;
    public virtual bool IsMainsCached(object key) => false;
    /// <summary>The player's mains by MainsKey, {game codename: [[character], ...]}, cached. Null if
    /// the request failed.</summary>
    public virtual JsonObject? FetchMains(object key) => null;
    /// <summary>Mains EnrichPlayerData would add without a request, or null.</summary>
    public virtual JsonObject? GetCachedMains(JsonObject? playerData) => null;

    // =====================================================
    // STANDINGS
    // =====================================================
    /// <summary>The event's top playerNumber, in placement order.</summary>
    public abstract JsonArray GetStandings(int playerNumber, Action<int, int>? progress = null, CancellationToken cancel = default);

    sealed class NoScope : IDisposable
    {
        public static readonly NoScope Instance = new();
        public void Dispose() { }
    }
}

/// <summary>The tournament data providers HyperDrive supports (Providers.py): just start.gg now.</summary>
public static class Providers
{
    public static readonly (string Host, Func<string, IProviderContext, TournamentDataProvider> Create)[] All =
    [
        (StartGGDataProvider.HostName, (url, context) => new StartGGDataProvider(url, context)),
    ];

    /// <summary>A provider for an event link, null if no provider has it.</summary>
    public static TournamentDataProvider? For(string? url, IProviderContext context) =>
        string.IsNullOrEmpty(url) ? null : All.FirstOrDefault(p => url.Contains(p.Host)).Create?.Invoke(url, context);
}
