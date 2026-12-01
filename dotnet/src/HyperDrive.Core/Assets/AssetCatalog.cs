using System.Globalization;
using System.Text.Json.Nodes;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace HyperDrive.Core.Assets;

/// <summary>One file to download for a pack.</summary>
public sealed record PackFile(string Name, long Size, string Url);

/// <summary>
/// The asset pack catalog (StreamHelperAssets' assets.json) and installing packs from it
/// (Helpers/AssetCatalog.py). A catalog is {game: {"name", "assets": {pack: {"name", "version",
/// "files", "description", "credits", "has_stage_data", "has_eyesight_data"}}}}. Each pack unpacks
/// into user_data/games/&lt;game&gt;/&lt;pack&gt;/; base_files holds the game's own config and is needed
/// by every other pack. installedGames is GameAssetManager.Games.
/// </summary>
public static class AssetCatalog
{
    public const string CatalogUrl = "https://raw.githubusercontent.com/joaorb64/StreamHelperAssets/main/assets.json";
    public const string ReleaseUrl = "https://github.com/joaorb64/StreamHelperAssets/releases/latest/download/";
    public static readonly string[] LogoUrls =
    [
        "https://raw.githubusercontent.com/joaorb64/StreamHelperAssets/main/games/{0}/base_files/logo_small.png",
        "https://raw.githubusercontent.com/joaorb64/StreamHelperAssets/main/games/{0}/base_files/logo.png",
    ];
    /// <summary>A cached logo older than this is fetched again, in case the game's logo changed.</summary>
    public static readonly TimeSpan LogoCacheMaxAge = TimeSpan.FromDays(30);
    public const string BaseFiles = "base_files";
    /// <summary>Partial downloads go here, so a cancelled or failed one never reaches a game folder.</summary>
    public const string DownloadsDir = ".downloads";
    public const int ChunkSize = 1024 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public const string StateInstalled = "installed";
    public const string StateUpdate = "update";
    public const string StateNew = "new";

    public static string GamesDir(string root) => Path.Combine(root, "user_data", "games");
    public static string LogoCacheDir(string root) => Path.Combine(root, "user_data", "asset_logo_cache");

    // =====================================================
    // CATALOG
    // =====================================================
    public static async Task<JsonObject> FetchCatalogAsync(HttpClient http, CancellationToken cancel = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(Timeout);
        var text = await http.GetStringAsync(CatalogUrl, timeout.Token);
        return JsonNode.Parse(text)?.AsObject() ?? [];
    }

