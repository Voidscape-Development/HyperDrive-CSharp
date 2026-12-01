using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HyperDrive.Core.Locale;
using HyperDrive.Core.Tournament;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Assets;

/// <summary>A row of the character, skin, variant, color or stage lists: the text the UI shows
/// and the data it holds (the Qt models' UserRole data in Python). The lists have no blank row:
/// the UI adds it.</summary>
public sealed record AssetItem(string Text, JsonObject Data);

/// <summary>
/// The games in user_data/games and the loaded one: its characters, skins, variants, colors,
/// stages and their localized names, and what it writes to the program state
/// (GameAssetManager.py, without its Qt models and icons). Paths kept in the data and the state
/// stay as Python wrote them ("./user_data/games/...", relative to root).
/// </summary>
public sealed class GameAssetManager : IGameAssets
{
    public const string StartGGCharactersUrl = "https://api.start.gg/characters";
    const string GamesPath = "./user_data/games/";
    const string StartGGCharactersPath = "./assets/characters.json";
    const string RegexSpecialChars = ".^$*+?{}[]\\|()";

    readonly string _root;
    readonly StateManager _state;
    readonly LocaleService _locale;
    readonly HttpClient _http;
    readonly ILogger _log;
    readonly Lock _loadLock = new();
    // Sorted listings of asset directories, cleared when games are reloaded
    readonly ConcurrentDictionary<string, List<string>> _assetDirCache = new();
    OrderedDictionary<string, JsonObject> _startggIdToCharacter = [];

    public GameAssetManager(string root, StateManager state, LocaleService locale, HttpClient http, ILogger? logger = null)
    {
        (_root, _state, _locale, _http, _log) = (root, state, locale, http, logger ?? NullLogger.Instance);
        Directory.CreateDirectory(Full(GamesPath));
        _state.Set("game", new JsonObject());
    }

    /// <summary>Every game by codename, alternate versions as "&lt;game&gt;__alt_&lt;n&gt;" after it.</summary>
    public JsonObject Games { get; private set; } = [];
    public JsonObject SelectedGame { get; private set; } = [];
    /// <summary>The loaded game's character_to_codename, with display_name, export_name and en_name.</summary>
    public JsonObject Characters { get; private set; } = [];
    public JsonObject Variants { get; private set; } = [];
    public JsonArray Colors { get; private set; } = [];
    public JsonObject Stages { get; private set; } = [];
    /// <summary>Each character's icon paths by skin; skin 0 is always there when it has any.</summary>
    public Dictionary<string, SortedDictionary<int, string>> StockIcons { get; private set; } = [];
    /// <summary>The skins each character has in any pack.</summary>
    public Dictionary<string, SortedSet<int>> Skins { get; private set; } = [];
    /// <summary>The pack with the biggest images among those having every skin.</summary>
    public string BiggestCompletePack { get; private set; } = "base_files/icon";
    public bool HasModdedContent { get; private set; }
    public IReadOnlyDictionary<string, JsonObject> StartGGIdToCharacter => _startggIdToCharacter;

    /// <summary>The characters that can be picked, sorted by text.</summary>
    public IReadOnlyList<AssetItem> CharacterItems { get; private set; } = [];
    /// <summary>Each character's skins, by character key: the data has "assets" (GetCharacterAssets)
    /// and the skin's names.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<AssetItem>> SkinItems { get; private set; } = new Dictionary<string, IReadOnlyList<AssetItem>>();
    public IReadOnlyList<AssetItem> VariantItems { get; private set; } = [];
    public IReadOnlyList<AssetItem> ColorItems { get; private set; } = [];
    /// <summary>The stages that can be picked, in the game's order (the UI sorts the list with a blank).</summary>
    public IReadOnlyList<AssetItem> StageItems { get; private set; } = [];

    /// <summary>The last game load started by LoadGameAssetsAsync.</summary>
    public Task LoadingTask { get; private set; } = Task.CompletedTask;

    /// <summary>The games were loaded from disk (onLoadAssets).</summary>
    public event Action? GamesLoaded;
    /// <summary>A game was loaded (onLoad).</summary>
    public event Action? GameLoaded;
    /// <summary>A JSON file couldn't be read: its path and the error.</summary>
    public event Action<string, string>? JsonError;

    string Full(string path) => Path.Combine(_root, path);

    // =====================================================
    // LOCALIZED NAMES
    // =====================================================
    /// <summary>The keys of a "locale" object of a game's config to look a language up with, in
    /// order: the full code (pt_BR), the language (pt), its remap.</summary>
    public static List<string> LocaleKeys(LocaleService locale, string code)
    {
        List<string?> keys = [code.Replace('-', '_'), Regex.Split(code, "-|_")[0], locale.GetRemaps(code)];
        return [.. keys.OfType<string>()];
    }

