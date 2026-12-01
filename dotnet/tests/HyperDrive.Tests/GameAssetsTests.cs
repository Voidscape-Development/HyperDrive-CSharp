using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HyperDrive.Core;
using HyperDrive.Core.Assets;
using HyperDrive.Core.Tournament;
using SharpCompress.Writers.SevenZip;

namespace HyperDrive.Tests;

/// <summary>An HttpClient answering from a function, never the network. Requests are counted.</summary>
sealed class FakeDownloads(Func<string, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
{
    public ConcurrentQueue<string> Requests { get; } = new();

    public static HttpResponseMessage Ok(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
    public static HttpResponseMessage Ok(string text) => Ok(Encoding.UTF8.GetBytes(text));
    public static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound) { Content = new StringContent("Not Found") };

    public static HttpClient Client(Func<string, HttpResponseMessage> answer, out FakeDownloads handler) =>
        Client((url, _) => Task.FromResult(answer(url)), out handler);

    public static HttpClient Client(Func<string, CancellationToken, Task<HttpResponseMessage>> answer, out FakeDownloads handler) =>
        new(handler = new FakeDownloads(answer));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        Requests.Enqueue(request.RequestUri!.ToString());
        return answer(request.RequestUri!.ToString(), cancel);
    }
}

static class Wait
{
    public static async Task For(Func<bool> condition, int seconds = 5)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, "timed out");
            await Task.Delay(5);
        }
    }
}

public class AssetCatalogTests
{
    static readonly JsonObject Catalog = JsonNode.Parse("""
        {
          "ssbu": {"name": "Super Smash Bros. Ultimate", "assets": {
            "portrait": {"name": "Portraits", "version": "26.07.31.1", "description": "Character select screen portraits",
                         "files": {"ssbu.portrait.7z.001": {"name": "ssbu.portrait.7z.001", "size": 1000}}},
            "base_files": {"name": "Super Smash Bros. Ultimate", "version": "26.07.31.1", "description": "Base config to use this game.",
                           "files": {"ssbu.base_files.7z.001": {"name": "ssbu.base_files.7z.001", "size": 10}}},
            "webm": {"name": "Webms", "version": "26.10.02.2", "description": "Vs Screen Webms",
                     "files": {"ssbu.webm.7z.002": {"name": "ssbu.webm.7z.002", "size": 2147483648},
                               "ssbu.webm.7z.001": {"name": "ssbu.webm.7z.001", "size": 1073741824}}}}},
          "ggst": {"name": "Guilty Gear -STRIVE-", "assets": {
            "base_files": {"name": "Guilty Gear -STRIVE-", "version": "1", "files": {}},
            "chibi": {"name": "Chibi characters", "version": "1", "files": {}}}}
        }
        """)!.AsObject();

    static readonly JsonObject Installed = JsonNode.Parse("""
        {"ssbu": {"assets": {"base_files": {"version": "26.07.31.1"}, "portrait": {"version": "26.07.31.1"}, "webm": {"version": "26.07.31.1"}}}}
        """)!.AsObject();

    [Fact]
    public void StatesAndUpdates()
    {
        Assert.Equal(["base_files", "portrait", "webm"], AssetCatalog.Packs(Catalog, "ssbu"));
        Assert.Equal(AssetCatalog.StateInstalled, AssetCatalog.PackState(Catalog, Installed, "ssbu", "portrait"));
        Assert.Equal(AssetCatalog.StateUpdate, AssetCatalog.PackState(Catalog, Installed, "ssbu", "webm"));
        Assert.Equal(AssetCatalog.StateNew, AssetCatalog.PackState(Catalog, Installed, "ggst", "chibi"));
        Assert.Equal([("ssbu", "webm")], AssetCatalog.Updates(Catalog, Installed));
        Assert.True(AssetCatalog.HasBaseFiles(Installed, "ssbu"));
        Assert.False(AssetCatalog.HasBaseFiles(Installed, "ggst"));
        Assert.Empty(AssetCatalog.InstalledPacks(Catalog, Installed, "ggst"));
        Assert.Equal(3L * 1024 * 1024 * 1024, AssetCatalog.PackSize(Catalog, "ssbu", "webm"));
    }

    [Fact]
    public void Search()
    {
        var everything = AssetCatalog.Packs(Catalog, "ssbu");
        Assert.Equal(everything, AssetCatalog.MatchingPacks(Catalog, "ssbu", ""));
        // The game's name matches: all its packs
        Assert.Equal(everything, AssetCatalog.MatchingPacks(Catalog, "ssbu", "  smash ULTIMATE "));
        // A pack's name or description matches: only those packs
        Assert.Equal(["webm"], AssetCatalog.MatchingPacks(Catalog, "ssbu", "webm"));
        Assert.Equal(["portrait"], AssetCatalog.MatchingPacks(Catalog, "ssbu", "select screen"));
        Assert.Empty(AssetCatalog.MatchingPacks(Catalog, "ggst", "webm"));
    }

