using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Tournament;

/// <summary>The requests to start.gg's official API that report and change sets (GameReport.py).</summary>
public static class StartGGMutations
{
    public const string MarkInProgress = """

        mutation MarkSetInProgress($setId: ID!) {
          markSetInProgress(setId: $setId) { id state }
        }
        """;
    public const string UpdateSet = """

        mutation UpdateBracketSet($setId: ID!, $winnerId: ID, $gameData: [BracketSetGameDataInput]) {
          updateBracketSet(setId: $setId, winnerId: $winnerId, gameData: $gameData) { id state }
        }
        """;
    public const string ReportSet = """

        mutation ReportBracketSet($setId: ID!, $winnerId: ID, $gameData: [BracketSetGameDataInput]) {
          reportBracketSet(setId: $setId, winnerId: $winnerId, gameData: $gameData) { id state }
        }
        """;
    /// <summary>A DQ: the set is won by winnerId, without games.</summary>
    public const string ReportDQ = """

        mutation ReportBracketSetDQ($setId: ID!, $winnerId: ID!) {
          reportBracketSet(setId: $setId, winnerId: $winnerId, isDQ: true) { id state }
        }
        """;
    public const string ResetSet = """

        mutation ResetSet($setId: ID!) {
          resetSet(setId: $setId) { id state }
        }
        """;
    /// <summary>Getting a set to where it'll be played, from the stream queue.</summary>
    public const string MarkSetCalled = """

        mutation MarkSetCalled($setId: ID!) {
          markSetCalled(setId: $setId) { id state }
        }
        """;
    public const string AssignStream = """

        mutation AssignStream($setId: ID!, $streamId: ID!) {
          assignStream(setId: $setId, streamId: $streamId) { id state }
        }
        """;
    public const string AssignStation = """

        mutation AssignStation($setId: ID!, $stationId: ID!) {
          assignStation(setId: $setId, stationId: $stationId) { id state }
        }
        """;
    public const string CurrentUser = """

        query CurrentUser {
          currentUser { id slug player { gamerTag } }
        }
        """;
}

/// <summary>start.gg refused the request: retrying won't help.</summary>
public sealed class ReportException(string message) : Exception(message);

/// <summary>The network or start.gg failed: retrying might help.</summary>
public sealed class RetryableReportException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A request of a scoreboard's queue: what Submit returns and RequestFinished says the
/// outcome of.</summary>
public sealed class ReportRequest(string kind, string setId, JsonObject variables)
{
    public string Kind { get; } = kind;
    public string SetId { get; } = setId;
    public JsonObject Variables { get; } = variables;
    public int Attempt { get; set; }
}

/// <summary>A scoreboard's reporting state (one of the Status* constants), with what went wrong.</summary>
public sealed record ReportStatus(string State, string Message = "", string? SetId = null, double? Time = null);

/// <summary>
/// Reports sets to start.gg through its official API (StartGGReporter.py), with the start.gg API
/// token set in Settings > API Keys (from an account that's an admin of the tournament). Each
/// scoreboard has its own queue of requests: they're sent one at a time, in order, newer game
/// updates replace ones not sent yet, and requests that fail because of the network are retried.
/// The events are raised on the thread that sent the request.
/// </summary>
public sealed class StartGGReporter(SettingsManager settings, HttpClient? http = null, IReadOnlyList<double>? retryDelays = null, ILogger? logger = null)
{
    public const string ApiUrl = "https://api.start.gg/gql/alpha";
    public const double TimeoutSecs = 20;
    /// <summary>Seconds before each retry.</summary>
    public static readonly double[] DefaultRetryDelays = [2, 5, 10, 20, 30];

    public const string KindStart = "start", KindUpdate = "update", KindReport = "report", KindReset = "reset";
    // Not tied to a scoreboard, see RunAction
    public const string KindCall = "call", KindAssignStream = "assign_stream", KindAssignStation = "assign_station";

