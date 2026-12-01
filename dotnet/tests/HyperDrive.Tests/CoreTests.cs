using System.Text.Json.Nodes;
using HyperDrive.Core;
using static HyperDrive.Core.StateDiff;

namespace HyperDrive.Tests;

/// <summary>A folder deleted after the test.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("hyperdrive-").FullName;
    public void Dispose() => Directory.Delete(Path, true);
}

public class JsonTests
{
    static JsonNode? P(string json) => JsonNode.Parse(json);

    [Theory]
    [InlineData("1", "1"), InlineData("\"a\"", "\"a\""), InlineData("null", "null"), InlineData("1.5", "1.5")]
    [InlineData("[1,{\"a\":null}]", "[1,{\"a\":null}]"), InlineData("{\"a\":1,\"b\":2}", "{\"b\":2,\"a\":1}")]
    public void Same(string a, string b) => Assert.True(Json.SameValue(P(a), P(b)));

    [Theory]
    [InlineData("1", "1.0"), InlineData("1", "true"), InlineData("0", "false"), InlineData("0", "null"), InlineData("\"\"", "null")]
    [InlineData("\"1\"", "1"), InlineData("[]", "null"), InlineData("[1]", "[1.0]"), InlineData("{\"a\":1}", "{\"a\":1.0}")]
    [InlineData("{}", "[]"), InlineData("[1,2]", "[2,1]"), InlineData("[]", "[null]"), InlineData("{\"a\":null}", "{}")]
    public void Different(string a, string b)
    {
        Assert.False(Json.SameValue(P(a), P(b)));
        Assert.False(Json.SameValue(P(b), P(a)));
    }

    [Fact]
    public void FloatsCreatedInCodeKeepTheirType()
    {
        Assert.False(Json.SameValue(JsonValue.Create(1.0), JsonValue.Create(1)));
        Assert.True(Json.SameValue(JsonValue.Create(1.0), P("1.0")));
    }

    [Theory]
    [InlineData("\"A\"", "A"), InlineData("5", "5"), InlineData("1.0", "1.0"), InlineData("true", "True"), InlineData("null", "None")]
    [InlineData("[1,{\"d\":null}]", "[1, {'d': None}]"), InlineData("[\"it's\",\"a\\\\b\"]", "[\"it's\", 'a\\\\b']")]
    public void PyText(string json, string text) => Assert.Equal(text, Json.PyText(P(json)));

    [Fact]
    public void Paths()
    {
        var root = new JsonObject { ["a"] = new JsonObject { ["n"] = null, ["s"] = "text" } };
        Assert.True(JsonPath.TryGet(root, "a.n", out var value) && value is null);
        Assert.False(JsonPath.TryGet(root, "a.s.x", out _));
        Assert.Equal(7, (int)JsonPath.Get(root, "missing", 7)!);
        // A value on the way is replaced by an object when setting, left alone when unsetting
        JsonPath.Set(root, "a.s.x", 1);
        Assert.Equal("{\"a\":{\"n\":null,\"s\":{\"x\":1}}}", root.ToJsonString());
        JsonPath.Unset(root, "a.n.y");
        JsonPath.Unset(root, "a.s.x");
        JsonPath.Unset(root, "b.c");
        Assert.Equal("{\"a\":{\"n\":null,\"s\":{}},\"b\":{}}", root.ToJsonString());
    }
}

public class StateDiffTests
{
    static JsonObject O(string json) => JsonNode.Parse(json)!.AsObject();

    static List<string> Changes(string old, string @new, string[][]? paths = null) =>
        Diff(O(old), O(@new), paths).Changes!.Select(c => string.Join(".", c.Path) + " " + c.Action).ToList();

    /// <summary>old with the delta applied, as the clients and the last saved state do.</summary>
    static JsonObject Apply(JsonObject old, List<Change> delta)
    {
        var state = (JsonObject)old.DeepClone();
        foreach (var (path, action, _, value) in delta)
        {
            var parent = state;
            foreach (var key in path[..^1]) parent = (JsonObject)parent[key]!;
            if (action == Removed) parent.Remove(path[^1]);
            else parent[path[^1]] = value?.DeepClone();
        }
        return state;
    }