    [Fact]
    public void Display()
    {
        Assert.Equal("0 KB", AssetCatalog.FormatSize(0));
        Assert.Equal("1 KB", AssetCatalog.FormatSize(300));
        Assert.Equal("512 KB", AssetCatalog.FormatSize(512 * 1024));
        Assert.Equal("22.6 MB", AssetCatalog.FormatSize((long)(22.6 * 1024 * 1024)));
        Assert.Equal("2.2 GB", AssetCatalog.FormatSize((long)(2.2 * 1024 * 1024 * 1024)));
        Assert.Equal(new DateOnly(2026, 10, 2), AssetCatalog.VersionDate("26.10.02.40910"));
        Assert.Null(AssetCatalog.VersionDate("1"));
        Assert.Null(AssetCatalog.VersionDate("26.13.40.1"));
        Assert.Null(AssetCatalog.VersionDate(null));
    }

    [Fact]
    public void PackFilesInOrder()
    {
        var files = AssetCatalog.PackFiles(Catalog, "ssbu", "webm");
        // Parts in order, whatever order the catalog lists them in
        Assert.Equal(["ssbu.webm.7z.001", "ssbu.webm.7z.002"], files.Select(f => f.Name));
        Assert.Equal(AssetCatalog.ReleaseUrl + "ssbu.webm.7z.001", files[0].Url);
    }

    /// <summary>A 7z holding &lt;pack&gt;/config.json and a file, split like the releases are.</summary>
    static List<byte[]> SplitArchive(string pack, int parts = 2)
    {
        using var archive = new MemoryStream();
        using (var writer = new SevenZipWriter(archive, new SevenZipWriterOptions { LeaveStreamOpen = true }))
        {
            writer.Write($"{pack}/config.json", new MemoryStream("""{"name": "Portraits", "version": "26.07.31.1"}"""u8.ToArray()), null);
            writer.Write($"{pack}/image.png", new MemoryStream(RandomNumberBytes(20000)), null);
        }
        var data = archive.ToArray();
        var size = data.Length / parts + 1;
        return [.. data.Chunk(size)];
    }

    static byte[] RandomNumberBytes(int n)
    {
        var data = new byte[n];
        new Random(1).NextBytes(data);
        return data;
    }

    static List<PackFile> Files(List<byte[]> parts, string prefix = "ssbu.portrait.7z") =>
        [.. parts.Select((p, i) => new PackFile($"{prefix}.{i + 1:000}", p.Length, $"https://x/{prefix}.{i + 1:000}"))];

    [Fact]
    public async Task InstallAndRemove()
    {
        using var dir = new TempDir();
        var gamesDir = Path.Combine(dir.Path, "games");
        var parts = SplitArchive("portrait");
        var files = Files(parts);
        var served = files.Zip(parts).ToDictionary(p => p.First.Url, p => p.Second);
        using var http = FakeDownloads.Client(url => served.TryGetValue(url, out var d) ? FakeDownloads.Ok(d) : FakeDownloads.NotFound(), out _);

        var progress = new List<(long, long)>();
        var unpacked = 0;
        Assert.True(await AssetCatalog.InstallPackAsync(http, gamesDir, "ssbu", "portrait", files,
            (done, total) => progress.Add((done, total)), () => unpacked++));
        var packDir = Path.Combine(gamesDir, "ssbu", "portrait");
        Assert.True(File.Exists(Path.Combine(packDir, "config.json")));
        Assert.Equal(20000, new FileInfo(Path.Combine(packDir, "image.png")).Length);
        long total = parts.Sum(p => p.Length);
        Assert.Equal((total, total), progress[^1]);
        Assert.True(progress.Zip(progress.Skip(1)).All(p => p.First.Item1 <= p.Second.Item1));
        Assert.Equal(1, unpacked);
        // Nothing left from the download
        Assert.False(Directory.Exists(Path.Combine(gamesDir, AssetCatalog.DownloadsDir)));

        // Installing again (an update) works the same
        Assert.True(await AssetCatalog.InstallPackAsync(http, gamesDir, "ssbu", "portrait", files, (_, _) => { }));

        AssetCatalog.RemovePack(gamesDir, "ssbu", "portrait");
        Assert.False(Directory.Exists(packDir));
        foreach (var pack in new[] { AssetCatalog.BaseFiles, "../ssbu", "missing" })
            Assert.Throws<ArgumentException>(() => AssetCatalog.RemovePack(gamesDir, "ssbu", pack));
        Assert.True(Directory.Exists(Path.Combine(gamesDir, "ssbu")));
    }

    [Fact]
    public async Task CancelAndFailureLeaveNothing()
    {
        using var dir = new TempDir();
        var gamesDir = Path.Combine(dir.Path, "games");
        var parts = SplitArchive("portrait");
        var files = Files(parts);
        var served = files.Zip(parts).ToDictionary(p => p.First.Url, p => p.Second);
        using var http = FakeDownloads.Client(url => served.TryGetValue(url, out var d) ? FakeDownloads.Ok(d) : FakeDownloads.NotFound(), out _);

        // Cancelled partway through
        using var cancel = new CancellationTokenSource();
        Assert.False(await AssetCatalog.InstallPackAsync(http, gamesDir, "ssbu", "portrait", files, (_, _) => cancel.Cancel(), cancel: cancel.Token));
        Assert.False(Directory.Exists(Path.Combine(gamesDir, "ssbu", "portrait")));
        Assert.False(Directory.Exists(Path.Combine(gamesDir, AssetCatalog.DownloadsDir)));

        // The second part is missing on the server
        served.Remove(files[1].Url);
        await Assert.ThrowsAsync<HttpRequestException>(() => AssetCatalog.InstallPackAsync(http, gamesDir, "ssbu", "portrait", files, (_, _) => { }));
        Assert.False(Directory.Exists(Path.Combine(gamesDir, "ssbu", "portrait")));
        Assert.False(Directory.Exists(Path.Combine(gamesDir, AssetCatalog.DownloadsDir)));
    }

