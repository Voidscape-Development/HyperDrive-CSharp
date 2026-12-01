using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Tournament;

/// <summary>
/// The one HTTP client every start.gg request goes through (and the reporter's), so the HTTPS
/// connection is kept alive instead of a new TCP + TLS handshake for every query. Like the
/// requests session it replaces, it keeps no cookies. Timeouts are per request.
/// </summary>
public static class StartGGHttp
{
    // start.gg's site API. Not the official one (api.start.gg/gql/alpha, which StartGGReporter
    // uses to report sets): several of the queries here ask for fields its schema doesn't have.
    public const string GqlUrl = "https://www.start.gg/api/-/gql";
    public const string SiteUrl = "https://www.start.gg/";
    public const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/144.0.0.0 Safari/537.36";

    public static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = true,
        MaxConnectionsPerServer = 16,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.All,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    static readonly ConcurrentDictionary<string, string> Queries = new();

    /// <summary>The text of src/TournamentDataProvider/StartGG&lt;name&gt;Query.txt under root.</summary>
    public static string ReadQuery(string root, string name) => Queries.GetOrAdd(
        Path.GetFullPath(Path.Combine(root, "src", "TournamentDataProvider", $"StartGG{name}Query.txt")), File.ReadAllText);

    /// <summary>f of each item with a few workers at once, results in the items' order. The first
    /// exception of an item is thrown as is.</summary>
    internal static List<T> ParallelMap<T>(IReadOnlyList<int> items, int workers, Func<int, T> f)
    {
        var results = new T[items.Count];
        try { Parallel.For(0, items.Count, new ParallelOptions { MaxDegreeOfParallelism = workers }, i => results[i] = f(items[i])); }
        catch (AggregateException e) { ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw(); }
        return [.. results];
    }
}

/// <summary>
/// What every start.gg request waits on before it's sent, whichever thread sends it: a token
/// bucket (rate requests every per seconds, burst at once after a quiet while), and a time before
/// which nothing is sent, set when start.gg answers 429 so every caller backs off, not just the
/// one that got it. Background requests (players' mains fetched ahead of time) are paced
/// further: one every backgroundInterval seconds, and only while reserve requests are left for
/// what the user is waiting for.
/// </summary>
public sealed class RateLimiter
{
    // start.gg allows 80 requests a minute; half the budget at most for background requests
    public const double RateDefault = 80, PerSecsDefault = 60, BackgroundIntervalSecs = 1.5;
    public const int BurstDefault = 60, ReserveDefault = 20;

    readonly Lock _lock = new();
    readonly Func<double> _clock;
    readonly Action<double> _sleep;
    readonly double _interval, _backgroundInterval;
    readonly int _burst, _reserve;
    readonly AsyncLocal<bool> _background = new();
    // When the bucket is full again (a token comes back every interval)
    double _fullAt, _blockedUntil, _nextBackgroundAt;

    public RateLimiter(double rate = RateDefault, double per = PerSecsDefault, int burst = BurstDefault,
        Func<double>? clock = null, Action<double>? sleep = null, double backgroundInterval = BackgroundIntervalSecs,
        int reserve = ReserveDefault)
    {
        _interval = per / rate;
        _burst = Math.Max(1, burst);
        _clock = clock ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        _sleep = sleep ?? (s => Thread.Sleep(TimeSpan.FromSeconds(s)));
        _backgroundInterval = backgroundInterval;
        _reserve = Math.Max(0, Math.Min(reserve, _burst - 1));
        _fullAt = _clock();
    }

    /// <summary>Waits until a request may be sent, and counts it. Requests are let through in the
    /// order they asked. Returns how long it waited.</summary>
    public double Acquire(bool? background = null)
    {
        var bg = background ?? _background.Value;
        double now, at;
        lock (_lock)
        {
            now = _clock();
            // A request may go when the bucket, emptied by burst requests, has a token back;
            // background ones leave reserve in it
            var keep = bg ? _reserve : 0;
            at = Math.Max(Math.Max(now, _fullAt - (_burst - 1 - keep) * _interval), _blockedUntil);
            if (bg)
            {
                at = Math.Max(at, _nextBackgroundAt);
                _nextBackgroundAt = at + _backgroundInterval;
            }
            _fullAt = Math.Max(_fullAt, at) + _interval;
        }
        var wait = at - now;
        if (wait > 0)
        {
            _sleep(wait);
            // start.gg said to back off while this one waited
            double more;
            lock (_lock) more = _blockedUntil - at;
            if (more > 0) _sleep(more);
        }
        return Math.Max(0, wait);
    }

