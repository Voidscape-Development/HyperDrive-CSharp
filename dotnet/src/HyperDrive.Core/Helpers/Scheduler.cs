using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Helpers;

/// <summary>
/// Runs the recurring jobs of the application, e.g. the completed sets pull (Scheduler.py).
///
/// A job's callback is called with a done action that it must call once its work has finished,
/// from any thread. A job never runs twice at the same time: runs requested while it's still
/// running are folded into a single run that starts once it's done, and the next scheduled run
/// starts one interval after the current one is done, so slow requests can't pile up. Callbacks
/// run on the thread that started them, or a thread pool thread for timed runs.
/// </summary>
public sealed class Scheduler(ILogger? logger = null) : IDisposable
{
    // Each pull is a full event query, so it isn't allowed to run too often
    public const int CompletedSetsDefaultIntervalSecs = 60;
    public const int CompletedSetsMinIntervalSecs = 30;
    // Each scoreboard on auto update refreshes its set this often
    public const int ScoreboardAutoUpdateDefaultIntervalSecs = 5;
    public const int ScoreboardAutoUpdateMinIntervalSecs = 3;
    public const string ScoreboardAutoUpdateGroup = "scoreboard_auto_update";
    /// <summary>A tracked stream's or station's next set loads this long after it comes up, so it
    /// can be held; 0 loads it at once.</summary>
    public const int TrackingNextSetDefaultDelaySecs = 5;
    // The loaded bracket's set results are pulled this often
    public const int BracketAutoUpdateDefaultIntervalSecs = 30;
    public const int BracketAutoUpdateMinIntervalSecs = 15;

    public const int TickMs = 1000;

    sealed class Job(string name, Action<Action> callback, int intervalMs, int minIntervalMs, string? group)
    {
        public readonly string Name = name;
        public readonly Action<Action> Callback = callback;
        /// <summary>Jobs of a group share their interval setting, e.g. one per scoreboard.</summary>
        public readonly string? Group = group;
        public readonly int MinIntervalMs = minIntervalMs;
        public int IntervalMs = Math.Max(intervalMs, minIntervalMs);
        public bool Enabled, Running;
        /// <summary>A run was requested while running (e.g. the tournament changed during a pull),
        /// so it runs again once done.</summary>
        public bool Rerun;
        /// <summary>Lets a late done() from an older run be told apart from the current one.</summary>
        public int RunId;
        public Timer? Timer;
        public int TimerGeneration;
        public long DueAt;
    }

    readonly ILogger _log = logger ?? NullLogger.Instance;
    readonly Lock _lock = new();
    readonly Dictionary<string, Job> _jobs = [];
    Timer? _tickTimer;

    /// <summary>Name of the job that was started, stopped, ran or finished running.</summary>
    public event Action<string>? JobStateChanged;
    /// <summary>Every second while any job is enabled, so countdown labels can share it.</summary>
    public event Action? Tick;

    public bool HasJob(string name)
    {
        lock (_lock) return _jobs.ContainsKey(name);
    }

    public int IntervalMs(string name)
    {
        lock (_lock) return _jobs[name].IntervalMs;
    }

    /// <summary>The second-by-second tick runs (some job is enabled).</summary>
    public bool TickActive
    {
        get { lock (_lock) return _tickTimer is not null; }
    }

    // =====================================================
    // JOBS
    // =====================================================
    public void Register(string name, Action<Action> callback, int intervalMs, int minIntervalMs = 0, string? group = null)
    {
        Unregister(name);
        lock (_lock) _jobs[name] = new Job(name, callback, intervalMs, minIntervalMs, group);
    }

    /// <summary>Removes a job, e.g. when the widget it updates is deleted. A run still in progress
    /// finishes, but nothing runs after it.</summary>
    public void Unregister(string name)
    {
        lock (_lock)
        {
            if (!_jobs.Remove(name, out var job)) return;
            job.Enabled = false;
            job.Rerun = false;
            StopTimer(job);
            UpdateTickTimer();
        }
    }

    public void Start(string name, bool runNow = false)
    {
        Job job;
        lock (_lock)
        {
            job = _jobs[name];
            job.Enabled = true;
            if (!runNow && !job.Running) StartTimer(job, job.IntervalMs);
            UpdateTickTimer();
        }
        if (runNow) Run(job);
        JobStateChanged?.Invoke(name);
    }

