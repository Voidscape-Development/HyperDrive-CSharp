using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Assets;

public enum DownloadJobState { Queued, Downloading, Unpacking, Done, Failed, Cancelled }

/// <summary>One pack to download and install. Jobs run one at a time, in order.</summary>
public sealed class DownloadJob(string game, string pack, string gameName, string packName, IReadOnlyList<PackFile> files)
{
    public string Game { get; } = game;
    public string Pack { get; } = pack;
    public string GameName { get; } = gameName;
    public string PackName { get; } = packName;
    public IReadOnlyList<PackFile> Files { get; } = files;
    public DownloadJobState State { get; internal set; }
    public long Total { get; internal set; } = files.Sum(f => f.Size);
    public long Done { get; internal set; }
    /// <summary>Bytes per second, smoothed.</summary>
    public double Speed { get; internal set; }
    public string Error { get; internal set; } = "";

    internal CancellationTokenSource? Cancel;
    /// <summary>Cancel was asked for while it ran: it stops at the next chance.</summary>
    public bool CancelRequested { get; internal set; }
    internal (long Time, long Done)? Sample;

    public bool Active => State is DownloadJobState.Queued or DownloadJobState.Downloading or DownloadJobState.Unpacking;

    public double? SecondsLeft() => Speed <= 0 ? null : Math.Max(0, Total - Done) / Speed;
}

/// <summary>
/// The asset pack catalog and the download queue behind the asset downloader window
/// (AssetDownloader.py, without the window). Events come from background threads.
/// </summary>
public sealed class AssetDownloader
{
    /// <summary>A catalog older than this is fetched again when the window opens or the game's assets load.</summary>
    public static readonly TimeSpan CatalogMaxAge = TimeSpan.FromMinutes(10);
    /// <summary>The name of base files jobs (the catalog names them after the game); the UI translates it.</summary>
    public const string BaseFilesName = "Base files";

    readonly string _root;
    readonly GameAssetManager _games;
    readonly HttpClient _http;
    readonly ILogger _log;
    readonly Lock _lock = new();
    readonly List<DownloadJob> _jobs = [];
    // Game logos loaded or loading this session
    readonly Dictionary<string, Task<byte[]?>> _logos = [];
    long? _catalogTime;
    DownloadJob? _running;
    bool _installedSomething;

    public AssetDownloader(string root, GameAssetManager games, HttpClient http, ILogger? logger = null)
    {
        (_root, _games, _http, _log) = (root, games, http, logger ?? NullLogger.Instance);
        // Installed versions change when the games are loaded again
        _games.GamesLoaded += EmitUpdates;
    }

    public JsonObject? Catalog { get; set; }
    public string? CatalogError { get; set; }
    public bool CatalogLoading { get; private set; }
    public DownloadJob? RunningJob => _running;
    public IReadOnlyList<DownloadJob> Jobs { get { lock (_lock) return [.. _jobs]; } }
    string GamesDir => AssetCatalog.GamesDir(_root);

    /// <summary>{game: [pack info]} of installed packs with a newer version.</summary>
    public event Action<Dictionary<string, List<JsonObject>>>? AssetUpdates;
    /// <summary>The catalog loaded, failed to load or started loading.</summary>
    public event Action? CatalogChanged;
    /// <summary>Jobs added, removed, started or finished.</summary>
    public event Action? JobsChanged;
    /// <summary>A running job's progress.</summary>
    public event Action<DownloadJob>? JobProgress;

    // =====================================================
    // CATALOG
    // =====================================================
    public bool CatalogIsFresh() => Catalog is not null && _catalogTime is { } time && Stopwatch.GetElapsedTime(time) < CatalogMaxAge;