    /// <summary>start.gg is rate limiting: nothing is sent for seconds, by anyone.</summary>
    public void BackOff(double seconds)
    {
        lock (_lock) _blockedUntil = Math.Max(_blockedUntil, _clock() + Math.Max(0, seconds));
    }

    /// <summary>using (limiter.Background()): the requests sent inside (and by the tasks started
    /// there) are background ones.</summary>
    public IDisposable Background()
    {
        var before = _background.Value;
        _background.Value = true;
        return new Restore(() => _background.Value = before);
    }

    sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

/// <summary>
/// Talks to start.gg's API (StartGGClient.py): one rate limiter every request goes through,
/// retries while start.gg is rate limiting or having server trouble, typed errors when a request
/// fails, and fetching the pages of a paged query in parallel.
/// </summary>
public sealed class StartGGClient
{
    // Status codes worth trying again: rate limiting and server-side errors. Anything else (bad
    // query, auth, not found) fails the same way every time.
    static readonly HashSet<int> RetryStatusCodes = [429, 500, 502, 503, 504];
    public const double MaxRetryDelaySecs = 8;
    // start.gg answers a query it refuses (the complexity cap, a field it doesn't know) with these
    // and its "errors": an answer, for the caller
    static readonly HashSet<int> GraphQLErrorStatusCodes = [400, 422];

    // Shared by every client: start.gg counts the requests of the whole app
    public static readonly RateLimiter SharedLimiter = new();

    readonly HttpClient _http;
    readonly Action<double> _sleep;
    readonly ILogger _log;

    public double TimeoutSecs { get; set; }
    public RateLimiter Limiter { get; }

    /// <summary>The shared HTTP client and limiter, or others (tests). A client given its own
    /// HTTP client or sleep gets its own limiter, on a clock that only passes when slept, so its
    /// waits are exactly the ones asked for.</summary>
    public StartGGClient(double timeoutSecs = 20, HttpClient? http = null, Action<double>? sleep = null,
        RateLimiter? limiter = null, ILogger? logger = null)
    {
        TimeoutSecs = timeoutSecs;
        _http = http ?? StartGGHttp.Shared;
        _sleep = sleep ?? (s => Thread.Sleep(TimeSpan.FromSeconds(s)));
        _log = logger ?? NullLogger.Instance;
        if (limiter is null && (http is not null || sleep is not null))
        {
            var now = 0.0;
            var inner = _sleep;
            _sleep = s => { inner(s); now += s; };
            limiter = new RateLimiter(clock: () => now, sleep: _sleep);
        }
        Limiter = limiter ?? SharedLimiter;
    }

