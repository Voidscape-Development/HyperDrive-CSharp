using System.Text.Json.Nodes;
using HyperDrive.App.Panels.Stage;
using HyperDrive.App.Services;
using HyperDrive.Core;
using HyperDrive.Core.Players;

namespace HyperDrive.App.Panels.Commentary;

/// <summary>A character picked: its key (en_name in the game's character_to_codename), the index of
/// its skin, and its variant's key.</summary>
public sealed record CharacterSlot(string? Character = null, int Skin = 0, string? Variant = null);

/// <summary>
/// A commentator, exported to commentary.&lt;n&gt; with the keys a player card writes
/// (ScoreboardPlayerWidget.py and PlayerWidgetMixin.py, for a commentator): their tag, sponsor,
/// real name, socials, pronouns, location, characters... A field's key is written once it's
/// edited, as Python did.
/// </summary>
public sealed class Commentator
{
    readonly AppServices _app;
    string _lastExportedName = "";

    public Commentator(AppServices app, int index)
    {
        _app = app;
        Index = index;
        using (app.State.SaveBlock())
        {
            ExportSocials();
            app.State.Set($"{Path}.seed", 0);
            app.State.Set($"{Path}.birthday", false);
            app.State.Set($"{Path}.country", new JsonObject());
            app.State.Set($"{Path}.state", new JsonObject());
            SetCharactersPerPlayer(1);
        }
    }

    /// <summary>Its number, from 1.</summary>
    public int Index { get; }
    public string Path => $"commentary.{Index}";

    /// <summary>Whether its card shows the fields after the tag and characters.</summary>
    public bool DetailsShown { get; set; } = true;

    /// <summary>Something changed: its card shows it again.</summary>
    public event Action? Changed;

    public string Name { get; private set; } = "";
    public string Team { get; private set; } = "";
    public string RealName { get; private set; } = "";
    public string Twitter { get; private set; } = "";
    public string Pronoun { get; private set; } = "";
    public string CustomText { get; private set; } = "";
    public string CountryCode { get; private set; } = "";
    public string StateCode { get; private set; } = "";
    public int Seed { get; private set; }
    public bool Birthday { get; private set; }
    /// <summary>The socials other than Twitter, which has its field.</summary>
    public JsonObject OtherSocials { get; private set; } = [];
    public List<CharacterSlot> Characters { get; private set; } = [];

    /// <summary>The tag, as the player database keys it: "sponsor tag", or the tag alone.</summary>
    public string Tag => Tags.MakeTag(Team, Name);

    void Set(string key, JsonNode? value) => _app.State.Set($"{Path}.{key}", value);

    // =====================================================
    // EDITING
    // =====================================================
    /// <summary>A text field edited: name (the tag), team (the sponsor), real_name, twitter,
    /// pronoun or custom_textbox.</summary>
    public void SetText(string field, string text)
    {
        switch (field)
        {
            case "name": Name = text; break;
            case "team": Team = text; break;
            case "real_name": RealName = text; break;
            case "twitter": Twitter = text; break;
            case "pronoun": Pronoun = text; break;
            case "custom_textbox": CustomText = text; break;
            default: throw new ArgumentException($"No field {field}", nameof(field));
        }
        Set(field, text);
        if (field is "name" or "team") NameChanged();
        if (field == "twitter") ExportSocials();
        Changed?.Invoke();
    }

    /// <summary>Shows the seed editor's change to this commentator's seed ("" for every player's).</summary>
    public void SeedOverrideChanged(string tag)
    {
        if (Tag == "" || (tag != "" && tag != Tag)) return;
        var seed = _app.Seeds.GetSeed(Tag);
        // Clearing every seed shouldn't wipe a seed that came with the player
        if (seed is null && tag == "") return;
        SetSeed(seed ?? 0);
    }

    public void SetSeed(int seed)
    {
        Seed = Math.Max(seed, 0);
        Set("seed", Seed);
        Changed?.Invoke();
    }

