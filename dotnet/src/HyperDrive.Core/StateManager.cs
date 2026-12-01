using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using static HyperDrive.Core.StateDiff;

namespace HyperDrive.Core;

/// <summary>
/// The program state: what the layouts, the web pages and the Stream Deck plugin show. Changes are
/// saved together shortly after they're made (or once a save block is released): the clients get
/// a delta of them (docs/state-protocol.md), out/program_state.json is written, and every value
/// that isn't an object gets a file in out/, named after its path.
/// </summary>
public sealed class StateManager(string root, SettingsManager settings, ILogger? logger = null)
{
    /// <summary>More changes than this are sent as the whole state (or the whole object they're in).</summary>
    public const int MaxDelta = 100;

    public const double DefaultBlockWatchdogSeconds = 30;

    /// <summary>Subtrees left out of the out/ files: large lookup tables only useful as JSON.</summary>
    public static readonly string[][] ExportExcludedPrefixes = [["game", "stages"]];

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    readonly ILogger _log = logger ?? NullLogger.Instance;
    readonly Lock _lock = new();
    readonly string _out = System.IO.Path.Combine(root, "out");
    Timer? _timer;
    bool _savePending, _timerActive;
    int _saveBlocked;
    DateTime? _saveBlockedSince;
    JsonObject _state = [];
    // The state as of the last save: what the clients and out/ have. Shares nothing with _state.
    JsonObject _lastSaved = [];
    // Paths set or unset since the last save: only these are compared with _lastSaved
    List<string[]> _changedPaths = [];

    /// <summary>Changes made within this time are saved together. Zero saves right away.</summary>
    public TimeSpan SaveDebounce { get; set; } = TimeSpan.FromMilliseconds(40);

    /// <summary>Counts the changes since the start; sent with each update and whole state.</summary>
    public long DeltaIndex { get; private set; }

    public string? LoadError { get; private set; }
    public string StatePath => System.IO.Path.Combine(_out, "program_state.json");

    /// <summary>{"delta_index", "delta": [{"path", "action", "value"}]}, raised with the state's
    /// lock held by the thread that saved, so clients get them in order. Its values are copies.</summary>
    public event Action<JsonObject>? StateUpdated;

    /// <summary>Too much changed for a delta: every client is sent the whole state. Lock held.</summary>
    public event Action? StateBigChange;

    // =====================================================
    // READING AND WRITING
    // =====================================================
    /// <summary>A copy of the value at the dotted path, or fallback when missing.</summary>
    public JsonNode? Get(string key, JsonNode? fallback = null)
    {
        lock (_lock) return JsonPath.TryGet(_state, key, out var value) ? value?.DeepClone() : fallback;
    }

    /// <summary>Reads the state and the number of its last change, which can't change meanwhile.
    /// The state must not be changed nor kept.</summary>
    public T Read<T>(Func<JsonObject, long, T> reader)
    {
        lock (_lock) return reader(_state, DeltaIndex);
    }

    /// <summary>Sets a copy of value at the dotted path.</summary>
    public void Set(string key, JsonNode? value)
    {
        lock (_lock)
        {
            JsonPath.Set(_state, key, value?.DeepClone());
            Changed(key);
        }
    }

    public void Unset(string key)
    {
        lock (_lock)
        {
            JsonPath.Unset(_state, key);
            Changed(key);
        }
    }

    void Changed(string key)
    {
        _changedPaths.Add(key.Split('.'));
        if (_saveBlocked == 0) RequestSave();
        else CheckSaveBlockWatchdog();
    }

    /// <summary>Loads out/program_state.json. One that can't be read leaves an empty state,
    /// saved over what the clients and out/ had.</summary>
    public void Load()
    {
        lock (_lock)
        {
            LoadError = null;
            try
            {
                var node = JsonNode.Parse(File.ReadAllBytes(StatePath));
                if (node is not JsonObject state)
                    throw new JsonException($"Expected an object, found {node?.GetValueKind().ToString() ?? "null"}");
                state.Remove("notes"); // Left behind by the removed Additional Notes widget
                state.Remove("timestamp"); // Written with every save, not part of the state
                _state = state;
                _lastSaved = (JsonObject)state.DeepClone();
                _changedPaths = [];
                StateBigChange?.Invoke();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception e)
            {
                _log.LogError(e, "Couldn't load {Path}", StatePath);
                LoadError = $"{StatePath}\n\n{e.Message}";
                _state = [];
                _changedPaths = [[]];
                SaveState();
            }
        }
    }

