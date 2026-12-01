using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Helpers;

/// <summary>
/// The pronouns the player fields suggest as you type (PronounHelper.py, without its Qt
/// completer): user_data/pronouns_list.txt, one pronoun per line.
/// </summary>
public sealed class Pronouns(string root, SettingsManager settings, ILogger? logger = null)
{
    public const string File = "./user_data/pronouns_list.txt";
    public const string DefaultsAddedSetting = "pronouns.defaults_added";

    /// <summary>Added to the list once, so there's something to pick from the start. Removing them
    /// afterwards sticks.</summary>
    public static readonly string[] Defaults =
        ["he/him", "she/her", "they/them", "he/they", "she/they", "they/he", "they/she", "any/all", "it/its", "xe/xem"];

    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    readonly ILogger _log = logger ?? NullLogger.Instance;
    readonly Lock _lock = new();
    List<string>? _list;

    string FullPath => Path.Combine(root, File);

    /// <summary>The pronoun list changed. Shared by every pronoun field, so a change shows up everywhere.</summary>
    public event Action? Changed;

    /// <summary>Strips the pronouns and removes empty ones and duplicates, keeping the order.</summary>
    public static List<string> Normalize(IEnumerable<string?> pronouns) =>
        [.. pronouns.Where(p => p is not null && p.Trim() != "").Select(p => p!.Trim()).Distinct()];

    /// <summary>The pronouns, loaded (and the defaults added the first time) when first asked for.</summary>
    public IReadOnlyList<string> List
    {
        get
        {
            lock (_lock)
            {
                if (_list is null)
                {
                    _list = Load();
                    AddDefaults();
                }
                return [.. _list];
            }
        }
    }

    /// <summary>Adds the default pronouns the first time the list is loaded.</summary>
    void AddDefaults()
    {
        if (settings.Get(DefaultsAddedSetting, false)) return;
        if (Save([.. _list!, .. Defaults])) settings.Set(DefaultsAddedSetting, true);
    }

    public List<string> Load()
    {
        if (!System.IO.File.Exists(FullPath))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FullPath)!);
                System.IO.File.WriteAllText(FullPath, "");
                _log.LogInformation("creating {File}", File);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogError(e, "Could not create {File}", File); }
            return [];
        }
        // Older versions wrote the file in the system's encoding (Latin-1 here, as .NET has no
        // ANSI code page without an extra package)
        foreach (var encoding in new Encoding[] { StrictUtf8, Encoding.Latin1 })
            try { return Normalize(System.IO.File.ReadAllText(FullPath, encoding).Split(["\r\n", "\n", "\r"], StringSplitOptions.None)); }
            catch (DecoderFallbackException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.LogError(e, "Could not read {File}", File);
                break;
            }
        return [];
    }

    public bool Save(IEnumerable<string?> pronouns)
    {
        var list = Normalize(pronouns);
        try { System.IO.File.WriteAllText(FullPath, string.Concat(list.Select(p => p + "\n")), StrictUtf8); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogError(e, "Could not save {File}", File);
            return false;
        }
        bool changed;
        lock (_lock)
        {
            changed = _list is null || !_list.SequenceEqual(list);
            _list = list;
        }
        if (changed) Changed?.Invoke();
        return true;
    }

    /// <summary>Adds a pronoun to the list if it isn't there yet.</summary>
    public void Add(string? pronoun)
    {
        var pronouns = List;
        if (pronoun is not null && pronoun.Trim() != "" && !pronouns.Contains(pronoun.Trim())) Save([.. pronouns, pronoun]);
    }
}