    public void SetBirthday(bool birthday)
    {
        Birthday = birthday;
        Set("birthday", birthday);
        Changed?.Invoke();
    }

    /// <summary>The country by code ("" for none); its state goes back to none.</summary>
    public void SetCountry(string? code)
    {
        CountryCode = code is not null && _app.Countries.All.ContainsKey(code) ? code : "";
        Set("country", _app.Countries.GetBasicCountryInfo(CountryCode));
        SetState("");
    }

    /// <summary>A state of the country, by code ("" for none).</summary>
    public void SetState(string? code)
    {
        var state = code is null or "" ? null : _app.Countries.GetStates(CountryCode)?[code] as JsonObject;
        StateCode = state is null ? "" : code!;
        Set("state", state is null ? new JsonObject() : StateData(CountryCode, code!, state));
        Changed?.Invoke();
    }

    /// <summary>A state as the layouts get it, with its flag when there's one (LoadStates).</summary>
    JsonObject StateData(string country, string code, JsonObject state)
    {
        var data = state.DeepClone().AsObject();
        // Windows has some weird thing with files named CON.png
        var path = $"./assets/state_flag/{country}/{(code == "CON" ? "_CON" : code)}.png";
        data["asset"] = File.Exists(System.IO.Path.Combine(_app.Root, path)) ? path : null;
        return data;
    }

    /// <summary>Replaces the socials other than Twitter.</summary>
    public void SetOtherSocials(JsonNode? socials)
    {
        var others = Socials.Clean(socials);
        others.Remove("twitter");
        if (Json.SameValue(others, OtherSocials)) return;
        OtherSocials = others;
        ExportSocials();
        Changed?.Invoke();
    }

    /// <summary>Every social, Twitter first.</summary>
    public JsonObject AllSocials()
    {
        var socials = new JsonObject { ["twitter"] = Twitter };
        foreach (var (k, v) in OtherSocials) socials[k] = v?.DeepClone();
        return Socials.Clean(socials);
    }

    void ExportSocials() => Set("socials", AllSocials());

    void NameChanged()
    {
        var merged = Team + " " + Name;
        if (merged != _lastExportedName)
        {
            ExportMergedName();
            ExportPlayerImages();
            ExportPlayerId(null);
        }
        _lastExportedName = merged;
    }

    void ExportMergedName()
    {
        Set("mergedName", (Team != "" ? Team + " | " : "") + Name);
        Set("mergedOnlyName", Name);
    }

    void ExportPlayerImages(JsonNode? onlineAvatar = null)
    {
        Set("online_avatar", onlineAvatar?.DeepClone());
        // Local avatar, sponsor logos and custom data, kept up to date
        _app.Export.ExportPlayerMedia(Name, Team, Path);
    }

    void ExportPlayerId(JsonNode? id)
    {
        if (!Json.SameValue(_app.State.Get($"{Path}.id"), id)) Set("id", id?.DeepClone());
    }

    // =====================================================
    // CHARACTERS
    // =====================================================
    public void SetCharactersPerPlayer(int number)
    {
        number = Math.Max(number, 0);
        Characters = [.. Characters.Take(number), .. Enumerable.Repeat(new CharacterSlot(), Math.Max(number - Characters.Count, 0))];
        CharactersChanged(includeMains: true);
    }

    /// <summary>Picks slot i's character; its skin goes back to the first.</summary>
    public void SetCharacter(int i, string? character)
    {
        Characters[i] = new(string.IsNullOrEmpty(character) ? null : character, 0, Characters[i].Variant);
        CharactersChanged();
    }

    public void SetSkin(int i, int skin)
    {
        Characters[i] = Characters[i] with { Skin = Math.Max(skin, 0) };
        CharactersChanged();
    }

    public void SetVariant(int i, string? variant)
    {
        Characters[i] = Characters[i] with { Variant = string.IsNullOrEmpty(variant) ? null : variant };
        CharactersChanged();
    }