    /// <summary>
    /// Sends a request (a POST with json, or a GET) and returns its JSON object. Waits for the rate
    /// limiter first, and retries (with backoff) while start.gg is rate limiting or having server
    /// trouble. Throws a ProviderException when it failed: the network, a status that isn't a
    /// success, or an answer that isn't a JSON object. A query start.gg refused comes back with its
    /// "errors", like any answer.
    /// </summary>
    public JsonObject Query(string url, HttpMethod method, JsonObject? json = null, int retries = 5, double? timeout = null)
    {
        var name = (string?)json?["operationName"] ?? url;
        int status = 0;
        string text = "";
        HttpResponseHeaders? headers = null;
        for (var attempt = 0; attempt <= retries; attempt++)
        {
            var lastAttempt = attempt == retries;
            Limiter.Acquire();
            try
            {
                (status, text, headers) = Send(url, method, json, timeout ?? TimeoutSecs);
            }
            catch (HttpRequestException e)
            {
                // Dropped/refused connections are usually transient
                if (lastAttempt) throw new ProviderException($"start.gg {name}: {e.GetType().Name}: {e.Message}", inner: e);
                _sleep(Math.Min(0.5 * Math.Pow(2, attempt), MaxRetryDelaySecs));
                continue;
            }
            catch (Exception e)
            {
                // Timeouts aren't retried: each one already waited a while
                throw new ProviderException($"start.gg {name}: {e.GetType().Name}: {e.Message}", inner: e);
            }
            if (status == 200 || !RetryStatusCodes.Contains(status) || lastAttempt) break;

            var delay = RetryAfter(headers, Math.Min(0.5 * Math.Pow(2, attempt), MaxRetryDelaySecs))!.Value;
            _log.LogWarning("start.gg {Name} returned {Status}, retrying in {Delay}s", name, status, delay);
            // Everyone waits, this request included (at its next Acquire)
            if (status == 429) Limiter.BackOff(delay);
            else _sleep(delay);
        }

        if (status != 200) _log.LogWarning("start.gg {Name} returned {Status}", name, status);
        // Out of retries: the others still shouldn't pile on
        if (status == 429) Limiter.BackOff(RetryAfter(headers, MaxRetryDelaySecs)!.Value);

        JsonNode? parsed;
        try { parsed = JsonNode.Parse(text); }
        catch (Exception e)
        {
            if (status != 200) throw ProviderErrors.FromHttpStatus(status, $"start.gg {name} returned {status}");
            throw new ProviderException($"start.gg {name} didn't return JSON", inner: e);
        }
        // Callers read it as an object: a null or a list (an error page, a proxy) is a failed request
        if (parsed is not JsonObject body)
        {
            var kind = parsed?.GetValueKind().ToString() ?? "null";
            _log.LogWarning("start.gg {Name} returned {Kind}", name, kind);
            if (status != 200) throw ProviderErrors.FromHttpStatus(status, $"start.gg {name} returned {status}");
            throw new ProviderException($"start.gg {name} returned {kind}");
        }
        if (status != 200 && !(GraphQLErrorStatusCodes.Contains(status) && Json.Truthy(body["errors"])))
        {
            var message = Json.Truthy(body["message"]) ? Json.PyText(body["message"]) : Json.Truthy(body["errors"]) ? Json.PyText(body["errors"]) : "";
            throw ProviderErrors.FromHttpStatus(status, $"start.gg {name} returned {status} {message}".Trim(), body,
                status == 429 ? RetryAfter(headers, null) : null);
        }
        // GraphQL errors (e.g. the complexity cap) come back as a 200, so they'd otherwise look
        // like an empty result
        if (Json.Truthy(body["errors"])) _log.LogWarning("start.gg {Name} returned errors: {Errors}", name, Json.Serialize(body["errors"]));
        return body;
    }

    (int Status, string Text, HttpResponseHeaders Headers) Send(string url, HttpMethod method, JsonObject? json, double timeout)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("client-version", "20");
        request.Headers.TryAddWithoutValidation("User-Agent", StartGGHttp.UserAgent);
        if (json is not null)
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json.ToJsonString()));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        try
        {
            using var response = _http.SendAsync(request, cts.Token).GetAwaiter().GetResult();
            var text = response.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
            return ((int)response.StatusCode, text, response.Headers);
        }
        catch (OperationCanceledException e) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException($"No answer in {timeout}s", e);
        }
    }

    /// <summary>The seconds start.gg's Retry-After says to wait, up to twice the longest backoff,
    /// else fallback.</summary>
    static double? RetryAfter(HttpResponseHeaders? headers, double? fallback) =>
        headers is not null && headers.TryGetValues("Retry-After", out var values)
        && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            ? Math.Min(seconds, MaxRetryDelaySecs * 2) : fallback;

    /// <summary>Query(), for the callers that don't tell a failed request from an empty answer:
    /// what start.gg answered if it's a JSON object (whatever its status), else {}.</summary>
    public JsonObject Request(string url, HttpMethod method, JsonObject? json = null, int retries = 5, double? timeout = null)
    {
        try { return Query(url, method, json, retries, timeout); }
        catch (ProviderException e)
        {
            _log.LogError("{Error}", e.ToString());
            return e.Response as JsonObject ?? [];
        }
        catch (Exception e)
        {
            _log.LogError(e, "start.gg request failed");
            return [];
        }
    }

    /// <summary>[fetchPage(1), fetchPage(2)...]. Page 1 tells how many pages there are (at
    /// totalPagesPath); the rest are fetched in parallel, a few at a time (how many are sent a
    /// minute is the rate limiter's business). Results stay in page order. A page that throws
    /// fails them all.</summary>
    public static List<JsonObject> FetchAllPages(Func<int, JsonObject> fetchPage, string totalPagesPath, CancellationToken cancel = default)
    {
        var first = fetchPage(1);
        var pages = new List<JsonObject> { first };
        var totalPages = (int)(Json.Number(JsonPath.Get(first, totalPagesPath)) ?? 1);
        if (totalPages > 1 && !cancel.IsCancellationRequested)
            pages.AddRange(StartGGHttp.ParallelMap([.. Enumerable.Range(2, totalPages - 1)], 4, fetchPage));
        return pages;
    }
}
