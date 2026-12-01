using System.Net;
using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Players;
using Microsoft.Data.Sqlite;

namespace HyperDrive.Tests;

/// <summary>test_player_db_seeds.py, test_player_db_threads.py and the player database parts of
/// test_socials.py.</summary>
public sealed class PlayerDbTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly SettingsManager _settings;
    readonly PlayerDb _db;

    public PlayerDbTests()
    {
        _settings = new SettingsManager(Path.Combine(_dir.Path, "user_data", "settings.json"));
        _settings.Load();
        _db = new PlayerDb(_dir.Path, _settings);
    }

    public void Dispose() => _dir.Dispose();

    static JsonObject P(string json) => JsonNode.Parse(json)!.AsObject();
    string UserData(string name) => Path.Combine(_dir.Path, "user_data", name);

    SqliteConnection Sql()
    {
        var connection = new SqliteConnection($"Data Source={_db.Path};Pooling=False");
        connection.Open();
        return connection;
    }

    void Exec(string sql)
    {
        using var connection = Sql();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    List<string> Query(string sql)
    {
        using var connection = Sql();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "NULL" : reader.GetValue(i).ToString())));
        return rows;
    }

    [Fact]
    public void MigratesFromLegacyJsonAndExportsAndImports()
    {
        File.WriteAllText(UserData("local_players.json"), """
            [{"prefix": "TSM", "gamerTag": "Bob", "mains": {"ssbu": [["Link", 0, ""]]}},
             {"prefix": "", "gamerTag": "Alice", "twitter": "alice"},
             {"gamerTag": "Carol", "mains": "{\"ssbu\": [[\"Peach\", 1]]}"}, 5]
            """);
        _db.LoadDB();
        Assert.Equal(["TSM Bob", "Alice", "Carol"], _db.Snapshot().Keys);
        Assert.Equal("""{"ssbu":[["Peach",1]]}""", _db.GetPlayer("Carol")!["mains"]!.ToJsonString());
        // Unset fields stay missing
        Assert.False(_db.GetPlayer("Alice")!.ContainsKey("mains"));
        Assert.Equal(3, _db.ReadDB().Count);
        // The JSON file is kept as a backup and not imported again
        Assert.False(File.Exists(UserData("local_players.json")));
        Assert.True(File.Exists(UserData("local_players.json.bak")));
        var again = new PlayerDb(_dir.Path, _settings);
        again.LoadDB();
        Assert.Equal(3, again.Count);

        var export = Path.Combine(_dir.Path, "export.json");
        _db.ExportJSON(export);
        var exported = JsonNode.Parse(File.ReadAllText(export))!.AsArray();
        Assert.Equal(["Bob", "Alice", "Carol"], exported.Select(p => (string)p!["gamerTag"]!));
        _db.DeletePlayers(["Alice", "Carol"]);
        Assert.Single(_db.ReadDB());
        Assert.Equal(3, _db.ImportJSON(export));
        Assert.Equal(["TSM Bob", "Alice", "Carol"], _db.Snapshot().Keys);
        Assert.Equal("alice", (string?)_db.GetPlayer("Alice")!["twitter"]);
    }

    [Fact]
    public void MigratesFromLegacyCsv()
    {
        File.WriteAllText(UserData("local_players.csv"),
            "prefix,gamerTag,name,mains\r\nTSM,Bob,'Bob, B','{\"ssbu\": [[\"Link\", 0]]}'\r\n\r\n,Al,'It''s Al',\nTSM,Bob,dup,{}\n");
        _db.LoadDB();
        Assert.Equal(["TSM Bob", "Al"], _db.Snapshot().Keys);
        var bob = _db.GetPlayer("TSM Bob")!;
        Assert.Equal("Bob, B", (string?)bob["name"]);
        Assert.Equal("""{"ssbu":[["Link",0]]}""", bob["mains"]!.ToJsonString());
        Assert.Equal("It's Al", (string?)_db.GetPlayer("Al")!["name"]);
        Assert.Equal("{}", _db.GetPlayer("Al")!["mains"]!.ToJsonString());
        Assert.True(File.Exists(UserData("local_players.csv.bak")));
        Assert.Equal(2, _db.ReadDB().Count);
    }

    [Fact]
    public void ReloadsAfterAnExternalEdit()
    {
        _db.AddPlayers([P("""{"prefix":"","gamerTag":"Dan","seed":3}"""), P("""{"prefix":"","gamerTag":"Erin"}""")]);
        var updates = 0;
        _db.DbUpdated += () => updates++;

        // Edited straight in the database, as the Python admin page did
        Exec("""
            UPDATE players SET name = 'Dan D', prefix = 'C9', tag = 'C9 Dan' WHERE tag = 'Dan';
            DELETE FROM players WHERE tag = 'Erin';
            INSERT INTO players (tag, prefix, "gamerTag", twitter) VALUES ('Finn', '', 'Finn', 'finn');
            """);
        _db.ReloadDB();
        Assert.Equal(1, updates);
        Assert.Equal(["C9 Dan", "Finn"], _db.Snapshot().Keys.Order());
        Assert.Equal("Dan D", (string?)_db.GetPlayer("C9 Dan")!["name"]);
        Assert.Equal("finn", (string?)_db.GetPlayer("Finn")!["twitter"]);

        // Fields that aren't saved survive a reload of the same player
        _db.AddPlayers([P("""{"prefix":"C9","gamerTag":"Dan","seed":9}""")]);
        Exec("UPDATE players SET twitter = 'dan' WHERE tag = 'C9 Dan'");
        _db.ReloadDB();
        Assert.Equal("dan", (string?)_db.GetPlayer("C9 Dan")!["twitter"]);
        Assert.Equal(9, (int?)_db.GetPlayer("C9 Dan")!["seed"]);
    }

    [Fact]
    public void UpdatesPlayers()
    {
        _db.AddPlayers([P("""{"prefix":"TSM","gamerTag":"Bob","name":"Bob B","mains":{"ssbu":[["Link",0,""]]},"seed":4}"""),
            P("""{"prefix":"","gamerTag":"Alice"}""")]);

        Assert.Equal("Eve", _db.UpdatePlayer(null, P("""{"prefix":" ","gamerTag":" Eve ","name":"Eve E"}""")));
        Assert.Equal("Eve", (string?)_db.GetPlayer("Eve")!["gamerTag"]);

        // Empty tags and tags of other players are refused
        Assert.Null(_db.UpdatePlayer(null, P("""{"prefix":"","gamerTag":""}""")));
        Assert.Null(_db.UpdatePlayer("Eve", P("""{"prefix":"","gamerTag":"Alice"}""")));
        Assert.True(_db.HasPlayer("Eve"));

        // Renaming keeps what the editor doesn't show, and drops the old entry
        Assert.Equal("G2 Bob", _db.UpdatePlayer("TSM Bob", P("""{"prefix":"G2","gamerTag":"Bob","name":"Bobby"}""")));
        Assert.False(_db.HasPlayer("TSM Bob"));
        var bob = _db.GetPlayer("G2 Bob")!;
        Assert.Equal("Bobby", (string?)bob["name"]);
        Assert.Equal("""{"ssbu":[["Link",0,""]]}""", bob["mains"]!.ToJsonString());
        Assert.Equal(4, (int?)bob["seed"]);

        Assert.Equal("G2 Bob", _db.UpdatePlayer("G2 Bob", P("""{"prefix":"G2","gamerTag":"Bob","twitter":"bob"}""")));
        var saved = _db.ReadDB();
        Assert.False(saved.ContainsKey("TSM Bob"));
        Assert.Equal("bob", (string?)saved["G2 Bob"]["twitter"]);
        // Imported seeds aren't saved with the players
        Assert.False(saved["G2 Bob"].ContainsKey("seed"));

        _db.DeletePlayers(["Alice", "Eve", "Nobody"]);
        Assert.Equal(["G2 Bob"], _db.Snapshot().Keys);
        Assert.Single(_db.ReadDB());
        _db.DeletePlayer("G2 Bob");
        Assert.Empty(_db.ReadDB());
    }

    [Fact]
    public async Task AddsPlayersFromThreads()
    {
        var adders = Enumerable.Range(0, 4).Select(t => Task.Run(() =>
        {
            for (var batch = 0; batch < 8; batch++)
                _db.AddPlayers(Enumerable.Range(0, 25).Select(i => P($$$"""{"gamerTag":"p{{{t}}}_{{{batch}}}_{{{i}}}","mains":{"ssbu":[["mario"]]}}""")));
        }));
        // What the UI and the web server do meanwhile
        var reader = Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                _db.Snapshot();
                _db.GetPlayer("p0_0_0");
                _db.GetPlayerFromTag("P1_0_0");
            }
        });
        await Task.WhenAll([.. adders, reader]).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(4 * 8 * 25, _db.Count);
        // Every player reached the file, whichever thread saved last
        Assert.Equal(4 * 8 * 25, _db.ReadDB().Count);
        Assert.Equal("p1_0_0", (string?)_db.GetPlayerFromTag("P1_0_0")!["gamerTag"]);
        Assert.Equal("""{"ssbu":[["mario",0]]}""", _db.GetPlayer("p0_0_0")!["mains"]!.ToJsonString());

        // Copies: changing one doesn't change the DB's
        _db.GetPlayer("p0_0_0")!["gamerTag"] = "changed";
        Assert.Equal("p0_0_0", (string?)_db.GetPlayer("p0_0_0")!["gamerTag"]);
    }

    [Fact]
    public void KeysPlayersByTheirTag()
    {
        // Spaces around the prefix or the tag don't make another player
        _db.AddPlayers([P("""{"prefix":" TSM ","gamerTag":" Tweek ","name":"Gavin"}""")]);
        Assert.Equal(["TSM Tweek"], _db.Snapshot().Keys);
        Assert.NotNull(_db.GetPlayer(PlayerDb.GetTag(P("""{"prefix":"TSM","gamerTag":"Tweek"}"""))));
        _db.AddPlayers([P("""{"prefix":"TSM","gamerTag":"Tweek","pronoun":"he/him"}""")]);
        Assert.Equal(["TSM Tweek"], _db.Snapshot().Keys);
        Assert.Equal("he/him", (string?)_db.GetPlayer("TSM Tweek")!["pronoun"]);
        Assert.Equal(["TSM Tweek"], _db.ReadDB().Keys);
        Assert.Equal(["TSM Tweek|TSM|Tweek"], Query("SELECT tag, prefix, \"gamerTag\" FROM players"));

        // No tag at all: not added
        _db.AddPlayers([P("""{"prefix":null,"gamerTag":null}"""), P("""{"gamerTag":" "}"""), null]);
        Assert.Equal(["TSM Tweek"], _db.Snapshot().Keys);
    }

    [Fact]
    public void KeepsTheMainsOfEachGame()
    {
        _db.AddPlayers([P("""{"gamerTag":"Leo","mains":{"ssbu":[["joker",2]],"sf6":[["ken",1]]}}""")]);
        // Mains from the provider come without skins: the saved ones are kept
        _db.AddPlayers([P("""{"gamerTag":"Leo","mains":{"ssbu":[["joker"],["byleth"]],"sf6":[["ken"]]}}""")]);
        Assert.Equal("""{"ssbu":[["joker",2],["byleth",0]],"sf6":[["ken",1]]}""", _db.GetPlayer("Leo")!["mains"]!.ToJsonString());
        // A game not in the update keeps what it had
        _db.AddPlayers([P("""{"gamerTag":"Leo","mains":{"sf6":[["ryu"]]}}""")]);
        Assert.Equal("""{"ssbu":[["joker",2],["byleth",0]],"sf6":[["ryu",0]]}""", _db.GetPlayer("Leo")!["mains"]!.ToJsonString());

        // Overwriting replaces the player, but keeps the mains of other games
        _db.AddPlayers([P("""{"gamerTag":"Leo","name":"L","mains":{"sf6":[["guile",3]]}}""")], overwrite: true);
        var leo = _db.GetPlayer("Leo")!;
        Assert.Equal("""{"ssbu":[["joker",2],["byleth",0]],"sf6":[["guile",3]]}""", leo["mains"]!.ToJsonString());
        Assert.Equal("L", (string?)leo["name"]);
    }

    [Fact]
    public void AddsColumnsToAnOldDatabase()
    {
        // A database made before the socials column
        Exec("""
            CREATE TABLE players (id INTEGER PRIMARY KEY, tag VARCHAR UNIQUE, prefix VARCHAR,
             "gamerTag" VARCHAR, name VARCHAR, twitter VARCHAR, country_code VARCHAR,
             state_code VARCHAR, mains JSON, pronoun VARCHAR, custom_textbox VARCHAR);
            INSERT INTO players (tag, prefix, "gamerTag", twitter) VALUES ('Beast', '', 'Beast', 'beast');
            """);
        var players = _db.ReadDB();
        Assert.Equal("beast", (string?)players["Beast"]["twitter"]);
        Assert.Equal("""{"twitter":"beast"}""", players["Beast"]["socials"]!.ToJsonString());
        Assert.Contains("socials|JSON", Query("SELECT name, type FROM pragma_table_info('players')"));
    }

    [Fact]
    public void SavesAndMergesSocials()
    {
        _db.AddPlayers([P("""{"gamerTag":"Beast","twitter":"beast","socials":{"instagram":"beast.ig"}}""")], overwrite: true);
        Assert.Equal("""{"twitter":"beast","instagram":"beast.ig"}""", _db.ReadDB()["Beast"]["socials"]!.ToJsonString());

        // start.gg data adds Twitch and changes Twitter, the Instagram typed in by hand stays
        _db.AddPlayers([P("""{"gamerTag":"Beast","twitter":"beast2","socials":{"twitter":"beast2","twitch":"beasttv"}}""")]);
        var saved = _db.ReadDB()["Beast"];
        Assert.Equal("beast2", (string?)saved["twitter"]);
        Assert.Equal("""{"twitter":"beast2","twitch":"beasttv","instagram":"beast.ig"}""", saved["socials"]!.ToJsonString());

        // A mains-only update leaves them alone
        _db.AddPlayers([P("""{"gamerTag":"Beast","mains":{}}""")]);
        Assert.Equal("beasttv", (string?)_db.ReadDB()["Beast"]["socials"]!["twitch"]);

        // With disable_overwrite, the DB's values win but new platforms are added
        _settings.Set("general.disable_overwrite", true);
        _db.AddPlayers([P("""{"gamerTag":"Beast","socials":{"twitch":"other","youtube":"yt"}}""")]);
        _settings.Unset("general.disable_overwrite");
        var socials = _db.ReadDB()["Beast"]["socials"]!;
        Assert.Equal("beasttv", (string?)socials["twitch"]);
        Assert.Equal("yt", (string?)socials["youtube"]);

        // The editor saves the whole set, removing one
        Assert.Equal("Beast", _db.UpdatePlayer("Beast", P("""{"gamerTag":"Beast","twitter":"beast2","socials":{"twitter":"beast2"}}""")));
        Assert.Equal("""{"twitter":"beast2"}""", _db.ReadDB()["Beast"]["socials"]!.ToJsonString());
    }

    /// <summary>A database as Python's SQLModel makes it (the SQL is what SQLAlchemy wrote to
    /// sqlite_master for PlayerDBModels.Player) is read and written unchanged.</summary>
    [Fact]
    public void ReadsAndWritesPythonsDatabase()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_db.Path)!);
        Exec("""
            CREATE TABLE players (
            	id INTEGER NOT NULL,
            	tag VARCHAR NOT NULL,
            	prefix VARCHAR,
            	"gamerTag" VARCHAR NOT NULL,
            	name VARCHAR,
            	twitter VARCHAR,
            	socials JSON,
            	country_code VARCHAR,
            	state_code VARCHAR,
            	mains JSON,
            	pronoun VARCHAR,
            	custom_textbox VARCHAR,
            	PRIMARY KEY (id)
            );
            CREATE UNIQUE INDEX ix_players_tag ON players (tag);
            INSERT INTO players VALUES (1, 'A B', 'A', 'B', NULL, 'x', '{"twitter": "x", "\u00e9": "\u00fc"}', 'US', NULL, '{"ssbu": [["mario", 1, ""]]}', NULL, NULL);
            INSERT INTO players VALUES (2, 'C', '', 'C', 'Cee', NULL, 'null', NULL, NULL, '{"a": [1.0, 2, "\u00e7\ud83d\ude00"]}', NULL, NULL);
            """);
        var before = Query("SELECT * FROM players ORDER BY id");

        _db.LoadDB();
        var ab = _db.GetPlayer("A B")!;
        Assert.Equal("""{"prefix":"A","gamerTag":"B","twitter":"x","socials":{"twitter":"x","é":"ü"},"country_code":"US","mains":{"ssbu":[["mario",1,""]]}}""",
            ab.ToJsonString(Json.Options));
        var c = _db.GetPlayer("C")!;
        Assert.False(c.ContainsKey("socials"));
        Assert.Equal("ç😀", (string?)c["mains"]!["a"]![2]);
        // Nothing changed: nothing rewritten, and written back as Python writes it
        Assert.Equal(before, Query("SELECT * FROM players ORDER BY id"));

        _db.AddPlayers([P("""{"prefix":"","gamerTag":"D","name":"Dé","mains":{"x":[["y",1.5]]},"socials":{"twitch":"d"}}""")]);
        _db.UpdatePlayer("C", P("""{"prefix":"","gamerTag":"C","pronoun":"she/her"}"""));
        Assert.Equal([
            before[0],
            """2|C||C|Cee|NULL|null|NULL|NULL|{"a": [1.0, 2, "\u00e7\ud83d\ude00"]}|she/her|NULL""",
            """3|D||D|Dé||{"twitch": "d"}|NULL|NULL|{"x": [["y", 1.5]]}|NULL|NULL""",
        ], Query("SELECT * FROM players ORDER BY id"));
    }

    /// <summary>A new database gets the table and index SQLModel makes.</summary>
    [Fact]
    public void CreatesPythonsTable()
    {
        _db.ReadDB();
        Assert.Equal([
            "0|id|INTEGER|1|NULL|1", "1|tag|VARCHAR|1|NULL|0", "2|prefix|VARCHAR|0|NULL|0", "3|gamerTag|VARCHAR|1|NULL|0",
            "4|name|VARCHAR|0|NULL|0", "5|twitter|VARCHAR|0|NULL|0", "6|socials|JSON|0|NULL|0", "7|country_code|VARCHAR|0|NULL|0",
            "8|state_code|VARCHAR|0|NULL|0", "9|mains|JSON|0|NULL|0", "10|pronoun|VARCHAR|0|NULL|0", "11|custom_textbox|VARCHAR|0|NULL|0",
        ], Query("PRAGMA table_info(players)"));
        Assert.Equal(["ix_players_tag|1"], Query("SELECT name, \"unique\" FROM pragma_index_list('players') WHERE origin = 'c'"));
        Assert.Equal(["tag"], Query("SELECT name FROM pragma_index_info('ix_players_tag')"));
    }

    [Fact]
    public void WritesJsonAsPython()
    {
        Assert.Equal("""{"a": [1, 1.0, 1.5, true, null, "\u00e9\ud83d\ude00\"\\\n\u007f"]}""",
            PlayerDb.PyJson(JsonNode.Parse("""{"a":[1,1.0,1.5,true,null,"é😀\"\\\n\u007f"]}""")));
        Assert.Equal("{}", PlayerDb.PyJson(new JsonObject()));
        Assert.Equal("null", PlayerDb.PyJson(null));
    }
}