    /// <summary>Swaps two slots' characters and skins (the last slot's goes to the first).</summary>
    public void SwapCharacters(int a, int b)
    {
        if (b > Characters.Count - 1) b = 0;
        if (a < 0 || b < 0 || a >= Characters.Count) return;
        (Characters[a], Characters[b]) = (Characters[b] with { Variant = Characters[a].Variant }, Characters[a] with { Variant = Characters[b].Variant });
        CharactersChanged();
    }

    /// <summary>A slot as the layouts get it: the character's data, its skin's name and assets,
    /// its variant.</summary>
    JsonObject CharacterData(CharacterSlot slot)
    {
        var item = _app.Games.CharacterItems.FirstOrDefault(c => Text(c.Data["en_name"]) == slot.Character);
        var data = item?.Data.DeepClone().AsObject() ?? new JsonObject { ["name"] = "" };
        var skins = item is null ? [] : _app.Games.SkinItems.GetValueOrDefault(slot.Character!) ?? [];
        var skin = slot.Skin < skins.Count ? skins[slot.Skin].Data : null;
        if (skin is not null)
        {
            if (Rulesets.Truthy(skin["name"])) data["name"] = skin["name"]!.DeepClone();
            if (Rulesets.Truthy(skin["en_name"])) data["en_name"] = skin["en_name"]!.DeepClone();
            data["assets"] = skin["assets"]?.DeepClone() ?? new JsonObject();
        }
        data["assets"] ??= new JsonObject();
        // The skin list is empty without a character
        data["skin"] = skins.Count == 0 ? -1 : Math.Min(slot.Skin, skins.Count - 1);
        if (skin is not null)
        {
            data["skin_name"] = skin["skin_name"]?.DeepClone() ?? "";
            data["en_skin_name"] = skin["en_skin_name"]?.DeepClone() ?? "";
        }
        data["variant"] = _app.Games.VariantItems.FirstOrDefault(v => Text(v.Data["en_name"]) == slot.Variant)?.Data.DeepClone() ?? new JsonObject();
        return data;
    }

    void CharactersChanged(bool includeMains = false)
    {
        var characters = new JsonObject();
        for (var i = 0; i < Characters.Count; i++) characters[(i + 1).ToString()] = CharacterData(Characters[i]);
        Set("character", characters);
        if (includeMains) Set("mains", characters.DeepClone());
        Changed?.Invoke();
    }

    /// <summary>The game's characters reloaded: the slots' data again, keeping the ones it still has.</summary>
    public void ReloadCharacters()
    {
        Characters = [.. Characters.Select(c => _app.Games.CharacterItems.Any(i => Text(i.Data["en_name"]) == c.Character) ? c : new CharacterSlot())];
        CharactersChanged();
    }

    /// <summary>Puts a player's mains in the character slots, in order: a {game codename: [[name,
    /// skin, variant], ...]} object, or a single [name, skin]. The characters already in the
    /// slots move down after them, so none is lost while there's room.</summary>
    public void ApplyMains(JsonNode? mains)
    {
        var game = _app.Games.SelectedGame;
        var entries = mains switch
        {
            JsonObject byGame => (byGame[Text(game["codename"])] is JsonArray { Count: > 0 } a ? a
                : byGame[Text(game["base_game_dir"] ?? game["codename"])] as JsonArray ?? []).OfType<JsonArray>().ToList(),
            JsonArray { Count: > 0 } single when single[0] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String => [single],
            _ => [],
        };
        var unique = new List<CharacterSlot>();
        var wanted = entries.Select(m => new CharacterSlot(m.Count > 0 && m[0] is { } n ? Text(n) : null,
            m.Count > 1 && Json.Number(m[1]) is { } s ? (int)s : 0, m.Count > 2 && m[2] is { } v ? Text(v) : null));
        foreach (var main in wanted.Concat(Characters.Where(c => c.Character is not null)))
            if (!string.IsNullOrEmpty(main.Character) && unique.All(u => u.Character != main.Character)
                && _app.Games.CharacterItems.Any(i => Text(i.Data["en_name"]) == main.Character))
                unique.Add(main);
        Characters = [.. Characters.Select((_, i) => i < unique.Count ? unique[i] : new CharacterSlot())];
        CharactersChanged();
    }

