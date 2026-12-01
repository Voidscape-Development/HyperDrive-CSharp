using System.Text.Json.Nodes;
using HyperDrive.App.Services;
using HyperDrive.Core;
using HyperDrive.Core.Players;

namespace HyperDrive.App.Panels;

/// <summary>
/// A person at a path of the program state, as the player list and the team battle show them:
/// the data part of the player cards (ScoreboardPlayerWidget.py, TeamPlayerWidget.py,
/// PlayerWidgetMixin.py). Each edit is sent at once; a player is loaded from the tournament
/// or the player database with <see cref="SetData"/>.
/// <para>The scoreboard's own player card has more (the avatar picker, the player database
/// button, variants); this has what the lists show.</para>
/// </summary>
public sealed class PlayerEntry
{
    /// <summary>The text fields, by their key in the state.</summary>
    public static readonly string[] TextFields = ["name", "team", "real_name", "pronoun", "twitter"];

    readonly AppServices _app;
    readonly bool _withSeed;
    Values _v = new();

    /// <summary>What a person is, swapped whole between two places.</summary>
    sealed class Values
    {
        public readonly Dictionary<string, string> Texts = TextFields.ToDictionary(k => k, _ => "");
        public string? Country, State;
        public string City = "";
        public int Seed;
        public List<(string? Key, int Skin)> Characters = [];
        public JsonObject Socials = [];
        public JsonNode? OnlineAvatar, Id;
    }

    /// <param name="index">Its number in its team or slot, from 1.</param>
    /// <param name="withSeed">Whether it has a seed (the player list's do).</param>
    public PlayerEntry(AppServices app, string path, int index, bool withSeed = false)
    {
        (_app, Path, Index, _withSeed) = (app, path, index, withSeed);
        SetCharacterCount(1);
        Export();
    }

    public string Path { get; }
    public int Index { get; }

    /// <summary>Its data changed (edited, loaded, cleared or swapped).</summary>
    public event Action? Changed;

    public string Text(string key) => _v.Texts[key];
    public string? Country => _v.Country;
    public string? State => _v.State;
    public int Seed => _v.Seed;
    public IReadOnlyList<(string? Key, int Skin)> Characters => _v.Characters;

    /// <summary>Sponsor and tag, as the player database keys them.</summary>
    public string Tag => Tags.MakeTag(Text("team"), Text("name"));

    // =====================================================
    // EDITING
    // =====================================================
    public void SetText(string key, string text)
    {
        if (_v.Texts[key] == text) return;
        _v.Texts[key] = text;
        Set(key, text);
        if (key is "name" or "team") ExportName();
        if (key == "twitter") ExportSocials();
        Changed?.Invoke();
    }

    /// <summary>A country by code (null for none); its state goes back to none.</summary>
    public void SetCountry(string? code)
    {
        code = string.IsNullOrEmpty(code) ? null : code;
        if (_v.Country == code) return;
        _v.Country = code;
        _v.State = null;
        ExportCountry();
        Changed?.Invoke();
    }

    /// <summary>A state of the country by its code (original_code), null for none.</summary>
    public void SetState(string? code)
    {
        code = string.IsNullOrEmpty(code) ? null : code;
        if (_v.State == code) return;
        _v.State = code;
        ExportCountry();
        Changed?.Invoke();
    }

    public void SetSeed(int seed)
    {
        _v.Seed = Math.Max(seed, 0);
        if (_withSeed) Set("seed", _v.Seed);
        Changed?.Invoke();
    }

    /// <summary>A character slot's character (its key, null for none) and skin.</summary>
    public void SetCharacter(int slot, string? key, int skin = 0)
    {
        if (slot < 0 || slot >= _v.Characters.Count) return;
        _v.Characters[slot] = (string.IsNullOrEmpty(key) ? null : key, Math.Max(skin, 0));
        ExportCharacters();
        Changed?.Invoke();
    }

    /// <summary>How many characters it has: slots added are empty, the last ones go.</summary>
    public void SetCharacterCount(int count)
    {
        count = Math.Max(count, 0);
        if (count == _v.Characters.Count && count > 0) return;
        while (_v.Characters.Count < count) _v.Characters.Add((null, 0));
        if (_v.Characters.Count > count) _v.Characters.RemoveRange(count, _v.Characters.Count - count);
        ExportCharacters(includeMains: true);
        Changed?.Invoke();
    }