    /// <summary>A copy of the first locale's value, or of fallback.</summary>
    public static JsonNode? Localized(JsonObject? locales, IEnumerable<string> keys, JsonNode? fallback)
    {
        foreach (var key in keys)
            if (locales is not null && locales.TryGetPropertyValue(key, out var value)) return value?.DeepClone();
        return fallback?.DeepClone();
    }

    // =====================================================
    // LOADING GAMES
    // =====================================================
    /// <summary>What the program does once its window is up.</summary>
    public Task UiMountedAsync() => Task.WhenAll(DownloadStartGGCharactersAsync(), LoadGamesAsync());

    public Task LoadGamesAsync() => Task.Run(LoadGames);

    /// <summary>The sorted names in an asset folder (none for a missing one), listed once per load.</summary>
    public List<string> ListAssetDir(string path) => _assetDirCache.GetOrAdd(path, p =>
        Directory.Exists(Full(p))
            ? [.. Directory.EnumerateFileSystemEntries(Full(p)).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)]
            : []);

    static List<string> SortedNames(string dir, bool directories) =>
        [.. (directories ? Directory.EnumerateDirectories(dir) : Directory.EnumerateFileSystemEntries(dir))
            .Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    JsonObject? ReadJson(string path)
    {
        try { return JsonNode.Parse(File.ReadAllBytes(Full(path))) as JsonObject ?? throw new System.Text.Json.JsonException("Expected an object"); }
        catch (Exception e)
        {
            _log.LogError("JSON error in {Path}: {Error}", path, e.Message);
            JsonError?.Invoke(path, e.Message);
            return null;
        }
    }

    public void LoadGames()
    {
        using var block = _state.SaveBlock();
        var games = new JsonObject();
        _assetDirCache.Clear();
        foreach (var game in SortedNames(Full(GamesPath), directories: true))
        {
            var gamePath = GamesPath + game + "/";
            if (!File.Exists(Full(gamePath + "base_files/config.json")))
            {
                _log.LogInformation("Game config for {Game} doesn't exist.", game);
                continue;
            }
            if (ReadJson(gamePath + "base_files/config.json") is not { } config) continue;
            games[game] = config;

            // Try logo_small, if it doesn't exist use logo
            foreach (var logo in new[] { "logo_small.png", "logo.png" })
                if (File.Exists(Full(gamePath + "base_files/" + logo)))
                {
                    config["logo_path"] = gamePath + "base_files/" + logo;
                    break;
                }

            var assets = new JsonObject();
            config["assets"] = assets;
            config["path"] = gamePath;
            var assetDirs = SortedNames(Full(gamePath), directories: false)
                .Concat(SortedNames(Full(gamePath + "base_files"), directories: false).Select(f => "base_files/" + f));
            foreach (var dir in assetDirs.Where(d => Directory.Exists(Full(gamePath + d))))
            {
                if (!File.Exists(Full(gamePath + dir + "/config.json")))
                {
                    _log.LogWarning("No config file for {Game} - {Dir}", game, dir);
                    continue;
                }
                _log.LogInformation("Found asset config for [{Game}][{Dir}]", game, dir);
                if (ReadJson(gamePath + dir + "/config.json") is { } assetConfig) assets[dir] = assetConfig;
            }

            // Translated game name
            var code = _locale.ProgramLocale;
            var locales = config["locale"] as JsonObject;
            var key = new[] { code.Replace('-', '_'), code.Split('-')[0] }.FirstOrDefault(k => locales?.ContainsKey(k) == true);
            if (key is not null && Truthy(locales![key]?["name"])) config["name"] = locales[key]!["name"]!.DeepClone();

            // Alternate versions as separate games
            var alternates = config["alternate_versions"] as JsonArray ?? [];
            for (var i = 0; i < alternates.Count; i++)
            {
                if (alternates[i] is not JsonObject alt) continue;
                var entry = config.DeepClone().AsObject();
                foreach (var (k, v) in alt) entry[k] = v?.DeepClone();
                entry["base_game_dir"] = game;
                entry["mods_active_default"] = true;
                entry["alternate_versions"] = new JsonArray(); // no recursive expansion
                if (Str(alt["logo_path"]) is { Length: > 0 } altLogo)
                {
                    var altLogoPath = $"{gamePath}base_files/{altLogo}";
                    entry["logo_path"] = File.Exists(Full(altLogoPath)) ? altLogoPath : config["logo_path"]?.DeepClone();
                }
                games[$"{game}__alt_{i}"] = entry;
            }
        }
        Games = games;
        GamesLoaded?.Invoke();
    }

    /// <summary>Updates assets/characters.json from start.gg, replacing it only once the new one is
    /// complete.</summary>
    public async Task DownloadStartGGCharactersAsync()
    {
        var path = Full(StartGGCharactersPath);
        try
        {
            // Parsed first: an invalid answer never replaces the file
            var node = JsonNode.Parse(await _http.GetStringAsync(StartGGCharactersUrl)) ?? throw new System.Text.Json.JsonException("Empty answer");
            await File.WriteAllTextAsync(path + ".tmp", node.ToJsonString(Json.Indented));
            File.Move(path + ".tmp", path, overwrite: true);
            _log.LogInformation("startgg characters file updated");
        }
        catch (Exception e)
        {
            _log.LogError("Could not update /assets/characters.json: {Error}", e.Message);
            try { File.Delete(path + ".tmp"); } catch (IOException) { }
        }
    }

    /// <summary>Replaces out/css's stylesheets with the game's (base_files/css/*.css).</summary>
    public void CopyCSS(string game)
    {
        var cssDir = Full("./out/css");
        try
        {
            Directory.CreateDirectory(cssDir);
            foreach (var file in Directory.GetFiles(cssDir, "*.css"))
                try { File.Delete(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogError("Error removing CSS file {File}: {Error}", file, e.Message); }
            var gameCss = Full($"./user_data/games/{game}/base_files/css");
            if (Directory.Exists(gameCss))
                foreach (var file in Directory.GetFiles(gameCss, "*.css"))
                {
                    _log.LogInformation("Copying CSS file: {File}", file);
                    try { File.Copy(file, Path.Combine(cssDir, Path.GetFileName(file)), overwrite: true); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogError("Error copying CSS file {File}: {Error}", file, e.Message); }
                }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogError("Error copying the CSS files: {Error}", e.Message); }
        _log.LogInformation("Game CSS file copy complete");
    }

    // =====================================================
    // LOADING A GAME
    // =====================================================
    public Task SetGameFromStartGGId(long id) => SetGameBy("smashgg_game_id", id);
    public Task SetGameFromIGDBId(long id) => SetGameBy("igdb_game_id", id);

    Task SetGameBy(string field, long id)
    {
        var game = Games.FirstOrDefault(g => Str(g.Value?[field]) == id.ToString(CultureInfo.InvariantCulture)).Key;
        return game is null ? Task.CompletedTask : LoadGameAssetsAsync(game);
    }

    /// <summary>Loads a game (null or "" for none) in the background; LoadingTask is the load.</summary>
    public Task LoadGameAssetsAsync(string? game, bool modsActive = false, bool modsReloadMode = false) =>
        LoadingTask = Task.Run(() => LoadGameAssets(game, modsActive, modsReloadMode));

    public void LoadGameAssets(string? game, bool modsActive = false, bool modsReloadMode = false)
    {
        lock (_loadLock)
        {
            try { LoadGameAssetsNow(game ?? "", modsActive, modsReloadMode); }
            catch (Exception e) { _log.LogError(e, "Loading the game {Game} failed", game); }
        }
        LoadStartGGCharacters();
    }

    /// <summary>start.gg's characters by id, from assets/characters.json.</summary>
    void LoadStartGGCharacters()
    {
        var characters = new OrderedDictionary<string, JsonObject>();
        foreach (var c in (ReadJson(StartGGCharactersPath)?["entities"]?["character"] as JsonArray ?? []).OfType<JsonObject>())
            characters[Str(c["id"]) ?? "None"] = c;
        _startggIdToCharacter = characters;
    }

    void LoadGameAssetsNow(string game, bool modsActive, bool modsReloadMode)
    {
        if (Games.Count == 0) return;
        if (game != "" && Games[game] is not JsonObject)
        {
            _log.LogError("No game {Game}", game);
            return;
        }
        var gameObj = game == "" ? [] : Games[game]!.AsObject();
        var gameDir = Str(gameObj["base_game_dir"]) ?? game;
        if (Truthy(gameObj["mods_active_default"])) modsActive = true;

        // Game is already loaded
        if (game == Str(SelectedGame["codename"]) && !modsReloadMode) return;
        _log.LogInformation("Changed to game: {Game}", game);

        // Asset files may have changed since the last load
        _assetDirCache.Clear();
        CopyCSS(gameDir);

        SelectedGame = gameObj;
        gameObj["codename"] = game;
        Characters = gameObj["character_to_codename"] as JsonObject ?? [];
        Variants = gameObj["variant_to_codename"] as JsonObject ?? [];
        Colors = gameObj["preset_colors"] as JsonArray ?? [];
        var assets = gameObj["assets"] as JsonObject ?? [];
        string PackDir(string pack) => $"./user_data/games/{gameDir}/{pack}";

        var iconPack = assets.Select(a => a.Key).FirstOrDefault(k => TypeHas(assets[k], "icon")) ?? assets.FirstOrDefault().Key ?? "";
        StockIcons = BuildStockIcons(assets, gameDir, iconPack);
        _log.LogInformation("Loaded stock icons");

        var skins = new Dictionary<string, SortedSet<int>>();
        var packSkinMask = new Dictionary<string, Dictionary<string, HashSet<int>>>();
        foreach (var (c, character) in Characters)
        {
            skins[c] = [];
            var codename = Str(character?["codename"]);
            foreach (var (pack, asset) in assets)
                foreach (var (_, number) in MatchSkinFiles(ListAssetDir(PackDir(pack)), asset, codename))
                {
                    skins[c].Add(number);
                    packSkinMask.TryAdd(c, []);
                    packSkinMask[c].TryAdd(pack, []);
                    packSkinMask[c][pack].Add(number);
                }
            _log.LogInformation("Character {Character} has {Count} skins", c, skins[c].Count);
        }
        Skins = skins;

        // A pack is complete with every skin of every character but random
        foreach (var (pack, asset) in assets)
            if (asset is JsonObject a)
                a["complete"] = skins.Where(s => !s.Key.Contains("random", StringComparison.OrdinalIgnoreCase))
                    .All(s => s.Value.All(skin => packSkinMask[s.Key].TryGetValue(pack, out var mask) && mask.Contains(skin)));

        // The biggest complete pack
        var biggest = "base_files/icon";
        double biggestAverage = 0;
        foreach (var (pack, asset) in assets)
            if (Truthy(asset?["complete"]) && asset?["average_size"] is JsonObject average && average.Count > 0 && pack is not ("stage_icon" or "variant_icon"))
            {
                var size = average.Sum(v => Json.Number(v.Value) ?? 0);
                if (size > biggestAverage) (biggest, biggestAverage) = (pack, size);
            }
        BiggestCompletePack = biggest;
        _log.LogInformation("Biggest complete assets: {Pack}", biggest);

        // Stage icons
        Stages = gameObj["stage_to_codename"] as JsonObject ?? [];
        var stagePack = assets.FirstOrDefault(a => TypeHas(a.Value, "stage_icon"));
        foreach (var (s, stage) in Stages)
        {
            if (stage is not JsonObject st) continue;
            if (stagePack.Key is not null)
                st["path"] = $"{PackDir(stagePack.Key)}/{Str(stagePack.Value?["prefix"]) ?? ""}{Str(st["codename"]) ?? ""}{Str(stagePack.Value?["postfix"]) ?? ""}.png";
            st["name"] = s;
        }

        // Translations of the characters, variants and colors
        var programKeys = LocaleKeys(_locale, _locale.ProgramLocale);
        var exportKeys = LocaleKeys(_locale, _locale.ExportLocale);
        var named = Characters.Select(c => (c.Value, (JsonNode?)c.Key))
            .Concat(Variants.Select(v => (v.Value, (JsonNode?)v.Key)))
            .Concat(Colors.Select(c => (c, c?["name"]?.DeepClone())));
        foreach (var (node, name) in named)
        {
            if (node is not JsonObject item) continue;
            var locales = item["locale"] as JsonObject;
            item["display_name"] = Localized(locales, programKeys, name);
            item["export_name"] = Localized(locales, exportKeys, name);
            item["en_name"] = name?.DeepClone();
        }

        using var block = _state.SaveBlock();
        _state.Set("game", new JsonObject
        {
            ["name"] = SelectedGame["name"]?.DeepClone(),
            ["smashgg_id"] = SelectedGame["smashgg_game_id"]?.DeepClone(),
            ["codename"] = game,
            ["logo"] = Truthy(SelectedGame["logo_path"]) ? SelectedGame["logo_path"]!.DeepClone() : (Str(SelectedGame["path"]) ?? "") + "/base_files/logo.png",
            ["defaults"] = SelectedGame["defaults"]?.DeepClone(),
            ["mods_active"] = modsActive,
            ["has_stages"] = Truthy(SelectedGame["stage_to_codename"]),
            ["has_variants"] = Truthy(SelectedGame["variant_to_codename"]),
            ["has_colors"] = Truthy(SelectedGame["preset_colors"]),
            ["igdb_id"] = SelectedGame["igdb_game_id"]?.DeepClone(),
        });
        HasModdedContent = false;
        UpdateCharacterItems(modsActive);
        UpdateSkinItems();
        UpdateVariantItems(modsActive);
        UpdateColorItems();
        UpdateStageItems(modsActive);
        _state.Set("game.has_modded_content", HasModdedContent);
        GameLoaded?.Invoke();
    }

    /// <summary>The files of a pack named prefix + codename + postfix + skin number, with the number.</summary>
    static IEnumerable<(string File, int Skin)> MatchSkinFiles(List<string> files, JsonNode? asset, string? codename)
    {
        var head = $"{Str(asset?["prefix"]) ?? ""}{codename}";
        var pattern = new Regex($"^({Str(asset?["prefix"]) ?? ""})({codename})({Str(asset?["postfix"]) ?? ""})([0-9]*)\\.([A-Za-z0-9]+)");
        return MatchFilesWithPrefix(files, pattern, head).Select(f => (f, SkinNumber(pattern.Match(f).Groups[4].Value)));
    }

    static int SkinNumber(string digits) => int.TryParse(digits, CultureInfo.InvariantCulture, out var n) ? n : 0;

    /// <summary>The files in sortedFiles that pattern matches. head is the literal text every match
    /// starts with: without regex special characters, only the files starting with it (a slice of
    /// the sorted list) are tested, instead of the whole folder.</summary>
    public static List<string> MatchFilesWithPrefix(List<string> sortedFiles, Regex pattern, string head)
    {
        IEnumerable<string> candidates = sortedFiles;
        if (head != "" && !head.Any(RegexSpecialChars.Contains))
        {
            var start = sortedFiles.BinarySearch(head, StringComparer.Ordinal);
            if (start < 0) start = ~start;
            candidates = sortedFiles.Skip(start).TakeWhile(f => f.StartsWith(head, StringComparison.Ordinal));
        }
        return [.. candidates.Where(f => pattern.IsMatch(f))];
    }

    /// <summary>Paths of each character's icons, by skin. A character the icon pack has none for
    /// gets them from another installed pack (see IconPackOrder), and none if no pack has it.</summary>
    Dictionary<string, SortedDictionary<int, string>> BuildStockIcons(JsonObject assets, string gameDir, string iconPack)
    {
        var packs = CharacterIcons.IconPackOrder(assets, iconPack)
            .Select(key => (key, asset: assets[key], files: ListAssetDir($"./user_data/games/{gameDir}/{key}"))).ToList();
        var stockIcons = new Dictionary<string, SortedDictionary<int, string>>();
        foreach (var (c, character) in Characters)
        {
            var icons = stockIcons[c] = [];
            foreach (var (key, asset, files) in packs)
            {
                var matches = MatchSkinFiles(files, asset, Str(character?["codename"])).ToList();
                if (matches.Count == 0) continue;
                if (key != iconPack) _log.LogInformation("No icon for {Character} in {IconPack}, using {Pack}", c, iconPack, key);
                foreach (var (f, number) in matches) icons[number] = $"./user_data/games/{gameDir}/{key}/{f}";
                // Skin 0 is the character's icon wherever one is needed
                icons.TryAdd(0, icons.First().Value);
                break;
            }
        }
        return stockIcons;
    }

    // =====================================================
    // THE LISTS
    // =====================================================
    /// <summary>Whether an item can be picked: modded ones only with mods on, and only in the game
    /// versions of its igdb_playable_list. Notes modded content the game has.</summary>
    bool Available(JsonNode? item, bool modsActive)
    {
        var modded = Truthy(item?["modded"]);
        var availability = item?["igdb_playable_list"] as JsonArray;
        var igdb = SelectedGame["igdb_game_id"];
        var listed = availability is null || availability.Count == 0 || availability.Any(a => PyEquals(a, igdb));
        if (modded && listed) HasModdedContent = true;
        return (!modded || modsActive) && listed;
    }

    static string ItemText(string? displayName, string? name) =>
        displayName != name ? $"{displayName ?? "None"} / {name}" : name ?? "";

    static IReadOnlyList<AssetItem> Sorted(IEnumerable<AssetItem> items) =>
        [.. items.OrderBy(i => i.Text, StringComparer.CurrentCulture)];

    JsonObject ItemData(string key, JsonObject item) => new()
    {
        ["name"] = item["export_name"]?.DeepClone(),
        ["en_name"] = key,
        ["display_name"] = item["display_name"]?.DeepClone(),
        ["codename"] = item["codename"]?.DeepClone(),
        ["modded"] = item["modded"]?.DeepClone() ?? false,
    };

    void UpdateCharacterItems(bool modsActive)
    {
        var items = new List<AssetItem>();
        foreach (var (c, node) in Characters)
            if (node is JsonObject character && Available(character, modsActive))
                items.Add(new(ItemText(Str(character["display_name"]), c), ItemData(c, character)));
        CharacterItems = Sorted(items);
    }

    void UpdateSkinItems()
    {
        var skinItems = new Dictionary<string, IReadOnlyList<AssetItem>>();
        var programKeys = LocaleKeys(_locale, _locale.ProgramLocale);
        foreach (var (key, node) in Characters)
        {
            if (node is not JsonObject character) continue;
            var items = new List<AssetItem>();
            var codename = Str(character["codename"]);
            foreach (var skin in Skins.GetValueOrDefault(key) ?? [])
            {
                var skinIndex = skin.ToString(CultureInfo.InvariantCulture);
                var assetData = new JsonObject { ["assets"] = codename is null ? new JsonObject() : GetCharacterAssets(codename, skin) };
                var names = character["skin_name"]?[skinIndex] as JsonObject;
                var skinName = Str(character["name"]);
                var skinNameEn = Str(character["en_name"]);
                if (names is not null)
                {
                    skinName = Str(Localized(names["locale"] as JsonObject, programKeys, Truthy(names["name"]) ? names["name"] : character["name"]));
                    if (Truthy(names["name"])) skinNameEn = Str(names["name"]);
                }
                if (!string.IsNullOrEmpty(skinName))
                {
                    assetData["skin_name"] = skinName;
                    assetData["en_skin_name"] = string.IsNullOrEmpty(skinNameEn) ? skinName : skinNameEn;
                }
                if (Truthy(names?["is_different_character"]))
                {
                    assetData["name"] = skinName;
                    assetData["en_name"] = skinNameEn;
                }
                items.Add(new(string.IsNullOrEmpty(skinName) ? skinIndex : skinName, assetData));
            }
            skinItems[key] = items;
        }
        SkinItems = skinItems;
    }

    void UpdateVariantItems(bool modsActive)
    {
        var gameDir = Str(SelectedGame["base_game_dir"]) ?? Str(SelectedGame["codename"]) ?? "";
        var iconDir = $"./user_data/games/{gameDir}/variant_icon/";
        var config = File.Exists(Full(iconDir + "config.json")) ? ReadJson(iconDir + "config.json") : null;
        var items = new List<AssetItem>();
        foreach (var (c, node) in Variants)
        {
            if (node is not JsonObject variant) continue;
            var data = ItemData(c, variant);
            var baseName = $"{iconDir}{Str(config?["prefix"])}{Str(variant["codename"])}{Str(config?["postfix"])}";
            data["icon_path"] = config is null ? "" : new[] { "png", "jpg", "gif", "webp" }
                .Select(ext => $"{baseName}.{ext}").FirstOrDefault(p => File.Exists(Full(p))) ?? "";
            data["image_size"] = config is not null && File.Exists(Full(baseName + ".png"))
                ? config["image_sizes"]?[Str(variant["codename"]) ?? "None"]?["null"]?.DeepClone() : null;
            if (Available(variant, modsActive)) items.Add(new(ItemText(Str(variant["display_name"]), c), data));
        }
        VariantItems = Sorted(items);
    }

    void UpdateColorItems()
    {
        var items = new List<AssetItem>();
        for (var i = 0; i < Colors.Count; i++)
        {
            if (Colors[i] is not JsonObject color) continue;
            items.Add(new(ItemText(Str(color["display_name"]), Str(color["name"])), new JsonObject
            {
                ["name"] = color["export_name"]?.DeepClone(),
                ["en_name"] = i,
                ["display_name"] = color["display_name"]?.DeepClone(),
                ["value"] = color["value"]?.DeepClone(),
                ["force_opponent"] = color["force_opponent"]?.DeepClone(),
            }));
        }
        ColorItems = items;
    }

    void UpdateStageItems(bool modsActive)
    {
        var programKeys = LocaleKeys(_locale, _locale.ProgramLocale);
        var exportKeys = LocaleKeys(_locale, _locale.ExportLocale);
        var items = new List<AssetItem>();
        foreach (var (_, node) in Stages)
        {
            if (node is not JsonObject stage) continue;
            var locales = stage["locale"] as JsonObject;
            var enName = stage["name"]?.DeepClone();
            stage["en_name"] = enName;
            stage["display_name"] = Localized(locales, programKeys, enName);
            stage["name"] = Localized(locales, exportKeys, enName);
            var display = Str(stage["display_name"]);
            var text = display != Str(enName) ? $"{display} / {Str(enName)}" : display ?? "";
            if (Available(stage, modsActive)) items.Add(new(text, stage));
        }
        StageItems = items;
        var stages = new JsonObject();
        foreach (var (_, stage) in Stages)
            if (Truthy(stage?["codename"])) stages[Str(stage!["codename"])!] = stage.DeepClone();
        _state.Set("game.stages", stages);
    }

    /// <summary>The characters that can be picked, by name, with their skins (the web action
    /// get_characters).</summary>
    public JsonObject GetCharacters()
    {
        var data = new JsonObject();
        foreach (var item in CharacterItems)
        {
            var character = item.Data.DeepClone().AsObject();
            var skins = SkinItems.GetValueOrDefault(Str(character["en_name"]) ?? "") ?? [];
            character["skins"] = new JsonArray([.. skins.Select(s => s.Data.DeepClone())]);
            data[Str(character["name"]) ?? "None"] = character;
        }
        return data;
    }

    /// <summary>The variants that can be picked, by name (the web action get_variants).</summary>
    public JsonObject GetVariants()
    {
        var data = new JsonObject();
        foreach (var item in VariantItems) data[Str(item.Data["name"]) ?? "None"] = item.Data.DeepClone();
        return data;
    }

    /// <summary>The games, by codename (the web action get_games).</summary>
    public JsonObject GetGames()
    {
        var data = new JsonObject();
        foreach (var (key, game) in Games)
            data[key] = new JsonObject
            {
                ["name"] = game?["name"]?.DeepClone(),
                ["locale"] = game?["locale"]?.DeepClone(),
                ["smashgg_game_id"] = game?["smashgg_game_id"]?.DeepClone(),
                ["igdb_game_id"] = game?["igdb_game_id"]?.DeepClone(),
                ["has_stages"] = Truthy(game?["stage_to_codename"]),
                ["has_variants"] = Truthy(game?["variant_to_codename"]),
                ["has_colors"] = Truthy(game?["preset_colors"]),
            };
        return data;
    }

    // =====================================================
    // CHARACTER ASSETS
    // =====================================================
    public JsonObject GetCharacterAssets(string codename, int skin, string? assetPack = null)
    {
        var charFiles = new JsonObject();
        var skinKey = skin.ToString(CultureInfo.InvariantCulture);
        foreach (var (assetKey, node) in SelectedGame["assets"] as JsonObject ?? [])
        {
            if (assetPack is not null && assetKey != assetPack || node is not JsonObject asset) continue;
            // A value Python only sets when the pack's entry exists already (else a KeyError ends the pack)
            JsonObject Existing() => charFiles[assetKey] as JsonObject ?? throw new KeyNotFoundException(assetKey);
            try
            {
                // Skip stage icon asset packs
                var types = CharacterIcons.Types(asset);
                if (types.Contains("stage_icon") || types.Contains("variant_icon")) continue;

                var assetPath = $"{Str(SelectedGame["path"])}/{assetKey}/";
                var baseName = (Str(asset["prefix"]) ?? "") + codename + (Str(asset["postfix"]) ?? "");
                var pattern = new Regex($"^({baseName})([0-9]*)\\.([A-Za-z0-9])");
                var skinFiles = new Dictionary<int, string>();
                foreach (var f in MatchFilesWithPrefix(ListAssetDir(assetPath), pattern, baseName))
                    skinFiles[SkinNumber(pattern.Match(f).Groups[2].Value)] = f;

                if (skinFiles.Count > 0)
                {
                    var entry = new JsonObject { ["type"] = asset["type"]?.DeepClone() ?? new JsonArray() };
                    charFiles[assetKey] = entry;
                    var mapped = asset["skin_mapping"]?[codename]?[skinKey];
                    // The skin, its remap, or else skin 0
                    entry["asset"] = assetPath + (skinFiles.TryGetValue(skin, out var file) ? file
                        : Truthy(mapped) ? skinFiles[int.Parse(Json.PyText(mapped), CultureInfo.InvariantCulture)]
                        : skinFiles[0]);
                }

                if (Truthy(asset["eyesights"]) && asset["eyesights"]?[codename] is JsonObject { Count: > 0 } eyesights)
                {
                    if (eyesights.ContainsKey(skinKey))
                    {
                        if (charFiles[assetKey] is JsonObject entry) entry["eyesight"] = eyesights[skinKey]?.DeepClone();
                    }
                    else
                    {
                        if (charFiles[assetKey] is not JsonObject) charFiles[assetKey] = new JsonObject();
                        Existing()["eyesight"] = eyesights.First().Value?.DeepClone();
                    }
                }

                foreach (var (field, key) in new[] { ("image_sizes", "image_size"), ("rescaling_factor", "rescaling_factor"), ("unflippable", "unflippable") })
                {
                    if (!Truthy(asset[field]) || asset[field]?[codename] is not JsonObject { Count: > 0 } values) continue;
                    if (values.ContainsKey(skinKey))
                    {
                        if (charFiles[assetKey] is JsonObject entry) entry[key] = values[skinKey]?.DeepClone();
                    }
                    // A rescaling factor falls back to skin 0's, the others to the first skin's
                    else Existing()[key] = field == "rescaling_factor"
                        ? (values.TryGetPropertyValue("0", out var zero) ? zero?.DeepClone() : (JsonNode)1)
                        : values.First().Value?.DeepClone();
                }

                if (Truthy(asset["metadata"]))
                {
                    var metadata = new JsonObject();
                    Existing()["metadata"] = metadata;
                    var export = _locale.ExportLocale;
                    string[] keys = [export, export.Split('-')[0]];
                    var list = asset["metadata"]!.AsArray();
                    for (var i = 0; i < list.Count; i++)
                    {
                        var meta = list[i]!;
                        var values = meta["values"] as JsonObject ?? throw new KeyNotFoundException("values");
                        var value = values[codename] as JsonObject;
                        var valueEn = value?["value"]?.DeepClone() ?? "";
                        metadata[i.ToString(CultureInfo.InvariantCulture)] = new JsonObject
                        {
                            ["title_en"] = meta["title"]?.DeepClone() ?? "",
                            ["title"] = Localized(meta["locale"] as JsonObject, keys, meta["title"] ?? ""),
                            ["value_en"] = valueEn,
                            ["value"] = Localized(value?["locale"] as JsonObject, keys, valueEn),
                        };
                    }
                }

                foreach (var field in new[] { "uncropped_edge", "average_size" })
                    if (Truthy(asset[field]) && charFiles[assetKey] is JsonObject entry) entry[field] = asset[field]!.DeepClone();
            }
            catch (Exception e)
            {
                _log.LogError(e, "Loading the {Pack} assets of {Character} failed", assetKey, codename);
            }
        }
        return charFiles;
    }

    // =====================================================
    // PROVIDER IDS
    // =====================================================
    public (string Key, JsonObject Character)? GetCharacterFromStartGGId(long id)
    {
        if (!_startggIdToCharacter.TryGetValue(id.ToString(CultureInfo.InvariantCulture), out var startgg)) return null;
        foreach (var (key, node) in Characters)
            if (node is JsonObject character && Json.SameValue(character["smashgg_name"], startgg["name"])) return (key, character);
        return null;
    }

    /// <summary>start.gg's id of a character of the loaded game, by its key (its en_name), or null.</summary>
    public long? GetStartGGCharacterId(string key)
    {
        if (Characters[key] is not JsonObject character || !Truthy(character["smashgg_name"])) return null;
        var gameId = Truthy(SelectedGame["smashgg_game_id"]) ? Str(SelectedGame["smashgg_game_id"]) : "";
        foreach (var (id, startgg) in _startggIdToCharacter)
            if (Json.SameValue(startgg["name"], character["smashgg_name"]) && (gameId == "" || Str(startgg["videogameId"]) == gameId))
                return long.Parse(id, CultureInfo.InvariantCulture);
        return null;
    }

    /// <summary>start.gg's id of a stage of the loaded game, by its codename.</summary>
    public long? GetStartGGStageId(string codename)
    {
        foreach (var (_, stage) in Stages)
            if (Str(stage?["codename"]) == codename && stage?["smashgg_id"] is { } id)
                return Json.Number(id) is { } n ? (long)n : long.TryParse(Str(id), CultureInfo.InvariantCulture, out var l) ? l : null;
        return null;
    }

    public (string Key, JsonObject Stage)? GetStageFromStartGGId(long id)
    {
        foreach (var (key, stage) in Stages)
            if (stage is JsonObject s && Str(s["smashgg_id"]) == id.ToString(CultureInfo.InvariantCulture)) return (key, s);
        return null;
    }

    // =====================================================
    // PYTHON VALUES
    // =====================================================
    /// <summary>Python's str() of a value, null for a missing one.</summary>
    static string? Str(JsonNode? node) => node is null ? null : Json.PyText(node);

    /// <summary>Python's truthiness: null, false, 0, "" and empty lists and objects are false.</summary>
    static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        JsonValue v => v.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.False or System.Text.Json.JsonValueKind.Null => false,
            System.Text.Json.JsonValueKind.String => v.GetValue<string>() != "",
            System.Text.Json.JsonValueKind.Number => Json.Number(v) != 0,
            _ => true,
        },
        _ => true,
    };

    /// <summary>Python's ==: 1 and 1.0 are equal.</summary>
    static bool PyEquals(JsonNode? a, JsonNode? b) =>
        Json.Number(a) is { } x && Json.Number(b) is { } y ? x == y : Json.SameValue(a, b);

    /// <summary>A pack's "type" has value: in the list, or in the text of a string one.</summary>
    static bool TypeHas(JsonNode? asset, string value) => asset?["type"] switch
    {
        JsonArray a => a.Any(t => Str(t) == value),
        JsonValue v when v.TryGetValue(out string? s) => s.Contains(value, StringComparison.Ordinal),
        _ => false,
    };
}