    public const string StatusIdle = "idle", StatusPending = "pending", StatusSending = "sending", StatusSynced = "synced",
        StatusReported = "reported", StatusError = "error", StatusRetrying = "retrying";

    static readonly Dictionary<string, string> ActionQueries = new()
    {
        [KindCall] = StartGGMutations.MarkSetCalled,
        [KindAssignStream] = StartGGMutations.AssignStream,
        [KindAssignStation] = StartGGMutations.AssignStation,
    };

    static readonly Dictionary<string, string> QueueQueries = new()
    {
        [KindStart] = StartGGMutations.MarkInProgress,
        [KindUpdate] = StartGGMutations.UpdateSet,
        [KindReport] = StartGGMutations.ReportSet,
        [KindReset] = StartGGMutations.ResetSet,
    };

    readonly HttpClient _http = http ?? StartGGHttp.Shared;
    readonly IReadOnlyList<double> _delays = retryDelays ?? DefaultRetryDelays;
    readonly ILogger _log = logger ?? NullLogger.Instance;
    readonly Lock _lock = new();
    // Scoreboard number -> its requests, the first one being sent
    readonly Dictionary<int, List<ReportRequest>> _queues = [];
    readonly HashSet<int> _sending = [];
    readonly Dictionary<int, ReportStatus> _status = [];

    /// <summary>Scoreboard number: its status changed.</summary>
    public event Action<int>? StatusChanged;
    /// <summary>Scoreboard number, set id: the set was reported.</summary>
    public event Action<int, string>? SetReported;
    /// <summary>Scoreboard number, set id: the set was reset on start.gg.</summary>
    public event Action<int, string>? SetReset;
    /// <summary>Scoreboard number, the request, whether start.gg took it: false once it's given up
    /// on (refused, or out of retries).</summary>
    public event Action<int, ReportRequest, bool>? RequestFinished;

    public string Token() => (settings.Get<string?>("api_keys.startgg", "") ?? "").Trim();
    public bool HasToken() => Token() != "";

    /// <summary>Sets of a bracket that hasn't started only have preview ids.</summary>
    public static bool IsReportableSetId(string? setId) => !string.IsNullOrEmpty(setId) && setId.All(char.IsAsciiDigit);

