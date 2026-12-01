using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Helpers;
using HyperDrive.Core.Reporting;
using SkiaSharp;
using static HyperDrive.Core.Helpers.DisplayControlsHelper;

namespace HyperDrive.Tests;

/// <summary>A program folder in a temp folder: its settings and state.</summary>
public class HelpersFixture : IDisposable
{
    protected readonly TempDir Dir = new();
    protected readonly SettingsManager Settings;
    protected readonly StateManager State;

    protected HelpersFixture()
    {
        Directory.CreateDirectory(Path.Combine(Dir.Path, "user_data"));
        Settings = new SettingsManager(Path.Combine(Dir.Path, "user_data", "settings.json"));
        Settings.Load();
        State = new StateManager(Dir.Path, Settings) { SaveDebounce = TimeSpan.Zero };
    }

    protected string Full(string path) => Path.Combine(Dir.Path, path);

    public virtual void Dispose()
    {
        GC.SuppressFinalize(this);
        Dir.Dispose();
    }
}

// test_player_media.py
public sealed class PlayerMediaTests : HelpersFixture
{
    const string PlayerPath = "score.1.team.1.player.1";
    readonly MediaHelper _media;
    readonly SponsorHelper _sponsors;
    readonly Scheduler _scheduler = new();
    readonly DynamicExport _export;

    public PlayerMediaTests()
    {
        _media = new MediaHelper(Dir.Path);
        _sponsors = new SponsorHelper(_media, State);
        _export = new DynamicExport(_media, _sponsors, Settings, State, _scheduler);
    }

    public override void Dispose()
    {
        _scheduler.Dispose();
        base.Dispose();
    }

    string Image(string name, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        using var bitmap = new SKBitmap(8, 8);
        bitmap.Erase(SKColors.Red);
        using var data = bitmap.Encode(format, 90);
        using (var file = File.Create(Full(name))) data.SaveTo(file);
        return name;
    }

    string? Get(string key) => (string?)State.Get($"{PlayerPath}.{key}");

    [Fact]
    public void Paths()
    {
        Assert.Equal("./user_data/player_avatar/HD Bay_Blade.png", MediaHelper.AvatarPath("HD", "Bay|Blade"));
        Assert.Equal("./user_data/player_avatar/Azure.png", MediaHelper.AvatarPath("", "Azure"));
        Assert.Equal("./user_data/sponsor_logo/HD.png", MediaHelper.SponsorLogoPath("hd"));
        Assert.Equal("./user_data/team_logo/team azure.png", MediaHelper.TeamLogoPath("Team Azure"));
        Assert.Equal("./user_data/custom_player_export/a_b", MediaHelper.CustomFolderPath("a/b "));
        Assert.True(MediaHelper.IsImage("x.JPEG"));
        Assert.False(MediaHelper.IsImage("x.txt"));
    }

    [Fact]
    public void SaveImageAsPng()
    {
        var destination = MediaHelper.SponsorLogoPath("HD");
        _media.SaveImageAsPng(Image("photo.jpg", SKEncodedImageFormat.Jpeg), destination);
        using (var codec = SKCodec.Create(Full(destination)))
        {
            Assert.Equal(SKEncodedImageFormat.Png, codec.EncodedFormat);
            Assert.Equal(8, codec.Info.Width);
        }
        _media.SaveImageAsPng(Image("logo.png"), MediaHelper.SponsorLogoPath("GG"));

        File.WriteAllText(Full("notes.txt"), "not an image");
        Assert.ThrowsAny<IOException>(() => _media.SaveImageAsPng("notes.txt", MediaHelper.SponsorLogoPath("BAD")));
        Assert.False(File.Exists(Full(MediaHelper.SponsorLogoPath("BAD"))));
        Assert.False(File.Exists(Full(MediaHelper.SponsorLogoPath("BAD") + ".tmp")));

        Assert.Equal(["GG", "HD"], _media.ListPngs("./user_data/sponsor_logo"));
        _media.Remove(MediaHelper.SponsorLogoPath("GG"));
        Assert.Equal(["HD"], _media.ListPngs("./user_data/sponsor_logo"));
    }

    [Fact]
    public void Sponsors()
    {
        string hd = MediaHelper.SponsorLogoPath("HD"), gg = MediaHelper.SponsorLogoPath("GG");
        _media.SaveImageAsPng(Image("a.png"), hd);
        _media.SaveImageAsPng(Image("b.png"), gg);
        string Valid(string sponsor) => _sponsors.ValidSponsors(sponsor) is var (logo, logos) ? $"{logo}:{string.Join(",", logos)}" : "";
        Assert.Equal($"{hd}:", Valid("hd"));
        // Each sponsor's logo, not only the first one's
        Assert.Equal($"{hd}:{hd},{gg}", Valid("HD | GG"));
        Assert.Equal(":", Valid("NONE"));
        Assert.Equal(":", Valid(""));

        State.Set($"{PlayerPath}.name", "Azure");
        _sponsors.ExportValidSponsors("HD | GG", PlayerPath);
        Assert.Equal($$"""{"1":"{{hd}}","2":"{{gg}}"}""", State.Get($"{PlayerPath}.sponsor_logos")!.ToJsonString());
        // A sponsor fewer leaves no stale logo behind
        _sponsors.ExportValidSponsors("HD | XX", PlayerPath);
        Assert.Equal($$"""{"1":"{{hd}}"}""", State.Get($"{PlayerPath}.sponsor_logos")!.ToJsonString());
        _sponsors.ExportValidSponsors("", PlayerPath);
        Assert.Null(State.Get($"{PlayerPath}.sponsor_logo"));
        Assert.Null(State.Get($"{PlayerPath}.sponsor_logos"));
    }