    [Fact]
    public void FindsEveryChange()
    {
        var old = "{\"a\":{\"x\":1,\"y\":{\"z\":\"s\"},\"gone\":{\"k\":1}},\"b\":[1,2],\"n\":null}";
        Assert.Empty(Changes(old, old));
        Assert.Equal(
            ["a.gone " + Removed, "a.x " + Changed, "a.y.w " + Added, "a.added " + Added, "b " + Changed, "n " + Changed],
            Changes(old, "{\"a\":{\"x\":2,\"y\":{\"z\":\"s\",\"w\":null},\"added\":{\"k\":1}},\"b\":[1,2,3],\"n\":0}"));
    }

    [Theory]
    [InlineData("{\"k\":{\"v\":1}}", "{\"k\":{\"v\":1.0}}", "k.v"), InlineData("{\"k\":[1]}", "{\"k\":[true]}", "k")]
    [InlineData("{\"k\":1}", "{\"k\":null}", "k"), InlineData("{\"k\":{\"a\":1}}", "{\"k\":[1]}", "k")]
    [InlineData("{\"l\":[{\"a\":1}]}", "{\"l\":[{\"a\":2}]}", "l")]
    public void ValuesThatAreNotObjectsChangeWhole(string old, string @new, string path) =>
        Assert.Equal([path + " " + Changed], Changes(old, @new));

    [Fact]
    public void ComparesOnlyThePaths()
    {
        var old = "{\"a\":{\"x\":1,\"y\":{\"z\":1}},\"b\":{\"k\":1},\"c\":1}";
        var @new = "{\"a\":{\"x\":2,\"y\":{\"z\":2,\"w\":3}},\"b\":{\"k\":1},\"c\":1}";
        Assert.Equal(["a.x " + Changed], Changes(old, @new, [["a", "x"]]));
        Assert.Equal(["a.y.w " + Added], Changes(old, @new, [["a", "y", "w"], ["b"], ["c"]]));
        Assert.Equal(["a.x " + Changed, "a.y.z " + Changed, "a.y.w " + Added], Changes(old, @new, [["a", "x"], ["a"]]));
        Assert.Empty(Changes(old, @new, [["nope", "k"], ["b", "k"], ["c", "k", "j"]]));
        // Through something that isn't an object on both sides: that's what changed
        Assert.Equal(["a " + Changed], Changes("{\"a\":null}", "{\"a\":{\"b\":{\"c\":1}}}", [["a", "b", "c"]]));
        Assert.Equal(["a " + Added], Changes("{}", "{\"a\":{\"b\":{\"c\":1}}}", [["a", "b", "c"]]));
    }

    static string Dict(int count, int value) =>
        "{" + string.Join(",", Enumerable.Range(0, count).Select(i => $"\"{i}\":{value}")) + "}";

    [Fact]
    public void SendsBigObjectsWhole()
    {
        var old = O($"{{\"top\":{{\"small\":{Dict(5, 0)},\"big\":{Dict(30, 0)},\"same\":{Dict(30, 0)}}}}}");
        var @new = O($"{{\"top\":{{\"small\":{Dict(5, 1)},\"big\":{Dict(30, 1)},\"same\":{Dict(30, 0)}}}}}");
        var (changes, delta) = Diff(old, @new, null, 10);
        Assert.Equal(35, changes!.Count);
        Assert.Equal([.. Enumerable.Range(0, 5).Select(i => $"top.small.{i}"), "top.big"], delta.Select(d => string.Join(".", d.Path)));
        Assert.Same(@new["top"]!["big"], delta[^1].New);
        Assert.True(Json.SameValue(@new, Apply(old, delta)));

        // Only the delta: the same, without going through what's sent whole
        Assert.Null(Diff(old, @new, null, 10, everyChange: false).Changes);
        Assert.Equal(delta.Select(d => string.Join(".", d.Path)), Diff(old, @new, null, 10, everyChange: false).Delta.Select(d => string.Join(".", d.Path)));
        // The state itself has no path to be sent at
        Assert.Equal(30, Diff(O(Dict(30, 0)), O(Dict(30, 1)), null, 10).Delta.Count);
    }

