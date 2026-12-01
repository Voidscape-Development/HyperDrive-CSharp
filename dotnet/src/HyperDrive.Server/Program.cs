// Runs the web server on its own, from the program's folder (the repository's root, by default the
// current directory): dotnet run --project dotnet/src/HyperDrive.Server -- <folder>
// It serves the state in out/program_state.json and the files; the actions answer 501 NOT_MIGRATED
// until the program behind them is migrated.
using HyperDrive.Core;
using HyperDrive.Core.Help;
using HyperDrive.Core.Locale;
using HyperDrive.Core.Players;
using HyperDrive.Server;
using Microsoft.Extensions.Logging;

var root = Path.GetFullPath(args.FirstOrDefault() ?? ".");
using var loggers = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
var log = loggers.CreateLogger("HyperDrive");

var settings = new SettingsManager(Path.Combine(root, "user_data", "settings.json"), log);
settings.Load();
var state = new StateManager(root, settings, log);
state.Load();
var players = new PlayerDb(root, settings, log);
players.LoadDB();
var locale = new LocaleService(root, settings, log);
locale.Load();
var wiki = new Wiki(root, log);
wiki.Load(locale.ProgramLocale);

await using var server = new HyperDriveServer(new ServerServices(root, state, settings,
    NotMigrated.Create<IWebActions>(), NotMigrated.Create<IDashboardActions>(),
    NotMigrated.Create<IReporting>(), wiki, new InlineDispatcher(), players));
await server.StartAsync();
await server.App.WaitForShutdownAsync();