    // =====================================================
    // LOADING
    // =====================================================
    /// <summary>
    /// Fills it in from a player of the tournament or the database ({gamerTag, prefix, name,
    /// country_code, state_code, mains...}): what the database has on them first, then what's
    /// given (or the other way around with "Don't overwrite" in the settings). Texts are
    /// censored. Empty values don't replace what's there.
    /// </summary>
    public void SetData(JsonObject data, bool fromDb = true, bool clear = true, bool noMains = false, bool enrichBlocking = true)
    {
        using var _ = _app.State.SaveBlock();
        if (clear) Clear(noMains);
        if (fromDb && _app.Players.GetPlayer(PlayerDb.GetTag(data)) is { } item)
        {
            SetData(item, fromDb: false, clear: false, noMains);
            if (_app.Settings.Get("general.disable_overwrite", false))
            {
                data = data.DeepClone().AsObject();
                foreach (var (k, v) in item) data[k] = v?.DeepClone();
            }
        }
        data = _app.Tournament.EnrichPlayer(data.DeepClone().AsObject(), enrichBlocking);
        var country = Str(data["country_code"]);
        string Censored(string key) => _app.BadWords.Censor(Str(data[key]), country) ?? "";

        foreach (var (key, field) in new[] { ("gamerTag", "name"), ("prefix", "team"), ("name", "real_name"), ("twitter", "twitter"), ("pronoun", "pronoun") })
            if (Json.Truthy(data[key])) SetText(field, Censored(key));
        if (Json.Truthy(data["avatar"]))
        {
            _v.OnlineAvatar = data["avatar"]!.DeepClone();
            ExportMedia();
        }
        if (Json.Truthy(data["id"])) Set("id", _v.Id = data["id"]!.DeepClone());
        if (Json.Truthy(data["city"])) Set("city", _v.City = Str(data["city"]));
        if (Json.Truthy(data["socials"]))
        {
            // Added to the ones loaded from the database before, so accounts only typed in here are kept
            var socials = Socials.Clean(data["socials"]);
            _app.BadWords.Censor(socials, country);
            foreach (var (k, v) in socials) if (k != "twitter") _v.Socials[k] = v?.DeepClone();
            if ((string?)socials["twitter"] is { Length: > 0 } t && Text("twitter") == "") SetText("twitter", t);
            ExportSocials();
        }
        if (country != "") SetCountry(country);
        if (Str(data["state_code"]) is { Length: > 0 } state) SetState(state);
        if (Json.Truthy(data["mains"]) && !noMains) ApplyMains(data["mains"]);
        if (Json.Number(data["seed"]) is { } seed) SetSeed((int)seed);
        foreach (var key in new[] { "wins", "losses", "winPercentage" })
            if (data[key] is not null) Set(key, data[key]!.DeepClone());
        Changed?.Invoke();
    }

    /// <summary>
    /// Puts a player's mains in the character slots, in order: a {game codename: [[name, skin,
    /// variant]...]} object, or one [name, skin]. The characters already there move down after
    /// them, and a character is only in one slot.
    /// </summary>
    public void ApplyMains(JsonNode? mains)
    {
        var game = _app.Games.SelectedGame;
        var entries = mains switch
        {
            JsonObject byGame => (byGame[Str(game["codename"])] as JsonArray is { Count: > 0 } a ? a
                : byGame[Str(game["base_game_dir"] ?? game["codename"])] as JsonArray ?? []).OfType<JsonArray>().ToList(),
            JsonArray { Count: > 0 } one when one[0] is JsonValue v && v.TryGetValue(out string? _) => [one],
            _ => [],
        };
        var unique = new List<(string Key, int Skin)>();
        foreach (var (key, skin) in entries.Select(m => (Str(m[0]), Json.Number(m.Count > 1 ? m[1] : null) is { } s ? (int)s : 0))
            .Concat(_v.Characters.Where(c => c.Key is not null).Select(c => (c.Key!, c.Skin))))
            if (key != "" && unique.All(u => u.Key != key)) unique.Add((key, skin));
        for (var i = 0; i < _v.Characters.Count; i++)
            _v.Characters[i] = i < unique.Count && _app.Games.Characters.ContainsKey(unique[i].Key) ? unique[i] : (null, 0);
        ExportCharacters(includeMains: true);
        Changed?.Invoke();
    }

    /// <summary>Empties it. noMains keeps its characters.</summary>
    public void Clear(bool noMains = false)
    {
        var characters = _v.Characters;
        _v = new Values();
        _v.Characters = noMains ? characters : [.. characters.Select(_ => ((string?)null, 0))];
        using (_app.State.SaveBlock()) Export();
        foreach (var key in new[] { "online_avatar", "wins", "losses", "winPercentage" }) _app.State.Unset($"{Path}.{key}");
        Changed?.Invoke();
    }

