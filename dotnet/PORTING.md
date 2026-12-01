# Porting guide

How Python modules are ported to C#, so the ported code reads as one codebase.

## Where code goes

- Program logic goes in `src/HyperDrive.Core`, one folder and namespace per area: `Locale`,
  `Players`, `Tournament` (start.gg and the tournament data), `Assets` (game assets), `Brackets`,
  `Reporting`, `Help` (the guide), `Helpers`. Web server code goes in `src/HyperDrive.Server`.
- Tests go in `tests/HyperDrive.Tests/<Area>Tests.cs`. Port the Python tests that cover the
  module (`test/test_*.py`), and reuse `test/fixtures` (see `Repo.Root` in `FoundationTests.cs`).
- Nothing Qt or UI is ported yet: windows, widgets, item models and icons come with the Avalonia
  UI. Port the logic under them, so the UI only has to show it.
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
  assets) and `IProviderContext` (what the start.gg provider needs). `CompletedSets`,
  `SeedPerformance`, `Socials`, `Tags`, `LocaleService` and `Countries` are ported already.
- The project's packages are set in `HyperDrive.Core.csproj`: Markdig, Microsoft.Data.Sqlite,
  SharpCompress and SkiaSharp. Ask before adding another.

## Building

```sh
export PATH=$HOME/.dotnet:$PATH
dotnet test dotnet/HyperDrive.slnx
```