    // =====================================================
    // SAVE BLOCKS
    // =====================================================
    /// <summary>Saves nothing until disposed, so several changes are sent together.
    /// watchdog false marks a block expected to last (startup).</summary>
    public IDisposable SaveBlock(bool watchdog = true)
    {
        BlockSaving(watchdog);
        return new Release(this);
    }

    sealed class Release(StateManager state) : IDisposable
    {
        int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) state.ReleaseSaving();
        }
    }

    public void BlockSaving(bool watchdog = true)
    {
        lock (_lock)
        {
            if (++_saveBlocked == 1) _saveBlockedSince = watchdog ? DateTime.UtcNow : null;
            LogBlock("Initial Block");
        }
    }

    public void ReleaseSaving()
    {
        lock (_lock)
        {
            _saveBlocked--;
            LogBlock("Release Block");
            // More releases than blocks would disable every future export, like a leaked block
            if (_saveBlocked < 0)
            {
                _log.LogError("Save block counter went negative ({Count}): a ReleaseSaving() without "
                    + "a matching BlockSaving(). Resetting to 0.", _saveBlocked);
                _saveBlocked = 0;
            }
            if (_saveBlocked == 0)
            {
                _saveBlockedSince = null;
                SaveState();
            }
        }
    }

    void LogBlock(string what)
    {
        if (settings.Get("general.statemanager_logging", false))
            _log.LogDebug("{What} - Current Blocking Status: {Count}", what, _saveBlocked);
    }

    /// <summary>Unblocks saving and saves, after an unbalanced BlockSaving().</summary>
    public void ResetSaveBlock(string reason)
    {
        lock (_lock)
        {
            if (_saveBlocked == 0) return;
            _log.LogError("Saving was stuck blocked ({Count}): {Reason}. Forcing a save.", _saveBlocked, reason);
            _saveBlocked = 0;
            _saveBlockedSince = null;
            SaveState();
        }
    }

    /// <summary>Recovers the export if saving has been blocked for too long.</summary>
    public void CheckSaveBlockWatchdog()
    {
        lock (_lock)
        {
            if (_saveBlocked <= 0 || _saveBlockedSince is not { } since) return;
            var timeout = settings.Get("general.statemanager_block_timeout", DefaultBlockWatchdogSeconds);
            var blockedFor = (DateTime.UtcNow - since).TotalSeconds;
            if (timeout > 0 && blockedFor > timeout)
                ResetSaveBlock($"saving has been blocked for {blockedFor:F1}s, which points to a "
                    + "BlockSaving() without a matching ReleaseSaving()");
        }
    }

    // =====================================================
    // SAVING
    // =====================================================
    public void SaveState()
    {
        lock (_lock)
        {
            if (_saveBlocked != 0) return;
            _savePending = false;
            // Never escapes into a caller holding a save block: it would skip its release
            try { DoSaveState(); }
            catch (Exception e) { _log.LogError(e, "Saving the state failed"); }
        }
    }

    /// <summary>Saves shortly, with the other changes made until then.</summary>
    public void RequestSave()
    {
        lock (_lock)
        {
            _savePending = true;
            if (SaveDebounce <= TimeSpan.Zero)
            {
                SaveState();
                return;
            }
            // Not restarted while active, so a stream of changes can't postpone the save forever
            if (_timerActive) return;
            _timerActive = true;
            _timer ??= new Timer(_ =>
            {
                lock (_lock) _timerActive = false;
                FlushPendingSave();
            });
            _timer.Change(SaveDebounce, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Saves now if changes are waiting for a scheduled save.</summary>
    public void FlushPendingSave()
    {
        lock (_lock)
            if (_savePending) SaveState();
    }

    /// <summary>One comparison of the last saved state with the state, at the changed paths,
    /// gives the delta sent, the files of out/ and the last saved state's update.</summary>
    void DoSaveState()
    {
        // Cleared up front: a change that can't be compared mustn't stall every later save
        var changedPaths = _changedPaths;
        _changedPaths = [];
        var exportFiles = !settings.Get("general.disable_export", false);

        List<Change>? changes;
        List<Change> delta;
        try
        {
            (changes, delta) = Diff(_lastSaved, _state, changedPaths, MaxDelta, everyChange: exportFiles);
        }
        catch (Exception e)
        {
            // No telling what changed: everything is sent and saved again
            _log.LogError(e, "Comparing the state failed");
            UpdateLastSavedState(null, null);
            SendBigChange();
            ExportJson();
            return;
        }
        if (delta.Count == 0) return;

        // Before anything that could fail: what isn't in _lastSaved would never reach the clients
        JsonArray? message = delta.Count <= MaxDelta ? [] : null;
        if (!UpdateLastSavedState(delta, message)) message = null;
        try
        {
            if (message is null) SendBigChange();
            else StateUpdated?.Invoke(new JsonObject { ["delta_index"] = ++DeltaIndex, ["delta"] = message });
        }
        catch (Exception e) { _log.LogError(e, "Sending the state failed"); }

        ExportJson();
        try
        {
            if (exportFiles) ExportChanges(changes!);
        }
        catch (Exception e) { _log.LogError(e, "Exporting the state's files failed"); }
    }

    void SendBigChange()
    {
        DeltaIndex++;
        StateBigChange?.Invoke();
    }

    /// <summary>Applies the delta to the last saved state, which makes it the state again
    /// without copying all of it; adds the changes to message as they're sent. Without a delta,
    /// or if that fails (false), the whole state is copied.</summary>
    bool UpdateLastSavedState(List<Change>? delta, JsonArray? message)
    {
        if (delta is not null)
            try
            {
                foreach (var (path, action, _, value) in delta)
                {
                    var parent = _lastSaved;
                    foreach (var key in path[..^1]) parent = (JsonObject)parent[key]!;
                    var sent = new JsonObject { ["path"] = new JsonArray([.. path.Select(k => (JsonNode)k)]), ["action"] = action };
                    if (action == Removed)
                    {
                        if (!parent.Remove(path[^1])) throw new KeyNotFoundException(string.Join(".", path));
                    }
                    else
                    {
                        parent[path[^1]] = value?.DeepClone();
                        sent["value"] = value?.DeepClone();
                    }
                    message?.Add(sent);
                }
                return true;
            }
            catch (Exception e) { _log.LogWarning(e, "Updating the last saved state failed"); }
        _lastSaved = (JsonObject)_state.DeepClone();
        return false;
    }

    /// <summary>Writes out/program_state.json, through a temp file so a reader never sees half
    /// of it. Never throws.</summary>
    public void ExportJson()
    {
        lock (_lock)
            try
            {
                byte[] encoded;
                _state["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                try { encoded = Encoding.UTF8.GetBytes(Json.Serialize(_state)); }
                finally { _state.Remove("timestamp"); }

                Directory.CreateDirectory(_out);
                var temp = StatePath + ".tmp";
                File.WriteAllBytes(temp, encoded);
                try { File.Move(temp, StatePath, overwrite: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // On Windows while a browser has the file open
                    File.Delete(temp);
                    File.WriteAllBytes(StatePath, encoded);
                }
            }
            catch (Exception e) { _log.LogError(e, "Writing {Path} failed", StatePath); }
    }

    // =====================================================
    // FILE EXPORT
    // =====================================================
    // Every value that isn't an object has a file in out/ named after its path: a/b.txt with the
    // value as text, or a/b.png for a local file ("./...", copied) or an image's address
    // (downloaded). null has no file, and neither has what's in ExportExcludedPrefixes.

    /// <summary>Updates the files of out/ with the changes found by Diff.</summary>
    public void ExportChanges(IEnumerable<Change> changes)
    {
        foreach (var (path, action, old, value) in changes)
            try
            {
                var file = string.Join("/", path.Select(FileKey));
                if (action == Added) CreateFiles(file, value);
                else if (action == Removed) RemoveFiles(file, old);
                else
                {
                    // Written over, unless its name changes or an object is involved
                    var newFile = FileName(file, value);
                    if (newFile is null || newFile != FileName(file, old)) RemoveFiles(file, old);
                    CreateFiles(file, value);
                }
            }
            catch (Exception e) { _log.LogError(e, "Exporting {Path} failed", string.Join(".", path)); }
    }

    static string FileKey(string key) => key.Replace('/', '_');

    static bool Excluded(string path) => ExportExcludedPrefixes
        .Select(p => string.Join("/", p.Select(FileKey)))
        .Any(prefix => path == prefix || path.StartsWith(prefix + "/"));

    /// <summary>A value exported as a file of its own type (copied or downloaded), not as text.</summary>
    static bool IsFile(JsonNode? value, out string text)
    {
        text = value is JsonValue v && v.TryGetValue(out string? s) ? s : "";
        return text.StartsWith("./") || (text.StartsWith("http") && (text.EndsWith(".png") || text.EndsWith(".jpg")));
    }

    /// <summary>The file exported for value at path; null for an object or null.</summary>
    string? FileName(string path, JsonNode? value) => value is null or JsonObject ? null
        : IsFile(value, out var text) ? $"{_out}/{path}.{text[(text.LastIndexOf('.') + 1)..]}"
        : $"{_out}/{path}.txt";

    void CreateFiles(string path, JsonNode? value)
    {
        if (value is null || Excluded(path)) return;
        if (value is JsonObject o)
        {
            foreach (var (key, child) in o) CreateFiles($"{path}/{FileKey(key)}", child);
            return;
        }
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName($"{_out}/{path}")!);
        var dest = FileName(path, value)!;
        if (!IsFile(value, out var source))
        {
            File.WriteAllText(dest, Json.PyText(value));
            return;
        }
        RemoveFile(dest);
        try
        {
            if (source.StartsWith("./"))
            {
                var file = System.IO.Path.Combine(root, source);
                if (File.Exists(file)) File.Copy(file, dest, overwrite: true);
            }
            // Not waited on: the save mustn't hang on the network
            else _ = Task.Run(() => DownloadImage(source, dest));
        }
        catch (Exception e) { _log.LogError(e, "Exporting {Path} failed", path); }
    }

    /// <summary>Removes the files CreateFiles made for value at path.</summary>
    void RemoveFiles(string path, JsonNode? value)
    {
        if (Excluded(path)) return;
        if (value is JsonObject o)
            foreach (var (key, child) in o) RemoveFiles($"{path}/{FileKey(key)}", child);
        else if (value is not null) RemoveFile(FileName(path, value)!);
        try
        {
            if (Directory.Exists($"{_out}/{path}")) Directory.Delete($"{_out}/{path}", recursive: true);
        }
        catch (Exception e) { _log.LogError(e, "Removing {Path} failed", path); }
    }

    void RemoveFile(string path)
    {
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
        catch (Exception e) { _log.LogError(e, "Removing {Path} failed", path); }
    }

    async Task DownloadImage(string url, string dest)
    {
        try
        {
            using var response = await Http.GetAsync(url);
            if (!response.IsSuccessStatusCode) return;
            await File.WriteAllBytesAsync(dest, await response.Content.ReadAsByteArrayAsync());
            if (!url.EndsWith(".jpg")) return;
            using (var image = SKBitmap.Decode(dest))
            using (var png = image.Encode(SKEncodedImageFormat.Png, 100))
                await File.WriteAllBytesAsync(System.IO.Path.ChangeExtension(dest, ".png"), png.ToArray());
            File.Delete(dest);
        }
        catch (Exception e) { _log.LogError(e, "Downloading {Url} failed", url); }
    }
}
