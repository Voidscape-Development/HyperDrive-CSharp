using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Players;

namespace HyperDrive.Tests;

/// <summary>The seeds set by hand (test_player_db_seeds.py's TestSeeds).</summary>
public sealed class SeedManagerTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly PlayerDb _db;
    readonly SeedManager _seeds;

    public SeedManagerTests()
    {
        var settings = new SettingsManager(Path.Combine(_dir.Path, "user_data", "settings.json"));
        settings.Load();
        _db = new PlayerDb(_dir.Path, settings);
        _seeds = new SeedManager(_dir.Path, _db);
    }

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void SeedsSetByHand()
    {
        _db.AddPlayers([new JsonObject { ["prefix"] = "", ["gamerTag"] = "Alice", ["seed"] = 7 }]);
        var changed = new List<string>();
        _seeds.SeedChanged += changed.Add;

        Assert.Equal(7, _seeds.GetSeed("Alice"));
        Assert.Null(_seeds.GetSeed("Nobody"));

        _seeds.SetSeed("Alice", 2);
        _seeds.SetSeed("Manual", 5);
        Assert.Equal(2, _seeds.GetSeed("Alice"));
        Assert.Equal(5, _seeds.GetSeed("Manual"));
        Assert.Equal(["Alice", "Manual"], changed[^2..]);

        // Saved as Python saves it, and loaded back
        var saved = JsonNode.Parse(File.ReadAllText(_seeds.Path))!;
        Assert.Equal("""{"event":"","seeds":{"Alice":2,"Manual":5}}""", saved.ToJsonString());
        var loaded = new SeedManager(_dir.Path, _db);
        loaded.Load();
        Assert.Equal(new Dictionary<string, int> { ["Alice"] = 2, ["Manual"] = 5 }, loaded.Overrides);

        // 0 is "no seed", not "use the imported one"
        _seeds.SetSeed("Alice", 0);
        Assert.Equal(0, _seeds.GetSeed("Alice"));
        _seeds.ResetSeed("Alice");
        Assert.Equal(7, _seeds.GetSeed("Alice"));

        _seeds.RenamePlayer("Manual", "Renamed");
        Assert.Equal(5, _seeds.GetSeed("Renamed"));
        Assert.Null(_seeds.GetOverride("Manual"));

        // Unsetting the event keeps them, loading an event drops the ones made without one
        _seeds.EventLoaded(null);
        Assert.Equal(5, _seeds.GetSeed("Renamed"));
        _seeds.EventLoaded("https://www.start.gg/tournament/a/event/b");
        Assert.Empty(_seeds.Overrides);
        _seeds.SetSeed("Alice", 1);
        // Reloading the same event keeps them, another event drops them
        _seeds.EventLoaded("https://www.start.gg/tournament/a/event/b");
        Assert.Equal(1, _seeds.GetSeed("Alice"));
        _seeds.EventLoaded("https://www.start.gg/tournament/a/event/c");
        Assert.Equal(7, _seeds.GetSeed("Alice"));
        Assert.Equal("", changed[^1]);

        _seeds.SetSeed("Alice", 3);
        _seeds.ClearAll();
        Assert.Empty(_seeds.Overrides);
        Assert.Equal(7, _seeds.GetSeed("Alice"));
    }

    [Fact]
    public void ReadsPythonsFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_seeds.Path)!);
        File.WriteAllText(_seeds.Path, "{\n  \"event\": \"https://start.gg/x\",\n  \"seeds\": {\n    \"HD Azure\": 3\n  }\n}");
        _seeds.Load();
        Assert.Equal("https://start.gg/x", _seeds.Event);
        Assert.Equal(3, _seeds.GetOverride("HD Azure"));

        File.WriteAllText(_seeds.Path, "not json");
        _seeds.Load();
        Assert.Empty(_seeds.Overrides);
    }
}