/// <summary>The player database editor at /admin.</summary>
public class PlayerAdminTests
{
    static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Select(f => KeyValuePair.Create(f.Key, f.Value)));

    [Fact]
    public async Task ListsSearchesSortsAndPages()
    {
        await using var f = await ServerFixture.Start();
        f.Players.AddPlayers(Enumerable.Range(0, 60).Select(i => (JsonObject?)new JsonObject { ["gamerTag"] = $"p{i:00}", ["name"] = $"N{59 - i:00}" })
            .Append(JsonNode.Parse("""{"prefix":"TSM","gamerTag":"Leffen","name":"William","twitter":"TSM_Leffen","socials":{"twitch":"leffen"},"country_code":"SE"}""")!.AsObject()));

        var page = await f.Http.GetStringAsync("/admin");
        Assert.Contains("61 players", page);
        Assert.Contains("Page 1 of 2", page);
        Assert.Contains(">p00</a>", page);
        Assert.DoesNotContain(">p55</a>", page);
        Assert.Equal(page, await f.Http.GetStringAsync("/admin/"));

        page = await f.Http.GetStringAsync("/admin/?page=2");
        Assert.Contains(">p55</a>", page);
        Assert.Contains("TSM Leffen", page);

        page = await f.Http.GetStringAsync("/admin/?search=tsm_leff");
        Assert.Contains("1 players", page);
        Assert.Contains("<td>twitter: TSM_Leffen, twitch: leffen</td>", page);
        Assert.Contains("<td>SE</td>", page);

        page = await f.Http.GetStringAsync("/admin/?sort=name&desc=1");
        Assert.True(page.IndexOf(">p59<", StringComparison.Ordinal) < 0);
        Assert.True(page.IndexOf("William", StringComparison.Ordinal) < page.IndexOf("N59", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.NotFound, (await f.Http.GetAsync("/admin/nope")).StatusCode);
    }

    [Fact]
    public async Task CreatesEditsAndDeletes()
    {
        await using var f = await ServerFixture.Start();
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = f.Http.BaseAddress };

        Assert.Contains("name=\"gamerTag\"", await http.GetStringAsync("/admin/edit"));
        var created = await http.PostAsync("/admin/edit", Form(("prefix", " TSM "), ("gamerTag", "Leffen"), ("twitter", "leffen"),
            ("socials", """{"twitch": "leffentv"}"""), ("mains", """{"ssbu": [["fox", 0]]}"""), ("name", "")));
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        var leffen = f.Players.GetPlayer("TSM Leffen")!;
        Assert.Equal("""{"twitter":"leffen","twitch":"leffentv"}""", leffen["socials"]!.ToJsonString());
        Assert.False(leffen.ContainsKey("name"));
        Assert.Equal("TSM Leffen", f.Players.ReadDB().Keys.Single());

        var form = await http.GetStringAsync("/admin/edit?tag=TSM%20Leffen");
        Assert.Contains("value=\"leffen\"", form);
        Assert.Contains("&quot;fox&quot;", form);

        // Renamed: the tag follows prefix and gamerTag
        f.Players.AddPlayers([new JsonObject { ["gamerTag"] = "Other", ["seed"] = 1 }]);
        await http.PostAsync("/admin/edit?tag=TSM%20Leffen", Form(("prefix", ""), ("gamerTag", "Leffen"), ("twitter", "leffen"),
            ("socials", """{"twitch": "leffentv"}"""), ("country_code", "SE")));
        Assert.Equal(["Leffen", "Other"], f.Players.ReadDB().Keys.Order());
        Assert.Equal("SE", (string?)f.Players.GetPlayer("Leffen")!["country_code"]);
        Assert.Equal(1, (int?)f.Players.GetPlayer("Other")!["seed"]);

        // Refused: a tag already used, no tag, JSON that isn't an object, a post from another site
        var taken = await http.PostAsync("/admin/edit?tag=Leffen", Form(("gamerTag", "Other")));
        Assert.Equal(HttpStatusCode.BadRequest, taken.StatusCode);
        Assert.Contains("Other is already in the database", await taken.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync("/admin/edit", Form(("gamerTag", " ")))).StatusCode);
        var badJson = await http.PostAsync("/admin/edit", Form(("gamerTag", "X"), ("mains", "[1]")));
        Assert.Contains("mains must be a JSON object", await badJson.Content.ReadAsStringAsync());
        Assert.False(f.Players.HasPlayer("X"));
        var forged = new HttpRequestMessage(HttpMethod.Post, "/admin/delete?tag=Leffen");
        forged.Headers.Add("Origin", "http://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(forged)).StatusCode);

        Assert.Equal(HttpStatusCode.Redirect, (await http.PostAsync("/admin/delete?tag=Leffen", null)).StatusCode);
        Assert.Equal(["Other"], f.Players.ReadDB().Keys);
        Assert.False(f.Players.HasPlayer("Leffen"));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/admin/edit?tag=Leffen")).StatusCode);
    }
}
