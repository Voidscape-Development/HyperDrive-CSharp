using Avalonia.Threading;
using HyperDrive.App.Web;
using HyperDrive.Core;
using HyperDrive.Core.Assets;
using HyperDrive.Core.Help;
using HyperDrive.Core.Helpers;
using HyperDrive.Core.Locale;
using HyperDrive.Core.Players;
using HyperDrive.Core.Reporting;
using HyperDrive.Core.Tournament;
using HyperDrive.Server;
using Microsoft.Extensions.Logging;

namespace HyperDrive.App.Services;

/// <summary>
/// The program: every service, made once at startup and handed to the views (HyperDrive.py's
/// singletons). Panels reach what they need from here and register their web actions on
/// <see cref="WebActions"/> and <see cref="DashboardActions"/>.
/// </summary>
public sealed class AppServices : IAsyncDisposable
{
    public string Root { get; }
    public ILoggerFactory Loggers { get; }
    public ILogger Log { get; }
    public SettingsManager Settings { get; }
    public StateManager State { get; }
    public LocaleService Locale { get; }
    public Countries Countries { get; }
    public Translations Translations { get; }
    public PlayerDb Players { get; }
    /// <summary>The seeds set by hand in the seed editor (SeedManager.py).</summary>
    public SeedManager Seeds { get; }
    public HttpClient Http { get; } = new() { Timeout = TimeSpan.FromSeconds(30) };
    public GameAssetManager Games { get; }
    public MediaHelper Media { get; }
    public SponsorHelper Sponsors { get; }
    public Scheduler Scheduler { get; }
    public DynamicExport Export { get; }
    public Pronouns Pronouns { get; }
    public BadWordFilter BadWords { get; }
    public ProgramContext Context { get; }
    public TournamentDataManager Tournament { get; }
    public Wiki Wiki { get; }
    public WebActions WebActions { get; }
    public DashboardActions DashboardActions { get; }
    public Scoreboards Scoreboards { get; }
    /// <summary>Reports the scoreboards' sets to start.gg, with the token of Settings > API Keys.</summary>
    public StartGGReporter Reporter { get; }
    /// <summary>Reporting sets from the web pages (/report, /report-admin, /report-approval).</summary>
    public WebReporting Reporting { get; }

    // The panels' models: made once, by the first that needs them (their panel or a web action)
    readonly Lazy<Panels.PlayerList> _playerList;
    readonly Lazy<Panels.TeamBattle> _teamBattle;
    readonly Lazy<Panels.BracketManager> _bracket;
    readonly Lazy<TournamentInfo> _tournamentInfo;
    readonly Lazy<Panels.Stage.StageStrikes> _stage;
    readonly Lazy<Panels.Commentary.Commentators> _commentary;
    readonly Lazy<Panels.StreamQueueController> _streamQueue;
    readonly Lazy<Panels.DisplayControls> _displayControls;
    public Panels.PlayerList PlayerList => _playerList.Value;
    public Panels.TeamBattle TeamBattle => _teamBattle.Value;
    public Panels.BracketManager Bracket => _bracket.Value;
    public TournamentInfo TournamentInfo => _tournamentInfo.Value;
    /// <summary>The scoreboards' stage strikes and the ruleset editor's state.</summary>
    public Panels.Stage.StageStrikes Stage => _stage.Value;
    public Panels.Commentary.Commentators Commentary => _commentary.Value;
    public Panels.StreamQueueController StreamQueue => _streamQueue.Value;
    /// <summary>The display controls; every change is broadcast to the clients as display_state.</summary>
    public Panels.DisplayControls DisplayControls => _displayControls.Value;
    public UiDispatcher Ui { get; } = new();
    public HyperDriveServer? Server { get; private set; }