    /// <summary>The game's logo as PNG bytes, or null.</summary>
    public static async Task<byte[]?> FetchLogoAsync(HttpClient http, string game)
    {
        foreach (var url in LogoUrls)
        {
            try
            {
                using var timeout = new CancellationTokenSource(Timeout);
                using var response = await http.GetAsync(string.Format(CultureInfo.InvariantCulture, url, game), timeout.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync(timeout.Token);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }
        }
        return null;
    }

    /// <summary>Where the game's logo is cached, or null for a game code that isn't a safe file name.</summary>
    public static string? LogoCachePath(string? game, string cacheDir)
    {
        if (string.IsNullOrEmpty(game) || game.StartsWith('.') || !game.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.'))
            return null;
        return Path.Combine(cacheDir, game + ".png");
    }

    /// <summary>The cached logo (or null), and whether it's recent enough.</summary>
    public static (byte[]? Data, bool Fresh) CachedLogo(string game, string cacheDir, TimeSpan? maxAge = null)
    {
        var path = LogoCachePath(game, cacheDir);
        try
        {
            if (path is null) return (null, false);
            var data = File.ReadAllBytes(path);
            return (data, DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < (maxAge ?? LogoCacheMaxAge));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, false); }
    }

    public static void SaveLogo(string game, byte[] data, string cacheDir)
    {
        if (LogoCachePath(game, cacheDir) is not { } path) return;
        try
        {
            Directory.CreateDirectory(cacheDir);
            // Written aside then swapped in, so a crash never leaves half a file
            File.WriteAllBytes(path + ".part", data);
            File.Move(path + ".part", path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The game's logo from the cache, fetched (and cached) when it isn't there or is old.
    /// An old cached logo is still used if the fetch fails.</summary>
    public static async Task<byte[]?> LoadLogoAsync(HttpClient http, string game, string cacheDir, TimeSpan? maxAge = null)
    {
        var (cached, fresh) = CachedLogo(game, cacheDir, maxAge);
        if (cached is not null && fresh) return cached;
        // A game code that isn't a file name is never fetched either: it would go in the URL
        if (LogoCachePath(game, cacheDir) is null) return null;
        var data = await FetchLogoAsync(http, game);
        if (data is null) return cached;
        SaveLogo(game, data, cacheDir);
        return data;
    }

    static JsonObject PacksOf(JsonObject catalog, string game) => catalog[game]?["assets"] as JsonObject ?? [];

    /// <summary>The game's packs, base files first, then by name.</summary>
    public static List<string> Packs(JsonObject catalog, string game)
    {
        var packs = PacksOf(catalog, game);
        return [.. packs.Select(p => p.Key)
            .OrderBy(p => p != BaseFiles)
            .ThenBy(p => Json.PyText(packs[p]?["name"] ?? p).ToLowerInvariant(), StringComparer.Ordinal)];
    }

    public static long PackSize(JsonObject catalog, string game, string pack) =>
        (PacksOf(catalog, game)[pack]?["files"] as JsonObject ?? []).Sum(f => (long)(Json.Number(f.Value?["size"]) ?? 0));

    /// <summary>The installed version of the pack, "" if it isn't installed.</summary>
    public static string InstalledVersion(JsonObject installedGames, string game, string pack) =>
        installedGames[game]?["assets"]?[pack] is JsonObject p && p["version"] is { } v ? Json.PyText(v) : "";

    public static bool HasBaseFiles(JsonObject installedGames, string game) =>
        installedGames[game]?["assets"] is JsonObject assets && assets.ContainsKey(BaseFiles);

    public static string PackState(JsonObject catalog, JsonObject installedGames, string game, string pack)
    {
        var installed = InstalledVersion(installedGames, game, pack);
        if (installed == "") return StateNew;
        return installed == Json.PyText(PacksOf(catalog, game)[pack]?["version"]) ? StateInstalled : StateUpdate;
    }

    /// <summary>The installed packs that have a newer version.</summary>
    public static List<(string Game, string Pack)> Updates(JsonObject catalog, JsonObject installedGames) =>
        [.. catalog.SelectMany(g => Packs(catalog, g.Key)
            .Where(p => PackState(catalog, installedGames, g.Key, p) == StateUpdate).Select(p => (g.Key, p)))];

    public static List<string> InstalledPacks(JsonObject catalog, JsonObject installedGames, string game) =>
        [.. Packs(catalog, game).Where(p => PackState(catalog, installedGames, game, p) != StateNew)];

    // =====================================================
    // SEARCH
    // =====================================================
    /// <summary>Every word is somewhere in the texts ("smash ultimate" matches Super Smash Bros. Ultimate).</summary>
    static bool Matches(string[] words, params JsonNode?[] texts)
    {
        var text = string.Join(" ", texts.Select(t => t is null ? "" : Json.PyText(t))).ToLowerInvariant();
        return words.All(text.Contains);
    }

    /// <summary>The game's packs a search matches: all of them when the query is empty or matches
    /// the game itself, else the packs whose name or description matches (possibly none).</summary>
    public static List<string> MatchingPacks(JsonObject catalog, string game, string query)
    {
        var words = query.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var packs = Packs(catalog, game);
        if (words.Length == 0 || Matches(words, catalog[game]?["name"], game)) return packs;
        var info = PacksOf(catalog, game);
        return [.. packs.Where(p => Matches(words, info[p]?["name"], info[p]?["description"]))];
    }

    // =====================================================
    // DISPLAY
    // =====================================================
    /// <summary>Bytes as e.g. 512 KB, 22.6 MB or 2.2 GB.</summary>
    public static string FormatSize(long size) => size switch
    {
        < 1024 * 1024 => $"{(size == 0 ? 0 : Math.Max(1, (long)Math.Round(size / 1024.0)))} KB",
        < 1024L * 1024 * 1024 => (size / 1024.0 / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
        _ => (size / 1024.0 / 1024 / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " GB",
    };

    /// <summary>Versions are year.month.day.build (26.10.02.40910). The date, or null for a
    /// version that isn't one.</summary>
    public static DateOnly? VersionDate(JsonNode? version)
    {
        var parts = (version is null ? "" : Json.PyText(version)).Split('.');
        if (parts.Length < 3) return null;
        try { return new DateOnly(2000 + int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture), int.Parse(parts[2], CultureInfo.InvariantCulture)); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentOutOfRangeException) { return null; }
    }

    // =====================================================
    // INSTALLING
    // =====================================================
    public static string PackPath(string gamesDir, string game, string pack) => Path.Combine(gamesDir, game, pack);

    /// <summary>The files to download for a pack, in order.</summary>
    public static List<PackFile> PackFiles(JsonObject catalog, string game, string pack) =>
        [.. (PacksOf(catalog, game)[pack]?["files"] as JsonObject ?? [])
            .Select(f => f.Value!)
            .Select(f => new PackFile((string)f["name"]!, (long)(Json.Number(f["size"]) ?? 0), ReleaseUrl + (string)f["name"]!))
            .OrderBy(f => f.Name, StringComparer.Ordinal)];

    /// <summary>Free bytes on the drive the games are on.</summary>
    public static long FreeSpace(string gamesDir)
    {
        var path = Path.GetFullPath(gamesDir);
        while (!Directory.Exists(path)) path = Path.GetDirectoryName(path)!;
        return new DriveInfo(path).AvailableFreeSpace;
    }

    /// <summary>
    /// Downloads a pack's files and unpacks them into the game's folder. progress(done, total) is
    /// called with the bytes downloaded so far, and onUnpack once the download is done and unpacking
    /// starts. Returns false if it was cancelled. Nothing is left in the downloads folder either way.
    /// </summary>
    public static async Task<bool> InstallPackAsync(HttpClient http, string gamesDir, string game, string pack,
        IReadOnlyList<PackFile> files, Action<long, long> progress, Action? onUnpack = null, CancellationToken cancel = default)
    {
        var workDir = Path.Combine(gamesDir, DownloadsDir, $"{game}.{pack}");
        TryDelete(workDir);
        Directory.CreateDirectory(workDir);
        try
        {
            var total = files.Sum(f => f.Size);
            long done = 0;
            var paths = new List<string>();
            var buffer = new byte[ChunkSize];
            foreach (var f in files)
            {
                var path = Path.Combine(workDir, Path.GetFileName(f.Name));
                paths.Add(path);
                using var response = await http.GetAsync(f.Url, HttpCompletionOption.ResponseHeadersRead, cancel);
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(cancel);
                await using var output = File.Create(path);
                int n;
                while ((n = await input.ReadAsync(buffer, cancel)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), cancel);
                    done += n;
                    progress(done, Math.Max(total, done));
                }
            }
            cancel.ThrowIfCancellationRequested();
            onUnpack?.Invoke();

            var gameDir = Path.Combine(gamesDir, game);
            Directory.CreateDirectory(gameDir);
            if (files.Any(f => f.Name.Contains(".7z")))
            {
                // A pack too big for one file comes split in parts (.7z.001, .7z.002...)
                var archive = Path.Combine(workDir, "pack.7z");
                await using (var output = File.Create(archive))
                    foreach (var path in paths)
                    {
                        await using var part = File.OpenRead(path);
                        await part.CopyToAsync(output, cancel);
                    }
                // Read in one pass: extracting entries one by one decompresses a solid archive again for each
                using var sevenZip = ArchiveFactory.OpenArchive(archive, new SharpCompress.Readers.ReaderOptions());
                using var reader = sevenZip.ExtractAllEntries();
                while (reader.MoveToNextEntry())
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!reader.Entry.IsDirectory)
                        reader.WriteEntryToDirectory(gameDir, new ExtractionOptions { ExtractFullPath = true, Overwrite = true });
                }
            }
            else
                foreach (var path in paths) File.Move(path, Path.Combine(gameDir, Path.GetFileName(path)), overwrite: true);

            progress(total, total);
            return true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            TryDelete(workDir);
            // Gone once nothing else is downloading, so it's never taken for a game
            try { Directory.Delete(Path.GetDirectoryName(workDir)!); } catch (IOException) { }
        }
    }

    static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Deletes an installed pack. Base files can't be removed this way: every other pack of
    /// the game needs them.</summary>
    public static void RemovePack(string gamesDir, string game, string pack)
    {
        if (pack == BaseFiles) throw new ArgumentException("Base files can't be removed on their own");
        var gameDir = RealPath(Path.Combine(gamesDir, game));
        var path = RealPath(PackPath(gamesDir, game, pack));
        // Only ever a pack folder directly inside the game's folder
        if (Path.GetDirectoryName(path) != gameDir || !Directory.Exists(path))
            throw new ArgumentException($"{path} isn't an installed pack of {game}");
        Directory.Delete(path, recursive: true);
    }

    static string RealPath(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return Directory.Exists(full) && new DirectoryInfo(full).ResolveLinkTarget(true) is { } target
            ? Path.TrimEndingDirectorySeparator(target.FullName) : full;
    }
}