    [Fact]
    public void LiveRefresh()
    {
        State.Set($"{PlayerPath}.name", "Kestrel");
        _export.ExportPlayerMedia("Kestrel", "ZZ", PlayerPath);
        Assert.Null(Get("avatar"));
        Assert.Null(Get("sponsor_logo"));

        // Added while the player is on the scoreboard
        _media.SaveImageAsPng(Image("a.png"), MediaHelper.AvatarPath("ZZ", "Kestrel"));
        _media.SaveImageAsPng(Image("b.png"), MediaHelper.SponsorLogoPath("ZZ"));
        _export.Refresh();
        Assert.Equal(MediaHelper.AvatarPath("ZZ", "Kestrel"), Get("avatar"));
        Assert.Equal(MediaHelper.SponsorLogoPath("ZZ"), Get("sponsor_logo"));

        _media.Remove(MediaHelper.AvatarPath("ZZ", "Kestrel"));
        _media.Remove(MediaHelper.SponsorLogoPath("ZZ"));
        _export.Refresh();
        Assert.Null(Get("avatar"));
        Assert.Null(Get("sponsor_logo"));
    }

    [Fact]
    public void AvatarFallback()
    {
        var sponsored = MediaHelper.AvatarPath("HD", "Marlowe");
        var tagOnly = MediaHelper.AvatarPath("", "Marlowe");
        Assert.Equal([sponsored, tagOnly], MediaHelper.AvatarPaths("HD", "Marlowe"));
        Assert.Equal([tagOnly], MediaHelper.AvatarPaths("", "Marlowe"));
        Assert.Null(_media.FindAvatar("HD", "Marlowe"));
        // Saved as the tag alone, which works with any sponsor
        Assert.Equal(tagOnly, _media.NewAvatarPath("HD", "Marlowe"));

        _media.SaveImageAsPng(Image("t.png"), tagOnly);
        State.Set($"{PlayerPath}.name", "Marlowe");
        _export.ExportPlayerMedia("Marlowe", "HD", PlayerPath);
        Assert.Equal(tagOnly, Get("avatar"));
        _export.ExportPlayerMedia("Marlowe", "NEW", PlayerPath);
        Assert.Equal(tagOnly, Get("avatar"));

        // The sponsor and tag one wins, live, and is the one replaced
        _media.SaveImageAsPng(Image("s.png"), MediaHelper.AvatarPath("NEW", "Marlowe"));
        _export.Refresh();
        Assert.Equal(MediaHelper.AvatarPath("NEW", "Marlowe"), Get("avatar"));
        Assert.Equal(MediaHelper.AvatarPath("NEW", "Marlowe"), _media.NewAvatarPath("NEW", "Marlowe"));

        // Removing it falls back to the tag alone
        _media.Remove(MediaHelper.AvatarPath("NEW", "Marlowe"));
        _export.Refresh();
        Assert.Equal(tagOnly, Get("avatar"));

        // No tag: no avatar, even with a sponsor
        Assert.Equal([MediaHelper.AvatarPath("HD", "")], MediaHelper.AvatarPaths("HD", ""));
    }

    [Fact]
    public void ChangesFromTheAppShowRightAway()
    {
        _export.Start();
        State.Set($"{PlayerPath}.name", "Kestrel");
        _export.ExportPlayerMedia("Kestrel", "", PlayerPath);
        _media.SaveImageAsPng(Image("a.png"), MediaHelper.AvatarPath("", "Kestrel"));
        _media.NotifyChanged();
        Assert.Equal(MediaHelper.AvatarPath("", "Kestrel"), Get("avatar"));
        Assert.True(_scheduler.IsEnabled(DynamicExport.Job));
    }
}

// test_dynamic_export.py
public sealed class DynamicExportTests : HelpersFixture
{
    const string PlayerPath = "score.1.team.1.player.1";
    const string Base = DynamicExport.BaseDir;
    readonly Scheduler _scheduler = new();
    readonly DynamicExport _export;
    int _bump = 2;

    public DynamicExportTests()
    {
        var media = new MediaHelper(Dir.Path);
        _export = new DynamicExport(media, new SponsorHelper(media, State), Settings, State, _scheduler);
        Directory.CreateDirectory(Full(Base));
    }

    public override void Dispose()
    {
        _scheduler.Dispose();
        base.Dispose();
    }

    void Write(string folder, string name, string content)
    {
        var path = Full($"{Base}/{folder}/{name}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        // Some file systems keep times in seconds; make sure a change shows
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(_bump += 2));
    }

