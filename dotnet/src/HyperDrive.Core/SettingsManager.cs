using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core;

/// <summary>user_data/settings.json, as SettingsManager.py. Writes go through a temp file,
/// so a crash while writing leaves the previous settings in place.</summary>
public sealed class SettingsManager(string path, ILogger? logger = null)
{
    /// <summary>Settings of removed features, dropped on load (bsky_account held a password).</summary>
    public static readonly string[] RemovedKeys =
        ["bsky_account", "thumbnail_config", "general.disable_thumbnail_widget", "hotkeys"];

    readonly Lock _lock = new();
    readonly ILogger _log = logger ?? NullLogger.Instance;
    JsonObject _settings = [];

    public string Path { get; } = path;
    public string TempPath => Path + ".tmp";
    public string BrokenPath => Path + ".broken";
    public string? LoadError { get; private set; }
    public bool FirstLaunch { get; private set; }

    /// <summary>True when settings.json couldn't be read nor moved aside: it's never written
    /// then, as that would replace what may be the user's only copy of their settings.</summary>
    public bool SaveDisabled { get; private set; }

    public void Load()
    {
        FirstLaunch = !File.Exists(Path);
        if (FirstLaunch) SaveSafely();
        lock (_lock)
        {
            LoadError = null;
            SaveDisabled = false;
            try
            {
                _settings = JsonNode.Parse(File.ReadAllBytes(Path)) as JsonObject
                    ?? throw new JsonException("Expected an object");
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                _settings = [];
            }
            catch (Exception e)
            {
                _settings = [];
                // A file that can't even be read (permissions, a lock) isn't broken: left as is
                var kept = e is IOException or UnauthorizedAccessException ? null : KeepBroken();
                SaveDisabled = kept is null;
                LoadError = $"{Path}\n\n{e.Message}\n\n" + (kept is not null
                    ? $"The file was kept as {kept}. HyperDrive starts with its default settings."
                    : "The file was left as it is: HyperDrive starts with its default settings, "
                      + "and the changes made to them won't be saved.");
                _log.LogError("{Error}", LoadError);
                return;
            }
            var removed = RemovedKeys.Where(k => JsonPath.Get(_settings, k) is not null).ToList();
            removed.ForEach(k => JsonPath.Unset(_settings, k));
            if (removed.Count > 0) SaveSafely();
        }
    }

    /// <summary>A copy of the value at the dotted path, or fallback when missing or null.</summary>
    public JsonNode? Get(string key, JsonNode? fallback = null)
    {
        lock (_lock) return JsonPath.Get(_settings, key)?.DeepClone() ?? fallback;
    }

    public T Get<T>(string key, T fallback)
    {
        try { return Get(key) is { } node ? node.Deserialize<T>(Json.Options) ?? fallback : fallback; }
        catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException) { return fallback; }
    }

    public void Set(string key, JsonNode? value)
    {
        lock (_lock)
        {
            JsonPath.Set(_settings, key, value?.DeepClone());
            SaveSafely();
        }
    }

    public void Unset(string key)
    {
        lock (_lock)
        {
            JsonPath.Unset(_settings, key);
            SaveSafely();
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            if (SaveDisabled) return;
            var encoded = JsonSerializer.SerializeToUtf8Bytes(_settings, Json.Indented);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
            using (var file = new FileStream(TempPath, FileMode.Create, FileAccess.Write))
            {
                file.Write(encoded);
                file.Flush(flushToDisk: true);
            }
            // On Windows the replace fails while another program has settings.json open
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try { File.Move(TempPath, Path, overwrite: true); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(50); }
            }
            File.WriteAllBytes(Path, encoded);
            try { File.Delete(TempPath); } catch (IOException) { }
        }
    }

    /// <summary>Changed in memory even when the disk is full; saved with the next change.</summary>
    void SaveSafely()
    {
        try { Save(); }
        catch (Exception e) { _log.LogError("Couldn't save {Path}: {Error}", Path, e.Message); }
    }

    /// <summary>Moves a settings.json that couldn't be loaded aside, keeping earlier ones.</summary>
    string? KeepBroken()
    {
        var dest = BrokenPath;
        for (var n = 2; File.Exists(dest); n++) dest = $"{BrokenPath}.{n}";
        try
        {
            File.Move(Path, dest);
            return dest;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogError("Couldn't move {Path} to {Dest}: {Error}", Path, dest, e.Message);
            return null;
        }
    }
}
