using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HyperDrive.Core.Players;
using Microsoft.Extensions.Logging;

namespace HyperDrive.Core.Tournament;

/// <summary>What start.gg's mains of a player are cached by: their user and the game.</summary>
public sealed record StartGGMainsKey(string Slug, long VideogameId);

/// <summary>
/// The start.gg tournament data provider (StartGGDataProvider.py). Every request goes through
/// its StartGGClient (the shared one unless given another): one rate limiter, retries, typed
/// errors. The queries are src/TournamentDataProvider/StartGG&lt;name&gt;Query.txt under the
/// program's folder.
/// </summary>
public sealed partial class StartGGDataProvider(string url, IProviderContext context, StartGGClient? client = null, ILogger? logger = null)
    : TournamentDataProvider(url, context, logger)
{
    public const string HostName = "start.gg";

    public override string Name => "StartGG";
    public override string Host => HostName;
    public override string GameIdKind => "startgg";
    public override string? Icon => "./assets/icons/startgg.svg";
    public override bool IconThemed => true;
    public override string? CompletedSetsButton => "Pull Latest Completed Sets from StartGG";
    // GetTournamentPhaseGroup returns the phase group's sets and how they connect, which the
    // bracket builds every bracket type from
    public override bool SupportsBrackets => true;
    public override bool SupportsStats => true;
    public override bool SupportsCompletedSets => true;
    public override bool SupportsSetActions => true;
    public override bool SupportsMainsPrefetch => true;
    // The client's rate limiter spaces them out
    public override bool PacesBackgroundRequests => true;

    // The fields that come from the local player database instead of start.gg with the
    // general.local_player_data setting: the set queries leave them out
    public static readonly string[] LocalProfileFields = ["twitter", "socials", "pronoun", "country_code", "state_code"];

    // Head-to-head: the 100 most recent sets between two players, 20 a request, keeping each
    // under start.gg's complexity cap of 1000 objects (a best of 5 costs ~30)
    const int RecentSetsPerPage = 20, RecentSetsMaxSets = 100;

    const string IconQuery = "\n                        query TournamentIconQuery($eventSlug: String!) {\n                            event(slug: $eventSlug) {\n                                tournament{\n                                    images(type: \"profile\") {\n                                        type\n                                        url\n                                    }\n                                }\n                            }\n                        }\n                    ";

    [GeneratedRegex(@"^UC[\w-]{22}$")] private static partial Regex YoutubeChannelId();
    [GeneratedRegex(@"^.*start.gg/admin/tournament/[^/]*/brackets/([^/]*)")] private static partial Regex AdminLink();
    [GeneratedRegex(@"\s*[\(\{\[].*?[\)\}\]]")] private static partial Regex Bracketed();

    public StartGGClient Client { get; } = client ?? new StartGGClient();
    public double RequestTimeoutSecs { get; set; } = 20;

    /// <summary>{start.gg player id: seed} of the event's entrants (FetchEntrants).</summary>
    public ConcurrentDictionary<string, JsonNode?> PlayerSeeds { get; } = new();
    readonly ConcurrentDictionary<StartGGMainsKey, JsonObject> _mainsCache = new();
    // {start.gg user id: profile fields}, for players looked up because they weren't in the local
    // player database (see FillFromLocalDB)
    readonly ConcurrentDictionary<string, JsonObject> _profileCache = new();

    IGameAssets Games => Context.Games;
    string Query(string name) => StartGGHttp.ReadQuery(Context.Root, name);
    string EventSlug() => Url.Split("start.gg/")[1];
    public string TranslateRoundName(string? name) => StartGGConvert.TranslateRoundName(name, Context.Locale);
    string Group(JsonNode? identifier) => J.Format(Context.Locale.PhaseNames["group"], identifier);
    T Failed<T>(ProviderException e, T empty) => ProviderErrors.Failed(e, empty, Log);

    // =====================================================
    // REQUESTS
    // =====================================================
    /// <summary>See StartGGClient.Query: what start.gg answered, a ProviderException when the
    /// request failed.</summary>
    JsonObject QueryRequests(string url, HttpMethod method, JsonObject? json = null) =>
        Client.Query(url, method, json, timeout: RequestTimeoutSecs);

    public override IDisposable BackgroundRequests() => Client.Limiter.Background();

    /// <summary>Runs a query on start.gg and returns its answer ({"data": ...}, with "errors" when
    /// start.gg refused part of it). Throws a ProviderException when the request failed. With
    /// require (e.g. "data.event"), also when the answer doesn't have it: start.gg refused the
    /// query, or the event doesn't exist.</summary>
    JsonObject Gql(string operationName, JsonObject variables, string query, string? require = null)
    {
        var data = QueryRequests(StartGGHttp.GqlUrl, HttpMethod.Post,
            new JsonObject { ["operationName"] = operationName, ["variables"] = variables, ["query"] = query });
        // No answer at all is a failed request, not an empty result
        if (data.Count == 0) throw new ProviderException($"start.gg didn't answer {operationName}");
        if (require is not null && J.Get(data, require) is null)
        {
            if (Json.Truthy(data["errors"])) throw new ProviderException($"start.gg refused {operationName}: {Json.Serialize(data["errors"])}");
            throw new ProviderException($"start.gg has no {require.Split('.')[^1]} for {operationName}", ProviderErrorKind.NotFound);
        }
        return data;
    }

    /// <summary>Every node of a paged list (at path of each page's answer, e.g. "data.event.sets"),
    /// in page order, without the ones start.gg sent twice. A page that fails, or comes without the
    /// list, fails them all: a list missing a page isn't the list. When start.gg's count says
    /// nodes are still missing (they moved to a page already fetched meanwhile), the pages are
    /// fetched again, twice at most. [] once cancelled. onPage(done, total) follows the pages.</summary>
    List<JsonNode> FetchConnection(Func<int, JsonObject> fetchPage, string path, string what, CancellationToken cancel,
        Action<int, int>? onPage = null)
    {
        int counted = 0, totalPages = 1;
        JsonObject? Page(int number)
        {
            if (cancel.IsCancellationRequested) return null;
            var data = fetchPage(number);
            if (J.Get(data, path) is null)
                throw new ProviderException($"start.gg sent no {what} (page {number}): {Json.Serialize(data["errors"])}");
            onPage?.Invoke(Interlocked.Increment(ref counted), Json.Truthy(J.Get(data, $"{path}.pageInfo.totalPages"))
                ? (int)Json.Number(J.Get(data, $"{path}.pageInfo.totalPages"))! : totalPages);
            return data;
        }
        List<JsonObject?> FetchAll()
        {
            counted = 0;
            var first = Page(1);
            totalPages = (int)(Json.Number(J.Get(first, $"{path}.pageInfo.totalPages")) is { } t && t != 0 ? t : 1);
            var pages = new List<JsonObject?> { first };
            // A few at a time. How many are sent a minute is the rate limiter's business.
            if (totalPages > 1 && first is not null) pages.AddRange(StartGGHttp.ParallelMap([.. Enumerable.Range(2, totalPages - 1)], 4, Page));
            return pages;
        }

        var nodes = new List<JsonNode>();
        var ids = new HashSet<string>();
        double? total = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var pages = FetchAll();
            if (pages.Any(p => p is null)) return [];
            total = Json.Number(J.Get(pages[0], $"{path}.pageInfo.total"));
            for (var number = 0; number < pages.Count; number++)
            {
                var index = 0;
                foreach (var node in J.Get(pages[number], $"{path}.nodes") as JsonArray ?? [])
                {
                    // Without an id, where it is stands for it
                    var id = J.Dict(node)["id"];
                    if (node is not null && ids.Add(id is not null ? "id " + Json.Serialize(id) : $"# {number} {index}")) nodes.Add(node);
                    index++;
                }
            }
            if (total is null || nodes.Count >= total) break;
            if (attempt < 2) Log.LogWarning("{What}: got {Count} of {Total}, fetching again", what, nodes.Count, total);
        }
        if (total is not null && nodes.Count < total) Log.LogError("{What}: only got {Count} of {Total}", what, nodes.Count, total);
        return nodes;
    }

    // =====================================================
    // TOURNAMENT
    // =====================================================
    public override JsonObject GetTournamentData(CancellationToken cancel = default)
    {
        var finalData = new JsonObject();
        try
        {
            var data = Gql("TournamentDataQuery", new() { ["eventSlug"] = EventSlug() }, Query("TournamentData"), require: "data.event");
            JsonNode? G(string path, JsonNode? fallback = null) => J.C(J.Get(data, "data.event." + path, fallback));
            if (Json.Truthy(G("videogame.id")))
            {
                Videogame = G("videogame.id");
                VideogameFound = G("videogame.id");
            }
            finalData["tournamentName"] = G("tournament.name", "");
            finalData["eventName"] = G("name", "");
            finalData["numEntrants"] = G("numEntrants", 0);
            finalData["address"] = G("tournament.venueAddress", "");
            finalData["city"] = J.Or(G("tournament.city"), "");
            finalData["state"] = J.Or(G("tournament.addrState"), "");
            finalData["cityState"] = CityState(J.Str(finalData["city"]), J.Str(finalData["state"]));
            var isOnline = G("isOnline");
            finalData["locationType"] = isOnline is null ? "" : Json.Truthy(isOnline) ? LocationOnline : LocationOffline;
            finalData["numAttendees"] = J.Or(G("tournament.numAttendees"), 0);
            finalData["timezone"] = J.Or(G("tournament.timezone"), "");
            finalData["hashtag"] = Hashtag(J.Str(G("tournament.hashtag")));
            finalData["discord"] = J.Or(G("tournament.links.discord"), "");
            finalData["shortLink"] = G("tournament.shortSlug", "");
            finalData["startAt"] = G("tournament.startAt", "");
            finalData["endAt"] = G("tournament.endAt", "");
            finalData["eventStartAt"] = G("startAt", "");
            finalData["eventEndAt"] = G("endAt", "");
            // The tournament's square logo and wide banner, for layouts to brand themselves
            finalData["logo"] = StartGGConvert.ImageUrl(G("tournament.images"), "profile");
            finalData["banner"] = StartGGConvert.ImageUrl(G("tournament.images"), "banner");
        }
        catch (ProviderException e) { return Failed(e, new JsonObject()); }
        catch (Exception e) { Log.LogError(e, "GetTournamentData"); }
        return finalData;
    }

    public override string? GetIconURL()
    {
        try
        {
            var data = Gql("TournamentIconQuery", new() { ["eventSlug"] = EventSlug() }, IconQuery);
            return J.List(J.Get(data, "data.event.tournament.images")).FirstOrDefault() is { } image ? J.Str(J.Dict(image)["url"]) : null;
        }
        catch (Exception e)
        {
            Log.LogError(e, "GetIconURL");
            return null;
        }
    }

    /// <summary>An admin link becomes its event's link. Any other link needs no request:
    /// GetTournamentData says whether the event exists.</summary>
    public override string Connect(CancellationToken cancel = default)
    {
        if (AdminLink().Match(Url) is { Success: true } m)
        {
            var data = Gql("TournamentSlugQuery", new() { ["id"] = m.Groups[1].Value }, Query("TournamentSlug"));
            var slug = J.Get(data, "data.event.slug");
            if (!Json.Truthy(slug)) throw new ProviderException($"No event found for {Url}", ProviderErrorKind.NotFound);
            Url = StartGGHttp.SiteUrl + J.Py(slug);
        }
        return Url;
    }

    public override string GetRealEventURL(string url)
    {
        Url = url;
        try { Connect(); }
        catch (Exception e) { Log.LogError("{Error}", e.ToString()); }
        return Url;
    }

    // =====================================================
    // PHASES AND BRACKETS
    // =====================================================
    public override JsonArray GetTournamentPhases(CancellationToken cancel = default)
    {
        var phases = new JsonArray();
        try
        {
            var data = Gql("TournamentPhasesQuery", new() { ["eventSlug"] = EventSlug() }, Query("TournamentPhases"), require: "data.event");
            foreach (var phase in J.List(J.Get(data, "data.event.phases")).Select(J.Dict))
            {
                var groups = new JsonArray();
                var phaseObj = new JsonObject { ["id"] = J.C(phase["id"]), ["name"] = J.C(phase["name"]), ["groups"] = groups };
                foreach (var group in J.List(J.Get(phase, "phaseGroups.nodes")).Select(J.Dict))
                    groups.Add(new JsonObject
                    {
                        ["id"] = J.C(group["id"]), ["name"] = Group(group["displayIdentifier"]), ["bracketType"] = J.C(group["bracketType"]),
                    });
                phases.Add(phaseObj);
            }
        }
        catch (ProviderException e) { return Failed(e, new JsonArray()); }
        catch (Exception e) { Log.LogError(e, "GetTournamentPhases"); }
        return phases;
    }

    JsonObject PhaseGroupPage(string operation, JsonNode id, int page, JsonObject? extra = null)
    {
        var variables = new JsonObject { ["id"] = J.C(id), ["page"] = page, ["perPage"] = 100 };
        foreach (var (k, v) in extra ?? []) variables[k] = J.C(v);
        var data = Gql(operation, variables, Query(operation.Replace("Query", "")));
        if (Json.Truthy(data["errors"])) Log.LogError("{Operation} errors (page {Page}): {Errors}", operation, page, Json.Serialize(data["errors"]));
        if (J.Get(data, "data.phaseGroup") is null)
            Log.LogWarning("{Operation} returned no phaseGroup for id {Id} (page {Page}): {Data}", operation, J.Py(id), page, Json.Serialize(data));
        return data;
    }

    (List<JsonObject> Seeds, JsonNode? ProgressionsOut) FetchPhaseGroupSeeds(JsonNode id, CancellationToken cancel)
    {
        var pages = StartGGClient.FetchAllPages(page => PhaseGroupPage("TournamentPhaseGroupSeedsQuery", id, page),
            "data.phaseGroup.seeds.pageInfo.totalPages", cancel);
        return ([.. pages.SelectMany(p => J.List(J.Get(p, "data.phaseGroup.seeds.nodes"))).Select(J.Dict)],
            J.Get(pages[0], "data.phaseGroup.progressionsOut"));
    }

    List<JsonObject> FetchPhaseGroupSets(JsonNode id, CancellationToken cancel)
    {
        // Sorted by round and identifier, which doesn't change between page requests. CALL_ORDER
        // does (sets get called, ties have no fixed order), so a set could move from one page to
        // another while the pages were fetched and be missed entirely.
        var sortType = "ROUND";
        (JsonObject First, double? Total, IEnumerable<JsonNode> Nodes) FetchAll()
        {
            var pages = StartGGClient.FetchAllPages(page => PhaseGroupPage("TournamentPhaseGroupSetsQuery", id, page,
                new() { ["sortType"] = sortType }), "data.phaseGroup.sets.pageInfo.totalPages", cancel);
            return (pages[0], Json.Number(J.Get(pages[0], "data.phaseGroup.sets.pageInfo.total")),
                pages.SelectMany(p => J.List(J.Get(p, "data.phaseGroup.sets.nodes"))).ToList());
        }
        var (first, total, nodes) = FetchAll();
        if (J.Get(first, "data.phaseGroup") is null && Json.Truthy(first["errors"]))
        {
            Log.LogWarning("Retrying TournamentPhaseGroupSetsQuery sorted by CALL_ORDER instead of {SortType}", sortType);
            sortType = "CALL_ORDER";
            (first, total, nodes) = FetchAll();
        }
        var sets = new List<JsonObject>();
        var ids = new HashSet<string>();
        void Merge(IEnumerable<JsonNode> found)
        {
            foreach (var s in found.OfType<JsonObject>())
                if (s["id"] is { } setId && ids.Add(J.Py(setId))) sets.Add(s);
        }
        Merge(nodes);
        // A set missing from the pages leaves a hole in the bracket, so fetch again until we have
        // every set start.gg says the group has
        for (var i = 0; i < 2 && total is not null && sets.Count < total && !cancel.IsCancellationRequested; i++)
        {
            Log.LogWarning("Phase group {Id}: got {Count} of {Total} sets, fetching again", J.Py(id), sets.Count, total);
            Merge(FetchAll().Nodes);
        }
        if (total is not null && sets.Count < total) Log.LogError("Phase group {Id}: only got {Count} of {Total} sets", J.Py(id), sets.Count, total);
        return sets;
    }

    /// <summary>The phase group's entrants (by seed) and its sets, in the bracket model's format.</summary>
    public override JsonObject GetTournamentPhaseGroup(JsonNode id, CancellationToken cancel = default)
    {
        var finalData = new JsonObject();
        try
        {
            // Seeds and sets are independent of each other, so they're fetched at once
            var fetchSeeds = Task.Run(() => FetchPhaseGroupSeeds(id, cancel));
            var fetchSets = Task.Run(() => FetchPhaseGroupSets(id, cancel));
            T Result<T>(Task<T> task, T empty)
            {
                try { return task.GetAwaiter().GetResult(); }
                // Half a phase group isn't one: no bracket is built from its entrants without its sets
                catch (ProviderException) { throw; }
                catch (Exception e)
                {
                    Log.LogError(e, "GetTournamentPhaseGroup");
                    return empty;
                }
            }
            var (seedList, progressionsOut) = Result(fetchSeeds, ([], null));
            var sets = Result(fetchSets, []);
            var seeds = seedList.OrderBy(s => Json.Number(s["seedNum"]) ?? 0).ToList();

            var teams = new JsonArray();
            foreach (var seed in seeds)
            {
                var team = new JsonObject();
                if (J.Get(seed, "entrant.participants") is JsonArray participants)
                {
                    var list = J.List(participants).ToList();
                    if (list.Count > 1) team["name"] = J.C(J.Get(seed, "entrant.name"));
                    team["players"] = J.Array(list.Select(p => (JsonNode?)ProcessEntrantData(p, J.Get(seed, "entrant.paginatedSets.nodes"))));
                }
                teams.Add(team);
            }
            finalData["entrants"] = teams;
            // Places players start.gg pairs after the phase group was loaded (swiss rounds)
            finalData["entrantIds"] = J.Array(seeds.Select(s => J.Get(s, "entrant.id") is { } e ? (JsonNode?)J.Py(e) : null));
            finalData["sets"] = StartGGConvert.BuildGraphSets(seeds, sets);
            finalData["progressionsIn"] = seeds.Count(s => Json.Truthy(J.Get(s, "progressionSource.originPhaseGroup.id")));
            finalData["progressionsOut"] = progressionsOut switch { JsonArray a => a.Count, JsonObject o => o.Count, _ => 0 };
            // {set id: where its winner goes on to}
            var progressions = new JsonObject();
            foreach (var s in sets)
                if (StartGGConvert.ProgressionName(s) is { Length: > 0 } name) progressions[J.Py(s["id"])] = name;
            finalData["progressions"] = progressions;
        }
        catch (ProviderException e) { return Failed(e, new JsonObject()); }
        catch (Exception e) { Log.LogError(e, "GetTournamentPhaseGroup"); }
        return finalData;
    }

    /// <summary>Only the results of the phase group's sets, and who plays them (swiss rounds are
    /// paired after the phase group was loaded).</summary>
    public override JsonObject GetTournamentPhaseGroupSets(JsonNode id, CancellationToken cancel = default)
    {
        try
        {
            return new JsonObject
            {
                ["sets"] = J.Array(FetchPhaseGroupSets(id, cancel).Select(s => (JsonNode?)new JsonObject
                {
                    ["id"] = J.Py(s["id"]),
                    ["score"] = new JsonArray(J.C(s["entrant1Score"]), J.C(s["entrant2Score"])),
                    ["finished"] = Json.Number(s["state"]) == 3,
                    ["winnerSlot"] = StartGGConvert.SetWinnerSlot(s),
                    ["slots"] = J.Array((s["slots"] as JsonArray ?? []).Select(slot => (JsonNode?)new JsonObject
                    {
                        ["prereqType"] = J.C(J.Dict(slot)["prereqType"]),
                        ["entrantId"] = J.Get(slot, "entrant.id") is { } e ? J.Py(e) : null,
                    })),
                })),
            };
        }
        catch (ProviderException e) { return Failed(e, new JsonObject()); }
        catch (Exception e)
        {
            Log.LogError(e, "GetTournamentPhaseGroupSets");
            return [];
        }
    }

    // =====================================================
    // SETS
    // =====================================================
    public override JsonObject? GetMatch(JsonNode? setId, CancellationToken cancel = default)
    {
        JsonObject? finalResult = null;
        try
        {
            // Both APIs at once. One that takes too long counts as {}, and isn't waited for; one
            // that failed as null.
            var fetchOld = Task.Run(() => GetMatchTasks(setId));
            var fetchNew = Task.Run(() => GetMatchNewApi(setId));
            try { Task.WhenAll(fetchOld, fetchNew).Wait(TimeSpan.FromSeconds(RequestTimeoutSecs)); }
            catch (AggregateException) { }
            JsonObject Outcome(Task<JsonObject> fetch)
            {
                if (!fetch.IsCompleted) return [];
                if (fetch.Exception is { } e)
                {
                    Log.LogError(e.InnerException, "GetMatch");
                    return [];
                }
                return fetch.Result;
            }
            // The set itself couldn't be asked for: a failed request, not a set with nothing in it
            if (fetchNew.IsCompleted && fetchNew.Exception?.InnerException is ProviderException failed && ProviderErrors.Raising) throw failed;

            var newApi = Outcome(fetchNew);
            var oldApi = Outcome(fetchOld);
            finalResult = [];
            foreach (var (k, v) in newApi.Concat(oldApi)) finalResult[k] = J.C(v);

            if (Json.Truthy(oldApi["winnerProgression"]))
            {
                var names = Context.Locale.MatchNames;
                var indicator = names.GetValueOrDefault((Json.Number(finalResult["round"]) ?? 0) < 0 ? "qualifier_losers_indicator" : "qualifier_winners_indicator");
                var winnerProgression = Bracketed().Replace(J.Py(oldApi["winnerProgression"]), "").Trim();
                if (names.GetValueOrDefault("qualifier") is { Length: > 0 } qualifier)
                    finalResult["round_name"] = J.Format(qualifier, winnerProgression, indicator);
            }
            if (newApi["isOnline"]?.GetValueKind() == System.Text.Json.JsonValueKind.False) finalResult["bestOf"] = null;

            var entrants = J.Or(newApi["entrants"], new JsonArray());
            finalResult["entrants"] = entrants;
            var oldEntrants = Json.Truthy(oldApi["entrants"]) ? oldApi["entrants"] as JsonArray ?? [] : [];
            for (var t = 0; t < oldEntrants.Count; t++)
            {
                var team = oldEntrants[t] as JsonArray ?? [];
                for (var p = 0; p < team.Count; p++)
                    if (Json.Truthy(J.Dict(team[p])["mains"]) && entrants is JsonArray e && t < e.Count && e[t] is JsonArray et
                        && p < et.Count && et[p] is JsonObject player)
                    {
                        player["mains"] = J.C(team[p]!["mains"]);
                        finalResult["has_selection_data"] = true;
                    }
            }
        }
        catch (ProviderException) { throw; }
        catch (Exception e) { Log.LogError(e, "GetMatch"); }
        return finalResult;
    }

    JsonObject GetMatchTasks(JsonNode? setId)
    {
        if (J.Py(setId).Contains("preview")) return StartGGConvert.ParseMatchDataOldApi(null, Games);
        try
        {
            // What requests made of the Python's params (a dict's values are its keys)
            var data = QueryRequests($"https://www.start.gg/api/-/gg_api./set/{J.Py(setId)};bustCache=true;expand=[\"setTask\"];fetchMostRecentCached=true"
                + "?extensions=cacheControl&cacheControl=version&cacheControl=noCache&Cache-Control=no-cache&Pragma=no-cache", HttpMethod.Get);
            return StartGGConvert.ParseMatchDataOldApi(data, Games);
        }
        catch (Exception e)
        {
            Log.LogError(e, "Set {SetId} from the older API", J.Py(setId));
            return [];
        }
    }

    JsonObject GetMatchNewApi(JsonNode? setId)
    {
        var data = Gql("SetQuery", new() { ["id"] = J.C(setId), ["profile"] = !UseLocalPlayerData() }, Query("Set"));
        var set = J.Get(data, "data.set");
        if (Json.Truthy(set)) return ParseMatchDataNewApi(set);
        Log.LogError("start.gg sent no set {SetId}: {Errors}", J.Py(setId), Json.Serialize(data["errors"]));
        return [];
    }

    public override JsonArray GetMatches(bool getFinished = false, Action<int, int>? progress = null, CancellationToken cancel = default)
    {
        var finalData = new JsonArray();
        try
        {
            JsonArray states = getFinished ? [1, 6, 2, 3] : [1, 6, 2];
            // Every page or none: a list missing a page looks like sets that don't exist
            var nodes = FetchConnection(page => Gql("EventMatchListQuery", new()
            {
                ["filters"] = new JsonObject { ["state"] = states.DeepClone(), ["hideEmpty"] = true },
                ["eventSlug"] = EventSlug(),
                ["page"] = page,
                ["perPage"] = 32,
            }, Query("Sets")), "data.event.sets", "the event's sets", cancel, (done, total) =>
            {
                progress?.Invoke(done, total);
                Log.LogInformation("Fetching sets... {Done}/{Total}", done, total);
            });
            // In page order, like fetching them one after another
            foreach (var set in nodes) finalData.Add(ParseMatchDataNewApi(set));
            return finalData;
        }
        catch (ProviderException e) { return Failed(e, new JsonArray()); }
        catch (Exception e)
        {
            Log.LogError(e, "GetMatches");
            return finalData;
        }
    }

    // =====================================================
    // PARSING SETS
    // =====================================================
    /// <summary>A set's stream as (url, name to show). A YouTube stream's streamName is usually
    /// the channel's name, with its id in streamId, but is the id itself for some, with a name in
    /// shortName.</summary>
    public static (string Url, string Name) ParseStream(JsonNode? streamNode)
    {
        var stream = J.Dict(streamNode);
        var name = Json.Truthy(stream["streamName"]) ? J.Py(stream["streamName"]) : "";
        if (name == "") return ("", "");
        switch (J.Str(stream["streamSource"]))
        {
            case "TWITCH":
                return ("https://twitch.tv/" + name, name);
            case "YOUTUBE":
                var channel = new[] { J.Str(stream["streamId"]), name }.FirstOrDefault(c => !string.IsNullOrEmpty(c) && YoutubeChannelId().IsMatch(c));
                if (YoutubeChannelId().IsMatch(name) && Json.Truthy(stream["shortName"])) name = J.Py(stream["shortName"]);
                return (channel is not null ? "https://youtube.com/channel/" + channel : "https://youtube.com/" + name, name);
            default:
                return (name, name);
        }
    }

    public JsonObject ParseMatchDataNewApi(JsonNode? setNode)
    {
        try
        {
            var set = (JsonObject)setNode!;
            var slots = J.Get(set, "slots") as JsonArray ?? [];
            var p1 = J.Dict(slots.Count > 0 ? slots[0] : null);
            var p2 = J.Dict(slots.Count > 1 ? slots[1] : null);

            // Add the pool's identifier if the phase has several pools
            var phaseName = J.C(J.Get(set, "phaseGroup.phase.name"));
            var roundName = TranslateRoundName(J.Str(set["fullRoundText"]));
            if (J.Str(J.Get(set, "phaseGroup.phase.bracketType")) == "MATCHMAKING") roundName = "";
            var isPools = (Json.Number(J.Get(set, "phaseGroup.phase.groupCount")) ?? 0) > 1;
            if (isPools) phaseName = (Json.Truthy(phaseName) ? J.Py(phaseName) : "") + " - " + Group(J.Get(set, "phaseGroup.displayIdentifier"));
            var (streamUrl, streamName) = ParseStream(set["stream"]);

            JsonNode? Name(JsonObject p) => p.Count > 0 && p["entrant"] is JsonObject e ? J.C(e.TryGetPropertyValue("name", out var n) ? n : "") : "";
            JsonNode? Seed(JsonObject p) => p.Count > 0 && Json.Truthy(p["entrant"]) ? J.C(J.Dict(p["entrant"])["initialSeedNum"]) : null;
            var station = set.TryGetPropertyValue("station", out var st) ? st : new JsonObject();
            var setData = new JsonObject
            {
                ["id"] = J.C(set["id"]),
                ["round"] = J.C(set["round"]),
                ["groupCount"] = J.C(J.Get(set, "phaseGroup.phase.groupCount")),
                ["numSeeds"] = J.C(J.Get(set, "phaseGroup.phase.numSeeds", -1)),
                ["team1score"] = J.C(set.TryGetPropertyValue("entrant1Score", out var s1) ? s1 : 0),
                ["team2score"] = J.C(set.TryGetPropertyValue("entrant2Score", out var s2) ? s2 : 0),
                ["round_name"] = roundName,
                ["tournament_phase"] = phaseName,
                ["bracket_type"] = J.C(J.Get(set, "phaseGroup.phase.bracketType", "")),
                ["p1_name"] = Name(p1),
                ["p2_name"] = Name(p2),
                ["p1_seed"] = Seed(p1),
                ["p2_seed"] = Seed(p2),
                ["stream"] = streamUrl,
                ["stream_name"] = streamName,
                ["station"] = station is null ? "" : J.C(((JsonObject)station).TryGetPropertyValue("number", out var n) ? n : ""),
                ["isOnline"] = J.C(J.Get(set, "event.isOnline")),
                ["isPools"] = isPools,
                // What reporting the set needs: its state, the entrants by slot and the games
                // already reported
                ["state"] = J.C(set["state"]),
            };
            List<string?> entrantIds = [.. new[] { p1, p2 }.Select(p => J.Get(p, "entrant.id") is { } id ? J.Py(id) : null)];
            setData["entrant_ids"] = J.Array(entrantIds.Select(i => (JsonNode?)i));
            setData["games"] = StartGGConvert.ParseSetGames(set, entrantIds, Games);

            var players = new JsonArray();
            foreach (var (slot, i) in new[] { p1, p2 }.Select((p, i) => (p, i)))
            {
                var team = new JsonArray();
                foreach (var entrant in J.List(J.Get(slot, "entrant.participants")))
                {
                    var player = entrant["player"];
                    var playerData = new JsonObject();
                    if (Json.Truthy(player))
                    {
                        playerData["prefix"] = J.C(player!["prefix"]);
                        playerData["gamerTag"] = J.C(player["gamerTag"]);
                        playerData["name"] = J.C(player["name"]);
                    }
                    if (Json.Truthy(entrant["user"]) && entrant["user"] is JsonObject user)
                    {
                        StartGGConvert.ParseUserSocials(user, playerData);
                        if (Json.Truthy(user["genderPronoun"])) playerData["pronoun"] = J.C(user["genderPronoun"]);
                        if (user["images"] is JsonArray { Count: > 0 } images) playerData["avatar"] = J.C(J.Dict(images[0])["url"]);
                        if (Json.Truthy(user["id"])) playerData["id"] = new JsonArray(J.C(J.Dict(player)["id"]), J.C(user["id"]));
                        if (Json.Truthy(user["location"]) && user["location"] is JsonObject location)
                        {
                            if (Json.Truthy(location["country"]) && StartGGConvert.CountryCode(Context.Countries, J.Py(location["country"])) is { } code)
                                playerData["country_code"] = code;
                            if (Json.Truthy(location["state"])) playerData["state_code"] = J.C(location["state"]);
                            else if (Json.Truthy(location["city"]) && Json.Truthy(playerData["country_code"])
                                && Context.Countries.FindState((string)playerData["country_code"]!, J.Py(location["city"])) is { Length: > 0 } state)
                                playerData["state_code"] = state;
                            if (Json.Truthy(location["city"])) playerData["city"] = J.C(location["city"]);
                        }
                    }
                    if (!playerData.ContainsKey("id")) playerData["id"] = new JsonArray(J.C(J.Dict(player)["id"]), 0);
                    if (playerData["id"] is JsonArray { Count: > 0 } ids && ids[0] is not null)
                        playerData["seed"] = PlayerSeeds.TryGetValue(J.Py(ids[0]), out var knownSeed) ? J.C(knownSeed) : null;
                    if (Json.Truthy(setData[$"p{i + 1}_seed"])) playerData["seed"] = J.C(setData[$"p{i + 1}_seed"]);
                    var standings = J.Dict(J.Get(slot, "entrant.standing.setRecordWithoutByes"));
                    playerData["wins"] = J.C(standings.TryGetPropertyValue("wins", out var w) ? w : "0");
                    playerData["losses"] = J.C(standings.TryGetPropertyValue("losses", out var l) ? l : "0");
                    playerData["winPercentage"] = J.C(standings.TryGetPropertyValue("winPercentage", out var wp) ? wp : "N/A");
                    if (UseLocalPlayerData()) FillFromLocalDB(playerData);
                    team.Add(playerData);
                }
                players.Add(team);
            }
            setData["entrants"] = players;
            return setData;
        }
        catch (Exception e)
        {
            Log.LogError(e, "ParseMatchDataNewApi");
            return [];
        }
    }

    // =====================================================
    // FUTURE SETS
    // =====================================================
    public JsonObject ProcessFutureSet(JsonObject set, JsonNode? eventSlug)
    {
        var phaseName = J.C(J.Get(set, "phaseGroup.phase.name"));
        if ((Json.Number(J.Get(set, "phaseGroup.phase.groupCount")) ?? 0) > 1)
            phaseName = (Json.Truthy(phaseName) ? J.Py(phaseName) : "") + " - " + Group(J.Get(set, "phaseGroup.displayIdentifier"));
        var frt = Json.Truthy(set["fullRoundText"]) ? J.Py(set["fullRoundText"]) : "";
        var totalGames = Json.Truthy(set["totalGames"]) ? set["totalGames"]!.DeepClone() : 0;
        var setEventSlug = J.Get(set, "event.slug", "");
        var setData = new JsonObject
        {
            ["id"] = J.C(set["id"]),
            ["match"] = TranslateRoundName(frt),
            ["phase"] = phaseName,
            ["best_of"] = totalGames,
            ["best_of_text"] = Json.Number(totalGames) > 0 ? J.Format(Context.Locale.MatchNames["best_of"], totalGames) : "",
            ["state"] = J.C(set["state"]),
            // When it was started, if it was (for the stream queue's estimated times)
            ["started_at"] = J.C(set["startedAt"]),
            ["team"] = new JsonObject(),
            ["station"] = J.C(J.Get(set, "station.number", -1)),
            ["event"] = J.C(setEventSlug),
            ["isCurrentEvent"] = J.Eq(setEventSlug, eventSlug),
        };
        var slots = set["slots"] as JsonArray ?? [];
        for (var teamIndex = 0; teamIndex < slots.Count; teamIndex++)
        {
            var entrant = J.Dict(slots[teamIndex])["entrant"];
            if (!Json.Truthy(entrant)) continue;
            var losers = frt.Contains("Gran") && (teamIndex == 1 || frt.Contains("Reset"));
            var e = J.Dict(entrant);
            var teamPlayers = new JsonObject();
            var teamData = new JsonObject
            {
                ["teamName"] = J.C(e.TryGetPropertyValue("name", out var n) ? n : ""),
                ["losers"] = losers,
                ["seed"] = J.C(e.TryGetPropertyValue("initialSeed", out var seed) ? seed : 889977666),
                ["player"] = teamPlayers,
            };
            foreach (var participant in J.List(e["participants"]))
            {
                var playerData = ProcessEntrantData(participant);
                if (UseLocalPlayerData()) FillFromLocalDB(playerData);
                var playerName = Json.Truthy(playerData["gamerTag"]) ? J.Py(playerData["gamerTag"]) : "";
                var team = playerData.TryGetPropertyValue("prefix", out var prefix) ? prefix : "";
                var countryCode = J.Str(playerData["country_code"]) ?? "";
                var stateCode = J.Str(playerData["state_code"]) ?? "";
                var stateData = new JsonObject();
                if (Context.Countries.GetStates(countryCode) is { } states && stateCode != "" && states[stateCode] is JsonObject state)
                {
                    // A copy: the countries' data is shared
                    stateData = (JsonObject)state.DeepClone();
                    var path = $"./assets/state_flag/{countryCode}/{(stateCode == "CON" ? "_CON" : stateCode)}.png";
                    stateData["asset"] = File.Exists(Path.Combine(Context.Root, path)) ? path : null;
                }
                JsonNode? Field(string key, JsonNode? fallback) => J.C(playerData.TryGetPropertyValue(key, out var v) ? v : fallback);
                var teamText = J.Str(team);
                teamPlayers[(teamPlayers.Count + 1).ToString()] = new JsonObject
                {
                    ["country"] = Context.Countries.GetBasicCountryInfo(countryCode),
                    ["state"] = stateData,
                    ["name"] = playerName,
                    ["team"] = J.C(team),
                    ["mergedName"] = !string.IsNullOrEmpty(teamText) ? teamText + "|" + playerName : playerName,
                    ["pronoun"] = Field("pronoun", ""),
                    ["real_name"] = Field("name", ""),
                    ["online_avatar"] = Field("avatar", ""),
                    ["twitter"] = Field("twitter", ""),
                    ["socials"] = Field("socials", new JsonObject()),
                    // For the commentary dashboard's stats of the players
                    ["id"] = Field("id", null),
                };
            }
            ((JsonObject)setData["team"]!)[(teamIndex + 1).ToString()] = teamData;
        }
        return setData;
    }

    public override JsonObject GetFutureMatch(JsonNode? matchId, CancellationToken cancel = default)
    {
        JsonObject data;
        try { data = Gql("FutureSetQuery", new() { ["id"] = J.C(matchId), ["profile"] = !UseLocalPlayerData() }, Query("FutureSet")); }
        catch (ProviderException e) { return Failed(e, new JsonObject()); }
        return J.Get(data, "data.set") is JsonObject set && set.Count > 0 ? ProcessFutureSet(set, EventSlug()) : [];
    }

    public override JsonObject GetFutureMatchesList(IReadOnlyList<JsonObject> sets, CancellationToken cancel = default)
    {
        if (sets.Count == 0) return [];
        // Fetched in parallel, kept in order
        var found = StartGGHttp.ParallelMap([.. Enumerable.Range(0, sets.Count)], 4, i =>
        {
            try { return GetFutureMatch(sets[i]["id"]) is { Count: > 0 } set ? set : null; }
            catch (Exception e)
            {
                Log.LogError(e, "GetFutureMatchesList");
                return null;
            }
        });
        return new(found.Select((set, i) => KeyValuePair.Create((i + 1).ToString(), (JsonNode?)set)));
    }

    // =====================================================
    // STREAMS AND STATIONS
    // =====================================================
    public override JsonArray GetStations(CancellationToken cancel = default)
    {
        var finalData = new JsonArray();
        try
        {
            var data = Gql("Stations", new() { ["eventSlug"] = EventSlug() }, Query("Stations"), require: "data.event");
            var queues = J.List(J.Get(data, "data.event.tournament.streamQueue")).ToList();
            foreach (var station in J.List(J.Get(data, "data.event.stations.nodes")))
                finalData.Add(new JsonObject
                {
                    ["id"] = J.C(station["id"]),
                    ["identifier"] = J.C(station["number"]),
                    ["type"] = "station",
                    ["stream"] = queues.Where(q => J.Py(J.Get(q, "stream.id")) == J.Py(station["streamId"]))
                        .Select(q => J.C(J.Get(q, "stream.streamName"))).DefaultIfEmpty("").First(),
                });
            foreach (var queue in queues)
                if (queue["stream"] is JsonObject stream)
                    finalData.Add(new JsonObject { ["id"] = J.C(stream["id"]), ["identifier"] = J.C(stream["streamName"]), ["type"] = "stream" });
            return finalData;
        }
        catch (ProviderException e) { return Failed(e, new JsonArray()); }
        catch (Exception e)
        {
            Log.LogError(e, "GetStations");
            return finalData;
        }
    }

    public override JsonObject GetStreamQueue(CancellationToken cancel = default)
    {
        try
        {
            var data = Gql("StreamQueueQuery", new() { ["slug"] = EventSlug(), ["profile"] = !UseLocalPlayerData() },
                Query("StreamQueue"), require: "data.event");
            Log.LogInformation("Stream queue loaded from StartGG");
            var eventSlug = J.Get(data, "data.event.slug", "");
            var finalData = new JsonObject();
            if (!Json.Truthy(J.Get(data, "data.event.tournament.streamQueue")))
            {
                Log.LogInformation("(No stream queue was found)");
                return finalData;
            }
            foreach (var q in J.List(J.Get(data, "data.event.tournament.streamQueue")))
            {
                var streamName = Json.Truthy(J.Get(q, "stream.streamName")) ? J.Py(J.Get(q, "stream.streamName")) : "";
                var queueData = new JsonObject();
                foreach (var set in J.List(q["sets"]))
                {
                    try { queueData[(queueData.Count + 1).ToString()] = ProcessFutureSet((JsonObject)set, eventSlug); }
                    // One set start.gg sent half of doesn't empty the queue
                    catch (Exception e) { Log.LogError(e, "Stream queue set"); }
                }
                finalData[streamName] = queueData;
            }
            return finalData;
        }
        // Not {}: that's a tournament without stream queues, and would empty the ones shown
        catch (ProviderException e) { return Failed(e, new JsonObject()); }
        catch (Exception e)
        {
            Log.LogError(e, "GetStreamQueue");
            return [];
        }
    }

    /// <summary>start.gg streams are always capacity 1, so a station from GetStations is just its
    /// identifier.</summary>
    public override JsonNode? GetStreamMatchId(JsonNode? station)
    {
        var streamName = station is JsonObject o ? (o.TryGetPropertyValue("identifier", out var id) ? id : "") : station;
        JsonNode? streamSet = null;
        try
        {
            var data = Gql("StreamSetsQuery", new() { ["eventSlug"] = EventSlug() }, Query("StreamSets"), require: "data.event");
            var eventId = J.Get(data, "data.event.id");
            var queues = J.List(J.Get(data, "data.event.tournament.streamQueue")).ToList();
            if (queues.Count > 0)
            {
                var name = (Json.Truthy(streamName) ? J.Str(streamName) ?? throw new InvalidOperationException("Not a stream name") : "").ToLowerInvariant();
                var queue = queues.FirstOrDefault(q => (J.Str(J.Get(q, "stream.streamName")) ?? "").ToLowerInvariant() == name);
                if (queue is not null)
                    streamSet = J.C(J.List(queue["sets"]).FirstOrDefault(s => J.Eq(J.Get(s, "event.id"), eventId)));
            }
        }
        catch (ProviderException e) { return Failed<JsonNode?>(e, null); }
        catch (Exception e) { Log.LogError(e, "GetStreamMatchId"); }
        return streamSet;
    }

    public override JsonArray? GetStationMatchsId(JsonNode? stationId)
    {
        try
        {
            var data = Gql("StationSetsQuery", new()
            {
                ["eventSlug"] = EventSlug(),
                ["filters"] = new JsonObject { ["state"] = new JsonArray(1, 2, 4, 5, 6), ["hideEmpty"] = true },
            }, Query("StationSets"), require: "data.event");
            return J.Array(J.List(J.Get(data, "data.event.sets.nodes"))
                .Where(s => J.Py(J.Get(s, "station.id", "-1")) == J.Py(stationId)).Select(J.C));
        }
        catch (ProviderException e) { return Failed<JsonArray?>(e, null); }
        catch (Exception e)
        {
            Log.LogError(e, "GetStationMatchsId");
            return null;
        }
    }

    /// <summary>The tournament's streams and the event's stations, with the ids start.gg's
    /// assignStream / assignStation take: {"streams": [{id, name}], "stations": [{id, number, stream}]}.</summary>
    public override JsonObject? GetStreamsAndStations(CancellationToken cancel = default)
    {
        JsonObject data;
        try { data = Gql("StreamsStationsQuery", new() { ["eventSlug"] = EventSlug() }, Query("StreamsStations")); }
        catch (ProviderException e) { return Failed(e, new JsonObject { ["streams"] = new JsonArray(), ["stations"] = new JsonArray() }); }
        static bool Enabled(JsonNode s) => s["id"] is not null && s["enabled"]?.GetValueKind() != System.Text.Json.JsonValueKind.False;
        var streams = J.List(J.Get(data, "data.event.tournament.streams")).Where(s => Json.Truthy(s) && Enabled(s))
            .Select(s => new JsonObject { ["id"] = J.C(s["id"]), ["name"] = J.Or(s["streamName"], "") }).ToList();
        var streamNames = new Dictionary<string, JsonNode?>();
        foreach (var s in streams) streamNames.TryAdd(J.Py(s["id"]), s["name"]);
        var stations = J.List(J.Get(data, "data.event.stations.nodes")).Where(s => Json.Truthy(s) && Enabled(s))
            .Select(s => new JsonObject
            {
                ["id"] = J.C(s["id"]),
                ["number"] = J.C(s["number"]),
                ["stream"] = streamNames.TryGetValue(J.Py(s["streamId"]), out var name) ? J.C(name) : "",
            }).OrderBy(s => Json.Number(s["number"]) ?? 0);
        return new JsonObject { ["streams"] = J.Array(streams), ["stations"] = J.Array(stations) };
    }

    // =====================================================
    // SET HISTORY
    // =====================================================
    /// <summary>The display identifier of a set's phase group: a major's (Pools C12) gives C12,
    /// otherwise start.gg gives "1".</summary>
    static JsonNode? PhaseId(JsonNode set) => J.Get(set, "phaseGroup.displayIdentifier") is var id && J.Str(id) == "1" ? "" : J.C(id);

    /// <summary>The characters played, most played first, as the layouts get them.</summary>
    JsonObject CharacterSlot(IEnumerable<JsonNode?> characterIds)
    {
        var result = new JsonObject();
        var index = 0;
        foreach (var (charId, _) in J.MostCommon(characterIds))
        {
            index++;
            if (J.Id(charId) is not { } id || Games.GetCharacterFromStartGGId(id) is not { } character) continue;
            var codename = character.Character.TryGetPropertyValue("codename", out var c) ? J.Py(c) : character.Key;
            result[index.ToString()] = new JsonObject
            {
                ["name"] = character.Character.TryGetPropertyValue("display_name", out var d) ? J.C(d) : codename,
                ["codename"] = codename,
                ["assets"] = Games.GetCharacterAssets(codename, 0),
                ["skin"] = 0,
                ["variant"] = new JsonObject(),
            };
        }
        return new JsonObject { ["character"] = result };
    }

    public override JsonObject GetLastSets(JsonNode? playerID, JsonNode? playerNumber, CancellationToken cancel = default)
    {
        try
        {
            var data = Gql("PlayerLastSetsQuery", new() { ["eventSlug"] = EventSlug(), ["playerID"] = J.C(playerID) }, Query("PlayerLastSets"));
            var setData = new JsonArray();
            foreach (var set in J.List(J.Get(data, "data.event.sets.nodes")))
            {
                if (!Json.Truthy(set["winnerId"]) || (set["slots"] as JsonArray)?.Count is not >= 2) continue;
                var slot0 = J.Dict(set["slots"]![0]);
                var slot1 = J.Dict(set["slots"]![1]);
                static JsonObject FirstPlayer(JsonObject slot) => J.List(J.Get(slot, "entrant.participants")).FirstOrDefault() is { } p ? J.Dict(p["player"]) : [];
                var player1 = FirstPlayer(slot0);
                var player2 = FirstPlayer(slot1);
                var entrant0 = J.Get(slot0, "entrant.id");
                var entrant1 = J.Get(slot1, "entrant.id");
                // Character selections per entrant from the games
                var chars = new Dictionary<string, List<JsonNode?>> { [J.Py(entrant0)] = [] };
                chars.TryAdd(J.Py(entrant1), []);
                foreach (var game in J.List(set["games"]))
                    foreach (var selection in J.List(game["selections"]))
                        if (chars.TryGetValue(J.Py(J.Get(selection, "entrant.id")), out var list) && Json.Truthy(selection["selectionValue"]))
                            list.Add(selection["selectionValue"]);

                // The focused player is in players[0], the opponent in players[1]
                var focusedFirst = J.Eq(player1["id"], playerID);
                var players = focusedFirst ? new[] { "1", "2" } : ["2", "1"];
                JsonNode? Score(string key) => set[key] is { } s ? J.C(s) : "0";
                setData.Add(new JsonObject
                {
                    ["phase_id"] = PhaseId(set),
                    ["phase_name"] = J.C(J.Get(set, "phaseGroup.phase.name")),
                    ["round_name"] = TranslateRoundName(J.Str(set["fullRoundText"])),
                    [$"player{players[0]}_score"] = Score("entrant1Score"),
                    [$"player{players[0]}_seed"] = J.C(slot0.TryGetPropertyValue("initialSeedNum", out var seed0) ? seed0 : 0),
                    [$"player{players[0]}_team"] = J.C(player1["prefix"]),
                    [$"player{players[0]}_name"] = J.C(player1["gamerTag"]),
                    [$"player{players[1]}_score"] = Score("entrant2Score"),
                    [$"player{players[1]}_seed"] = J.C(slot1.TryGetPropertyValue("initialSeedNum", out var seed1) ? seed1 : 0),
                    [$"player{players[1]}_team"] = J.C(player2["prefix"]),
                    [$"player{players[1]}_name"] = J.C(player2["gamerTag"]),
                    ["player_char"] = CharacterSlot(chars.GetValueOrDefault(J.Py(focusedFirst ? entrant0 : entrant1)) ?? []),
                    ["oponent_char"] = CharacterSlot(chars.GetValueOrDefault(J.Py(focusedFirst ? entrant1 : entrant0)) ?? []),
                });
            }
            return new JsonObject { ["playerNumber"] = J.C(playerNumber), ["last_sets"] = setData };
        }
        catch (Exception e)
        {
            Log.LogError(e, "GetLastSets");
            return new JsonObject { ["playerNumber"] = J.C(playerNumber), ["last_sets"] = new JsonArray() };
        }
    }

    public override JsonArray GetCompletedSets(CancellationToken cancel = default)
    {
        try
        {
            var data = Gql("CompletedSetsQuery", new() { ["eventSlug"] = EventSlug() }, Query("CompletedSets"), require: "data.event");
            var setData = new JsonArray();
            foreach (var set in J.List(J.Get(data, "data.event.sets.nodes")))
            {
                if (!Json.Truthy(set["winnerId"]) || (set["slots"] as JsonArray)?.Count is not >= 2) continue;
                var slots = (JsonArray)set["slots"]!;
                var p1 = J.Dict(slots[0]);
                var p2 = J.Dict(slots[1]);

                // Characters played, by participant. A selection without a participant goes to
                // its entrant's only participant.
                var characters = new Dictionary<string, List<string>>();
                var participantsByEntrant = new Dictionary<string, List<JsonNode>>();
                foreach (var slot in slots) participantsByEntrant[J.Py(J.Get(slot, "entrant.id"))] = [.. J.List(J.Get(slot, "entrant.participants"))];
                foreach (var game in J.List(set["games"]))
                    foreach (var selection in J.List(game["selections"]))
                    {
                        var participantId = J.Get(selection, "participant.id");
                        if (participantId is null)
                        {
                            if (participantsByEntrant.GetValueOrDefault(J.Py(J.Get(selection, "entrant.id"))) is not { Count: 1 } participants) continue;
                            participantId = participants[0]["id"];
                        }
                        if (J.Id(selection["selectionValue"]) is { } id && Games.GetCharacterFromStartGGId(id) is { } character)
                        {
                            if (!characters.TryGetValue(J.Py(participantId), out var keys)) characters[J.Py(participantId)] = keys = [];
                            CompletedSets.AddCharacterKey(keys, character.Key);
                        }
                    }

                JsonObject TeamInfo(JsonObject slot)
                {
                    var team = new JsonObject();
                    foreach (var participant in J.List(J.Get(slot, "entrant.participants")))
                    {
                        var player = Json.Truthy(participant["player"]) ? J.Dict(participant["player"]) : [];
                        var (countryCode, stateCode) = StartGGConvert.LocationCodes(J.Get(participant, "user.location"), Context.Countries);
                        team[(team.Count + 1).ToString()] = new JsonObject
                        {
                            ["sponsor"] = J.C(player.TryGetPropertyValue("prefix", out var prefix) ? prefix : ""),
                            ["gamertag"] = J.C(player["gamerTag"]),
                            ["country_code"] = countryCode,
                            ["state_code"] = stateCode,
                            ["character_keys"] = J.Array((characters.GetValueOrDefault(J.Py(participant["id"])) ?? []).Select(k => (JsonNode?)k)),
                        };
                    }
                    return team;
                }

                // Setting the right winner
                var players = J.Eq(J.Get(p1, "entrant.id", 0), set["winnerId"]) ? new[] { "winner", "loser" } : ["loser", "winner"];
                JsonNode? Score(string key) => set[key] is { } s ? J.C(s) : "0";
                setData.Add(new JsonObject
                {
                    ["phase_id"] = PhaseId(set),
                    ["phase_name"] = J.C(J.Get(set, "phaseGroup.phase.name")),
                    ["round_name"] = TranslateRoundName(J.Str(set["fullRoundText"])),
                    [$"{players[0]}_score"] = Score("entrant1Score"),
                    [$"{players[0]}_seed"] = J.C(J.Get(p1, "entrant.initialSeedNum", 0)),
                    [$"{players[0]}_team"] = TeamInfo(p1),
                    // Team names, only useful with more than one player on a team
                    [$"{players[0]}_team_name"] = J.C(J.Get(p1, "entrant.name", "")),
                    [$"{players[1]}_score"] = Score("entrant2Score"),
                    [$"{players[1]}_seed"] = J.C(J.Get(p2, "entrant.initialSeedNum", 0)),
                    [$"{players[1]}_team"] = TeamInfo(p2),
                    [$"{players[1]}_team_name"] = J.C(J.Get(p2, "entrant.name", "")),
                    ["bracket_type"] = J.C(J.Get(set, "phaseGroup.phase.bracketType")),
                });
            }
            return CompletedSets.Finish(setData, Context);
        }
        catch (ProviderException e) { return Failed(e, new JsonArray()); }
        catch (Exception e)
        {
            Log.LogError(e, "GetCompletedSets");
            return [];
        }
    }

    public override JsonObject GetPlayerHistoryStandings(JsonNode? playerID, JsonNode? playerNumber, JsonNode? gameType, CancellationToken cancel = default)
    {
        var historySets = new JsonArray();
        try
        {
            var data = Gql("TournamentHistoryDataQuery", new() { ["playerID"] = J.C(playerID), ["gameID"] = J.C(gameType) },
                Query("PlayerTournamentHistory"));
            foreach (var standing in J.List(J.Get(data, "data.player.recentStandings")))
            {
                if (!Json.Truthy(standing["placement"])) continue;
                JsonObject? entry = null;
                try { entry = ParseHistoryStanding(standing); }
                catch (Exception e) { Log.LogError(e, "Tournament history"); }
                if (entry is not null) historySets.Add(entry);
            }
        }
        catch (Exception e)
        {
            Log.LogError(e, "GetPlayerHistoryStandings");
            historySets = [];
        }
        return new JsonObject { ["playerNumber"] = J.C(playerNumber), ["history_sets"] = historySets };
    }

    /// <summary>A placement of the player's tournament history, null when start.gg sent it
    /// without its event (deleted or hidden events).</summary>
    JsonObject? ParseHistoryStanding(JsonNode standing)
    {
        var ev = J.Dict(J.Get(standing, "entrant.event"));
        if (ev.Count == 0)
        {
            Log.LogWarning("Tournament history: placement without an event: {Standing}", Json.Serialize(standing));
            return null;
        }
        var tournament = J.Dict(ev["tournament"]);
        var picture = J.List(tournament["images"]).FirstOrDefault() is { } image ? J.C(J.Dict(image)["url"]) : null;
        if (!Json.Truthy(picture)) Log.LogInformation("No logo for {Tournament} - {Event}", J.Py(J.Or(tournament["name"], "?")), J.Py(J.Or(ev["name"], "?")));
        return new JsonObject
        {
            ["placement"] = J.C(standing["placement"]),
            ["event_name"] = J.C(ev["name"]),
            ["tournament_name"] = J.C(tournament["name"]),
            ["tournament_picture"] = picture,
            ["entrants"] = J.C(ev["numEntrants"]),
            ["event_date"] = J.C(ev["startAt"]),
            ["seed"] = J.C(J.Get(standing, "entrant.initialSeedNum")),
            ["bracket_type"] = SeedPerformance.EventBracketType(J.List(ev["phases"]).Select(p => J.Str(J.Dict(p)["bracketType"]))),
        };
    }

    /// <summary>The event's last completed sets, for how long sets take: [{id, startedAt,
    /// completedAt, totalGames, dq}].</summary>
    public override JsonArray? GetSetDurations(int count = 40, CancellationToken cancel = default)
    {
        JsonObject data;
        try { data = Gql("SetDurationsQuery", new() { ["eventSlug"] = EventSlug(), ["perPage"] = count }, Query("SetDurations")); }
        catch (ProviderException e) { return Failed<JsonArray?>(e, []); }
        return J.Array(J.List(J.Get(data, "data.event.sets.nodes")).Where(Json.Truthy).Select(s => (JsonNode?)new JsonObject
        {
            ["id"] = J.C(s["id"]),
            ["startedAt"] = J.C(s["startedAt"]),
            ["completedAt"] = J.C(s["completedAt"]),
            ["totalGames"] = J.C(s["totalGames"]),
            ["dq"] = Json.Number(s["entrant1Score"]) == -1 || Json.Number(s["entrant2Score"]) == -1,
        }));
    }

    /// <summary>null when cancelled (Python emitted nothing).</summary>
    public override JsonObject? GetRecentSets(JsonNode id1, JsonNode id2, JsonNode? videogame, JsonNode? requestTime, CancellationToken cancel = default)
    {
        try
        {
            var (pid1, pid2) = (J.Py(id1[0]), J.Py(id2[0]));
            // start.gg gives a player's sets against an opponent (opponentId), most recent first.
            // It can't be combined with a videogame filter, so sets of other games are left out here.
            var (totalPages, nodes) = FetchHeadToHeadPage(pid1, pid2, 1, RecentSetsPerPage);
            if (cancel.IsCancellationRequested) return null;
            totalPages = Math.Min(totalPages, RecentSetsMaxSets / RecentSetsPerPage);
            if (totalPages > 1)
                // A few at a time; the rate limiter paces them
                nodes = [.. nodes, .. StartGGHttp.ParallelMap([.. Enumerable.Range(2, totalPages - 1)], 4,
                    page => FetchHeadToHeadPage(pid1, pid2, page, RecentSetsPerPage).Nodes).SelectMany(n => n)];
            if (cancel.IsCancellationRequested) return null;

            var recentSets = new List<JsonObject>();
            var seen = new HashSet<string>();
            foreach (var set in nodes.OfType<JsonObject>())
            {
                if (!Json.Truthy(set) || !seen.Add(J.Py(set["id"]))) continue;
                var ev = Json.Truthy(set["event"]) ? J.Dict(set["event"]) : [];
                if (J.Py(J.Get(ev, "videogame.id")) != J.Py(videogame)) continue;
                if (ParseRecentSet(set, ev, pid1, pid2) is { } entry) recentSets.Add(entry);
            }
            // Sets of the same event keep start.gg's order
            return new JsonObject
            {
                ["sets"] = J.Array(recentSets.OrderByDescending(s => Json.Number(s["timestamp"]) ?? 0)),
                ["request_time"] = J.C(requestTime),
            };
        }
        catch (Exception e)
        {
            Log.LogError(e, "GetRecentSets");
            return new JsonObject { ["sets"] = new JsonArray(), ["request_time"] = J.C(requestTime) };
        }
    }

    /// <summary>A page of pid1's sets against pid2. If start.gg refuses it (the complexity cap, e.g.
    /// sets with many games), it's asked for again as two pages of half the size.</summary>
    (int TotalPages, List<JsonNode?> Nodes) FetchHeadToHeadPage(string pid1, string pid2, int page, int perPage)
    {
        var data = Gql("HeadToHeadQuery", new() { ["pid1"] = pid1, ["pid2"] = pid2, ["page"] = page, ["perPage"] = perPage }, Query("HeadToHead"));
        var sets = J.Get(data, "data.player.sets");
        if (sets is null && Json.Truthy(data["errors"]) && perPage > 1 && perPage % 2 == 0)
        {
            var first = FetchHeadToHeadPage(pid1, pid2, page * 2 - 1, perPage / 2);
            var second = FetchHeadToHeadPage(pid1, pid2, page * 2, perPage / 2);
            return ((first.TotalPages + 1) / 2, [.. first.Nodes, .. second.Nodes]);
        }
        return ((int)(Json.Number(J.Get(sets, "pageInfo.totalPages", 1)) is { } t && t != 0 ? t : 1),
            [.. J.Get(sets, "nodes") as JsonArray ?? []]);
    }

    JsonObject? ParseRecentSet(JsonObject set, JsonObject ev, string pid1, string pid2)
    {
        try
        {
            if (StartGGConvert.RecentSetPlayer1Slot(set, pid1, pid2) is not { } p1Slot || ev.Count == 0) return null;
            // DQs
            if (Json.Number(set["entrant1Score"]) == -1 || Json.Number(set["entrant2Score"]) == -1) return null;

            var entrantIds = (set["slots"] as JsonArray ?? []).Select(slot => Json.Truthy(J.Get(slot, "entrant.id")) ? J.Py(J.Get(slot, "entrant.id")) : "").ToList();
            var (p1Entrant, p2Entrant) = (entrantIds[p1Slot], entrantIds[1 - p1Slot]);
            var winner = J.Py(set["winnerId"]) == p1Entrant ? 0 : 1;
            JsonNode?[] scores = [set["entrant1Score"], set["entrant2Score"]];
            var score = scores[0] is not null && scores[1] is not null
                ? new JsonArray(J.C(scores[p1Slot]), J.C(scores[1 - p1Slot]))
                : winner == 0 ? new JsonArray("W", "L") : new JsonArray("L", "W");

            // Characters per entrant from the games' selections
            var chars = new Dictionary<string, List<JsonNode?>> { [p1Entrant] = [] };
            chars.TryAdd(p2Entrant, []);
            foreach (var game in J.List(set["games"]))
                foreach (var selection in J.List(game["selections"]))
                {
                    var eid = Json.Truthy(J.Get(selection, "entrant.id")) ? J.Py(J.Get(selection, "entrant.id")) : "";
                    if (chars.TryGetValue(eid, out var list) && Json.Truthy(selection["selectionValue"])) list.Add(selection["selectionValue"]);
                }

            return new JsonObject
            {
                ["id"] = J.C(set["id"]),
                ["tournament"] = J.C(J.Get(ev, "tournament.name")),
                ["event"] = J.C(ev["name"]),
                ["online"] = J.C(ev["isOnline"]),
                ["score"] = score,
                ["timestamp"] = J.C(ev["startAt"]),
                ["winner"] = winner,
                ["round"] = TranslateRoundName(J.Str(set["fullRoundText"])),
                ["phase_name"] = J.C(J.Get(set, "phaseGroup.phase.name")),
                ["phase_id"] = PhaseId(set),
                ["p1_char"] = CharacterSlot(chars[p1Entrant]),
                ["p2_char"] = CharacterSlot(chars[p2Entrant]),
            };
        }
        catch (Exception e)
        {
            Log.LogError(e, "Head to head set");
            return null;
        }
    }

    // =====================================================
    // ENTRANTS AND PLAYERS
    // =====================================================
    JsonObject ProcessEntrantData(JsonNode? entrant, JsonNode? setData = null) =>
        StartGGConvert.ProcessEntrantData(entrant, setData, Games, Context.Countries);

    public override JsonArray FetchEntrants(Action<int, int>? progress = null, CancellationToken cancel = default)
    {
        var players = new JsonArray();
        try
        {
            var eventSlug = EventSlug();
            // Every page or none: entrants missing a page would be pulled as if they were all of them
            var teams = FetchConnection(page => Gql("EventEntrantsListQuery", new() { ["eventSlug"] = eventSlug, ["page"] = page },
                Query("Entrants")), "data.event.entrants", "the event's entrants", cancel);
            if (cancel.IsCancellationRequested) return [];
            var seeds = new Dictionary<string, JsonNode?>();
            foreach (var team in teams.Select(J.Dict))
            {
                var seed = team.TryGetPropertyValue("initialSeedNum", out var s) ? s : 0;
                foreach (var entrant in J.List(team["participants"]))
                {
                    var playerData = ProcessEntrantData(entrant);
                    playerData["seed"] = J.C(seed);
                    seeds[J.Py(playerData["id"]![0])] = seed;
                    players.Add(playerData);
                }
            }
            foreach (var (id, seed) in seeds) PlayerSeeds[id] = J.C(seed);
            Log.LogInformation("Entrants processed: {Count}", players.Count);
        }
        catch (ProviderException e) { return Failed(e, new JsonArray()); }
        catch (Exception e) { Log.LogError(e, "FetchEntrants"); }
        return players;
    }

    bool UseLocalPlayerData() => Context.UseLocalPlayerData();

    /// <summary>Fills playerData's profile fields (LocalProfileFields) from the local player
    /// database. A player not in it yet is looked up on start.gg once and saved to it, so the next
    /// sets find them there.</summary>
    public JsonObject FillFromLocalDB(JsonObject playerData)
    {
        var tag = Tags.MakeTag(J.Str(playerData["prefix"]), J.Str(playerData["gamerTag"]));
        if (tag == "") return playerData;
        if (Context.GetSavedPlayer(tag) is { } saved)
        {
            foreach (var field in LocalProfileFields)
                if (Json.Truthy(saved[field]) && !Json.Truthy(playerData[field])) playerData[field] = J.C(saved[field]);
            return playerData;
        }
        var userId = playerData["id"] is JsonArray { Count: > 1 } ids ? ids[1] : null;
        if (Json.Truthy(userId) && GetUserProfile(userId!) is { Count: > 0 } profile)
        {
            foreach (var (k, v) in profile) playerData[k] = J.C(v);
            var player = new JsonObject { ["prefix"] = J.C(playerData["prefix"]), ["gamerTag"] = J.C(playerData["gamerTag"]) };
            foreach (var (k, v) in profile) player[k] = J.C(v);
            Context.SavePlayers([player]);
        }
        return playerData;
    }

    /// <summary>The LocalProfileFields of a start.gg user, {} when they have none, or null when the
    /// request failed (not cached: tried again next time). Kept for the session.</summary>
    public JsonObject? GetUserProfile(JsonNode userId)
    {
        if (_profileCache.TryGetValue(J.Py(userId), out var cached)) return (JsonObject)cached.DeepClone();
        JsonObject data;
        try { data = Gql("UserProfileQuery", new() { ["id"] = J.C(userId) }, Query("UserProfile")); }
        catch (ProviderException e)
        {
            Log.LogError("{Error}", e.ToString());
            return null;
        }
        var user = J.Get(data, "data.user");
        if (!Json.Truthy(user)) return data.Count == 0 || Json.Truthy(data["errors"]) ? null : [];
        var parsed = ProcessEntrantData(new JsonObject { ["player"] = new JsonObject(), ["user"] = J.C(user) });
        var profile = new JsonObject();
        foreach (var field in LocalProfileFields)
            if (Json.Truthy(parsed[field])) profile[field] = J.C(parsed[field]);
        _profileCache[J.Py(userId)] = profile;
        return (JsonObject)profile.DeepClone();
    }

    /// <summary>Mains for entrants loaded with GetTournamentPhaseGroup, whose query doesn't embed
    /// each entrant's sets (that pushed start.gg's complexity over its cap on larger brackets):
    /// fetched here per player. Without blocking, only cached ones (the others are fetched in the
    /// background).</summary>
    public override JsonObject EnrichPlayerData(JsonObject playerData, bool blocking = true)
    {
        if (playerData.Count == 0 || Json.Truthy(playerData["mains"]) || MainsKey(playerData) is not StartGGMainsKey key) return playerData;
        JsonObject? mains;
        if (_mainsCache.TryGetValue(key, out var cached)) mains = cached;
        else if (!blocking) return playerData;
        else mains = FetchMains(key);
        if (Json.Truthy(mains)) playerData["mains"] = J.C(mains);
        return playerData;
    }

    // =====================================================
    // PLAYER MAINS
    // =====================================================
    /// <summary>What a player's mains are cached by: their start.gg user and the game, null if
    /// either is unknown.</summary>
    public override object? MainsKey(JsonObject? playerData) =>
        J.Str(playerData?["startgg_user_slug"]) is { Length: > 0 } slug && J.Id(Games.SelectedGame["smashgg_game_id"]) is { } id and not 0
            ? new StartGGMainsKey(slug, id) : null;

    public override bool IsMainsCached(object key) => key is StartGGMainsKey k && _mainsCache.ContainsKey(k);

    /// <summary>A player's mains (by MainsKey), cached for the event. Null if the request failed:
    /// that isn't cached, so it's retried next time.</summary>
    public override JsonObject? FetchMains(object key)
    {
        if (key is not StartGGMainsKey k) return null;
        if (_mainsCache.TryGetValue(k, out var cached)) return (JsonObject)cached.DeepClone();
        var mains = FetchUserMains(k.Slug, k.VideogameId);
        if (mains is not null) _mainsCache[k] = (JsonObject)mains.DeepClone();
        return mains;
    }

    public override JsonObject? GetCachedMains(JsonObject? playerData) =>
        MainsKey(playerData) is StartGGMainsKey k && _mainsCache.TryGetValue(k, out var mains) ? (JsonObject)mains.DeepClone() : null;

    /// <summary>A start.gg user's mains in a game: {game codename: [[character], ...]}, or {}.</summary>
    public JsonObject GetUserMains(string? slug, JsonNode? videogameId) => FetchUserMains(slug, videogameId) ?? [];

    /// <summary>GetUserMains, but null when the request itself failed, to tell "no mains" from
    /// "try again".</summary>
    JsonObject? FetchUserMains(string? slug, JsonNode? videogameId)
    {
        if (string.IsNullOrEmpty(slug) || !Json.Truthy(videogameId)) return [];
        JsonObject data;
        try { data = Gql("UserMainsQuery", new() { ["userSlug"] = slug, ["videogameId"] = J.C(videogameId) }, Query("UserMains")); }
        catch (ProviderException e)
        {
            Log.LogError("{Error}", e.ToString());
            return null;
        }
        if (Json.Truthy(data["errors"]) || !Json.Truthy(data["data"])) return null;
        var player = J.Get(data, "data.user.player");
        if (!Json.Truthy(player)) return [];
        var startggMains = ProcessEntrantData(new JsonObject { ["player"] = J.C(player) })["startggMains"] as JsonArray ?? [];
        if (!Json.Truthy(Games.SelectedGame["codename"])) return [];
        var mains = J.Array(startggMains.Select(m => J.Id(m![0]) is { } id ? Games.GetCharacterFromStartGGId(id) : null)
            .Where(c => c is not null).Select(c => (JsonNode?)new JsonArray(c!.Value.Key)));
        return mains.Count > 0 ? new JsonObject { [J.Py(Games.SelectedGame["codename"])] = mains } : [];
    }

    // =====================================================
    // STANDINGS
    // =====================================================
    public override JsonArray GetStandings(int playerNumber, Action<int, int>? progress = null, CancellationToken cancel = default)
    {
        try
        {
            var eventSlug = EventSlug();
            // Each placement is its own page: an entrant's sets (for their mains) are too heavy to
            // ask for several entrants at once without going over the complexity cap. A placement
            // that can't be fetched fails the standings: left out, everyone after it would move up.
            JsonObject? FetchPlacement(int placement) => cancel.IsCancellationRequested ? null
                : Gql("TournamentStandingsQuery", new() { ["playerNumber"] = placement, ["eventSlug"] = eventSlug },
                    Query("TournamentStandings"), require: "data.event.standings");

            // Page 1 says how many entrants there are, so no requests are sent past the last one
            var first = FetchPlacement(1);
            if (cancel.IsCancellationRequested) return [];
            var total = J.Get(first, "data.event.standings.pageInfo.total");
            var count = Json.Number(total) is { } t && t == Math.Floor(t) ? Math.Min(playerNumber, (int)t) : playerNumber;

            var pages = new JsonObject?[Math.Max(count, 1) + 1];
            pages[1] = first;
            var done = 1;
            var progressLock = new Lock();
            progress?.Invoke(done, count);
            // A few at a time. How many are sent a minute is the rate limiter's business.
            StartGGHttp.ParallelMap([.. Enumerable.Range(2, Math.Max(0, count - 1))], 6, placement =>
            {
                var page = FetchPlacement(placement);
                lock (progressLock)
                {
                    pages[placement] = page;
                    progress?.Invoke(++done, count);
                }
                return 0;
            });
            if (cancel.IsCancellationRequested) return [];

            var teams = new JsonArray();
            foreach (var standing in Enumerable.Range(1, Math.Max(0, count)).SelectMany(p => J.Get(pages[p], "data.event.standings.nodes") as JsonArray ?? []))
            {
                var team = new JsonObject();
                var participants = J.List(J.Get(standing, "entrant.participants")).ToList();
                if (participants.Count > 1) team["name"] = J.C(J.Get(standing, "entrant.name"));
                var players = new JsonArray();
                team["players"] = players;
                team["wins"] = J.C(J.Get(standing, "setRecordWithoutByes.wins", 0));
                team["losses"] = J.C(J.Get(standing, "setRecordWithoutByes.losses", 0));
                team["winPercentage"] = J.C(J.Get(standing, "setRecordWithoutByes.winPercentage", "N/A"));
                var sets = J.Get(standing, "entrant.paginatedSets.nodes");
                var seed = J.Get(standing, "entrant.initialSeedNum");
                foreach (var entrant in participants)
                {
                    var playerData = ProcessEntrantData(entrant, sets);
                    if (Json.Number(seed) is { } s && s == Math.Floor(s)) playerData["seed"] = J.C(seed);
                    players.Add(playerData);
                }
                teams.Add(team);
            }
            return teams;
        }
        catch (ProviderException e) { return Failed(e, new JsonArray()); }
        catch (Exception e)
        {
            Log.LogError(e, "GetStandings");
            return [];
        }
    }
}