    /// <summary>Fetches the catalog unless a fresh one is loaded; the task ends once it's loaded.</summary>
    public Task LoadCatalog(bool force = false)
    {
        lock (_lock)
        {
            if (CatalogLoading) return Task.CompletedTask;
            if (!force && CatalogIsFresh())
            {
                EmitUpdates();
                return Task.CompletedTask;
            }
            CatalogLoading = true;
        }
        CatalogChanged?.Invoke();
        return Task.Run(async () =>
        {
            try
            {
                var catalog = await AssetCatalog.FetchCatalogAsync(_http);
                (Catalog, CatalogError, _catalogTime) = (catalog, null, Stopwatch.GetTimestamp());
                CatalogLoading = false;
                CatalogChanged?.Invoke();
                EmitUpdates();
            }
            catch (Exception e)
            {
                (CatalogError, CatalogLoading) = (e.Message, false);
                CatalogChanged?.Invoke();
            }
        });
    }

    public List<(string Game, string Pack)> Updates() =>
        Catalog is { } catalog ? AssetCatalog.Updates(catalog, _games.Games) : [];

    public void EmitUpdates()
    {
        var updates = new Dictionary<string, List<JsonObject>>();
        foreach (var (game, pack) in Updates())
        {
            if (!updates.TryGetValue(game, out var packs)) updates[game] = packs = [];
            packs.Add(Catalog![game]!["assets"]![pack]!.AsObject());
        }
        AssetUpdates?.Invoke(updates);
    }

    public Task CheckAssetUpdates() => LoadCatalog();

    /// <summary>The game's logo (PNG bytes or null), from the disk cache when it can, and loaded
    /// once a session however many times it's asked for.</summary>
    public Task<byte[]?> GetLogoAsync(string game)
    {
        lock (_lock)
        {
            // A failed load isn't kept: a later request tries again
            if (_logos.TryGetValue(game, out var logo) && !logo.IsFaulted) return logo;
            return _logos[game] = Task.Run(() => AssetCatalog.LoadLogoAsync(_http, game, AssetCatalog.LogoCacheDir(_root)));
        }
    }

    // =====================================================
    // DOWNLOAD QUEUE
    // =====================================================
    public DownloadJob? ActiveJob(string game, string pack)
    {
        lock (_lock) return _jobs.FirstOrDefault(j => j.Game == game && j.Pack == pack && j.Active);
    }

    /// <summary>Installed by a job this session, though the games may not have been loaded again
    /// yet to show it.</summary>
    public bool JustInstalled(string game, string pack)
    {
        lock (_lock) return _jobs.LastOrDefault(j => j.Game == game && j.Pack == pack)?.State == DownloadJobState.Done;
    }

    /// <summary>Queues packs of the catalog. A game without its base files gets them first, since
    /// its other packs need them.</summary>
    public void Enqueue(IEnumerable<(string Game, string Pack)> packs)
    {
        var catalog = Catalog ?? throw new InvalidOperationException("No catalog");
        var games = _games.Games;
        var toAdd = new List<(string Game, string Pack)>();
        foreach (var (game, pack) in packs)
        {
            var baseFiles = (game, AssetCatalog.BaseFiles);
            if (pack != AssetCatalog.BaseFiles && !AssetCatalog.HasBaseFiles(games, game)
                && !JustInstalled(game, AssetCatalog.BaseFiles) && !toAdd.Contains(baseFiles))
                toAdd.Add(baseFiles);
            if (!toAdd.Contains((game, pack))) toAdd.Add((game, pack));
        }
        lock (_lock)
            // Base files go first, so they're installed before the packs that need them
            foreach (var (game, pack) in toAdd.OrderBy(p => p.Pack != AssetCatalog.BaseFiles))
            {
                if (_jobs.Any(j => j.Game == game && j.Pack == pack && j.Active)) continue;
                var info = catalog[game]!;
                _jobs.Add(new DownloadJob(game, pack, Json.PyText(info["name"] ?? game),
                    pack == AssetCatalog.BaseFiles ? BaseFilesName : Json.PyText(info["assets"]?[pack]?["name"] ?? pack),
                    AssetCatalog.PackFiles(catalog, game, pack)));
            }
        JobsChanged?.Invoke();
        StartNext();
    }