    string? Custom(string path = PlayerPath) => State.Get($"{path}.custom")?.ToJsonString();

    void Export(string name, string team = "", string path = PlayerPath)
    {
        // The widgets set other keys first, so the player's path exists
        State.Set($"{path}.name", name);
        _export.ExportPlayerMedia(name, team, path);
    }

    void WriteAzure()
    {
        Write("Azure", "bio.txt", "Plays since 2014.\r\n");
        Write("Azure", "stats.json", """{"wins": 12, "mains": ["mario"]}""");
        Write("Azure", "notes.md", "# Notes\n");
        Write("Azure", "broken.json", "{not json");
        Write("Azure", "card.png", "\x89PNG");
        Write("Azure", "twitter.handle.txt", "@azure");
        Write("Azure", "desktop.ini", "[.ShellClassInfo]");
        Write("Azure", ".hidden.txt", "x");
    }

    [Fact]
    public void Values()
    {
        WriteAzure();
        Export("azure");
        var expected = new JsonObject
        {
            ["bio"] = "Plays since 2014.",
            ["broken"] = "{not json",
            ["card"] = $"{Base}/Azure/card.png",
            ["notes"] = "# Notes\n",
            ["stats"] = JsonNode.Parse("""{"wins": 12, "mains": ["mario"]}"""),
            ["twitter_handle"] = "@azure",
        };
        Assert.True(Json.SameValue(expected, State.Get($"{PlayerPath}.custom")), Custom());
        // Sorted by file name, as Python
        Assert.Equal(["bio", "broken", "card", "notes", "stats", "twitter_handle"],
            State.Get($"{PlayerPath}.custom")!.AsObject().Select(p => p.Key));
        // Doesn't touch the player's own keys
        Assert.Equal("azure", (string?)State.Get($"{PlayerPath}.name"));
        Assert.Equal("Plays since 2014.", (string?)_export.CustomData("Azure", "")["bio"]);
    }

    [Fact]
    public void Matching()
    {
        Write("HD Crimson", "bio.txt", "sponsored");
        Export("Crimson", "HD", path: "commentary.1");
        Assert.Equal("""{"bio":"sponsored"}""", Custom("commentary.1"));

        // The tag's own folder wins over the sponsor and tag one
        Write("Crimson", "bio.txt", "tag only");
        Export("Crimson", "HD", path: "commentary.1");
        Assert.Equal("""{"bio":"tag only"}""", Custom("commentary.1"));
        Assert.Equal($"{Base}/Crimson", _export.FindCustomFolder("crimson", "HD"));

        // Nobody's folder: cleared
        Export("Nobody", "HD", path: "commentary.1");
        Assert.Null(Custom("commentary.1"));
        Export("", "", path: "commentary.1");
        Assert.Null(Custom("commentary.1"));
    }

    [Fact]
    public void Refresh()
    {
        WriteAzure();
        Export("azure");
        Write("Azure", "bio.txt", "Edited.");
        File.Delete(Full($"{Base}/Azure/notes.md"));
        _export.Refresh();
        Assert.Equal("Edited.", (string?)State.Get($"{PlayerPath}.custom.bio"));
        Assert.Null(State.Get($"{PlayerPath}.custom.notes"));

        // A folder made after the player was loaded is found
        Export("Violet", path: "score.1.team.2.player.1");
        Assert.Null(Custom("score.1.team.2.player.1"));
        Write("violet", "bio.txt", "new");
        _export.Refresh();
        Assert.Equal("""{"bio":"new"}""", Custom("score.1.team.2.player.1"));

        // A removed player is forgotten, and not brought back
        State.Unset("score.1.team.2.player.1");
        Write("violet", "bio.txt", "newer");
        _export.Refresh();
        Assert.Null(State.Get("score.1.team.2.player.1"));
        Assert.DoesNotContain("score.1.team.2.player.1", _export.People);
    }

    [Fact]
    public void Setting()
    {
        Write("Azure", "bio.txt", "Edited.");
        Export("azure");
        Settings.Set(DynamicExport.Setting, false);
        _export.Refresh(force: true);
        Assert.Null(Custom());
        Settings.Set(DynamicExport.Setting, true);
        _export.SettingChanged();
        Assert.Equal("Edited.", (string?)State.Get($"{PlayerPath}.custom.bio"));
    }
}

// test_alt_text.py
public sealed class AltTextTests : HelpersFixture
{
    readonly AltText _alt;

    public AltTextTests() => _alt = new AltText(Settings, State);

    static JsonObject Player(string name, string twitter = "", string pronoun = "", int seed = 0, string country = "",
        params (string Name, string Variant)[] characters)
    {
        var chars = new JsonObject();
        for (var i = 0; i < characters.Length; i++)
            chars[(i + 1).ToString()] = new JsonObject
            {
                ["name"] = characters[i].Name,
                ["variant"] = characters[i].Variant != "" ? new JsonObject { ["name"] = characters[i].Variant } : new JsonObject(),
            };
        return new()
        {
            ["mergedName"] = name,
            ["name"] = name,
            ["twitter"] = twitter,
            ["pronoun"] = pronoun,
            ["seed"] = seed,
            ["country"] = country != "" ? new JsonObject { ["code"] = country } : new JsonObject(),
            ["character"] = chars,
        };
    }

