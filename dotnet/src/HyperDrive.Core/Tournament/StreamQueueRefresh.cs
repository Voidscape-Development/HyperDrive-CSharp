using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Tournament;

/// <summary>
/// Updates the stream queue from the provider (StreamQueueWidget.RunRefresh, Fetched and
/// FetchFailed), as the scheduler's "stream_queue" job: start.gg's queues, the sets added by hand,
/// and now and then how long sets take. An update that fails keeps the queues shown and when
/// they were last updated (an empty answer would have emptied them); one that says nothing is
/// queued empties them; an answer for the event loaded before is dropped.
/// </summary>
public sealed class StreamQueueRefresh(StreamQueueModel model, TournamentDataManager manager, ILogger? logger = null)
{
    public const string JobName = "stream_queue";
    public const int DefaultIntervalSecs = 15;
    public const int MinIntervalSecs = 5;
    /// <summary>How long sets take is pulled again at most this often, with the queues.</summary>
    public const int DurationsIntervalSecs = 120;

    readonly ILogger _log = logger ?? NullLogger.Instance;

    public StreamQueueModel Model { get; } = model;
    /// <summary>Why the last update failed, null when it worked.</summary>
    public string? LastError { get; private set; }
    public Dictionary<int, List<long>> Durations { get; private set; } = [];
    /// <summary>When the durations were pulled (Unix seconds).</summary>
    public double DurationsUpdated { get; set; }
    public Func<double> Clock { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>The queues were updated (the widget's Changed(save: false)).</summary>
    public event Action? Updated;
    /// <summary>The update failed: the status says so, and the queues are exported as they were.</summary>
    public event Action? Failed;

    /// <summary>The scheduler's job: done() once the update is over.</summary>
    public Task Run(Action done)
    {
        var provider = manager.Provider;
        if (provider is null)
        {
            done();
            return Task.CompletedTask;
        }
        var addedIds = Model.AddedSetIds();
        var fetchDurations = Clock() - DurationsUpdated >= DurationsIntervalSecs;

        // Through the manager: the answer is dropped if another event was loaded meanwhile, or if
        // a later update was started
        return manager.Run((_, cancel) =>
        {
            var result = new JsonObject { ["queues"] = provider.GetStreamQueue(cancel), ["added"] = new JsonObject() };
            if (fetchDurations)
                try { result["durations"] = provider.GetSetDurations(cancel: cancel); }
                catch (Exception e) { _log.LogError(e, "Set durations"); }
            foreach (var setId in addedIds)
                try
                {
                    if (provider.GetFutureMatch(setId, cancel) is { Count: > 0 } data) result["added"]![setId] = data;
                }
                catch (Exception e) { _log.LogError(e, "Added set {Id}", setId); }
            return result;
        }, result => Fetched(result, provider), FetchFailed, key: JobName, onFinished: done);
    }

    void FetchFailed(Exception error)
    {
        LastError = error.Message is { Length: > 0 } message ? message : error.GetType().Name;
        _log.LogError("Stream queue not updated: {Error}", LastError);
        Failed?.Invoke();
    }

    void Fetched(JsonObject result, TournamentDataProvider provider)
    {
        // Another event was loaded meanwhile
        if (!ReferenceEquals(provider, manager.Provider)) return;
        LastError = null;
        try
        {
            Model.SetProviderQueues(result["queues"] as JsonObject ?? []);
            Model.SetAddedSetData(result["added"] as JsonObject ?? []);
            if (result["durations"] is JsonArray durations)
            {
                Durations = SetDurations.Durations(durations);
                DurationsUpdated = Clock();
            }
        }
        catch (Exception e) { _log.LogError(e, "Stream queue"); }
        Updated?.Invoke();
    }
}