    // =====================================================
    // SENDING
    // =====================================================
    /// <summary>Runs a request on start.gg's API and returns its data.</summary>
    public async Task<JsonObject> Send(string query, JsonObject variables, string? token = null, CancellationToken cancel = default)
    {
        token = string.IsNullOrEmpty(token) ? Token() : token;
        if (token == "") throw new ReportException("No start.gg API token. Set one in Settings > API Keys.");
        int status;
        string text;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(TimeSpan.FromSeconds(TimeoutSecs));
            using var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(new JsonObject { ["query"] = query, ["variables"] = variables.DeepClone() }.ToJsonString())),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _http.SendAsync(request, cts.Token);
            status = (int)response.StatusCode;
            text = await response.Content.ReadAsStringAsync(cts.Token);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            throw new RetryableReportException(e.Message, e);
        }
        if (status == 429 || status >= 500) throw new RetryableReportException($"start.gg answered {status}");
        JsonObject body;
        try { body = JsonNode.Parse(text) as JsonObject ?? throw new ReportException($"start.gg answered {status} with something that isn't a JSON object"); }
        catch (System.Text.Json.JsonException) { throw new RetryableReportException($"start.gg answered {status} with something that isn't JSON"); }
        if (status is 401 or 403) throw new ReportException(J.Truthy(body["message"]) ? J.Py(body["message"]) : "The start.gg API token was refused");
        if (J.Truthy(body["errors"]))
            throw new ReportException(string.Join("; ", J.List(body["errors"]).Select(e => J.Truthy(J.Dict(e)["message"]) ? J.Py(e["message"]) : J.Py(e))));
        if (body["success"]?.GetValueKind() == System.Text.Json.JsonValueKind.False)
            throw new ReportException(J.Truthy(body["message"]) ? J.Py(body["message"]) : "start.gg refused the request");
        return J.Truthy(body["data"]) ? body["data"]!.DeepClone() as JsonObject ?? [] : [];
    }

    /// <summary>Send(), tried again after each of delays while the network or start.gg fails.</summary>
    public async Task<JsonObject> SendRetrying(string query, JsonObject variables, string? token = null,
        IReadOnlyList<double>? delays = null, CancellationToken cancel = default)
    {
        delays ??= _delays;
        for (var attempt = 0; ; attempt++)
        {
            try { return await Send(query, variables, token, cancel); }
            catch (RetryableReportException) when (attempt < delays.Count && !cancel.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(delays[attempt]), cancel);
            }
        }
    }

    // =====================================================
    // STATUS
    // =====================================================
    public ReportStatus Status(int scoreboard)
    {
        lock (_lock) return _status.GetValueOrDefault(scoreboard) ?? new ReportStatus(StatusIdle);
    }

    void SetStatus(int scoreboard, string state, string message = "", string? setId = null)
    {
        lock (_lock)
            _status[scoreboard] = new ReportStatus(state, message, setId ?? Status(scoreboard).SetId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        StatusChanged?.Invoke(scoreboard);
    }

    public bool Busy(int scoreboard)
    {
        lock (_lock) return _queues.GetValueOrDefault(scoreboard)?.Count > 0;
    }

    // =====================================================
    // REQUEST QUEUE
    // =====================================================
    /// <summary>Drops requests not sent yet, e.g. another set was loaded.</summary>
    public void Clear(int scoreboard)
    {
        lock (_lock)
        {
            var queue = _queues.GetValueOrDefault(scoreboard) ?? [];
            _queues[scoreboard] = _sending.Contains(scoreboard) ? [.. queue.Take(1)] : [];
            SetStatus(scoreboard, StatusIdle);
        }
    }

    /// <summary>Queues a request. Returns it (null if it can't be sent), the one RequestFinished
    /// says the outcome of.</summary>
    public ReportRequest? Submit(int scoreboard, string kind, string? setId, JsonObject? variables = null)
    {
        lock (_lock)
        {
            if (!IsReportableSetId(setId))
            {
                SetStatus(scoreboard, StatusError, "This set can't be reported: its bracket hasn't started on start.gg yet", setId);
                return null;
            }
            var vars = (JsonObject?)variables?.DeepClone() ?? [];
            vars["setId"] = setId;
            var request = new ReportRequest(kind, setId!, vars);
            if (!_queues.TryGetValue(scoreboard, out var queue)) _queues[scoreboard] = queue = [];
            // Only the latest games matter
            if (kind == KindUpdate)
            {
                var start = _sending.Contains(scoreboard) ? 1 : 0;
                for (var i = queue.Count - 1; i >= start; i--)
                    if (queue[i].Kind == KindUpdate) queue.RemoveAt(i);
            }
            queue.Add(request);
            if (!_sending.Contains(scoreboard))
            {
                SetStatus(scoreboard, StatusPending, "", setId);
                Next(scoreboard);
            }
            return request;
        }
    }

    void Next(int scoreboard)
    {
        ReportRequest request;
        lock (_lock)
        {
            if (_queues.GetValueOrDefault(scoreboard) is not { Count: > 0 } queue || _sending.Contains(scoreboard)) return;
            request = queue[0];
            _sending.Add(scoreboard);
            SetStatus(scoreboard, StatusSending, "", request.SetId);
        }
        var query = QueueQueries[request.Kind];
        var token = Token();
        _ = Task.Run(async () =>
        {
            (bool Ok, bool Retry, string Message) result;
            try
            {
                await Send(query, request.Variables, token);
                result = (true, false, "");
            }
            catch (RetryableReportException e) { result = (false, true, e.Message); }
            catch (Exception e)
            {
                if (e is not ReportException) _log.LogError(e, "start.gg request");
                result = (false, false, e.Message);
            }
            Done(scoreboard, request, result.Ok, result.Retry, result.Message);
        });
    }

    void Done(int scoreboard, ReportRequest request, bool ok, bool retry, string message)
    {
        lock (_lock)
        {
            _sending.Remove(scoreboard);
            var queue = _queues.GetValueOrDefault(scoreboard) ?? [];
            if (ok)
            {
                if (queue.Count > 0 && queue[0] == request) queue.RemoveAt(0);
                _log.LogInformation("start.gg: {Kind} for set {SetId} done", request.Kind, request.SetId);
                if (request.Kind == KindReport)
                {
                    SetStatus(scoreboard, StatusReported, "", request.SetId);
                    SetReported?.Invoke(scoreboard, request.SetId);
                }
                else if (request.Kind == KindReset)
                {
                    SetStatus(scoreboard, StatusIdle, "Set reset on start.gg", request.SetId);
                    SetReset?.Invoke(scoreboard, request.SetId);
                }
                else SetStatus(scoreboard, StatusSynced, "", request.SetId);
                RequestFinished?.Invoke(scoreboard, request, true);
                Next(scoreboard);
                return;
            }

            _log.LogError("start.gg: {Kind} for set {SetId} failed: {Message}", request.Kind, request.SetId, message);
            if (retry && request.Attempt < _delays.Count)
            {
                var delay = _delays[request.Attempt++];
                SetStatus(scoreboard, StatusRetrying, string.Format(CultureInfo.InvariantCulture, "{0} Retrying in {1}s.", message, delay), request.SetId);
                // Kept at the front of the queue, unless it was cleared meanwhile
                _ = Task.Delay(TimeSpan.FromSeconds(delay)).ContinueWith(_ => Next(scoreboard), TaskScheduler.Default);
                return;
            }

            // Given up: what's left can't go through without it
            if (queue.Count > 0 && queue[0] == request) queue.RemoveAt(0);
            RequestFinished?.Invoke(scoreboard, request, false);
            // A start isn't worth stopping the rest for
            if (request.Kind != KindStart) _queues[scoreboard] = [.. queue.Where(r => r.Kind == KindReset)];
            SetStatus(scoreboard, StatusError, message, request.SetId);
            Next(scoreboard);
        }
    }

    /// <summary>Sends again what failed last (given by the caller, as the games may have changed since).</summary>
    public ReportRequest? Retry(int scoreboard, ReportRequest? request) =>
        request is null ? null : Submit(scoreboard, request.Kind, request.SetId, request.Variables);

    // =====================================================
    // OTHER ACTIONS
    // =====================================================
    /// <summary>Calls a set, or assigns it to a stream or a station, on start.gg. Not queued like
    /// reports: it's one request, retried while the network fails. (ok, message).</summary>
    public async Task<(bool Ok, string Message)> RunAction(string kind, string? setId, JsonObject? variables = null, CancellationToken cancel = default)
    {
        if (!IsReportableSetId(setId)) return (false, "This set can't be changed: its bracket hasn't started on start.gg yet");
        var vars = (JsonObject?)variables?.DeepClone() ?? [];
        vars["setId"] = setId;
        try
        {
            await SendRetrying(ActionQueries[kind], vars, Token(), cancel: cancel);
            _log.LogInformation("start.gg: {Kind} for set {SetId} done", kind, setId);
            return (true, "");
        }
        catch (Exception e)
        {
            _log.LogError("start.gg: {Kind} for set {SetId} failed: {Message}", kind, setId, e.Message);
            return (false, e.Message);
        }
    }

    /// <summary>(ok, who the token belongs to, or what went wrong).</summary>
    public async Task<(bool Ok, string Message)> TestToken()
    {
        try
        {
            var data = await Send(StartGGMutations.CurrentUser, [], Token());
            var user = J.Dict(data["currentUser"]);
            var name = J.Get(user, "player.gamerTag") is { } tag && J.Truthy(tag) ? J.Py(tag) : J.Truthy(user["slug"]) ? J.Py(user["slug"]) : "";
            return (true, name);
        }
        catch (Exception e) { return (false, e.Message); }
    }
}