    static JsonObject Data() => new()
    {
        ["tournamentInfo"] = new JsonObject
        {
            ["tournamentName"] = "Big House",
            ["eventName"] = "Singles",
            ["startAt"] = "2026-10-01",
            ["shortLink"] = "bighouse",
        },
        ["game"] = new JsonObject { ["name"] = "Ultimate" },
        ["commentary"] = new JsonObject { ["1"] = new JsonObject { ["mergedName"] = "Caster" } },
        ["player_list"] = new JsonObject
        {
            ["slot"] = new JsonObject
            {
                ["1"] = new JsonObject { ["player"] = new JsonObject { ["1"] = Player("Alice", "@alice", "she/her", 3, "US", ("Fox", "Red")) } },
                ["2"] = new JsonObject { ["player"] = new JsonObject { ["1"] = Player("Bob", "bob", seed: 1, characters: ("Falco", "")) } },
                ["5"] = new JsonObject { ["name"] = "Duo", ["player"] = new JsonObject { ["1"] = Player("Cy"), ["2"] = Player("Di", seed: 8) } },
                ["6"] = new JsonObject { ["name"] = "", ["player"] = new JsonObject { ["1"] = Player("") } },
            },
        },
    };

    JsonObject Options(JsonObject? changes = null)
    {
        var options = _alt.LoadOptions();
        foreach (var (k, v) in changes ?? []) options[k] = v?.DeepClone();
        return options;
    }

    [Fact]
    public void SimpleDefaults()
    {
        var text = _alt.Generate(Data(), Options());
        Assert.Equal(["BIG HOUSE", "Singles - 2026-10-01", "Game: Ultimate"], text.Split('\n')[..3]);
        Assert.Contains("1/ Alice (US, Fox - Red)", text);
        Assert.Contains("2/ Bob (Falco)", text);
        Assert.Contains("5/ Duo [Cy / Di]", text);
        Assert.Contains("Commentators: Caster", text);
        // Empty slots are left out
        Assert.DoesNotContain("6/", text);
        Assert.EndsWith("Stream powered by HyperDrive", text);
        Assert.DoesNotContain("@", text);
        Assert.DoesNotContain("Seed", text);
        Assert.DoesNotContain("start.gg", text);
    }

    [Fact]
    public void SimpleExtras()
    {
        var options = Options(new()
        {
            ["show_twitter"] = true,
            ["show_pronoun"] = true,
            ["show_seed"] = true,
            ["show_bracket_link"] = true,
            ["show_variants"] = false,
            ["header_text"] = "Results!",
            ["footer_text"] = "#BigHouse",
        });
        var text = _alt.Generate(Data(), options, "https://start.gg/t/event/singles");
        Assert.Equal("Results!", text.Split('\n')[0]);
        Assert.Contains("Bracket: https://start.gg/t/event/singles", text);
        Assert.Contains("1/ Alice @alice (she/her) (US, Fox) - Seed 3", text);
        Assert.Contains("2/ Bob @bob (Falco) - Seed 1", text);
        // A team's seed is its first seeded player's
        Assert.Contains("5/ Duo [Cy / Di] - Seed 8", text);
        Assert.EndsWith("#BigHouse", text);
        // No link given: the short link is used
        Assert.Contains("Bracket: https://start.gg/bighouse", _alt.Generate(Data(), options));
    }

    [Fact]
    public void FillTemplate()
    {
        var values = new Dictionary<string, string> { ["name"] = "Bob", ["twitter"] = "", ["seed"] = "4" };
        Assert.Equal("Bob #4", AltText.FillTemplate("{name}[[ ({twitter})]][[ #{seed}]]", values));
        // Unknown names are kept so a typo shows
        Assert.Equal("{nmae}", AltText.FillTemplate("{nmae}", values));
    }

    [Fact]
    public void TemplateMode()
    {
        var options = Options(new()
        {
            ["mode"] = "template",
            ["template_header"] = "{tournament} | {bracket_link}",
            ["template_entry"] = "#{placement} [[{team}: ]]{players}[[ (seed {seed})]]",
            ["template_player"] = "{name}[[ {twitter}]]",
            ["template_footer"] = "[[Casters: {commentators}]]",
        });
        Assert.Equal("Big House | link\n\n#1 Alice @alice (seed 3)\n#2 Bob @bob (seed 1)\n#5 Duo: Cy / Di (seed 8)\n\nCasters: Caster",
            _alt.Generate(Data(), options, "link"));
    }

    [Fact]
    public void EmptyState()
    {
        Assert.Contains("STANDINGS:", _alt.Generate([], Options()));
        _alt.Generate([], Options(new() { ["mode"] = "template" }));
    }