    static string Text(JsonNode? node) => node is null ? "" : Json.PyText(node);

    // =====================================================
    // PLAYER DATA
    // =====================================================
    /// <summary>Loads a player's data (from the player database, the web, a set...), as on a
    /// player card: what the player database has for their tag first, unless dontLoadFromDB.</summary>
    public void SetData(JsonObject data, bool dontLoadFromDB = false, bool clear = true, bool noMains = false)
    {
        using var _ = _app.State.SaveBlock();
        if (clear) Clear(noMains);
        data = data.DeepClone().AsObject();

        // Load player data from DB; will be overwritten by incoming data
        if (!dontLoadFromDB && _app.Players.GetPlayer(PlayerDb.GetTag(data)) is { } saved)
        {
            SetData(saved, dontLoadFromDB: true, clear: false, noMains);
            if (_app.Settings.Get("general.disable_overwrite", false))
                foreach (var (k, v) in saved) data[k] = v?.DeepClone();
        }
        data = _app.Tournament.EnrichPlayer(data);

        var country = data["country_code"] is { } c ? Text(c) : null;
        string Censored(string key) => _app.BadWords.Censor(Text(data[key]), country) ?? "";
        bool Has(string key) => Rulesets.Truthy(data[key]);

        if (Has("gamerTag") && Text(data["gamerTag"]) != Name) SetText("name", Censored("gamerTag"));
        if (Has("prefix") && Text(data["prefix"]) != Team) SetText("team", Censored("prefix"));
        if (Has("name") && Text(data["name"]) != RealName) SetText("real_name", Censored("name"));
        if (Has("avatar")) ExportPlayerImages(data["avatar"]);
        if (Has("id")) ExportPlayerId(data["id"]);
        if (Has("city")) Set("city", data["city"]!.DeepClone());
        if (Has("twitter") && Text(data["twitter"]) != Twitter) SetText("twitter", Censored("twitter"));
        if (Has("socials"))
        {
            // Added to the ones loaded from the DB before, so accounts only typed in locally are kept
            var socials = new JsonObject();
            foreach (var (platform, handle) in Socials.Clean(data["socials"]))
                socials[platform] = _app.BadWords.Censor(Text(handle), country);
            SetOtherSocials(Socials.Merge(OtherSocials, socials));
        }
        if (Has("custom_textbox") && Text(data["custom_textbox"]) != CustomText)
            SetText("custom_textbox", Censored("custom_textbox").Replace("\\n", "\n"));
        if (Has("pronoun") && Text(data["pronoun"]) != Pronoun) SetText("pronoun", Censored("pronoun"));
        if (Has("country_code") && country != CountryCode) SetCountry(country);
        if (Has("state_code")) SetState(Text(data["state_code"]));
        if (Has("mains") && !noMains) ApplyMains(data["mains"]);
        if (data["seed"] is { } seed && Json.Number(seed) is { } s) SetSeed(s > 0 ? (int)s : 0);
        // Seeds set by hand in the seed editor win over loaded ones
        if (data["gamerTag"] is { } tag && Json.PyText(tag) != "" && _app.Seeds.GetOverride(Tag) is { } overridden) SetSeed(overridden);
        foreach (var key in new[] { "wins", "losses", "winPercentage" })
            if (data[key] is { } value) Set(key, value.DeepClone());
        Changed?.Invoke();
    }