    /// <summary>Swaps who's here with who's at other.</summary>
    public void SwapWith(PlayerEntry other)
    {
        if (other == this) return;
        (_v, other._v) = (other._v, _v);
        // Each keeps its number of characters
        (_v.Characters, other._v.Characters) = (Resize(_v.Characters, other._v.Characters.Count), Resize(other._v.Characters, _v.Characters.Count));
        using (_app.State.SaveBlock())
        {
            Export();
            other.Export();
        }
        Changed?.Invoke();
        other.Changed?.Invoke();
    }

    static List<(string?, int)> Resize(List<(string?, int)> list, int count) =>
        [.. list.Take(count), .. Enumerable.Repeat(((string?)null, 0), Math.Max(count - list.Count, 0))];

    // =====================================================
    // EXPORTING
    // =====================================================
    void Set(string key, JsonNode? value) => _app.State.Set($"{Path}.{key}", value);

    /// <summary>Sends everything it has.</summary>
    public void Export()
    {
        foreach (var (key, text) in _v.Texts) Set(key, text);
        ExportName();
        ExportSocials();
        ExportCountry();
        ExportCharacters(includeMains: true);
        Set("city", _v.City);
        Set("id", _v.Id?.DeepClone());
        if (_withSeed) Set("seed", _v.Seed);
    }

    void ExportName()
    {
        var (team, name) = (Text("team"), Text("name"));
        Set("mergedName", team != "" ? $"{team} | {name}" : name);
        Set("mergedOnlyName", name);
        ExportMedia();
    }

    // Local avatar, sponsor logos and custom data, kept up to date
    void ExportMedia()
    {
        Set("online_avatar", _v.OnlineAvatar?.DeepClone());
        _app.Export.ExportPlayerMedia(Text("name"), Text("team"), Path);
    }

    void ExportSocials() => Set("socials", Socials.Get(new JsonObject { ["socials"] = _v.Socials.DeepClone(), ["twitter"] = Text("twitter") }));

    void ExportCountry()
    {
        Set("country", _app.Countries.GetBasicCountryInfo(_v.Country));
        Set("state", StateInfo(_v.Country, _v.State) ?? new JsonObject());
    }

    /// <summary>A state as sent to the layouts, with its flag when there's one.</summary>
    public JsonObject? StateInfo(string? country, string? code)
    {
        if (country is null || code is null) return null;
        var state = (_app.Countries.GetStates(country) ?? []).Select(p => p.Value).OfType<JsonObject>()
            .FirstOrDefault(s => Str(s["original_code"]) == code);
        if (state is null) return null;
        var info = state.DeepClone().AsObject();
        var key = Str(state["code"]);
        // Windows has trouble with files named CON
        var asset = $"./assets/state_flag/{country}/{(key == "CON" ? "_CON" : key)}.png";
        info["asset"] = File.Exists(System.IO.Path.Combine(_app.Root, asset)) ? asset : null;
        return info;
    }

    void ExportCharacters(bool includeMains = false)
    {
        var characters = new JsonObject();
        for (var i = 0; i < _v.Characters.Count; i++) characters[(i + 1).ToString()] = CharacterData(_v.Characters[i].Key, _v.Characters[i].Skin);
        Set("character", characters);
        if (includeMains) Set("mains", characters);
    }

    /// <summary>A character as sent to the layouts: its name, its skin's assets.</summary>
    public JsonObject CharacterData(string? key, int skin)
    {
        var item = key is null ? null : _app.Games.CharacterItems.FirstOrDefault(c => Str(c.Data["en_name"]) == key);
        var data = item?.Data.DeepClone().AsObject() ?? new JsonObject { ["name"] = "" };
        var skins = key is null ? null : _app.Games.SkinItems.GetValueOrDefault(key);
        var skinData = skins is not null && skin >= 0 && skin < skins.Count ? skins[skin].Data : null;
        if (skinData is not null)
        {
            if (Json.Truthy(skinData["name"])) data["name"] = skinData["name"]!.DeepClone();
            if (Json.Truthy(skinData["en_name"])) data["en_name"] = skinData["en_name"]!.DeepClone();
            if (item is not null) data["assets"] = skinData["assets"]?.DeepClone() ?? new JsonObject();
            data["skin_name"] = skinData["skin_name"]?.DeepClone() ?? "";
            data["en_skin_name"] = skinData["en_skin_name"]?.DeepClone() ?? "";
        }
        data["assets"] ??= new JsonObject();
        data["skin"] = skin;
        data["variant"] = new JsonObject();
        return data;
    }

    static string Str(JsonNode? node) => node is null ? "" : Json.PyText(node);
}