    void StartNext()
    {
        DownloadJob? job;
        var reload = false;
        lock (_lock)
        {
            if (_running is not null) return;
            job = _jobs.FirstOrDefault(j => j.State == DownloadJobState.Queued);
            if (job is null)
                (reload, _installedSomething) = (_installedSomething, false);
            else
            {
                (job.State, job.Done, job.Speed, job.Sample) = (DownloadJobState.Downloading, 0, 0, null);
                job.Cancel = new CancellationTokenSource();
                if (job.CancelRequested) job.Cancel.Cancel();
                _running = job;
            }
        }
        // Picks up what was installed, then EmitUpdates runs again
        if (reload) _ = _games.LoadGamesAsync();
        if (job is null) return;
        _ = Task.Run(() => Run(job));
        JobsChanged?.Invoke();
    }

    async Task Run(DownloadJob job)
    {
        try
        {
            var ok = await AssetCatalog.InstallPackAsync(_http, GamesDir, job.Game, job.Pack, job.Files,
                (done, total) => Progress(job, done, total), () => Unpacking(job), job.Cancel!.Token);
            lock (_lock)
            {
                job.State = ok ? DownloadJobState.Done : DownloadJobState.Cancelled;
                _installedSomething |= ok;
            }
        }
        catch (Exception e)
        {
            // Cancelled while unpacking counts as cancelled too
            (job.State, job.Error) = job.CancelRequested ? (DownloadJobState.Cancelled, "") : (DownloadJobState.Failed, e.Message);
            if (!job.CancelRequested) _log.LogError("Downloading {Game}/{Pack} failed: {Error}", job.Game, job.Pack, e.Message);
        }
        finally
        {
            lock (_lock) _running = null;
            JobsChanged?.Invoke();
            StartNext();
        }
    }

    void Progress(DownloadJob job, long done, long total)
    {
        (job.Done, job.Total) = (done, total);
        var now = Stopwatch.GetTimestamp();
        if (job.Sample is not { } sample) job.Sample = (now, done);
        else
        {
            var seconds = Stopwatch.GetElapsedTime(sample.Time, now).TotalSeconds;
            if (seconds >= 0.5)
            {
                var speed = (done - sample.Done) / seconds;
                job.Speed = job.Speed == 0 ? speed : job.Speed * 0.7 + speed * 0.3;
                job.Sample = (now, done);
            }
        }
        JobProgress?.Invoke(job);
    }

    void Unpacking(DownloadJob job)
    {
        if (job.State != DownloadJobState.Downloading) return;
        job.State = DownloadJobState.Unpacking;
        JobsChanged?.Invoke();
    }

    public void Cancel(DownloadJob job)
    {
        lock (_lock)
        {
            if (job.State == DownloadJobState.Queued) job.State = DownloadJobState.Cancelled;
            else if (job.Active)
            {
                job.CancelRequested = true;
                job.Cancel?.Cancel();
            }
        }
        JobsChanged?.Invoke();
    }

    /// <summary>Cancels every job: a download would otherwise hold up quitting until it finished.</summary>
    public void CancelAll()
    {
        foreach (var job in Jobs.Where(j => j.Active)) Cancel(job);
    }

    public void Retry(DownloadJob job)
    {
        lock (_lock)
        {
            if (job.Active) return;
            _jobs.Remove(job);
            (job.State, job.Error, job.Done, job.CancelRequested, job.Cancel) = (DownloadJobState.Queued, "", 0, false, null);
            _jobs.Add(job);
        }
        JobsChanged?.Invoke();
        StartNext();
    }

    public void ClearFinished()
    {
        lock (_lock) _jobs.RemoveAll(j => !j.Active);
        JobsChanged?.Invoke();
    }

    /// <summary>Deletes an installed pack, then loads the games again.</summary>
    public void RemovePack(string game, string pack)
    {
        try { AssetCatalog.RemovePack(GamesDir, game, pack); }
        finally { _ = _games.LoadGamesAsync(); }
    }
}
