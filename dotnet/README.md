# HyperDrive in C#

The migration of HyperDrive to C# and .NET 10. The Python app stays the working one until the GUI
is migrated, to Avalonia. Until then this code isn't connected to it.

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
| `HyperDrive.Server` | The web server on ASP.NET Core and Kestrel, with its own Socket.IO v4 server, and the `/admin` player editor | `WebServer.py`, `WebActionRegistry.py`, `WebDashboard.py`, `WebReporting.py`, `LayoutList.py` |
| `tests/HyperDrive.Tests` | xUnit tests, ported from `test/` | |

Parry.gg isn't ported. `PORTING.md` has the conventions, and `package.sh` builds the single-file
release (`.github/workflows/build_dotnet.yml`).

The clients don't change. The layouts, the web app and the Stream Deck plugin connect over
Socket.IO with `transports: ["websocket"]`, and the state protocol is the same
([docs/state-protocol.md](../docs/state-protocol.md)). Dashboard and reporting station tokens are
the same as Python's, so browsers stay unlocked. Polling isn't supported: a client that asks for it
gets a 400.

## What the program provides

The server takes everything through `ServerServices`, so the Avalonia app can host it in its own
process:

- `IWebActions`: one method per action of `ActionRegistry`, for the HTTP routes and socket.io
  events (`WebServerActions.py`).
- `IDashboardActions` and `IReporting`: the dashboard and set reporting (`WebReporting`, which
  reads the event's sets from start.gg's site API and reports them with the API token). The guide is
  `HyperDrive.Core.Help.Wiki` (Markdig), shown in the program's language.
- `IUiDispatcher`: runs the actions marked `Gui` on the UI thread, which will be Avalonia's
  `Dispatcher.UIThread`.
- `PlayerDb`: the local player database (`user_data/players.db`), which `/admin` edits with
  plain server-rendered pages (sqladmin in Python). The program connects its `DbUpdated` to
  `BroadcastAction("get_playerdb")`.

Until those parts are migrated, `NotMigrated.Create<T>()` stands in for them and every call
answers `501 NOT_MIGRATED`.

To push to clients from the program, `HyperDriveServer` has `SendProgramState`, `BroadcastAction`
(for example `"get_characters"` once the game changes) and `BroadcastDisplayState`.

## Running

```sh
dotnet test dotnet/HyperDrive.slnx
# The server on its own, serving the repository's files and out/program_state.json on port 5500
dotnet run --project dotnet/src/HyperDrive.Server -- .
```