    [Fact]
    public void OptionsAreSavedAndPlacementsFromSlots()
    {
        var options = _alt.LoadOptions();
        options["show_seed"] = true;
        options["unknown"] = 1;
        _alt.SaveOptions(options);
        Assert.True((bool?)_alt.LoadOptions()["show_seed"]);
        Assert.False(_alt.LoadOptions().ContainsKey("unknown"));
        int[] slots = [1, 2, 3, 4, 5, 6, 7, 8, 9, 13, 17];
        Assert.Equal([1, 2, 3, 4, 5, 5, 7, 7, 9, 13, 17], slots.Select(s => AltText.CalculatePlacement(s)));
        Assert.Equal(5, AltText.CalculatePlacement(8, "SINGLE_ELIMINATION"));
        Assert.Equal("@x", AltText.FormatTwitter(" @x"));
        Assert.Equal("", AltText.FormatSeed("abc"));
        Assert.Equal("3", AltText.FormatSeed("3"));
    }

    [Fact]
    public void TopNReadsTheProgramState()
    {
        State.Set("tournamentInfo", Data()["tournamentInfo"]);
        State.Set("player_list", Data()["player_list"]);
        Settings.Set("TOURNAMENT_URL", "https://start.gg/x");
        var text = _alt.GenerateTopN(options: Options(new() { ["show_bracket_link"] = true }));
        Assert.Contains("1/ Alice", text);
        Assert.Contains("Bracket: https://start.gg/x", text);
    }
}

// test_display_controls.py (the helper; the DisplayControls manager isn't ported)
public sealed class DisplayControlsHelperTests
{
    static void MakeLayouts(string root)
    {
        foreach (var path in new[]
        {
            "scoreboard/ssbultimate.html", "scoreboard - MTF/fgc.html", "commentators/tag.html", "include/globals.js",
            "include/page.html", "deprecated/README.txt", "deprecated/player_list/index.html", "empty/index.css",
        })
        {
            var full = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "");
        }
    }

    [Fact]
    public void Helper()
    {
        Assert.Equal("main stage", NormalizeGroupName("  Main   Stage "));
        Assert.Equal("a b", NormalizeGroupName("a,b"));
        Assert.Equal("", NormalizeGroupName(null));
        Assert.Equal(40, NormalizeGroupName(new string('x', 100)).Length);
        Assert.Equal("show", NormalizeAction("SHOW"));
        Assert.Null(NormalizeAction("nope"));
        Assert.True(Resolve("show", false));
        Assert.False(Resolve("hide", true));
        Assert.False(Resolve("toggle", true));
        Assert.True(Resolve("toggle", false));

        using var dir = new TempDir();
        MakeLayouts(dir.Path);
        var folders = LayoutFolders(dir.Path);
        Assert.Equal(["commentators", "player_list", "scoreboard", "scoreboard - MTF"], folders);
        Assert.Equal("scoreboard", MatchFolder("Scoreboard", folders));
        Assert.Equal("scoreboard - MTF", MatchFolder("scoreboard - mtf", folders));
        Assert.Null(MatchFolder("nope", folders));
        Assert.Empty(LayoutFolders("/does/not/exist"));

        var state = JsonNode.Parse("""{"folders": {"scoreboard": false, "bracket": true}, "groups": {"main": false}}""");
        Assert.False(IsVisible(state, "scoreboard"));
        Assert.True(IsVisible(state, "bracket"));
        Assert.False(IsVisible(state, "bracket", ["Main"]));
        Assert.True(IsVisible(state, "bracket", ["other"]));
        Assert.True(IsVisible(new JsonObject(), "anything", ["main"]));
    }

    [Fact]
    public void BuildsTheLayoutsState()
    {
        var state = BuildState(["a", "b"], JsonNode.Parse("""{"b": false, "gone": false}""")!.AsObject(),
            JsonNode.Parse("""{"z": 0, "m": false}""")!.AsObject());
        Assert.Equal("""{"folders":{"a":true,"b":false,"gone":false},"groups":{"m":false,"z":true}}""", state.ToJsonString());
    }
}

// test_stage_strike_logic.py
public sealed class StageStrikeTests : HelpersFixture
{
    static readonly string[] Starters = ["bf", "fd", "sv", "ps2", "tc"];
    readonly GameReport _report = new();

    StageStrikeLogic NewLogic(string[]? counterpick = null, int[]? strikeOrder = null, int banCount = 0, bool useDSR = false)
    {
        var logic = new StageStrikeLogic(State, 1, n => n == 1 ? _report : null);
        logic.SetRuleset(new StageRuleset
        {
            NeutralStages = [.. Starters.Select(s => new JsonObject { ["codename"] = s })],
            CounterpickStages = [.. (counterpick ?? []).Select(s => new JsonObject { ["codename"] = s })],
            StrikeOrder = [.. strikeOrder ?? [1, 2, 1]],
            BanCount = banCount,
            UseDSR = useDSR,
        });
        return logic;
    }

    static void StrikeGame1(StageStrikeLogic logic, string[][]? strikes = null)
    {
        logic.RpsResult(0);
        foreach (var step in strikes ?? [["bf"], ["fd", "sv"], ["ps2"]])
        {
            foreach (var stage in step) logic.StageClicked(stage);
            logic.ConfirmClicked();
        }
    }

