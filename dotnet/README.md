# HyperDrive in C#

The migration of HyperDrive to C# and .NET 10. The Python app stays the working one until the GUI
is migrated, to Avalonia. Until then this code isn't connected to it.

## Projects

| Project | What it is | Python |
| - | - | - |
| `src/HyperDrive.Core` | The program state (diffs, deltas, debounced saves, save blocks, `out/` export) and the settings | `StateManager.py`, `SettingsManager.py`, `Helpers/DictHelper.py` |
| `src/HyperDrive.Server` | The web server on ASP.NET Core and Kestrel, with its own Socket.IO v4 server | `WebServer.py`, `WebActionRegistry.py`, `WebDashboard.py`, `WebReporting.py`, `LayoutList.py` |
| `tests/HyperDrive.Tests` | xUnit tests | `test/test_state_*.py`, `test_settings_manager.py`, `test_web_*.py` |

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
- `IDashboardActions` and `IReporting`: the dashboard and set reporting. The guide is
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
