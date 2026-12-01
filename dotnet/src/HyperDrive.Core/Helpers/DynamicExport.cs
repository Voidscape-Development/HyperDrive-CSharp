using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Helpers;

/// <summary>
/// Exports a person's files in user_data to the layouts, and again whenever they change: their
/// avatar, their sponsors' logos, and the files in their folder in user_data/custom_player_export/
/// as <c>&lt;path&gt;.custom</c> (see docs/layout-data.md) (DynamicExport.py).
///
/// A person's custom folder is named after their tag, or their sponsor and tag ("TEAM Tag"), in
/// any case. Each file is exported by its name without the extension: text files as their
/// contents, .json files as what they hold, anything else (images, videos...) as its path.
/// </summary>
public sealed class DynamicExport(MediaHelper media, SponsorHelper sponsors, SettingsManager settings,
    StateManager state, Scheduler scheduler, ILogger? logger = null)
{
    public const string BaseDir = MediaHelper.CustomPlayerDir;
    public const string Setting = "general.custom_player_export";
    /// <summary>Scheduler job that checks the files for changes.</summary>
    public const string Job = "custom_player_export";
    /// <summary>How often the files are checked for changes.</summary>
    public const int PollIntervalMs = 1000;

    static readonly string[] TextExtensions = [".txt", ".csv", ".xml", ".html", ".md"];
    // Files the OS puts in folders
    static readonly string[] IgnoredFiles = ["desktop.ini", "thumbs.db"];
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    readonly ILogger _log = logger ?? NullLogger.Instance;
    // Taken before the state's own lock
    readonly Lock _lock = new();
    // Path -> (tag, sponsor) of the person exported there
    readonly Dictionary<string, (string Name, string Team)> _people = [];
    // Path -> the custom folder and files last exported there, to tell when they change
    readonly Dictionary<string, string> _signatures = [];
    // Path -> the avatar and sponsor logos last exported there
    readonly Dictionary<string, string> _mediaSignatures = [];
    bool _started;

    /// <summary>The paths whose people are exported and kept up to date.</summary>
    public IReadOnlyCollection<string> People
    {
        get { lock (_lock) return [.. _people.Keys]; }
    }

    // =====================================================
    // SETUP
    // =====================================================
    /// <summary>Custom data is exported. Avatars and sponsor logos always are.</summary>
    public bool Enabled() => Tournament.J.Truthy(settings.Get(Setting, (JsonNode?)true));

    /// <summary>Starts checking the people's files for changes.</summary>
    public void Start()
    {
        if (!scheduler.HasJob(Job))
        {
            scheduler.Register(Job, done => { try { Refresh(); } finally { done(); } }, PollIntervalMs);
            if (!_started)
            {
                // Files changed from the app show up right away
                media.Changed += () => Refresh();
                _started = true;
            }
        }
        scheduler.Start(Job);
    }

    /// <summary>Exports the custom data again, or clears it when disabled.</summary>
    public void SettingChanged() => Refresh(force: true);

    // =====================================================
    // EXPORTING
    // =====================================================
    /// <summary>Exports the avatar, sponsor logos and custom data of the person now at path, and
    /// keeps them up to date while their files change.</summary>
    public void ExportPlayerMedia(string? name, string? team, string path)
    {
        lock (_lock)
        {
            _people[path] = (name ?? "", team ?? "");
            Export(path, Folders(), force: true);
        }
    }

    /// <summary>Exports again the files that changed since they were exported (or all of them,
    /// with force), e.g. on a timer.</summary>
    public void Refresh(bool force = false)
    {
        lock (_lock)
        {
            if (_people.Count == 0) return;
            var folders = Folders();
            foreach (var path in _people.Keys.ToList())
            {
                // Unset when its widget is removed
                if (state.Get(path) is null)
                {
                    _people.Remove(path);
                    _signatures.Remove(path);
                    _mediaSignatures.Remove(path);
                    continue;
                }
                Export(path, folders, force);
            }
        }
    }

    void ExportMedia(string path, string name, string team, bool force)
    {
        var avatars = MediaHelper.AvatarPaths(team, name);
        var logos = team != "" ? SponsorHelper.CandidatePaths(team) : [];
        var signature = string.Join("\n", avatars.Concat(logos).Select(p => $"{p}|{Stat(media.Full(p))}"));
        if (!force && _mediaSignatures.GetValueOrDefault(path) == signature) return;
        _mediaSignatures[path] = signature;

        state.Set($"{path}.avatar", media.FindAvatar(team, name));
        sponsors.ExportValidSponsors(team, path);
    }

    void Export(string path, Dictionary<string, string> folders, bool force = false)
    {
        var (name, team) = _people[path];
        ExportMedia(path, name, team, force);

        var folder = MatchFolder(name, team, folders);
        var files = folder is not null ? Files(folder) : [];

        var signature = folder + "\n" + string.Join("\n", files.Select(f =>
        {
            try { f.Refresh(); return f.Exists ? $"{f.Name}|{f.LastWriteTimeUtc.Ticks}|{f.Length}" : null; }
            catch (IOException) { return null; }
        }).OfType<string>());
        if (!force && _signatures.GetValueOrDefault(path) == signature) return;
        _signatures[path] = signature;

        var custom = folder is not null ? Custom(folder, files) : [];
        var key = $"{path}.custom";
        if (custom.Count > 0)
        {
            if (!Json.SameValue(state.Get(key), custom)) state.Set(key, custom);
        }
        else if (state.Get(key) is not null) state.Unset(key);
    }

    /// <summary>The files of a custom folder, sorted by name in any case.</summary>
    public List<FileInfo> Files(string folder)
    {
        try
        {
            return [.. new DirectoryInfo(media.Full(folder)).EnumerateFiles()
                .Where(f => !f.Name.StartsWith('.') && !IgnoredFiles.Contains(f.Name.ToLowerInvariant()))
                .OrderBy(f => f.Name.ToLowerInvariant(), StringComparer.Ordinal)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Could not read {Folder}: {Error}", folder, e.Message);
            return [];
        }
    }

    // =====================================================
    // CUSTOM FOLDERS
    // =====================================================
    /// <summary>The custom data folder of a person, whether or not it's exported.</summary>
    public string? FindCustomFolder(string name, string team) => MatchFolder(name, team, Folders(always: true));

    public static string FolderKey(string name) => MediaHelper.Sanitize(name).Trim().ToUpperInvariant();

    /// <summary>The people's folders, by sanitized upper case name.</summary>
    Dictionary<string, string> Folders(bool always = false)
    {
        Dictionary<string, string> folders = [];
        var baseDir = media.Full(BaseDir);
        if (!(always || Enabled()) || !Directory.Exists(baseDir)) return folders;
        try
        {
            foreach (var dir in new DirectoryInfo(baseDir).EnumerateDirectories())
                folders[FolderKey(dir.Name)] = $"{BaseDir}/{dir.Name}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Could not read {Folder}: {Error}", BaseDir, e.Message);
        }
        return folders;
    }

    static string? MatchFolder(string name, string team, Dictionary<string, string> folders)
    {
        if (name.Trim() == "") return null;
        // The tag first, so a sponsor change doesn't lose the player's folder
        List<string> candidates = [name];
        if (team.Trim() != "") candidates.Add($"{team} {name}");
        foreach (var candidate in candidates)
            if (folders.TryGetValue(FolderKey(candidate), out var folder)) return folder;
        return null;
    }

    static string Stat(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? $"{info.LastWriteTimeUtc.Ticks}|{info.Length}" : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    // =====================================================
    // CUSTOM DATA VALUES
    // =====================================================
    /// <summary>A person's custom data as the layouts get it, for someone who isn't on a
    /// scoreboard (e.g. a player of an upcoming set). {} when there's none or custom data is off.</summary>
    public JsonObject CustomData(string? name, string? team)
    {
        var folder = MatchFolder(name ?? "", team ?? "", Folders());
        return folder is not null ? Custom(folder, Files(folder)) : [];
    }

    JsonObject Custom(string folder, List<FileInfo> files)
    {
        JsonObject custom = [];
        foreach (var file in files)
        {
            // State paths are split on dots
            var key = Path.GetFileNameWithoutExtension(file.Name).Trim().Replace('.', '_');
            if (key == "") continue;
            if (custom.ContainsKey(key))
            {
                _log.LogWarning("{Folder}: more than one file is named {Key}, keeping the first", folder, key);
                continue;
            }
            if (Value(file, Path.GetExtension(file.Name).ToLowerInvariant(), folder, out var value)) custom[key] = value;
        }
        return custom;
    }

    bool Value(FileInfo file, string ext, string folder, out JsonNode? value)
    {
        value = null;
        if (ext == ".json")
        {
            try
            {
                // A file holding null isn't exported
                value = JsonNode.Parse(File.ReadAllBytes(file.FullName));
                return value is not null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("Could not read {Path}: {Error}", file.FullName, e.Message);
                return false;
            }
            catch (JsonException e)
            {
                _log.LogWarning("{Path} isn't valid JSON, exporting it as text: {Error}", file.FullName, e.Message);
                ext = ".txt";
            }
        }

        if (TextExtensions.Contains(ext))
        {
            string text;
            try { text = File.ReadAllText(file.FullName, StrictUtf8); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                _log.LogWarning("Could not read {Path} as text: {Error}", file.FullName, e.Message);
                return false;
            }
            // Python reads text with universal newlines
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            // Editors end files with a newline that layouts would show
            value = ext == ".txt" ? text.TrimEnd('\r', '\n') : text;
            return true;
        }

        // Same form as the other paths layouts get, e.g. avatar
        value = $"{folder}/{file.Name}";
        return true;
    }
}
