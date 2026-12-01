using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Players;

/// <summary>
/// Seeds set by hand, on top of the ones imported with the entrants (SeedManager.py).
/// Imported seeds live in the player database entries ("seed") and aren't saved. Seeds set here
/// are saved to user_data/seeds.json with the event they were made for, and are dropped when a
/// different event is loaded. With no event loaded they are kept, so everything can be seeded by
/// hand.
/// </summary>
public sealed class SeedManager(string root, PlayerDb players, ILogger? logger = null)
{
    public const string FilePath = "user_data/seeds.json";

    readonly ILogger _log = logger ?? NullLogger.Instance;
    readonly Lock _lock = new();
    // tag (prefix + gamerTag) -> seed. 0 means "no seed".
    readonly OrderedDictionary<string, int> _overrides = [];

    public string Path { get; } = System.IO.Path.Combine(root, FilePath);

    /// <summary>The URL of the event the seeds were set for, "" for none.</summary>
    public string Event { get; private set; } = "";

    /// <summary>A player's seed changed. Empty tag when every seed may have changed.</summary>
    public event Action<string>? SeedChanged;

    /// <summary>A copy of the seeds set by hand, {tag: seed}.</summary>
    public Dictionary<string, int> Overrides
    {
        get { lock (_lock) return _overrides.ToDictionary(); }
    }

    // =====================================================
    // SAVING
    // =====================================================
    public void Load()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(Path)) return;
                var data = JsonNode.Parse(File.ReadAllText(Path)) as JsonObject ?? [];
                Event = Json.PyText(data["event"]);
                _overrides.Clear();
                foreach (var (tag, seed) in data["seeds"] as JsonObject ?? [])
                    _overrides[tag] = (int)(Json.Number(seed) ?? throw new FormatException($"Seed of {tag} isn't a number"));
            }
            catch (Exception e)
            {
                _log.LogError(e, "Couldn't load {Path}", FilePath);
                _overrides.Clear();
            }
        }
    }

    void Save()
    {
        try
        {
            var seeds = new JsonObject();
            foreach (var (tag, seed) in _overrides) seeds[tag] = seed;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.WriteAllText(Path, new JsonObject { ["event"] = Event, ["seeds"] = seeds }.ToJsonString(Json.Indented));
        }
        catch (Exception e) { _log.LogError(e, "Couldn't save {Path}", FilePath); }
    }

    // =====================================================
    // SEEDS
    // =====================================================
    /// <summary>The seed that came with the entrants, or null.</summary>
    public int? GetImportedSeed(string tag) =>
        players.GetPlayer(tag)?["seed"] is { } seed && Json.Number(seed) is { } n ? (int)n : null;

    public int? GetOverride(string tag)
    {
        lock (_lock) return _overrides.TryGetValue(tag, out var seed) ? seed : null;
    }

    /// <summary>The seed to show for a player: the one set by hand, else the imported one.</summary>
    public int? GetSeed(string tag) => GetOverride(tag) ?? GetImportedSeed(tag);

    public void SetSeed(string tag, int seed)
    {
        if (string.IsNullOrEmpty(tag)) return;
        lock (_lock)
        {
            _overrides[tag] = Math.Max(0, seed);
            Save();
        }
        SeedChanged?.Invoke(tag);
    }

    /// <summary>Goes back to the imported seed.</summary>
    public void ResetSeed(string tag)
    {
        lock (_lock)
        {
            if (!_overrides.Remove(tag)) return;
            Save();
        }
        SeedChanged?.Invoke(tag);
    }

    public void RenamePlayer(string oldTag, string newTag)
    {
        lock (_lock)
        {
            if (oldTag == newTag || !_overrides.Remove(oldTag, out var seed)) return;
            _overrides[newTag] = seed;
            Save();
        }
        SeedChanged?.Invoke(newTag);
    }

    public void ClearAll()
    {
        lock (_lock)
        {
            _overrides.Clear();
            Save();
        }
        SeedChanged?.Invoke("");
    }

    // =====================================================
    // EVENTS
    // =====================================================
    /// <summary>Drops the seeds set for another event. Unsetting the event keeps them.</summary>
    public void EventLoaded(string? url)
    {
        url ??= "";
        bool hadSeeds;
        lock (_lock)
        {
            if (url == "" || url == Event) return;
            hadSeeds = _overrides.Count > 0;
            if (hadSeeds) _log.LogInformation("Another event was loaded, clearing the seeds set by hand");
            _overrides.Clear();
            Event = url;
            Save();
        }
        if (hadSeeds) SeedChanged?.Invoke("");
    }
}
