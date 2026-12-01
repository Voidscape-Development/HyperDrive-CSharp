using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Helpers;
using HyperDrive.Core.Tournament;

namespace HyperDrive.Tests;

/// <summary>What the commentary dashboard gets for the players of a set that isn't on a scoreboard
/// (test_commentary_preview.py): custom data and avatar, and stats only for 1v1 sets, cached.</summary>
public sealed class CommentaryPreviewTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly ProgramStandIn _program = new();
    readonly StateManager _state;
    readonly FakeProvider _provider;
    readonly Scheduler _scheduler = new();
    TournamentDataProvider? _current;
    readonly CommentaryPreview _preview;

    static readonly JsonObject Azure = JsonNode.Parse("""{"gamerTag":"Azure","prefix":"HD","id":[11,111]}""")!.AsObject();
    // As in the stream queue
    static readonly JsonObject Marlowe = JsonNode.Parse("""{"name":"Marlowe","team":"","id":[22,222]}""")!.AsObject();

    public CommentaryPreviewTests()
    {
        var settings = new SettingsManager(Path.Combine(_dir.Path, "user_data", "settings.json"));
        settings.Load();
        _state = new StateManager(_dir.Path, settings) { SaveDebounce = TimeSpan.Zero };
        var media = new MediaHelper(_dir.Path);
        var export = new DynamicExport(media, new SponsorHelper(media, _state), settings, _state, _scheduler);
        _provider = new FakeProvider("https://www.start.gg/tournament/t/event/e", _program) { Stats = true };
        _provider.LastSetsAnswer = [JsonNode.Parse("""{"round_name":"Winners Round 1","player1_score":2,"player2_score":0}""")];
        _provider.HistorySetsAnswer = [JsonNode.Parse("""
            {"placement":3,"seed":8,"bracket_type":"DOUBLE_ELIMINATION","tournament_name":"Big House","event_date":1700000000}
            """)];
        _preview = new CommentaryPreview(() => _current, _state, media, export);

        var custom = Path.Combine(_dir.Path, "user_data", "custom_player_export");
        Directory.CreateDirectory(Path.Combine(custom, "Azure"));
        File.WriteAllText(Path.Combine(custom, "Azure", "bio.txt"), "Two-time champion\n");
        Directory.CreateDirectory(Path.Combine(custom, "Marlowe"));
        File.WriteAllText(Path.Combine(custom, "Marlowe", "stats.json"), """{"wins": 12}""");
    }

    public void Dispose()
    {
        _scheduler.Dispose();
        _program.Dispose();
        _dir.Dispose();
    }

    static JsonArray Teams(params JsonNode?[][] teams) => [.. teams.Select(t => (JsonNode)new JsonArray([.. t.Select(p => p?.DeepClone())]))];
    int Calls() => _provider.Calls.Count;

    [Fact]
    public void WithoutAProvider()
    {
        var result = _preview.Preview(Teams([Azure], [Marlowe]));
        Assert.False((bool)result["stats"]!);
        Assert.Null(result["recent_sets"]);
        Assert.Equal("""{"bio":"Two-time champion"}""", result["teams"]![0]![0]!["custom"]!.ToJsonString());
        Assert.Equal("""{"stats":{"wins":12}}""", result["teams"]![1]![0]!["custom"]!.ToJsonString());
        Assert.False(result["teams"]![0]![0]!.AsObject().ContainsKey("last_sets"));
    }

    [Fact]
    public void Stats()
    {
        _current = _provider;
        _state.Set("provider_videogame.id", 1386);
        var result = _preview.Preview(Teams([Azure], [Marlowe]));
        Assert.True((bool)result["stats"]!);
        Assert.Equal("""[{"winner":1}]""", result["recent_sets"]!.ToJsonString());
        var azure = result["teams"]![0]![0]!;
        Assert.Equal("Winners Round 1", (string?)azure["last_sets"]![0]!["round_name"]);
        Assert.Equal(2, Json.Number(azure["last_sets"]![0]!["player_score"]));
        Assert.Equal(3, Json.Number(azure["history_sets"]![0]!["placement"]));
        Assert.Equal("2023", (string?)azure["history_sets"]![0]!["event_date_year"]);
        // Seeded 8th, came 3rd: placement rounds above the seed
        Assert.True(Json.Number(azure["history_sets"]![0]!["spr"]) > 0);
        Assert.Equal(5, Calls());

        // Asked again (another commentator's page): from the cache
        _preview.Preview(Teams([Azure], [Marlowe]));
        Assert.Equal(5, Calls());
    }

    [Fact]
    public void DoublesAndMissingIds()
    {
        _current = _provider;
        // No stats for teams of two, like on the scoreboard
        var result = _preview.Preview(Teams([Azure, Marlowe], [Marlowe, Azure]));
        Assert.False((bool)result["stats"]!);
        Assert.Equal(2, result["teams"]![0]!.AsArray().Count);
        Assert.Equal(0, Calls());

        // A player without an id (e.g. a custom set): their own stats only
        result = _preview.Preview(Teams([Azure], [new JsonObject { ["gamerTag"] = "Guest" }]));
        Assert.True((bool)result["stats"]!);
        Assert.Null(result["recent_sets"]);
        Assert.False(result["teams"]![1]![0]!.AsObject().ContainsKey("last_sets"));
        Assert.Contains(_provider.Calls, c => c.What == "last sets");

        // Not a provider with stats
        _provider.Stats = false;
        Assert.False((bool)_preview.Preview(Teams([Azure], [Marlowe]))["stats"]!);

        // Garbage in
        Assert.Equal("[]", _preview.Preview(null)["teams"]!.ToJsonString());
        Assert.Equal("[[],[]]", _preview.Preview(JsonNode.Parse("""[["x"], null]"""))["teams"]!.ToJsonString());
    }
}