    [Fact]
    public async Task LogoCache()
    {
        using var dir = new TempDir();
        var cacheDir = Path.Combine(dir.Path, "logos");
        using var http = FakeDownloads.Client(url =>
        {
            var game = url.Split("/games/")[1].Split('/')[0];
            return game == "offline" || url.EndsWith("logo_small.png") ? FakeDownloads.NotFound() : FakeDownloads.Ok("new " + game);
        }, out var handler);
        int Fetches() => handler.Requests.Count(u => u.EndsWith("logo.png"));
        async Task<string?> Load(string game) => await AssetCatalog.LoadLogoAsync(http, game, cacheDir) is { } d ? Encoding.UTF8.GetString(d) : null;

        // Not cached: fetched (logo_small, then logo) and saved
        Assert.Equal("new ssbu", await Load("ssbu"));
        Assert.Equal("new ssbu", File.ReadAllText(Path.Combine(cacheDir, "ssbu.png")));
        // Cached: no fetch
        Assert.Equal("new ssbu", await Load("ssbu"));
        Assert.Equal(1, Fetches());

        // Old: fetched again
        var path = Path.Combine(cacheDir, "ssbu.png");
        File.WriteAllText(path, "old");
        var old = DateTime.UtcNow - AssetCatalog.LogoCacheMaxAge - TimeSpan.FromMinutes(1);
        File.SetLastWriteTimeUtc(path, old);
        Assert.Equal("new ssbu", await Load("ssbu"));
        Assert.Equal(2, Fetches());

        // Old, and the fetch fails: the old one is better than none
        path = Path.Combine(cacheDir, "offline.png");
        File.WriteAllText(path, "old");
        File.SetLastWriteTimeUtc(path, old);
        Assert.Equal("old", await Load("offline"));
        // Never fetched and the fetch fails: nothing saved, tried again next time
        File.Delete(path);
        Assert.Null(await Load("offline"));
        Assert.False(File.Exists(path));

        // Game codes that aren't plain file names are never cached
        foreach (var game in new[] { "../ssbu", "a/b", ".hidden", "" })
        {
            Assert.Null(AssetCatalog.LogoCachePath(game, cacheDir));
            await Load(game);
        }
        Assert.Equal(["ssbu.png"], Directory.GetFiles(cacheDir).Select(Path.GetFileName));
        Assert.Equal(["logos"], Directory.GetFileSystemEntries(dir.Path).Select(Path.GetFileName));
    }

    [Fact]
    public void FreeSpace()
    {
        using var dir = new TempDir();
        // Works before the games folder exists
        Assert.True(AssetCatalog.FreeSpace(Path.Combine(dir.Path, "not", "yet")) > 0);
    }

    [Fact]
    public async Task DownloadFile()
    {
        using var dir = new TempDir();
        var target = Path.Combine(dir.Path, "characters.json");
        File.WriteAllText(target, "previous");
        using var http = FakeDownloads.Client(url => url.EndsWith("missing") ? FakeDownloads.NotFound() : FakeDownloads.Ok("""{"a": 1}"""), out _);
        var progress = new List<long>();

        // A download the validator rejects, or that fails, leaves the file as it was
        Assert.False(await DownloadHelper.DownloadFileAsync(http, "https://x/file", target, validator: _ => false));
        Assert.False(await DownloadHelper.DownloadFileAsync(http, "https://x/missing", target));
        Assert.Equal("previous", File.ReadAllText(target));

        Assert.True(await DownloadHelper.DownloadFileAsync(http, "https://x/file", target,
            validator: path => JsonNode.Parse(File.ReadAllText(path)) is not null, progress: (done, _) => progress.Add(done)));
        Assert.Equal("""{"a": 1}""", File.ReadAllText(target));
        Assert.Equal(8, progress[^1]);

        Assert.Equal("512.00 B", DownloadHelper.FormatBytes(512));
        Assert.Equal("1.5 KB", DownloadHelper.FormatBytes(1536, 1));
        Assert.Equal(100, DownloadHelper.AverageThroughput([(0, DateTime.UnixEpoch), (200, DateTime.UnixEpoch.AddSeconds(2))]));
    }
}