    [Fact]
    public void DeltasTurnTheOldStateIntoTheNew()
    {
        var random = new Random(0);
        string[] keys = ["a", "b", "c", "1", "x y"];
        JsonNode? Value(int depth) => random.Next(10) switch
        {
            < 4 when depth < 3 => new JsonObject(keys.OrderBy(_ => random.Next()).Take(random.Next(4))
                .Select(k => KeyValuePair.Create(k, Value(depth + 1)))),
            < 5 => new JsonArray(Value(depth + 1)),
            < 6 => null,
            < 7 => random.Next(2) == 0,
            < 8 => random.Next(3),
            _ => "s" + random.Next(3),
        };
        for (var i = 0; i < 3000; i++)
        {
            var old = Value(0) as JsonObject ?? [];
            var @new = (JsonObject)old.DeepClone();
            var paths = new List<string[]>();
            for (var n = random.Next(5); n > 0; n--)
            {
                var path = string.Join(".", Enumerable.Range(0, random.Next(1, 4)).Select(_ => keys[random.Next(keys.Length)]));
                if (random.Next(4) == 0) JsonPath.Unset(@new, path);
                else JsonPath.Set(@new, path, Value(1));
                paths.Add(path.Split('.'));
            }
            foreach (var (max, ps) in new[] { ((int?)null, (List<string[]>?)null), (2, paths), (null, paths) })
            {
                var (_, delta) = Diff(old, @new, ps, max);
                Assert.True(Json.SameValue(@new, Apply(old, delta)), $"{old.ToJsonString()} -> {@new.ToJsonString()}");
            }
        }
    }
}

public sealed class StateManagerTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly SettingsManager _settings;
    readonly StateManager _state;
    readonly List<object> _sent = [];

    public StateManagerTests()
    {
        _settings = new SettingsManager(Path.Combine(_dir.Path, "user_data", "settings.json"));
        _settings.Load();
        _state = new StateManager(_dir.Path, _settings) { SaveDebounce = TimeSpan.Zero };
        _state.StateUpdated += m => _sent.Add(m.ToJsonString());
        _state.StateBigChange += () => _sent.Add("big");
    }

    public void Dispose() => _dir.Dispose();

    Dictionary<string, string> Files() => Directory.GetFiles(Path.Combine(_dir.Path, "out"), "*", SearchOption.AllDirectories)
        .Where(f => !f.EndsWith("program_state.json"))
        .ToDictionary(f => Path.GetRelativePath(Path.Combine(_dir.Path, "out"), f).Replace('\\', '/'), File.ReadAllText);

    JsonNode? Saved() => JsonNode.Parse(File.ReadAllText(_state.StatePath));

    [Fact]
    public void SendsDeltasInOrder()
    {
        _state.Set("score.1.team.1.name", "A");
        _state.Set("score.1.team.1.name", "A"); // Unchanged: nothing sent
        _state.Unset("score.1.team");
        Assert.Equal([
            """{"delta_index":1,"delta":[{"path":["score"],"action":"dictionary_item_added","value":{"1":{"team":{"1":{"name":"A"}}}}}]}""",
            """{"delta_index":2,"delta":[{"path":["score","1","team"],"action":"dictionary_item_removed"}]}""",
        ], _sent);
        Assert.Equal("""{"score":{"1":{}}}""", _state.Read((s, _) => s.ToJsonString()));
        var saved = Saved()!.AsObject();
        Assert.True(saved.Remove("timestamp"));
        Assert.Equal("""{"score":{"1":{}}}""", saved.ToJsonString());
    }

    [Fact]
    public void SaveBlocksSendChangesTogether()
    {
        using (_state.SaveBlock())
        {
            _state.Set("a", 1);
            _state.Set("b", 2);
            Assert.Empty(_sent);
        }
        Assert.Single(_sent);
        using (_state.SaveBlock())
            for (var i = 0; i <= StateManager.MaxDelta; i++) _state.Set($"k{i}", i);
        Assert.Equal("big", _sent[^1]);
        Assert.Equal(2, _state.DeltaIndex);
        // A leaked block is reset by the watchdog
        _settings.Set("general.statemanager_block_timeout", 0.01);
        _state.BlockSaving();
        Thread.Sleep(50);
        _state.Set("c", 3);
        Assert.Equal(3, _state.DeltaIndex);
    }

    [Fact]
    public void ExportsFiles()
    {
        File.WriteAllText(Path.Combine(_dir.Path, "img.png"), "png");
        _state.Set("p", JsonNode.Parse("""{"name":"A","avatar":"./img.png","missing":"./nope.png","n":5,"f":1.0,"b":true}"""));
        Assert.Equal(new Dictionary<string, string>
            { ["p/name.txt"] = "A", ["p/avatar.png"] = "png", ["p/n.txt"] = "5", ["p/f.txt"] = "1.0", ["p/b.txt"] = "True" }, Files());
        _state.Set("p.avatar", "plain");
        _state.Unset("p.n");
        Assert.Equal(new Dictionary<string, string>
            { ["p/name.txt"] = "A", ["p/avatar.txt"] = "plain", ["p/f.txt"] = "1.0", ["p/b.txt"] = "True" }, Files());
        _state.Set("p", JsonNode.Parse("""{"a/b":{"c":[1,{"d":null}]}}"""));
        Assert.Equal(new Dictionary<string, string> { ["p/a_b/c.txt"] = "[1, {'d': None}]" }, Files());
        _state.Set("p", "gone");
        Assert.Equal(new Dictionary<string, string> { ["p.txt"] = "gone" }, Files());
        // Sent and saved, but without files
        _state.Set("game", JsonNode.Parse("""{"name":"G","stages":{"bf":{"name":"BF"}}}"""));
        Assert.Equal(new Dictionary<string, string> { ["p.txt"] = "gone", ["game/name.txt"] = "G" }, Files());
        _settings.Set("general.disable_export", true);
        _state.Set("p", "again");
        Assert.Equal("gone", Files()["p.txt"]);
        Assert.Equal("again", (string?)Saved()!["p"]);
    }

    [Fact]
    public void LoadsTheSavedState()
    {
        Directory.CreateDirectory(Path.Combine(_dir.Path, "out"));
        File.WriteAllText(_state.StatePath, """{"a":1,"timestamp":5,"notes":"x"}""");
        _state.Load();
        Assert.Equal("""{"a":1}""", _state.Read((s, _) => s.ToJsonString()));
        Assert.Equal(["big"], _sent);
        _state.Set("a", 1);
        Assert.Single(_sent);

        File.WriteAllText(_state.StatePath, "[1]");
        _state.Load();
        Assert.NotNull(_state.LoadError);
        Assert.Equal("""{"path":["a"],"action":"dictionary_item_removed"}""", JsonNode.Parse((string)_sent[^1])!["delta"]![0]!.ToJsonString());
    }

    [Fact]
    public void DebouncesSaves()
    {
        _state.SaveDebounce = TimeSpan.FromMilliseconds(100);
        _state.Set("a", 1);
        _state.Set("b", 2);
        Assert.Empty(_sent);
        SpinWait.SpinUntil(() => _sent.Count > 0, 2000);
        Assert.Single(_sent);
        Assert.Equal(2, JsonNode.Parse((string)_sent[0])!["delta"]!.AsArray().Count);
        _state.Read((_, _) => 0); // The save is done once its lock is released
    }
}