    Dictionary<int, string?> GameReportStages() =>
        _report.Games.Select((g, i) => (g, i)).Where(x => x.g.Stage is not null).ToDictionary(x => x.i, x => x.g.Stage);

    static string Lists(List<List<string?>> lists) => string.Join("|", lists.Select(l => string.Join(",", l)));

    [Fact]
    public void Game1LeavesOneStage()
    {
        var logic = NewLogic();
        StrikeGame1(logic);
        var state = logic.CurrentState();
        Assert.Equal("tc", state.SelectedStage);
        // Only played games are in stagesPicked
        Assert.Empty(state.StagesPicked);
        Assert.Equal("bf,ps2|fd,sv", Lists(state.StrikedBy));
    }

    [Fact]
    public void ClicksAfterGame1StageDecided()
    {
        var logic = NewLogic();
        StrikeGame1(logic);
        var before = logic.History.Count;
        logic.StageClicked("bf");
        logic.ConfirmClicked();
        Assert.Equal("tc", logic.CurrentState().SelectedStage);
        Assert.Equal(before, logic.History.Count);
    }

    [Fact]
    public void GameReportStagesAreKept()
    {
        var logic = NewLogic(counterpick: ["kalos"], banCount: 2, useDSR: true);
        StrikeGame1(logic);
        logic.MatchWinner(0);
        Assert.Equal(["tc"], logic.CurrentState().StagesPicked);

        // The winner bans two, the loser picks
        logic.StageClicked("bf");
        logic.StageClicked("fd");
        logic.ConfirmClicked();
        // DSR: game 1's stage can't be picked again
        logic.StageClicked("tc");
        Assert.Null(logic.CurrentState().SelectedStage);
        logic.StageClicked("kalos");
        Assert.Equal("kalos", logic.CurrentState().SelectedStage);
        logic.MatchWinner(1);

        Assert.Equal(["tc", "kalos"], logic.CurrentState().StagesPicked);
        Assert.Equal(new Dictionary<int, string?> { [0] = "tc", [1] = "kalos" }, GameReportStages());
    }

    [Fact]
    public void GentlemansGame1KeepsGameReportInOrder()
    {
        var logic = NewLogic();
        logic.RpsResult(0);
        logic.SetGentlemans(true);
        logic.StageClicked("fd");
        logic.MatchWinner(0);
        logic.SetGentlemans(true);
        logic.StageClicked("sv");
        logic.MatchWinner(1);
        // Game 2's stage used to overwrite game 1's in the game report
        Assert.Equal(["fd", "sv"], logic.CurrentState().StagesPicked);
        Assert.Equal(new Dictionary<int, string?> { [0] = "fd", [1] = "sv" }, GameReportStages());
    }

    [Fact]
    public void GentlemansAfterStrikesDoesNotKeepUnplayedStage()
    {
        var logic = NewLogic(useDSR: true);
        StrikeGame1(logic);
        Assert.Equal("tc", logic.CurrentState().SelectedStage);
        logic.SetGentlemans(true);
        logic.StageClicked("bf");
        logic.MatchWinner(0);
        // tc was never played, so it isn't banned by DSR
        Assert.Equal(["bf"], logic.CurrentState().StagesPicked);
        Assert.False(logic.IsStageBanned("tc"));
    }

    [Fact]
    public void UnbanAfterTurnSwitch()
    {
        var logic = NewLogic();
        logic.RpsResult(0);
        logic.StageClicked("bf");
        Assert.Equal(["bf"], logic.CurrentState().StrikedStages[0]);
        logic.StageClicked("bf");
        Assert.Empty(logic.CurrentState().StrikedStages[0]);
        Assert.Equal("|", Lists(logic.CurrentState().StrikedBy));
    }

    [Fact]
    public void NoStrikesBeforeRps()
    {
        var logic = NewLogic();
        logic.StageClicked("bf");
        logic.ConfirmClicked();
        Assert.Equal("", Lists(logic.CurrentState().StrikedStages));
        Assert.Single(logic.CurrentState().StrikedStages);
        Assert.Equal(0, logic.CurrentState().CurrStep);
    }

    [Fact]
    public void SecondRpsIgnored()
    {
        var logic = NewLogic();
        logic.RpsResult(0);
        logic.StageClicked("bf");
        // The other page's report arriving late
        logic.RpsResult(1);
        Assert.Equal(0, logic.CurrentState().CurrPlayer);
        Assert.Equal("bf|", Lists(logic.CurrentState().StrikedBy));
    }

    [Fact]
    public void TooFewStrikesLetsNextPlayerPick()
    {
        // 5 starters but only 2 strikes: 3 stages are left after striking
        var logic = NewLogic(strikeOrder: [1, 1]);
        StrikeGame1(logic, [["bf"], ["fd"]]);
        Assert.Null(logic.CurrentState().SelectedStage);
        Assert.True(logic.IsPicking());
        // Struck and counterpick stages can't be picked for game 1
        logic.StageClicked("bf");
        logic.StageClicked("kalos");
        Assert.Null(logic.CurrentState().SelectedStage);
        logic.StageClicked("ps2");
        Assert.Equal("ps2", logic.CurrentState().SelectedStage);
    }