    public void Stop(string name)
    {
        lock (_lock)
        {
            var job = _jobs[name];
            job.Enabled = false;
            StopTimer(job);
            UpdateTickTimer();
        }
        JobStateChanged?.Invoke(name);
    }

    public void TriggerNow(string name)
    {
        Job job;
        lock (_lock) job = _jobs[name];
        Run(job);
    }

    // =====================================================
    // INTERVALS
    // =====================================================
    public void SetInterval(string name, int intervalMs)
    {
        bool active;
        lock (_lock)
        {
            var job = _jobs[name];
            job.IntervalMs = Math.Max(intervalMs, job.MinIntervalMs);
            active = job.Timer is not null;
            if (active) StartTimer(job, job.IntervalMs);
        }
        if (active) JobStateChanged?.Invoke(name);
    }

    public void SetGroupInterval(string group, int intervalMs)
    {
        List<string> names;
        lock (_lock) names = [.. _jobs.Values.Where(j => j.Group == group).Select(j => j.Name)];
        foreach (var name in names) SetInterval(name, intervalMs);
    }

    // =====================================================
    // STATUS
    // =====================================================
    public bool IsEnabled(string name)
    {
        lock (_lock) return _jobs[name].Enabled;
    }

    public bool IsRunning(string name)
    {
        lock (_lock) return _jobs[name].Running;
    }

    /// <summary>Time until the next run, or null if no run is scheduled.</summary>
    public long? RemainingMs(string name)
    {
        lock (_lock)
        {
            var job = _jobs[name];
            return job.Timer is null ? null : Math.Max(0, job.DueAt - Environment.TickCount64);
        }
    }

    // =====================================================
    // RUNNING JOBS
    // =====================================================
    // A single shot timer; a fire from a timer that was stopped or restarted since is dropped
    void StartTimer(Job job, int ms)
    {
        job.Timer?.Dispose();
        var generation = ++job.TimerGeneration;
        job.DueAt = Environment.TickCount64 + ms;
        job.Timer = new Timer(_ => Fired(job, generation), null, ms, Timeout.Infinite);
    }

    static void StopTimer(Job job)
    {
        job.Timer?.Dispose();
        job.Timer = null;
        job.TimerGeneration++;
    }

    void Fired(Job job, int generation)
    {
        lock (_lock)
        {
            if (generation != job.TimerGeneration) return;
            StopTimer(job);
        }
        Run(job);
    }

    void Run(Job job)
    {
        int runId;
        lock (_lock)
        {
            if (job.Running)
            {
                _log.LogDebug("Scheduler: {Name} is still running, running again once done", job.Name);
                job.Rerun = true;
                return;
            }
            StopTimer(job);
            job.Running = true;
            runId = ++job.RunId;
        }
        JobStateChanged?.Invoke(job.Name);
        void Done() => Finished(job, runId);
        try { job.Callback(Done); }
        catch (Exception e)
        {
            _log.LogError(e, "Scheduler: {Name} failed", job.Name);
            Done();
        }
    }

    void Finished(Job job, int runId)
    {
        bool rerun, notify;
        lock (_lock)
        {
            if (!job.Running || runId != job.RunId) return;
            job.Running = false;
            rerun = job.Rerun;
            job.Rerun = false;
            if (!rerun && job.Enabled) StartTimer(job, job.IntervalMs);
            // Not for a job that was unregistered while it ran
            notify = !rerun && _jobs.GetValueOrDefault(job.Name) == job;
        }
        if (rerun) Run(job);
        else if (notify) JobStateChanged?.Invoke(job.Name);
    }

    void UpdateTickTimer()
    {
        var anyEnabled = _jobs.Values.Any(j => j.Enabled);
        if (anyEnabled && _tickTimer is null) _tickTimer = new Timer(_ => Tick?.Invoke(), null, TickMs, TickMs);
        else if (!anyEnabled && _tickTimer is not null)
        {
            _tickTimer.Dispose();
            _tickTimer = null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var job in _jobs.Values) StopTimer(job);
            _jobs.Clear();
            _tickTimer?.Dispose();
            _tickTimer = null;
        }
    }
}