public class CharacterIconsTests
{
    [Fact]
    public void IconPackOrder()
    {
        var assets = JsonNode.Parse("""
            {"base_files": {"name": "Game"}, "base_files/icon": {"type": ["icon"]}, "full": {"type": ["full"]},
             "art": {"type": ["art"]}, "pixel_art": {"type": ["icon"]}, "portrait": {"type": "portrait"},
             "stage_icon": {"type": ["stage_icon"]}, "variant_icon": {"type": ["variant_icon"]}, "icon_hd": {"type": ["icon_hd"]}}
            """)!.AsObject();
        // The icon pack, then other icons, portraits, full art and the rest; never the base config
        // or packs that don't picture characters
        Assert.Equal(["base_files/icon", "icon_hd", "pixel_art", "portrait", "full", "art"], CharacterIcons.IconPackOrder(assets, "base_files/icon"));
        // Whatever pack the loader picked comes first
        Assert.Equal("art", CharacterIcons.IconPackOrder(assets, "art")[0]);
        // A missing pick, or no packs at all
        Assert.Equal(["full"], CharacterIcons.IconPackOrder(JsonNode.Parse("""{"full": {"type": ["full"]}}""")!.AsObject(), ""));
        Assert.Empty(CharacterIcons.IconPackOrder([], ""));
        Assert.Empty(CharacterIcons.IconPackOrder(null, ""));
    }

    [Theory]
    [InlineData("Baby Luigi", "BL"), InlineData("Tifa", "TI"), InlineData("Z+F Splat Charger", "ZS"), InlineData("Roger Jr.", "RJ")]
    [InlineData("Bosch", "BO"), InlineData("", "?"), InlineData(null, "?")]
    public void Initials(string? name, string initials) => Assert.Equal(initials, CharacterIcons.Initials(name));
}

