# Porting guide

How the Python was ported to C#, and how to keep porting what changes on the Python side, so the
code reads as one codebase.

## Where code goes

- Program logic goes in `src/HyperDrive.Core`, one folder and namespace per area: `Locale`,
  `Players`, `Tournament` (start.gg and the tournament data), `Assets` (game assets), `Brackets`,
  `Reporting`, `Help` (the guide), `Helpers`. Web server code goes in `src/HyperDrive.Server`.
- Tests go in `tests/HyperDrive.Tests/<Area>Tests.cs`. Port the Python tests that cover the
  module (`test/test_*.py`), and reuse `test/fixtures` (see `Repo.Root` in `FoundationTests.cs`).
- Logic goes in Core, and the UI only shows it: a widget's logic is ported under it, in Core, and
  its view in `HyperDrive.App` (see "The UI" below).
- Parry.gg isn't ported: start.gg is the only tournament data provider.

## How

- **No static singletons.** Classes are instances that take what they use in their constructor:
  the program's folder (`root`), `SettingsManager`, `StateManager`, `LocaleService`, `Countries`
  and an optional `ILogger`. Paths are relative to `root`. Paths kept in the state or the
  database stay as Python wrote them (`"./assets/..."`).
- **JSON-shaped data stays JSON.** Data from start.gg, the program state, the player database's
  players and game definitions are `JsonObject`/`JsonArray`, shaped like Python's dicts. Use
  typed C# only where it makes the code simpler. The helpers in `Json.cs` cover the usual
  traps:
  - `Json.Number(node)` reads any number. `GetValue<double>()` throws on a node made from an
    int.
  - `Json.PyText` gives Python's `str()`.
  - `JsonPath` handles dotted paths.
  - `Json.SameValue` compares values.
  - A `JsonNode` can only have one parent: `DeepClone()` it to put it in a second place.
- **Qt becomes plain .NET.** Signals become C# events. `QThread`, workers and `concurrent.futures`
  become `Task`s. `QTimer` becomes `System.Threading.Timer`. `requests` becomes one shared
  `HttpClient`. Locks become `Lock`.
- **Same behaviour, the same files.** Read and write the same files and formats, so existing
  `user_data` keeps working. Keep the Python's comments that explain why, shortened.
- **Short code.** Fewer lines that work beat more lines. No speculative abstractions. Warnings
  are errors.
- Shared contracts: `Tournament/Contracts.cs` has `IGameAssets` (implemented by the game
  assets) and `IProviderContext` (what the start.gg provider needs).
- Python's truth of a JSON value is `Json.Truthy`; the app's other Python-like helpers are `Py`
  (`Services/Py.cs`). Don't write new copies.
- Packages: Core has Markdig, Microsoft.Data.Sqlite, SharpCompress and SkiaSharp; the app has
  Avalonia (with its color picker), Dock and CommunityToolkit.Mvvm. Ask before adding another.

## Building

```sh
export PATH=$HOME/.dotnet:$PATH
dotnet test dotnet/HyperDrive.slnx
```

## The UI (HyperDrive.App)

The desktop app is Avalonia 12 with the Fluent theme, Dock for the panels, and
CommunityToolkit.Mvvm where view models help. `App.axaml.cs` starts it, `Services/AppServices.cs`
holds every service (settings, state, locale, tournament, games, players...), and
`Views/MainWindow` is the command bar plus the docked panels.

- **A panel** lives in `Panels/<Name>/`. Its `<Name>Panel.cs` (an `AppPanel`) makes its view in
  `CreateView()`. Views are `.axaml` files with code-behind. Port the Qt widget's layout and
  behaviour; don't copy Qt's look pixel for pixel.
- **Its web actions** go in the same folder, in a `partial class WebActions` / `partial class
  DashboardActions` file that overrides the members of `Web/ActionBases.cs`. Port
  `src/WebServerActions.py` / `src/WebDashboard.py`. Actions marked `Gui` in `ActionRegistry` already
  run on the UI thread, so they can touch the views.
- **Scoreboards** are reached through `app.Scoreboards` (`Services/Scoreboards.cs`). The
  scoreboard panel implements `IScoreboard` and sets `Scoreboards.Create`. A panel that needs more
  from a scoreboard adds the member to `IScoreboard`, with a doc comment, and says so.
- **Text** is translated with `{app:Tr Text}` in XAML and `Tr.T(context, text)` in code. Use the
  Python's translation context: `QApplication.translate("app", ...)` is `"app"`, and a Qt `.ui`
  file's context is its class name.
- **Look:**
  - Colors are the `Hd*` brushes (`HdWindow`, `HdSurface`, `HdRaised`, `HdBorder`, `HdText`,
    `HdMuted`, `HdAccent`, `HdOnAccent`, `HdAccentSoft`, `HdAccentText`, `HdStatusOk`...), as
    `DynamicResource`, so they follow theme changes.
  - Classes from `Theming/Styles.axaml`: `card`, `cardTitle`, `muted`, `chip`, `bar`.
  - Icons are `<theming:Icon Kind="refresh" />`, the files in `assets/icons`, drawn in the text
    color.
- **Threads:** events from Core (`TournamentDataManager`, `GameAssetManager`, `PlayerDb`...) can
  come from worker threads. Use `Dispatcher.UIThread.Post` before touching a view.
- **Windows** are opened through `AppWindows` (`Windows/`), each window's part in its own file.
  Remember a window's place with `Controls/WindowPlacement`, and pick colors with
  `Controls/ColorButton`.
- **Tests** go in `tests/HyperDrive.App.Tests/<Name>Tests.cs`:
  - Use `[AvaloniaFact]` and a `TestRoot`, which is a temp program folder linking the
    repository's assets.
  - Save a screenshot with `ShellTests.Screenshot(window, "<name>")`, and look at it.
- **Shared files:** only the panel's own folder and tests change, plus `IScoreboard` as above.
  Ask before adding a package or a service to `AppServices`.
