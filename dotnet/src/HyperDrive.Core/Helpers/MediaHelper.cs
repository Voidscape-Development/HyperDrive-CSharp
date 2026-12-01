using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace HyperDrive.Core.Helpers;

/// <summary>
/// Where HyperDrive looks for the images and files of players, sponsors and teams in user_data,
/// and saving them there (MediaHelper.py). Paths are as Python writes them ("./user_data/..."),
/// relative to root.
/// </summary>
public sealed partial class MediaHelper(string root, ILogger? logger = null)
{
    public const string AvatarDir = "./user_data/player_avatar";
    public const string SponsorLogoDir = "./user_data/sponsor_logo";
    public const string TeamLogoDir = "./user_data/team_logo";
    public const string CustomPlayerDir = "./user_data/custom_player_export";

    /// <summary>What the image pickers accept; saved as PNG.</summary>
    public static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".tif", ".tiff"];

    readonly ILogger _log = logger ?? NullLogger.Instance;

    public string Root { get; } = root;

    /// <summary>A player's media, a sponsor logo or a team logo was changed from the app.</summary>
    public event Action? Changed;

    /// <summary>The file at a path relative to root (an absolute path stays as it is).</summary>
    public string Full(string path) => Path.GetFullPath(Path.Combine(Root, path));

    // =====================================================
    // PATHS
    // =====================================================
    // Characters that can't be in (Windows) file names; replaced by _
    [GeneratedRegex(@"[,/|;:<>\\?*]")]
    private static partial Regex InvalidCharacters();

    public static string Sanitize(string name) => InvalidCharacters().Replace(name, "_");

    public static string AvatarPath(string team, string name) =>
        $"{AvatarDir}/{Sanitize(team != "" ? $"{team} {name}" : name)}.png";

    /// <summary>Where a person's avatar is looked for, in order: their sponsor and tag
    /// ("HD Azure.png"), then their tag alone ("Azure.png"), so their avatar stays when their
    /// sponsor changes.</summary>
    public static List<string> AvatarPaths(string team, string name) =>
        team != "" && name != "" ? [AvatarPath(team, name), AvatarPath("", name)] : [AvatarPath(team, name)];

    /// <summary>The avatar a person gets, if they have one.</summary>
    public string? FindAvatar(string team, string name) => AvatarPaths(team, name).FirstOrDefault(p => File.Exists(Full(p)));

    /// <summary>Where to save a person's avatar: over the one they have, or as their tag alone,
    /// which works with any sponsor.</summary>
    public string NewAvatarPath(string team, string name) => FindAvatar(team, name) ?? AvatarPath("", name);

    public static string SponsorLogoPath(string sponsor) => $"{SponsorLogoDir}/{Sanitize(sponsor).ToUpperInvariant()}.png";

    public static string TeamLogoPath(string team) => $"{TeamLogoDir}/{team.ToLowerInvariant()}.png";

    /// <summary>Where a new custom data folder for this tag is made.</summary>
    public static string CustomFolderPath(string name) => $"{CustomPlayerDir}/{Sanitize(name).Trim()}";

    // =====================================================
    // IMAGE FILES
    // =====================================================
    public static bool IsImage(string path) => ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>For a file dialog.</summary>
    public static string ImageFilter() => "Images (" + string.Join(" ", ImageExtensions.Select(e => "*" + e)) + ")";

    /// <summary>Copies the image at source to destination as a PNG, converting it if it's in
    /// another format. Throws IOException if it can't be read or saved.</summary>
    public void SaveImageAsPng(string source, string destination)
    {
        var from = Full(source);
        var to = Full(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        // Written next to it then moved, so layouts never load half a file
        var temporary = to + ".tmp";
        try
        {
            if (Path.GetExtension(from).Equals(".png", StringComparison.OrdinalIgnoreCase))
                File.Copy(from, temporary, true);
            else
            {
                using var bitmap = SKBitmap.Decode(from)
                    ?? throw new IOException($"{Path.GetFileName(from)} isn't an image HyperDrive can read");
                using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                using (var file = File.Create(temporary)) data.SaveTo(file);
            }
            File.Move(temporary, to, true);
        }
        catch (Exception e)
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            if (e is IOException) throw;
            throw new IOException($"{Path.GetFileName(from)} isn't an image HyperDrive can read", e);
        }
        _log.LogInformation("Saved {Source} as {Destination}", source, destination);
    }

    public void Remove(string path)
    {
        var full = Full(path);
        if (File.Exists(full)) File.Delete(full);
        else if (Directory.Exists(full)) Directory.Delete(full, true);
        else return;
        _log.LogInformation("Removed {Path}", path);
    }

    /// <summary>The names (without .png) of the images in folder.</summary>
    public List<string> ListPngs(string folder)
    {
        var full = Full(folder);
        if (!Directory.Exists(full)) return [];
        return [.. Directory.EnumerateFiles(full)
            .Select(Path.GetFileName)
            .Where(n => n!.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .Select(n => Path.GetFileNameWithoutExtension(n)!)
            .OrderBy(n => n.ToLowerInvariant(), StringComparer.Ordinal)];
    }

    // =====================================================
    // CHANGE NOTIFICATIONS
    // =====================================================
    public void NotifyChanged() => Changed?.Invoke();
}

/// <summary>The sponsor logos a player gets (SponsorHelper.py).</summary>
public sealed partial class SponsorHelper(MediaHelper media, StateManager state)
{
    [GeneratedRegex(@"[,/|;: <>\\?*]")]
    private static partial Regex Separators();

    /// <summary>The logos looked for, in order: the whole sponsor ("HD | GG"), then each of the
    /// sponsors in it ("HD", "GG").</summary>
    public static List<string> CandidatePaths(string sponsorName)
    {
        List<string> paths = [MediaHelper.SponsorLogoPath(sponsorName)];
        foreach (var sponsor in Separators().Split(sponsorName))
        {
            var path = MediaHelper.SponsorLogoPath(sponsor);
            if (sponsor != "" && !paths.Contains(path)) paths.Add(path);
        }
        return paths;
    }

    /// <summary>(sponsor_logo, sponsor_logos) for a sponsor: the whole sponsor's logo and no list,
    /// or the logos of the sponsors in it, the first as sponsor_logo.</summary>
    public (string? Logo, List<string> Logos) ValidSponsors(string? sponsorName)
    {
        if (string.IsNullOrEmpty(sponsorName)) return (null, []);
        var candidates = CandidatePaths(sponsorName);
        if (Exists(candidates[0])) return (candidates[0], []);
        var logos = candidates.Skip(1).Where(Exists).ToList();
        return (logos.FirstOrDefault(), logos);
    }

    bool Exists(string path) => File.Exists(media.Full(path)) || Directory.Exists(media.Full(path));

    public void ExportValidSponsors(string? sponsorName, string path)
    {
        var (logo, logos) = ValidSponsors(sponsorName);
        if (logo is not null) state.Set($"{path}.sponsor_logo", logo);
        else state.Unset($"{path}.sponsor_logo");

        if (logos.Count > 0)
        {
            var numbered = new JsonObject();
            for (var i = 0; i < logos.Count; i++) numbered[(i + 1).ToString()] = logos[i];
            state.Set($"{path}.sponsor_logos", numbered);
        }
        else state.Unset($"{path}.sponsor_logos");
    }
}