    /// <param name="root">The program's folder: assets/, layout/, user_data/, out/...</param>
    /// <param name="reporter">Makes the start.gg reporter (tests give one that doesn't reach start.gg).</param>
    public AppServices(string root, ILoggerFactory? loggers = null, Func<SettingsManager, StartGGReporter>? reporter = null)
    {
        Root = Path.GetFullPath(root);
        Loggers = loggers ?? LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
        Log = Loggers.CreateLogger("HyperDrive");
        Settings = new SettingsManager(Path.Combine(Root, "user_data", "settings.json"), Log);
        State = new StateManager(Root, Settings, Log);
        Locale = new LocaleService(Root, Settings, Log);
        Countries = new Countries(Root, Locale, Log);
        Translations = new Translations(Root, Locale, Log);
        Players = new PlayerDb(Root, Settings, Log);
        Seeds = new SeedManager(Root, Players, Log);
        Games = new GameAssetManager(Root, State, Locale, Http, Log);
        Media = new MediaHelper(Root, Log);
        Sponsors = new SponsorHelper(Media, State);
        Scheduler = new Scheduler(Log);
        Export = new DynamicExport(Media, Sponsors, Settings, State, Scheduler, Log);
        Pronouns = new Pronouns(Root, Settings, Log);
        BadWords = new BadWordFilter(Root, Settings, Locale, Log);
        Context = new ProgramContext(Games, Players, Countries, Locale, Settings, Root);
        Tournament = new TournamentDataManager(Context, Settings, State, Games, Translations,
            SynchronizationContext.Current, logger: Log);
        Wiki = new Wiki(Root, Log);
        // Seeds set by hand are for one event
        Tournament.TournamentChanged += () => Seeds.EventLoaded(Tournament.Provider is not null ? Settings.Get("TOURNAMENT_URL", "") : null);
        Scoreboards = new Scoreboards(State);
        Reporter = reporter?.Invoke(Settings) ?? new StartGGReporter(Settings, Http, logger: Log);
        Reporting = WebReporting.Create(Root, Settings, Tournament, Games, Reporter, Log);
        _playerList = new(() => Panels.PlayerList.Create(this));
        _teamBattle = new(() => Panels.TeamBattle.Create(this));
        _bracket = new(() => Panels.BracketManager.Create(this));
        _tournamentInfo = new(() => Panels.TournamentInfoPanel.Create(this));
        _stage = new(() => new Panels.Stage.StageStrikes(this));
        _commentary = new(() => new Panels.Commentary.Commentators(this));
        _streamQueue = new(() => new Panels.StreamQueueController(this));
        _displayControls = new(() =>
        {
            var controls = new Panels.DisplayControls(Settings, State, Path.Combine(Root, "layout"));
            controls.Changed += () => Server?.BroadcastDisplayState(controls.AllState());
            return controls;
        });
        WebActions = new WebActions(this);
        DashboardActions = new DashboardActions(this);
    }

    /// <summary>Loads what's saved, in the order Python did: settings, state, languages, players.
    /// Before the UI is shown: the language and the theme come from here.</summary>
    public void Load()
    {
        Settings.Load();
        using (State.SaveBlock(watchdog: false))
        {
            State.Load();
            // The scoreboards are made again (ScoreboardManager.py)
            State.Unset("score");
        }
        Locale.Load();
        Countries.Load();
        Translations.Load();
        Tr.Source = Translations;
        Players.LoadDB();
        Seeds.Load();
        Pronouns.Load();
        _ = Task.Run(BadWords.Load);
        Wiki.Load(Locale.ProgramLocale);
    }

    /// <summary>Once the window is up: the games, the tournament and the web server.</summary>
    public async Task StartAsync(string? url = null)
    {
        _ = Games.UiMountedAsync();
        Tournament.UiMounted();
        // The completed sets' auto pull (HyperDrive.py starts it with the window)
        Tournament.RegisterCompletedSetsJob(Scheduler);
        Server = new HyperDriveServer(new ServerServices(Root, State, Settings, WebActions, DashboardActions,
            Reporting, Wiki, Ui, Players), url);
        Players.DbUpdated += () => Server.BroadcastAction("get_playerdb");
        Games.GameLoaded += () => Server.BroadcastAction("get_characters");
        try { await Server.StartAsync(); }
        catch (Exception e) { Log.LogError(e, "The web server couldn't start"); }
    }

    /// <summary>The address the web server answers on, for the links the program opens.</summary>
    public string WebAddress => Server?.Addresses.FirstOrDefault()?.Replace("0.0.0.0", "localhost")
        ?? $"http://localhost:{Settings.Get("general.webserver_port", 5500)}";

    public async ValueTask DisposeAsync()
    {
        if (Server is not null)
        {
            await Server.StopAsync();
            await Server.DisposeAsync();
        }
        State.FlushPendingSave();
        Scheduler.Dispose();
        Http.Dispose();
    }
}

/// <summary>Runs the web actions that use the UI on Avalonia's UI thread.</summary>
public sealed class UiDispatcher : IUiDispatcher
{
    public object? Invoke(Func<object?> fn, TimeSpan timeout)
    {
        if (Dispatcher.UIThread.CheckAccess()) return fn();
        var operation = Dispatcher.UIThread.InvokeAsync(fn);
        if (!operation.GetTask().Wait(timeout)) throw new TimeoutException();
        return operation.GetTask().GetAwaiter().GetResult();
    }
}
