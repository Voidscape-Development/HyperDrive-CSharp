using System.Text.Json.Nodes;
using HyperDrive.Core;
using static HyperDrive.Core.Helpers.DisplayControlsHelper;

namespace HyperDrive.App.Panels;

/// <summary>
/// Display Controls (DisplayControls.py's manager): shows and hides layouts, by layout folder and by
/// group, from the panel, the web server (e.g. a Stream Deck) and socket.io. Saved in the settings,
/// so hidden layouts stay hidden after a restart, and kept in program_state's display. The layouts
/// play their show animation when turned on and their hide animation when turned off.
/// </summary>
public sealed class DisplayControls
{
    public const string SettingsKey = "display_controls";

    readonly SettingsManager _settings;
    readonly StateManager _state;
    readonly string _layoutDir;
    // Folder or group name -> shown, in the order they were first switched
    readonly JsonObject _folderValues = [];
    readonly JsonObject _groupValues = [];

    /// <summary>Something was shown or hidden, or the folders or groups changed.</summary>
    public event Action? Changed;

    public List<string> Folders { get; private set; }

    public DisplayControls(SettingsManager settings, StateManager state, string layoutDir)
    {
        _settings = settings;
        _state = state;
        _layoutDir = layoutDir;
        Folders = LayoutFolders(layoutDir);
        var saved = settings.Get(SettingsKey) as JsonObject;
        foreach (var (k, v) in saved?["folders"] as JsonObject ?? []) _folderValues[k] = !IsFalse(v);
        foreach (var (k, v) in saved?["groups"] as JsonObject ?? [])
            if (NormalizeGroupName(k) is { Length: > 0 } name) _groupValues[name] = !IsFalse(v);
        Export();
    }

    static bool IsFalse(JsonNode? v) => v is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.False;
    static bool Shown(JsonObject values, string name) => !values.TryGetPropertyValue(name, out var v) || !IsFalse(v);

    // =====================================================
    // STATE
    // =====================================================
    /// <summary>{"folders": {name: shown}, "groups": {name: shown}}, as in program_state's display.</summary>
    public JsonObject State() => BuildState(Folders, _folderValues, _groupValues);

    /// <summary>What display_state answers and is broadcast: {"kind": "all", "shown", ...State()}.</summary>
    public JsonObject AllState()
    {
        var state = State();
        var result = new JsonObject { ["kind"] = "all", ["shown"] = AllShown(state) };
        foreach (var key in new[] { "folders", "groups" }) result[key] = state[key]!.DeepClone();
        return result;
    }

    public void RefreshFolders()
    {
        Folders = LayoutFolders(_layoutDir);
        Export();
    }

    void Save()
    {
        // Only switched-off folders are saved: new layouts start out shown
        var folders = new JsonObject();
        foreach (var (k, v) in _folderValues)
            if (IsFalse(v)) folders[k] = false;
        _settings.Set(SettingsKey, new JsonObject { ["folders"] = folders, ["groups"] = _groupValues.DeepClone() });
        Export();
    }

    void Export()
    {
        _state.Set("display", State());
        Changed?.Invoke();
    }

    // =====================================================
    // SHOWING AND HIDING
    // =====================================================
    static JsonObject Error(string code) => new() { ["error"] = code };

    /// <summary>Shows, hides or toggles a folder or group: {"kind", "name", "shown"}, or {"error"}.</summary>
    public JsonObject Set(string? kind, string? name, string? action)
    {
        action = NormalizeAction(action);
        if (action is null) return Error("UNKNOWN_ACTION");
        if (kind == KindFolder)
        {
            if (MatchFolder(name, Folders) is not { } folder) return Error("NO_FOLDER");
            var shown = Resolve(action, Shown(_folderValues, folder));
            _folderValues[folder] = shown;
            Save();
            return new() { ["kind"] = kind, ["name"] = folder, ["shown"] = shown };
        }
        if (kind == KindGroup)
        {
            var group = NormalizeGroupName(name);
            if (group == "") return Error("NO_GROUP");
            // A group that isn't known yet is added: a Stream Deck can hide it before a layout
            // using it has been opened
            var shown = Resolve(action, Shown(_groupValues, group));
            _groupValues[group] = shown;
            Save();
            return new() { ["kind"] = kind, ["name"] = group, ["shown"] = shown };
        }
        return Error("UNKNOWN_KIND");
    }

    public JsonObject Get(string? kind, string? name)
    {
        if (kind == KindFolder)
            return MatchFolder(name, Folders) is { } folder
                ? new() { ["kind"] = kind, ["name"] = folder, ["shown"] = Shown(_folderValues, folder) }
                : Error("NO_FOLDER");
        if (kind == KindGroup)
        {
            var group = NormalizeGroupName(name);
            return _groupValues.ContainsKey(group)
                ? new() { ["kind"] = kind, ["name"] = group, ["shown"] = Shown(_groupValues, group) }
                : Error("NO_GROUP");
        }
        return Error("UNKNOWN_KIND");
    }

    public bool AllShown() => AllShown(State());

    static bool AllShown(JsonObject state) =>
        new[] { "folders", "groups" }.All(k => ((JsonObject)state[k]!).All(p => !IsFalse(p.Value)));

    /// <summary>Shows or hides every folder and group. Toggle hides everything if everything is
    /// shown, otherwise shows everything.</summary>
    public JsonObject SetAll(string? action)
    {
        action = NormalizeAction(action);
        if (action is null) return Error("UNKNOWN_ACTION");
        if (action == ActionToggle) action = AllShown() ? ActionHide : ActionShow;
        var shown = action == ActionShow;
        foreach (var folder in Folders.Union(_folderValues.Select(p => p.Key)).ToList()) _folderValues[folder] = shown;
        foreach (var group in _groupValues.Select(p => p.Key).ToList()) _groupValues[group] = shown;
        Save();
        return new() { ["kind"] = "all", ["shown"] = shown };
    }

    // =====================================================
    // GROUPS
    // =====================================================
    /// <summary>Adds the groups a layout uses (shown) if they aren't known yet.</summary>
    public void AddGroups(IEnumerable<string?> groups)
    {
        var added = false;
        foreach (var name in groups)
            if (NormalizeGroupName(name) is { Length: > 0 } group && !_groupValues.ContainsKey(group))
            {
                _groupValues[group] = true;
                added = true;
            }
        if (added) Save();
    }

    public void RemoveGroup(string? name)
    {
        if (_groupValues.Remove(NormalizeGroupName(name))) Save();
    }
}