/// <summary>A fake game in a temp folder, loaded by a GameAssetManager in Portuguese.</summary>
public sealed class GameAssetManagerTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly StateManager _state;
    readonly GameAssetManager _games;
    readonly List<string> _jsonErrors = [];
    string Root => _dir.Path;

    const string Config = """
        {
          "name": "Test Game", "smashgg_game_id": 1, "igdb_game_id": 100,
          "locale": {"pt_BR": {"name": "Jogo Teste"}},
          "defaults": {"bestOf": 3},
          "character_to_codename": {
            "Mario": {"codename": "mario", "smashgg_name": "Mario", "locale": {"pt_BR": "Mário"},
                      "skin_name": {"1": {"name": "Fire Mario", "locale": {"pt_BR": "Mario de Fogo"}},
                                    "2": {"name": "Dr. Mario", "is_different_character": true}}},
            "Luigi": {"codename": "luigi", "smashgg_name": "Luigi"},
            "Modded Guy": {"codename": "mod", "modded": true},
            "Other Version": {"codename": "other", "igdb_playable_list": [200]},
            "Random": {"codename": "random"}
          },
          "variant_to_codename": {"Ice": {"codename": "ice", "locale": {"es_LA": "Hielo"}}},
          "preset_colors": [{"name": "Red", "value": "ff0000", "locale": {"pt": "Vermelho"}}],
          "stage_to_codename": {
            "Battlefield": {"codename": "bf", "smashgg_id": 311, "locale": {"pt_BR": "Campo de Batalha"}},
            "Modded Stage": {"codename": "ms", "modded": true}
          },
          "alternate_versions": [{"name": "Test Game Plus", "igdb_game_id": 200, "logo_path": "logo_plus.png"}]
        }
        """;

    const string FullConfig = """
        {"prefix": "", "postfix": "_", "type": ["full"], "version": "1", "average_size": {"x": 500, "y": 400},
         "eyesights": {"mario": {"0": {"x": 1, "y": 2}, "2": {"x": 3, "y": 4}}},
         "rescaling_factor": {"mario": {"1": 1.5}},
         "metadata": [{"title": "Weight", "locale": {"pt-BR": "Peso"},
                       "values": {"mario": {"value": "98", "locale": {"pt": "noventa e oito"}}}}],
         "skin_mapping": {"mario": {"5": "1"}}, "uncropped_edge": ["u"]}
        """;

    void Write(string path, string text = "")
    {
        var full = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    public GameAssetManagerTests()
    {
        var game = "user_data/games/tst/";
        Write(game + "base_files/config.json", Config);
        Write(game + "base_files/logo.png");
        Write(game + "base_files/css/game.css", "body {}");
        Write(game + "base_files/icon/config.json", """{"prefix": "chara_2_", "postfix": "_", "type": ["icon"]}""");
        foreach (var f in new[] { "chara_2_mario_00.png", "chara_2_mario_01.png", "chara_2_luigi_00.png" }) Write(game + "base_files/icon/" + f);
        Write(game + "full/config.json", FullConfig);
        foreach (var f in new[] { "mario_0.png", "mario_1.png", "mario_2.png", "luigi_0.png", "random_0.png", "mariokart.png" }) Write(game + "full/" + f);
        Write(game + "stage_icon/config.json", """{"prefix": "stage_", "postfix": "", "type": ["stage_icon"]}""");
        Write(game + "variant_icon/config.json", """{"prefix": "", "postfix": "", "image_sizes": {"ice": {"null": {"x": 10, "y": 10}}}}""");
        Write(game + "variant_icon/ice.png");
        Write(game + "no_config/file.png");
        Write("user_data/games/broken/base_files/config.json", "{not json");
        Write("out/css/old.css");
        Write("assets/characters.json", """
            {"entities": {"character": [{"id": 3, "name": "Mario", "videogameId": 2},
              {"id": 1, "name": "Mario", "videogameId": 1}, {"id": 2, "name": "Luigi", "videogameId": 1}]}}
            """);

        var (locale, _) = Repo.Load(_dir, "pt-BR");
        var settings = new SettingsManager(Path.Combine(Root, "user_data", "settings.json"));
        settings.Load();
        _state = new StateManager(Root, settings) { SaveDebounce = TimeSpan.Zero };
        _games = new GameAssetManager(Root, _state, locale, new HttpClient(new FakeDownloads((_, _) => throw new HttpRequestException("offline"))));
        _games.JsonError += (path, _) => _jsonErrors.Add(path);
        _games.LoadGames();
    }

    public void Dispose() => _dir.Dispose();

    JsonNode? State(string key) => _state.Get(key);

    [Fact]
    public void LoadsGames()
    {
        Assert.Equal(["tst", "tst__alt_0"], _games.Games.Select(g => g.Key));
        Assert.Equal(["./user_data/games/broken/base_files/config.json"], _jsonErrors);
        var game = _games.Games["tst"]!;
        Assert.Equal("Jogo Teste", (string?)game["name"]);
        Assert.Equal("./user_data/games/tst/", (string?)game["path"]);
        Assert.Equal("./user_data/games/tst/base_files/logo.png", (string?)game["logo_path"]);
        Assert.Equal(["base_files", "full", "stage_icon", "variant_icon", "base_files/icon"], game["assets"]!.AsObject().Select(a => a.Key));

        var alt = _games.Games["tst__alt_0"]!;
        Assert.Equal("Test Game Plus", (string?)alt["name"]);
        Assert.Equal("tst", (string?)alt["base_game_dir"]);
        Assert.Equal(200, (int?)alt["igdb_game_id"]);
        // Its logo doesn't exist: the game's
        Assert.Equal("./user_data/games/tst/base_files/logo.png", (string?)alt["logo_path"]);
        Assert.Empty(alt["alternate_versions"]!.AsArray());

        var games = _games.GetGames();
        Assert.True((bool)games["tst"]!["has_stages"]!);
        Assert.Equal(1, (int?)games["tst"]!["smashgg_game_id"]);
    }

    [Fact]
    public void LoadsAGame()
    {
        var loaded = 0;
        _games.GameLoaded += () => loaded++;
        _games.LoadGameAssets("tst");
        Assert.Equal(1, loaded);

        var game = State("game")!;
        Assert.Equal("Jogo Teste", (string?)game["name"]);
        Assert.Equal(1, (int?)game["smashgg_id"]);
        Assert.Equal("tst", (string?)game["codename"]);
        Assert.Equal("./user_data/games/tst/base_files/logo.png", (string?)game["logo"]);
        Assert.Equal(3, (int?)game["defaults"]!["bestOf"]);
        Assert.False((bool)game["mods_active"]!);
        Assert.True((bool)game["has_stages"]! && (bool)game["has_variants"]! && (bool)game["has_colors"]!);
        Assert.Equal(100, (int?)game["igdb_id"]);
        // Modded Guy can't be picked with mods off, but the game has modded content
        Assert.True((bool)game["has_modded_content"]!);

        // The game's CSS replaces the previous one
        Assert.True(File.Exists(Path.Combine(Root, "out", "css", "game.css")));
        Assert.False(File.Exists(Path.Combine(Root, "out", "css", "old.css")));

        // Skins, packs and icons
        Assert.Equal([0, 1, 2], _games.Skins["Mario"]);
        var assets = _games.SelectedGame["assets"]!;
        Assert.True((bool)assets["full"]!["complete"]!);
        Assert.False((bool)assets["base_files/icon"]!["complete"]!);
        Assert.Equal("full", _games.BiggestCompletePack);
        Assert.Equal("./user_data/games/tst/base_files/icon/chara_2_mario_01.png", _games.StockIcons["Mario"][1]);
        // No icon in the icon pack: the full art's
        Assert.Equal("./user_data/games/tst/full/random_0.png", _games.StockIcons["Random"][0]);
        Assert.Empty(_games.StockIcons["Modded Guy"]);

        // Names: the program's and the export's language (both pt-BR here)
        var mario = _games.Characters["Mario"]!;
        Assert.Equal(("Mário", "Mário", "Mario"), ((string?)mario["display_name"], (string?)mario["export_name"], (string?)mario["en_name"]));
        Assert.Equal(["Luigi", "Mário / Mario", "Random"], _games.CharacterItems.Select(i => i.Text));
        Assert.Equal("""{"name":"Mário","en_name":"Mario","display_name":"Mário","codename":"mario","modded":false}""",
            Json.Serialize(_games.CharacterItems[1].Data));

        var skins = _games.SkinItems["Mario"];
        Assert.Equal(["0", "Mario de Fogo", "Dr. Mario"], skins.Select(s => s.Text));
        Assert.Equal("Fire Mario", (string?)skins[1].Data["en_skin_name"]);
        Assert.Null(skins[1].Data["name"]);
        Assert.Equal("Dr. Mario", (string?)skins[2].Data["en_name"]);
        Assert.Equal("./user_data/games/tst//full/mario_2.png", (string?)skins[2].Data["assets"]!["full"]!["asset"]);

        var characters = _games.GetCharacters();
        Assert.Equal(["Luigi", "Mário", "Random"], characters.Select(c => c.Key));
        Assert.Equal(3, characters["Mário"]!["skins"]!.AsArray().Count);

        var variant = _games.VariantItems.Single();
        Assert.Equal("Ice", variant.Text);
        Assert.Equal("./user_data/games/tst/variant_icon/ice.png", (string?)variant.Data["icon_path"]);
        Assert.Equal(10, (int?)variant.Data["image_size"]!["x"]);
        Assert.Equal(["Ice"], _games.GetVariants().Select(v => v.Key));

        var color = _games.ColorItems.Single();
        Assert.Equal("Vermelho / Red", color.Text);
        Assert.Equal("""{"name":"Vermelho","en_name":0,"display_name":"Vermelho","value":"ff0000","force_opponent":null}""", color.Data.ToJsonString());

        Assert.Equal(["Campo de Batalha / Battlefield"], _games.StageItems.Select(s => s.Text));
        var stage = State("game.stages.bf")!;
        Assert.Equal("./user_data/games/tst/stage_icon/stage_bf.png", (string?)stage["path"]);
        Assert.Equal(("Campo de Batalha", "Battlefield", "Campo de Batalha"),
            ((string?)stage["name"], (string?)stage["en_name"], (string?)stage["display_name"]));
        Assert.NotNull(State("game.stages.ms"));
    }

    [Fact]
    public void CharacterAssets()
    {
        _games.LoadGameAssets("tst");
        var assets = _games.GetCharacterAssets("mario", 2);
        Assert.Equal(["full", "base_files/icon"], assets.Select(a => a.Key));
        var full = assets["full"]!;
        Assert.Equal("./user_data/games/tst//full/mario_2.png", (string?)full["asset"]);
        Assert.Equal(3, (int?)full["eyesight"]!["x"]);
        // No factor for the skin: skin 0's, else 1
        Assert.Equal(1, (int?)full["rescaling_factor"]);
        Assert.Equal("""{"0":{"title_en":"Weight","title":"Peso","value_en":"98","value":"noventa e oito"}}""", full["metadata"]!.ToJsonString());
        Assert.Equal("""["u"]""", full["uncropped_edge"]!.ToJsonString());
        Assert.Equal(500, (int?)full["average_size"]!["x"]);
        // A skin the pack doesn't have: skin 0
        Assert.Equal("./user_data/games/tst//base_files/icon/chara_2_mario_00.png", (string?)assets["base_files/icon"]!["asset"]);

        var skin1 = _games.GetCharacterAssets("mario", 1)["full"]!;
        Assert.Equal(1, (int?)skin1["eyesight"]!["x"]);
        Assert.Equal(1.5, (double?)skin1["rescaling_factor"]);
        // Remapped skin
        Assert.Equal("./user_data/games/tst//full/mario_1.png", (string?)_games.GetCharacterAssets("mario", 5)["full"]!["asset"]);
        Assert.Equal(["full"], _games.GetCharacterAssets("mario", 0, "full").Select(a => a.Key));
        Assert.Empty(_games.GetCharacterAssets("nobody", 0));
    }

    [Fact]
    public async Task StartGGIdsAndGameSelection()
    {
        IGameAssets games = _games;
        Assert.Null(games.GetCharacterFromStartGGId(1));
        await _games.SetGameFromStartGGId(1);
        Assert.Equal("tst", (string?)games.SelectedGame["codename"]);
        Assert.Equal("Mario", games.GetCharacterFromStartGGId(1)?.Key);
        Assert.Null(games.GetCharacterFromStartGGId(99));
        // The game's Mario, not the other game's
        Assert.Equal(1, games.GetStartGGCharacterId("Mario"));
        Assert.Equal(2, games.GetStartGGCharacterId("Luigi"));
        Assert.Null(games.GetStartGGCharacterId("Random"));
        Assert.Equal("Battlefield", games.GetStageFromStartGGId(311)?.Key);
        Assert.Null(games.GetStageFromStartGGId(1));
        Assert.Equal(311, games.GetStartGGStageId("bf"));
        Assert.Null(games.GetStartGGStageId("ms"));

        // The alternate version: mods on, and its own characters
        await _games.SetGameFromIGDBId(200);
        Assert.Equal("tst__alt_0", (string?)State("game.codename"));
        Assert.True((bool)State("game.mods_active")!);
        Assert.Equal(5, _games.CharacterItems.Count);
        Assert.Equal("./user_data/games/tst/full/random_0.png", _games.StockIcons["Random"][0]);

        // No game
        await _games.LoadGameAssetsAsync(null);
        Assert.Equal("", (string?)State("game.codename"));
        Assert.Empty(_games.CharacterItems);
    }

    [Fact]
    public async Task DownloadsStartGGCharacters()
    {
        var answer = """{"entities":{"character":[{"id":9,"name":"Peach"}]}}""";
        using var http = FakeDownloads.Client(_ => FakeDownloads.Ok(answer), out _);
        var games = new GameAssetManager(Root, _state, Repo.Load(_dir).Locale, http);
        var path = Path.Combine(Root, "assets", "characters.json");

        await games.DownloadStartGGCharactersAsync();
        Assert.Equal("Peach", (string?)JsonNode.Parse(File.ReadAllText(path))!["entities"]!["character"]![0]!["name"]);
        Assert.Contains("\n  \"entities\"", File.ReadAllText(path));

        // An invalid answer leaves the file as it was
        answer = "{broken";
        await games.DownloadStartGGCharactersAsync();
        Assert.Contains("Peach", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void LocaleHelpers()
    {
        var (locale, _) = Repo.Load(_dir);
        Assert.Equal(["es_MX", "es", "es_LA"], GameAssetManager.LocaleKeys(locale, "es-MX"));
        Assert.Equal(["pt_BR", "pt"], GameAssetManager.LocaleKeys(locale, "pt-BR"));
        var locales = JsonNode.Parse("""{"es_LA": "Hielo", "pt": "Gelo"}""")!.AsObject();
        Assert.Equal("Hielo", (string?)GameAssetManager.Localized(locales, GameAssetManager.LocaleKeys(locale, "es-MX"), "Ice"));
        Assert.Equal("Gelo", (string?)GameAssetManager.Localized(locales, ["pt_BR", "pt"], "Ice"));
        Assert.Equal("Ice", (string?)GameAssetManager.Localized(null, ["fr"], "Ice"));

        List<string> files = ["a.png", "mario_0.png", "mario_1.png", "mariokart.png", "z.png"];
        Assert.Equal(["mario_0.png", "mario_1.png"], GameAssetManager.MatchFilesWithPrefix(files, new Regex(@"^(mario_)([0-9]*)\."), "mario_"));
        // A head with special characters tests every file
        Assert.Equal(["mario_1.png"], GameAssetManager.MatchFilesWithPrefix(files, new Regex(@"^mario_1\."), "mario_1."));
    }
}

/// <summary>The download queue: base files first, one job at a time, cancel, retry, failures, and
/// loading the games again once at the end. Downloads are faked.</summary>
public sealed class AssetDownloaderTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly GameAssetManager _games;
    readonly AssetDownloader _downloader;
    readonly FakeDownloads _http;
    // Packs whose download fails, and a gate that holds downloads until opened
    readonly HashSet<string> _failing = [];
    readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly List<string> _installed = [];
    int _loads;

    static string File(string name) => name.Replace(' ', '_') + ".bin";

    static JsonObject Pack(string name, string version = "2") => new()
    {
        ["name"] = name,
        ["version"] = version,
        ["files"] = new JsonObject { [File(name)] = new JsonObject { ["name"] = File(name), ["size"] = 1000 } },
    };

    static readonly JsonObject Catalog = new()
    {
        ["ssbu"] = new JsonObject
        {
            ["name"] = "Super Smash Bros. Ultimate",
            ["assets"] = new JsonObject { ["base_files"] = Pack("Ultimate"), ["portrait"] = Pack("Portraits"), ["webm"] = Pack("Webms") },
        },
        ["ggst"] = new JsonObject
        {
            ["name"] = "Guilty Gear -STRIVE-",
            ["assets"] = new JsonObject { ["base_files"] = Pack("Guilty Gear"), ["chibi"] = Pack("Chibi characters") },
        },
    };

    public AssetDownloaderTests()
    {
        void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_dir.Path, path))!);
            System.IO.File.WriteAllText(Path.Combine(_dir.Path, path), text);
        }
        // Installed: ssbu's base files and an old portrait pack
        Write("user_data/games/ssbu/base_files/config.json", """{"version": "2", "name": "Super Smash Bros. Ultimate"}""");
        Write("user_data/games/ssbu/portrait/config.json", """{"version": "1", "name": "Portraits"}""");

        var http = FakeDownloads.Client(async (url, cancel) =>
        {
            if (url == AssetCatalog.CatalogUrl) return FakeDownloads.Ok(Catalog.ToJsonString());
            if (url.Contains("/base_files/logo")) return FakeDownloads.Ok("png:" + url.Split("/games/")[1].Split('/')[0]);
            var name = url[AssetCatalog.ReleaseUrl.Length..];
            await _gate.Task.WaitAsync(cancel);
            if (_failing.Contains(name)) return FakeDownloads.NotFound();
            lock (_installed) _installed.Add(name);
            return FakeDownloads.Ok(new byte[1000]);
        }, out _http);
        var (locale, _) = Repo.Load(_dir);
        var settings = new SettingsManager(Path.Combine(_dir.Path, "user_data", "settings.json"));
        var state = new StateManager(_dir.Path, settings) { SaveDebounce = TimeSpan.Zero };
        _games = new GameAssetManager(_dir.Path, state, locale, http);
        _games.LoadGames();
        _games.GamesLoaded += () => Interlocked.Increment(ref _loads);
        _downloader = new AssetDownloader(_dir.Path, _games, http);
    }

    public void Dispose()
    {
        // A failed check mustn't leave a fake download waiting
        _gate.TrySetResult();
        _downloader.CancelAll();
        Wait.For(() => _downloader.RunningJob is null).Wait();
        _dir.Dispose();
    }

    int CatalogFetches() => _http.Requests.Count(u => u == AssetCatalog.CatalogUrl);

    [Fact]
    public async Task CatalogAndUpdates()
    {
        var updates = new List<Dictionary<string, List<JsonObject>>>();
        _downloader.AssetUpdates += updates.Add;
        await _downloader.CheckAssetUpdates();
        Assert.Equal(["ssbu"], updates[^1].Keys);
        Assert.Equal("Portraits", (string?)updates[^1]["ssbu"][0]["name"]);
        // Fresh: no second fetch, the updates are sent again
        await _downloader.CheckAssetUpdates();
        Assert.Equal(2, updates.Count);
        Assert.Equal(1, CatalogFetches());
        await _downloader.LoadCatalog(force: true);
        Assert.Equal(2, CatalogFetches());
        Assert.False(_downloader.CatalogLoading);
    }

    [Fact]
    public async Task QueueAddsBaseFilesFirst()
    {
        _downloader.Catalog = Catalog;
        _downloader.Enqueue([("ggst", "chibi"), ("ssbu", "webm")]);
        var jobs = _downloader.Jobs;
        Assert.Equal([("ggst", "base_files"), ("ggst", "chibi"), ("ssbu", "webm")], jobs.Select(j => (j.Game, j.Pack)));
        Assert.Equal(AssetDownloader.BaseFilesName, jobs[0].PackName);
        // Queuing what's already queued adds nothing
        _downloader.Enqueue([("ggst", "chibi")]);
        Assert.Equal(3, _downloader.Jobs.Count);

        // One at a time
        await Wait.For(() => _http.Requests.Any(u => u.EndsWith("Guilty_Gear.bin")));
        Assert.Same(jobs[0], _downloader.RunningJob);
        Assert.All(jobs.Skip(1), j => Assert.Equal(DownloadJobState.Queued, j.State));
        _gate.SetResult();
        await Wait.For(() => jobs.All(j => j.State == DownloadJobState.Done) && _loads > 0);
        Assert.Equal(["Guilty_Gear.bin", "Chibi_characters.bin", "Webms.bin"], _installed);
        Assert.True(System.IO.File.Exists(Path.Combine(_dir.Path, "user_data", "games", "ggst", "Chibi_characters.bin")));
        // The games are loaded again once, when the queue is done
        await Task.Delay(50);
        Assert.Equal(1, _loads);
        Assert.True(_downloader.JustInstalled("ggst", "chibi"));
        _downloader.ClearFinished();
        Assert.Empty(_downloader.Jobs);
    }

    [Fact]
    public async Task CancelRetryAndFailure()
    {
        _downloader.Catalog = Catalog;
        _downloader.Enqueue([("ssbu", "webm"), ("ggst", "chibi")]);
        var (baseFiles, webm, chibi) = (_downloader.Jobs[0], _downloader.Jobs[1], _downloader.Jobs[2]);
        Assert.Equal(("base_files", "webm", "chibi"), (baseFiles.Pack, webm.Pack, chibi.Pack));
        await Wait.For(() => _downloader.RunningJob == baseFiles);
        _downloader.Cancel(chibi);
        Assert.Equal(DownloadJobState.Cancelled, chibi.State);
        _downloader.Cancel(baseFiles);
        await Wait.For(() => baseFiles.State == DownloadJobState.Cancelled);
        // The next one starts
        await Wait.For(() => _downloader.RunningJob == webm);

        _failing.Add("Webms.bin");
        _gate.SetResult();
        await Wait.For(() => webm.State == DownloadJobState.Failed && _downloader.RunningJob is null);
        Assert.Contains("404", webm.Error);
        // Nothing was installed: the games aren't loaded again
        Assert.Equal(0, _loads);

        _failing.Clear();
        _downloader.Retry(webm);
        await Wait.For(() => webm.State == DownloadJobState.Done && _loads > 0);
        Assert.Equal(["Webms.bin"], _installed);
        Assert.Same(webm, _downloader.Jobs[^1]);
    }

    [Fact]
    public async Task LogosLoadOnce()
    {
        // Asked for three times: loaded once, everyone answered
        var logos = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => _downloader.GetLogoAsync("ssbu")).Append(_downloader.GetLogoAsync("ggst")));
        Assert.Equal(["png:ssbu", "png:ssbu", "png:ssbu", "png:ggst"], logos.Select(l => Encoding.UTF8.GetString(l!)));
        Assert.Equal(2, _http.Requests.Count(u => u.Contains("/base_files/logo")));
        await _downloader.GetLogoAsync("ssbu");
        Assert.Equal(2, _http.Requests.Count(u => u.Contains("/base_files/logo")));
    }

    [Fact]
    public async Task CancelAllOnQuit()
    {
        _downloader.Catalog = Catalog;
        _downloader.Enqueue([("ssbu", "webm")]);
        await Wait.For(() => _downloader.RunningJob is not null);
        _downloader.CancelAll();
        await Wait.For(() => _downloader.Jobs[0].State == DownloadJobState.Cancelled);
    }
}
