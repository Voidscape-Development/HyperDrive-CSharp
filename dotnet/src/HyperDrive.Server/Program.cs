// Runs the web server on its own, from the program's folder (the repository's root, by default the
// current directory): dotnet run --project dotnet/src/HyperDrive.Server -- <folder>
// It serves the state in out/program_state.json and the files; the actions answer 501 NOT_MIGRATED
// until the program behind them is migrated.
using HyperDrive.Core;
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

await using var server = new HyperDriveServer(new ServerServices(root, state, settings,
    NotMigrated.Create<IWebActions>(), NotMigrated.Create<IDashboardActions>(),
    NotMigrated.Create<IReporting>(), NotMigrated.Create<IWiki>(), new InlineDispatcher(), players));
await server.StartAsync();
await server.App.WaitForShutdownAsync();
