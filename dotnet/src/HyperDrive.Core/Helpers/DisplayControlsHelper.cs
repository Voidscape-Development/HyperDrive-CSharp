using System.Text.Json;
using System.Text.Json.Nodes;

namespace HyperDrive.Core.Helpers;

/// <summary>
/// Display Controls: shows and hides layouts, by layout folder (scoreboard, commentators...) and by
/// group (a layout's ?display=&lt;group&gt;). A layout is shown while its folder and every one of
/// its groups are on (DisplayControlsHelper.py).
/// </summary>
public static class DisplayControlsHelper
{
    public const string KindFolder = "folder";
    public const string KindGroup = "group";
    public static readonly string[] Kinds = [KindFolder, KindGroup];

    public const string ActionShow = "show";
    public const string ActionHide = "hide";
    public const string ActionToggle = "toggle";
    public static readonly string[] Actions = [ActionShow, ActionHide, ActionToggle];

    public const int MaxGroupName = 40;

    // Folders in layout/ that aren't layouts
    static readonly string[] IgnoredFolders = ["include"];

    // =====================================================
    // GROUP NAMES AND ACTIONS
    // =====================================================
    /// <summary>A group's name as it's kept and matched: lowercase, without commas (they separate
    /// a layout's groups) or extra spaces. Empty if there's nothing left.</summary>
    public static string NormalizeGroupName(string? name)
    {
        var normalized = string.Join(" ", (name ?? "").Replace(',', ' ')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        return normalized[..Math.Min(normalized.Length, MaxGroupName)].Trim();
    }

    public static string? NormalizeAction(string? action)
    {
        action = (action ?? "").Trim().ToLowerInvariant();
        return Actions.Contains(action) ? action : null;
    }

    /// <summary>Whether something is shown after an action, from whether it is now.</summary>
    public static bool Resolve(string? action, bool shown) => action switch
    {
        ActionShow => true,
        ActionHide => false,
        _ => !shown,
    };

    // =====================================================
    // LAYOUT FOLDERS
    // =====================================================
    /// <summary>The layout folders in root: every folder with a page in it, by name (the layouts
    /// know theirs from their URL, so it's the name, not the path). Sorted, without duplicates.</summary>
    public static List<string> LayoutFolders(string root)
    {
        if (!Directory.Exists(root)) return [];
        HashSet<string> folders = [];
        void Walk(string path)
        {
            if (path != root && Directory.EnumerateFiles(path).Any(f => f.EndsWith(".html", StringComparison.OrdinalIgnoreCase)))
                folders.Add(Path.GetFileName(path));
            foreach (var dir in Directory.EnumerateDirectories(path))
            {
                var name = Path.GetFileName(dir);
                if (!IgnoredFolders.Contains(name) && !name.StartsWith('.')) Walk(dir);
            }
        }
        Walk(root);
        return [.. folders.OrderBy(f => f.ToLowerInvariant(), StringComparer.Ordinal)];
    }

    /// <summary>The folder called name (exactly, or else ignoring case), or null.</summary>
    public static string? MatchFolder(string? name, IEnumerable<string> folders)
    {
        name = (name ?? "").Trim();
        var list = folders.ToList();
        return list.Contains(name) ? name : list.FirstOrDefault(f => f.ToLowerInvariant() == name.ToLowerInvariant());
    }

    // =====================================================
    // LAYOUT STATE
    // =====================================================
    static bool NotFalse(JsonNode? value) => value is not JsonValue v || v.GetValueKind() != JsonValueKind.False;

    /// <summary>What the layouts get in program_state's display: every folder and group with
    /// whether it's on. Folders never switched are on.</summary>
    public static JsonObject BuildState(IEnumerable<string> folders, JsonObject folderValues, JsonObject groupValues)
    {
        JsonObject stateFolders = [];
        foreach (var f in folders) stateFolders[f] = !folderValues.TryGetPropertyValue(f, out var v) || NotFalse(v);
        // Switched folders that aren't in layout/ anymore still apply, should they come back
        foreach (var (f, value) in folderValues)
            if (!stateFolders.ContainsKey(f)) stateFolders[f] = NotFalse(value);
        JsonObject groups = [];
        foreach (var (g, value) in groupValues.OrderBy(p => p.Key, StringComparer.Ordinal)) groups[g] = NotFalse(value);
        return new JsonObject { ["folders"] = stateFolders, ["groups"] = groups };
    }

    /// <summary>Whether a layout in folder with these groups is shown (the same as the layouts
    /// work out in globals.js).</summary>
    public static bool IsVisible(JsonNode? state, string folder, IEnumerable<string?>? groups = null)
    {
        var o = state as JsonObject;
        if (!NotFalse((o?["folders"] as JsonObject)?[folder])) return false;
        var stateGroups = o?["groups"] as JsonObject;
        return (groups ?? []).All(g => NotFalse(stateGroups?[NormalizeGroupName(g)]));
    }
}