    /// <summary>Empties the card: its fields, location, socials and characters (but its
    /// characters with noMains).</summary>
    public void Clear(bool noMains = false)
    {
        using (_app.State.SaveBlock())
        {
            foreach (var (field, value) in new[] { ("name", Name), ("team", Team), ("real_name", RealName), ("twitter", Twitter), ("pronoun", Pronoun), ("custom_textbox", CustomText) })
                if (value != "") SetText(field, "");
            SetSeed(0);
            if (CountryCode != "") SetCountry("");
            else if (StateCode != "") SetState("");
            if (!noMains && Characters.Any(c => c != new CharacterSlot()))
            {
                Characters = [.. Characters.Select(_ => new CharacterSlot())];
                CharactersChanged();
            }
            SetOtherSocials(null);
            foreach (var key in new[] { "online_avatar", "wins", "losses", "winPercentage" }) _app.State.Unset($"{Path}.{key}");
        }
        Changed?.Invoke();
    }

    /// <summary>Saves the commentator to the player database, as a new player or over the one with
    /// their tag.</summary>
    public void SaveToPlayerDb()
    {
        var player = new JsonObject
        {
            ["prefix"] = Team,
            ["gamerTag"] = Name,
            ["name"] = RealName,
            ["twitter"] = Twitter,
            ["socials"] = AllSocials(),
            ["pronoun"] = Pronoun,
            ["custom_textbox"] = string.Join("\\n", CustomText.Split('\n').Select(l => l.TrimEnd('\r'))),
        };
        var game = Text(_app.Games.SelectedGame["codename"]);
        if (game != "")
            player["mains"] = new JsonObject
            {
                [game] = new JsonArray([.. Characters.Where(c => c.Character is not null)
                    .Select(c => (JsonNode)new JsonArray(c.Character, c.Skin, c.Variant ?? ""))]),
            };
        if (CountryCode != "") player["country_code"] = CountryCode;
        if (StateCode != "") player["state_code"] = StateCode;
        _app.Players.AddPlayers([player], overwrite: true);
        _app.Pronouns.Add(Pronoun);
        CharactersChanged(includeMains: true);
    }

    /// <summary>Whether the player database has them: saving updates them.</summary>
    public bool InPlayerDb => Name != "" && _app.Players.HasPlayer(Tag);

    // =====================================================
    // ORDER
    // =====================================================
    sealed record Snapshot(string Name, string Team, string RealName, string Twitter, string Pronoun, string CustomText,
        string Country, string State, int Seed, bool Birthday, JsonObject Socials, List<CharacterSlot> Characters,
        JsonNode? Id, JsonNode? OnlineAvatar, JsonNode? Wins, JsonNode? Losses, JsonNode? WinPercentage, JsonNode? City);

    Snapshot Take()
    {
        JsonNode? Get(string key) => _app.State.Get($"{Path}.{key}")?.DeepClone();
        return new(Name, Team, RealName, Twitter, Pronoun, CustomText, CountryCode, StateCode, Seed, Birthday,
            OtherSocials.DeepClone().AsObject(), [.. Characters], Get("id"), Get("online_avatar"), Get("wins"), Get("losses"), Get("winPercentage"), Get("city"));
    }

    void Put(Snapshot s)
    {
        foreach (var (field, value) in new[] { ("name", s.Name), ("team", s.Team), ("real_name", s.RealName), ("twitter", s.Twitter), ("pronoun", s.Pronoun), ("custom_textbox", s.CustomText) })
            if (_app.State.Get($"{Path}.{field}") is not null || value != "") SetText(field, value);
        SetSeed(s.Seed);
        SetBirthday(s.Birthday);
        SetCountry(s.Country);
        SetState(s.State);
        SetOtherSocials(s.Socials);
        Characters = [.. s.Characters];
        CharactersChanged();
        foreach (var (key, value) in new[] { ("id", s.Id), ("online_avatar", s.OnlineAvatar), ("wins", s.Wins), ("losses", s.Losses), ("winPercentage", s.WinPercentage), ("city", s.City) })
            Set(key, value);
    }

    /// <summary>Swaps this commentator's data with other's.</summary>
    public void SwapWith(Commentator other)
    {
        if (other == this) return;
        using var _ = _app.State.SaveBlock();
        var (mine, theirs) = (Take(), other.Take());
        Put(theirs);
        other.Put(mine);
    }
}