    [Fact]
    public void NoBansSkipsToPick()
    {
        var logic = NewLogic(banCount: 0);
        StrikeGame1(logic);
        logic.MatchWinner(0);
        Assert.Equal((1, 1), (logic.CurrentState().CurrStep, logic.CurrentState().CurrPlayer));

        // Ending a gentleman's pick goes back to the loser picking too
        logic.SetGentlemans(true);
        logic.SetGentlemans(false);
        Assert.Equal((1, 1), (logic.CurrentState().CurrStep, logic.CurrentState().CurrPlayer));
    }

    [Fact]
    public void InvalidWinnerIgnored()
    {
        var logic = NewLogic();
        StrikeGame1(logic);
        Assert.False(logic.ReportWinner(2));
        Assert.Equal(0, logic.CurrentState().CurrGame);
        Assert.False(logic.ReportWinner(-1));
        Assert.Equal(0, logic.CurrentState().CurrGame);
    }

    [Fact]
    public void TeamsConfirmWinner()
    {
        var logic = NewLogic();
        StrikeGame1(logic);
        Assert.False(logic.ReportWinner(0, team: 1));
        Assert.Equal(new StageStrikeLogic.Pending(0, 1), logic.PendingWinner);
        Assert.Equal("""{"winner":0,"team":1}""", State.Get("score.1.stage_strike.pendingWinner")!.ToJsonString());
        Assert.True(logic.ReportWinner(0, team: 2));
        Assert.Equal("tc|", Lists(logic.CurrentState().StagesWon));
    }

    [Fact]
    public void UndoRedoByTeam()
    {
        var logic = NewLogic();
        logic.Actor = 1;
        logic.RpsResult(0);
        Assert.True(logic.CanUndo(1));
        Assert.False(logic.CanUndo(2));
        logic.Undo();
        Assert.Equal(-1, logic.CurrentState().CurrPlayer);
        Assert.True(logic.CanRedo(1));
        var exported = State.Get("score.1.stage_strike")!;
        Assert.Equal(1, (int?)exported["nextActor"]);
        Assert.True((bool?)exported["canRedo"]);
        logic.Redo();
        Assert.Equal(0, logic.CurrentState().CurrPlayer);
    }

    [Fact]
    public void ExportsTheStateAsPython()
    {
        State.Set("game.stages.tc", new JsonObject { ["name"] = "Town" });
        var logic = NewLogic();
        StrikeGame1(logic);
        var exported = State.Get("score.1.stage_strike")!.AsObject();
        Assert.Equal(["currGame", "currPlayer", "currStep", "strikedStages", "strikedBy", "stagesWon", "stagesPicked",
            "selectedStage", "selectedStageData", "lastWinner", "gentlemans", "characterSelect", "characterLock",
            "pendingWinner", "lastActor", "nextActor", "canUndo", "canRedo"], exported.Select(p => p.Key));
        Assert.Equal("""[["bf"],["fd","sv"],["ps2"],[]]""", exported["strikedStages"]!.ToJsonString());
        Assert.Equal("""{"name":"Town"}""", exported["selectedStageData"]!.ToJsonString());
        Assert.Equal("""{"active":false,"game":null,"submitted":{"1":false,"2":false}}""", exported["characterSelect"]!.ToJsonString());
        Assert.Equal("""{"score":[0,0],"locked":{"1":false,"2":false}}""", exported["characterLock"]!.ToJsonString());
    }

    void SetScore(int team1, int team2)
    {
        State.Set("score.1.team.1.score", team1);
        State.Set("score.1.team.2.score", team2);
    }

    static JsonObject Pick1 => JsonNode.Parse("""{"1": {"1": [["Mario", 0]]}}""")!.AsObject();
    static JsonObject Pick2 => JsonNode.Parse("""{"2": {"1": [["Fox", 2]]}}""")!.AsObject();

    static void AssertReady(Dictionary<int, JsonNode?>? ready)
    {
        Assert.NotNull(ready);
        Assert.Equal([1, 2], ready.Keys.Order());
        Assert.Equal(Pick1["1"]!.ToJsonString(), ready[1]!.ToJsonString());
        Assert.Equal(Pick2["2"]!.ToJsonString(), ready[2]!.ToJsonString());
    }

    [Fact]
    public void CharacterSelectOncePerScore()
    {
        var logic = NewLogic();
        SetScore(0, 0);
        Assert.Equal("""{"1":false,"2":false}""", logic.CharacterLockState(logic.CurrentScore())["locked"]!.ToJsonString());

        // Team 1 picks: locked for this score, waiting for team 2
        Assert.Equal((true, null), logic.SelectCharacters(Pick1, team: 1));
        Assert.True(logic.CharactersLocked([0, 0], 1));
        Assert.False(logic.CharactersLocked([0, 0], 2));
        Assert.Equal((false, null), logic.SelectCharacters(Pick1, team: 1));
        Assert.Equal("""{"1":true,"2":false}""", State.Get("score.1.stage_strike.characterLock.locked")!.ToJsonString());

        // Team 2 picks: both teams' picks are ready together
        var (accepted, ready) = logic.SelectCharacters(Pick2, team: 2);
        Assert.True(accepted);
        AssertReady(ready);
        Assert.Equal((false, null), logic.SelectCharacters(Pick2, team: 2));

        // The next game unlocks both teams
        SetScore(1, 0);
        Assert.False(logic.CharactersLocked(logic.CurrentScore(), 1));
        Assert.Equal((true, null), logic.SelectCharacters(Pick1, team: 1));
    }