public sealed class SettingsManagerTests : IDisposable
{
    readonly TempDir _dir = new();
    string SettingsPath => Path.Combine(_dir.Path, "user_data", "settings.json");
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void SetsAndGets()
    {
        var settings = new SettingsManager(SettingsPath);
        settings.Load();
        Assert.True(settings.FirstLaunch);
        settings.Set("general.webserver_port", 5600);
        var loaded = new SettingsManager(SettingsPath);
        loaded.Load();
        Assert.False(loaded.FirstLaunch);
        Assert.Equal(5600, loaded.Get("general.webserver_port", 5500));
        Assert.Equal("x", loaded.Get("general.missing", "x"));
        Assert.False(File.Exists(settings.TempPath));
    }

    [Fact]
    public void DropsRemovedKeys()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """{"bsky_account":{"password":"p"},"general":{"disable_thumbnail_widget":true,"x":1}}""");
        new SettingsManager(SettingsPath).Load();
        Assert.Equal("""{"general":{"x":1}}""", JsonNode.Parse(File.ReadAllText(SettingsPath))!.ToJsonString());
    }

    [Fact]
    public void KeepsABrokenFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, "{broken");
        var settings = new SettingsManager(SettingsPath);
        settings.Load();
        Assert.NotNull(settings.LoadError);
        Assert.Equal("{broken", File.ReadAllText(settings.BrokenPath));
        settings.Set("a", 1);
        Assert.True(File.Exists(SettingsPath));
    }
}
