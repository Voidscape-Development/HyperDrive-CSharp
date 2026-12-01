# HyperDrive in C#

HyperDrive ported to C# and .NET 10: the desktop app on Avalonia, the web server and all the program's
logic. It reads and writes the same files as the Python app (`user_data`, `out/`, the layouts'
state), so it can replace it on the same folder.

## Projects

| Project / folder | What it is | Python |
| - | - | - |
| `HyperDrive.Core` | The program state and the settings | `StateManager.py`, `SettingsManager.py`, `Helpers/DictHelper.py` |
| `Core/Locale` | Languages, tournament terms, countries, the program's translations (read from the `.ts` files) | `Helpers/LocaleHelper.py`, `Helpers/CountryHelper.py` |
| `Core/Players` | The player database (`user_data/players.db`), socials, tags | `PlayerDB.py`, `PlayerDBModels.py`, `Helpers/SocialsHelper.py` |
| `Core/Assets` | Games, characters, skins, stages, asset packs and their downloads | `GameAssetManager.py`, `AssetDownloader.py`, `Helpers/AssetCatalog.py`, `Helpers/DownloadHelper.py` |
| `Core/Tournament` | The start.gg client and provider, event lookup, set reporting, completed sets, the stream queue; the loaded event (`TournamentDataManager`, the providers' `ProgramContext`), its info tab's state, players' mains and stats, the commentary dashboard's preview | `TournamentDataProvider/`, `StartGGReporter.py`, `StreamQueue.py`, `SetDurations.py`, `TournamentDataManager.py`, `TournamentInfoWidget.py` (its state), `PlayerMains.py`, `StatsUtil.py`, `CommentaryPreview.py` |
| `Core/Brackets` | The bracket model, export, focus and placement | `BracketModel.py`, `BracketExport.py`, `Helpers/Bracket*.py` |
| `Core/Reporting` | Game reports and the web reporting store | `GameReport.py`, `ReportingStore.py` |
| `Core/Layouts` | The layouts' themes: options, built-in themes, the CSS and files the layouts read | `LayoutOptions/LayoutThemes.py` |
| `Core/Help` | The guide (Markdig) | `Wiki.py` |
| `Core/Helpers` | The scheduler, player media (avatars, sponsor logos, custom player data), the bad word filter, pronouns, display controls, alt text, the stage strike | `Scheduler.py`, `Helpers/MediaHelper.py`, `Helpers/SponsorHelper.py`, `Helpers/DynamicExport.py`, `Helpers/BadWordFilter.py`, `Helpers/PronounHelper.py`, `Helpers/DisplayControlsHelper.py`, `Helpers/AltTextHelper.py`, `StageStrikeLogic.py` |
| `HyperDrive.App` | The desktop app (Avalonia 12, Fluent, Dock): the main window and its command bar, the nine panels, the windows (settings, player database, assets, guide, layout themes, about), HyperDrive's theme and icons, the web actions | `HyperDrive.py`, the widgets and windows, `Theme.py`, `CommandBar.py`, `WebServerActions.py`, `WebDashboard.py` |
| `HyperDrive.Server` | The web server on ASP.NET Core and Kestrel, with its own Socket.IO v4 server, and the `/admin` player editor | `WebServer.py`, `WebActionRegistry.py`, `WebDashboard.py`, `WebReporting.py`, `LayoutList.py` |
| `tests/HyperDrive.Tests` | xUnit tests of Core and the server, ported from `test/` | |
| `tests/HyperDrive.App.Tests` | Headless UI tests (Avalonia.Headless); they save screenshots in their `bin/.../screenshots` | |

Parry.gg isn't ported. `PORTING.md` has the conventions, and `package.sh` builds the single-file
release (`.github/workflows/build_dotnet.yml`).

The clients don't change. The layouts, the web app and the Stream Deck plugin connect over
Socket.IO with `transports: ["websocket"]`, and the state protocol is the same
([docs/state-protocol.md](../docs/state-protocol.md)). Dashboard and reporting station tokens are
the same as Python's, so browsers stay unlocked. Polling isn't supported: a client that asks for it
gets a 400.

## How it fits together

`HyperDrive.App` makes every service once (`Services/AppServices.cs`) and runs the web server in its
own process. The server takes the program through `ServerServices`:

- `IWebActions` and `IDashboardActions`: one method per action of `ActionRegistry` and per dashboard
  route. The app implements them in `Web/WebActions.cs`, each panel's in its own folder.
- `IReporting`: web reporting (`WebReporting`), with the scoreboards' start.gg reporter.
- `IUiDispatcher`: runs the actions marked `Gui` on Avalonia's UI thread.
- `PlayerDb`, which `/admin` also edits, and the guide (`HyperDrive.Core.Help.Wiki`).

To push to clients, `HyperDriveServer` has `SendProgramState`, `BroadcastAction` (for example
`"get_characters"` once the game changes) and `BroadcastDisplayState`.

## Running

```sh
dotnet test dotnet/HyperDrive.slnx
# The app, on the repository's folder (or HyperDrive's, as the release bundles it)
dotnet run --project dotnet/src/HyperDrive.App -- .
# The web server alone, without the app: it serves the files and out/program_state.json, and its
# actions answer 501 NOT_MIGRATED
dotnet run --project dotnet/src/HyperDrive.Server -- .
```