    [Fact]
    public void CharacterSelectBothTeams()
    {
        var logic = NewLogic();
        SetScore(0, 0);
        JsonObject Both() => new() { ["1"] = Pick1["1"]!.DeepClone(), ["2"] = Pick2["2"]!.DeepClone() };
        var (accepted, ready) = logic.SelectCharacters(Both());
        Assert.True(accepted);
        AssertReady(ready);
        // A page for both teams locks both, and a team's page too
        Assert.Equal((false, null), logic.SelectCharacters(Both()));
        Assert.Equal((false, null), logic.SelectCharacters(Pick1, team: 1));
    }

    [Fact]
    public void CharacterSelectDropsPicksFromEarlierScore()
    {
        var logic = NewLogic();
        SetScore(0, 0);
        logic.SelectCharacters(Pick1, team: 1);
        // The game ended before team 2 picked: team 1's old pick isn't used
        SetScore(0, 1);
        var (accepted, ready) = logic.SelectCharacters(Pick2, team: 2);
        Assert.True(accepted);
        Assert.Null(ready);
        Assert.Null(logic.CharacterSelect!.Teams[1]);
        Assert.Equal(Pick2["2"]!.ToJsonString(), logic.CharacterSelect.Teams[2]!.ToJsonString());
    }

    [Fact]
    public void MissingScoreboardIsIgnored()
    {
        var logic = new StageStrikeLogic(State, 2, n => n == 1 ? _report : null);
        logic.SetRuleset(new StageRuleset { NeutralStages = [new() { ["codename"] = "bf" }], StrikeOrder = [] });
        logic.RpsResult(0);
        Assert.Equal(0, (int?)State.Get("score.2.stage_strike.currPlayer"));
        Assert.Empty(_report.Games);
    }
}

// BadWordFilter.py and PronounHelper.py
public sealed class BadWordAndPronounTests : HelpersFixture
{
    [Fact]
    public void CensorsBadWords()
    {
        var (locale, _) = Repo.Load(Dir);
        File.WriteAllText(Full("user_data/badword_whitelist.txt"), "Dipshit\n");
        File.WriteAllText(Full("user_data/badword_blacklist.txt"), "zorp\n");
        Directory.CreateDirectory(Full("assets/ngword"));
        foreach (var file in Directory.GetFiles(Path.Combine(Repo.Root, "assets", "ngword")))
            File.Copy(file, Full($"assets/ngword/{Path.GetFileName(file)}"));
        var filter = new BadWordFilter(Dir.Path, Settings, locale);
        filter.Load();

        Assert.Contains("en", filter.Patterns.Keys);
        Assert.Contains("en-americas", filter.Languages("US"));
        Assert.Equal("Big *** Energy", filter.CensorString("Big Shit Energy"));
        // Leetspeak and accents
        Assert.Equal("*** ***", filter.CensorString("sh1t shít"));
        Assert.Equal("a_***.b", filter.CensorString("a_shit.b"));
        Assert.Equal("Classic", filter.CensorString("Classic"));
        // The user's lists
        Assert.Equal("dipshit ***", filter.CensorString("dipshit Zorp"));

        var player = new JsonObject { ["name"] = "shit", ["team"] = new JsonObject { ["name"] = "ok shit" }, ["seed"] = 1 };
        filter.Censor(player);
        Assert.Equal("""{"name":"***","team":{"name":"ok ***"},"seed":1}""", player.ToJsonString());

        Settings.Set(BadWordFilter.Setting, false);
        Assert.Equal("shit", filter.Censor("shit"));
    }

    [Fact]
    public void PronounList()
    {
        Assert.Equal(["he/him", "x"], Pronouns.Normalize([" he/him ", "", null, "x", "he/him"]));
        File.WriteAllText(Full(Pronouns.File), "she/her\n custom \n");
        var pronouns = new Pronouns(Dir.Path, Settings);
        var changes = 0;
        pronouns.Changed += () => changes++;
        // The defaults are added the first time, after the user's own
        Assert.Equal(["she/her", "custom", "he/him", "they/them"], pronouns.List.Take(4));
        Assert.True(Settings.Get(Pronouns.DefaultsAddedSetting, false));

        pronouns.Save(["a/b"]);
        pronouns.Add("c/d ");
        pronouns.Add("a/b");
        Assert.Equal("a/b\nc/d\n", File.ReadAllText(Full(Pronouns.File)));
        Assert.Equal(3, changes);

        // Removed defaults stay removed
        Assert.Equal(["a/b", "c/d"], new Pronouns(Dir.Path, Settings).List);
    }
}
