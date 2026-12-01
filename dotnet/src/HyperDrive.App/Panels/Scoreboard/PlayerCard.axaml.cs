using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using HyperDrive.Core.Players;
using HyperDrive.Core.Tournament;
using HyperDrive.Core;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>
/// A player of a scoreboard team (ScoreboardPlayerWidget.py, PlayerWidgetMixin.py): tag, sponsor,
/// real name, pronouns, socials, location, seed, characters with their skins. Each field is written
/// to the program state at Path (score.N.team.T.player.P) as Python's widget wrote it: text fields
/// when they're done being edited, the others when they change.
/// </summary>
public partial class PlayerCard : UserControl
{
    // Fields folded away when the player's details are hidden: the tag, sponsor and characters stay
    public static readonly string[] DetailElements =
        ["seedLabel", "seed", "real_name", "pronoun", "twitterLabel", "twitter", "socials", "birthday", "locationLabel", "country", "state", "custom_textbox"];

    readonly AppServices _app;
    readonly ScoreboardLists _lists;
    readonly List<CharacterRow> _rows = [];
    readonly HashSet<string> _hidden = [], _display = [];
    JsonObject _otherSocials = [];
    string _lastExportedName = "";
    bool _losers, _swapping, _detailsShown = true;

    /// <summary>Where the player is in the state: score.N.team.T.player.P.</summary>
    public string Path { get; }
    public int Index { get; }
    public int TeamNumber { get; }

    /// <summary>The player's id changed: their stats are asked for again.</summary>
    public event Action? IdChanged;
    public event Action? SeedChanged;
    public event Action? DataChanged;
    /// <summary>The tag or sponsor was edited (the team's generated name follows them).</summary>
    public event Action? NameEdited;
    public event Action? MoveUpClicked, MoveDownClicked;
    /// <summary>The grip was dragged and let go over another card.</summary>
    public event Action<PlayerCard, Point>? Dropped;

    // For the designer
    public PlayerCard() : this(null!, null!, "", 0, 0) { }

    public PlayerCard(AppServices app, ScoreboardLists lists, string path, int index, int teamNumber, PlayerEntry? entry = null)
    {
        InitializeComponent();
        (_app, _lists, Path, Index, TeamNumber, _entry, _loading) = (app, lists, path, index, teamNumber, entry, entry is not null);
        if (app is null) return;
        SetupMedia();

        TagBox.ItemsSource = lists.Tags;
        Pronoun.ItemsSource = lists.Pronouns;
        Country.ItemsSource = lists.Countries;
        Country.ItemTemplate = State.ItemTemplate = lists.Template(16);
        lists.Changed += ListChanged;

        OnEdited(Sponsor, () => { CommitText("team", Sponsor.Text); NameDone(); });
        OnEdited(TagBox, () => { CommitText("name", TagBox.Text); NameDone(); });
        OnEdited(RealName, () => CommitText("real_name", RealName.Text));
        OnEdited(Twitter, () => { CommitText("twitter", Twitter.Text); ExportSocials(); });
        OnEdited(Pronoun, () => CommitText("pronoun", Pronoun.Text));
        TagBox.SelectionChanged += (_, _) =>
        {
            // Picked from the player database: loaded once the box is done with the pick
            if (_loadingData == 0 && TagBox.SelectedItem is string tag && _app.Players.GetPlayer(tag) is { } player)
                Dispatcher.UIThread.Post(() => SetData(player));
        };
        CustomText.TextChanged += (_, _) =>
        {
            Put($"{Path}.custom_textbox", CustomText.Text ?? "");
            DataChanged?.Invoke();
        };
        Seed.ValueChanged += (_, _) =>
        {
            Put($"{Path}.seed", SeedValue);
            ToEntry("seed");
            SeedChanged?.Invoke();
        };
        Birthday.IsCheckedChanged += (_, _) => Put($"{Path}.birthday", Birthday.IsChecked == true);
        Country.SelectionChanged += (_, _) =>
        {
            LoadStates();
            ComboChanged("country", Country);
        };
        State.SelectionChanged += (_, _) => ComboChanged("state", State);

        SaveButton.Click += (_, _) => SavePlayerToDb();
        ClearButton.Click += (_, _) => Clear();
        MoveUpButton.Click += (_, _) => MoveUpClicked?.Invoke();
        MoveDownButton.Click += (_, _) => MoveDownClicked?.Invoke();
        DetailsButton.Click += (_, _) => SetDetailsShown(!_detailsShown);
        Grip.PointerPressed += (_, e) => e.Pointer.Capture(Grip);
        Grip.PointerReleased += (_, e) =>
        {
            e.Pointer.Capture(null);
            Dropped?.Invoke(this, e.GetPosition(TopLevel.GetTopLevel(this)));
        };
        UpdateDetailsButton();

        // What Python's widget exported when made
        ExportSocials();
        Put($"{Path}.seed", 0);
        Put($"{Path}.birthday", false);
        Country.SelectedIndex = 0;
        ComboChanged("country", Country);
        SetCharactersPerPlayer(1);
        ManageSaveText();
        if (entry is not null) FollowEntry();
    }

    /// <summary>Stops following the shared lists, once the card is removed.</summary>
    public void Detach()
    {
        _lists.Changed -= ListChanged;
        DetachMedia();
    }

    void ListChanged(string list)
    {
        switch (list)
        {
            case nameof(ScoreboardLists.Characters): ReloadCharacters(); break;
            case nameof(ScoreboardLists.Countries):
                var code = Py.Str(SelectedData(Country)?["code"]);
                Country.ItemsSource = _lists.Countries;
                Country.SelectedIndex = Math.Max(0, _lists.Countries.FindIndex(o => code != "" && Py.Str(o.Data?["code"]) == code));
                break;
            case nameof(ScoreboardLists.Tags):
                TagBox.ItemsSource = _lists.Tags;
                ManageSaveText();
                break;
            case nameof(ScoreboardLists.Pronouns): Pronoun.ItemsSource = _lists.Pronouns; break;
        }
    }

    /// <summary>Calls done when a field's editing is over: it lost the focus, or Enter was pressed.</summary>
    static void OnEdited(Control field, Action done)
    {
        field.LostFocus += (_, _) => done();
        field.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Return) done();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    void CommitText(string key, string? text)
    {
        Put($"{Path}.{key}", text ?? "");
        ToEntry(key);
        DataChanged?.Invoke();
    }

    void NameDone()
    {
        NameChanged();
        ManageSaveText();
        NameEdited?.Invoke();
    }

    static JsonObject? SelectedData(ComboBox combo) => (combo.SelectedItem as Option)?.Data;

    void ComboChanged(string key, ComboBox combo)
    {
        Put($"{Path}.{key}", SelectedData(combo)?.DeepClone() ?? (combo.SelectedItem is null ? null : new JsonObject()));
        ToEntry(key);
        DataChanged?.Invoke();
    }

    int SeedValue => (int)(Seed.Value ?? 0);

    // =====================================================
    // FIELDS
    // =====================================================
    public string GamerTag => TagBox.Text ?? "";
    public string SponsorText => Sponsor.Text ?? "";

    /// <summary>The player's key in the database: sponsor and tag.</summary>
    public string CurrentPlayerTag => SponsorText != "" ? SponsorText + " " + GamerTag : GamerTag;

    void LoadStates()
    {
        var states = _lists.States(SelectedData(Country));
        State.ItemsSource = states;
        State.SelectedIndex = 0;
    }

    // =====================================================
    // CHARACTERS
    // =====================================================
    /// <summary>A character slot: the character, its skin and variant, and moving it.</summary>
    sealed class CharacterRow
    {
        public required Grid Panel;
        public required ComboBox Character, Skin, Variant;

        public JsonObject? CharacterData => SelectedData(Character);
        public JsonObject? SkinData => SelectedData(Skin);
        public JsonObject? VariantData => SelectedData(Variant);
    }

    public int CharacterCount => _rows.Count;

    public void SetCharactersPerPlayer(int number)
    {
        while (_rows.Count < number)
        {
            var index = _rows.Count;
            var row = new CharacterRow
            {
                Panel = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,*,*,Auto,Auto"), ColumnSpacing = 4 },
                Character = Combo(_lists.Characters, 24),
                Skin = Combo([], 24),
                Variant = Combo(_lists.Variants, 20),
            };
            ToolTip.SetTip(row.Skin, Tr.App("Skin"));
            Grid.SetColumn(row.Skin, 1);
            Grid.SetColumn(row.Variant, 2);
            row.Panel.Children.AddRange([row.Character, row.Skin, row.Variant,
                MoveButton("arrow_up", 3, () => SwapCharacters(index, index - 1)), MoveButton("arrow_down", 4, () => SwapCharacters(index, index + 1))]);
            row.Character.SelectionChanged += (_, _) =>
            {
                LoadSkinOptions(row);
                CharactersChanged();
            };
            row.Skin.SelectionChanged += (_, _) => CharactersChanged();
            row.Variant.SelectionChanged += (_, _) => CharactersChanged();
            _rows.Add(row);
            CharactersPanel.Children.Add(row.Panel);
            row.Character.SelectedIndex = 0;
            row.Variant.SelectedIndex = 0;
            AttachPicker(row);
        }
        while (_rows.Count > number)
        {
            CharactersPanel.Children.Remove(_rows[^1].Panel);
            _rows.RemoveAt(_rows.Count - 1);
        }
        UpdateVariantsShown();
        CharactersChanged(includeMains: true);
    }

    ComboBox Combo(List<Option> items, double icon) => new()
    {
        ItemsSource = items, ItemTemplate = _lists.Template(icon), HorizontalAlignment = HorizontalAlignment.Stretch,
        MaxDropDownHeight = 420, MinWidth = 60,
    };

    static Button MoveButton(string icon, int column, Action click)
    {
        var button = new Button { Classes = { "bar" }, Padding = new Thickness(4), Content = new Icon { Kind = icon, Width = 12, Height = 12 } };
        Grid.SetColumn(button, column);
        button.Click += (_, _) => click();
        return button;
    }

    void LoadSkinOptions(CharacterRow row)
    {
        var enName = Py.Str(row.CharacterData?["en_name"]);
        var skins = enName != "" ? _lists.Skins.GetValueOrDefault(enName) ?? [] : [];
        row.Skin.ItemsSource = skins;
        row.Skin.SelectedIndex = skins.Count > 0 ? 0 : -1;
    }

    void ReloadCharacters()
    {
        if (_entry is not null)
        {
            ReloadEntryCharacters();
            return;
        }
        foreach (var row in _rows)
        {
            row.Character.ItemsSource = _lists.Characters;
            row.Character.SelectedIndex = 0;
            row.Variant.ItemsSource = _lists.Variants;
            row.Variant.SelectedIndex = 0;
        }
        UpdateVariantsShown();
    }

    // The variant dropdowns only show for games with variants
    void UpdateVariantsShown()
    {
        foreach (var row in _rows)
        {
            row.Variant.IsVisible = _lists.HasVariants && _entry is null;
            Grid.SetColumnSpan(row.Skin, row.Variant.IsVisible ? 1 : 2);
        }
    }

    /// <summary>The character slots as the state has them: {1: {name, en_name, codename, assets,
    /// skin, skin_name, variant...}}.</summary>
    JsonObject CharactersJson()
    {
        var characters = new JsonObject();
        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            var character = row.CharacterData;
            var skin = row.SkinData;
            var data = character?.DeepClone().AsObject() ?? new JsonObject { ["name"] = "" };
            if (Json.Truthy(skin?["name"])) data["name"] = skin!["name"]!.DeepClone();
            if (Json.Truthy(skin?["en_name"])) data["en_name"] = skin!["en_name"]!.DeepClone();
            if (skin is not null && character is not null) data["assets"] = skin["assets"]?.DeepClone();
            data["assets"] ??= new JsonObject();
            data["skin"] = row.Skin.SelectedIndex;
            if (skin is not null)
            {
                data["skin_name"] = skin["skin_name"]?.DeepClone() ?? "";
                data["en_skin_name"] = skin["en_skin_name"]?.DeepClone() ?? "";
            }
            data["variant"] = row.VariantData?.DeepClone() ?? new JsonObject();
            characters[(i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)] = data;
        }
        return characters;
    }

    public void CharactersChanged(bool includeMains = false)
    {
        var characters = CharactersJson();
        Put($"{Path}.character", characters);
        if (includeMains) Put($"{Path}.mains", characters);
        ToEntry("character");
    }

    /// <summary>The en_name of the character in each slot ("" for none).</summary>
    public List<string> Characters => [.. _rows.Select(r => Py.Str(r.CharacterData?["en_name"]))];

    public void SwapCharacters(int index1, int index2)
    {
        if (index1 < 0 || index1 >= _rows.Count) return;
        if (index2 > _rows.Count - 1 || index2 < 0) index2 = 0;
        using (_app.State.SaveBlock())
        {
            var (a, b) = (_rows[index1], _rows[index2]);
            var (character, skin, variant) = (a.Character.SelectedIndex, a.Skin.SelectedIndex, a.Variant.SelectedIndex);
            SetRow(a, b.Character.SelectedIndex, b.Skin.SelectedIndex, b.Variant.SelectedIndex);
            SetRow(b, character, skin, variant);
            CharactersChanged();
        }
    }

    static void SetRow(CharacterRow row, int character, int skin, int variant)
    {
        row.Character.SelectedIndex = character;
        row.Skin.SelectedIndex = skin < row.Skin.ItemCount ? skin : -1;
        row.Variant.SelectedIndex = variant;
    }

    /// <summary>Selects a character by its en_name (none when it isn't one), with a skin.</summary>
    public void SetCharacter(int slot, string? enName, int skin = 0)
    {
        if (slot < 0 || slot >= _rows.Count) return;
        var row = _rows[slot];
        var index = Math.Max(0, _lists.Characters.FindIndex(o => enName is not null && Py.Str(o.Data?["en_name"]) == enName));
        if (row.Character.SelectedIndex != index) row.Character.SelectedIndex = index;
        var skinIndex = skin < row.Skin.ItemCount ? skin : -1;
        if (row.Skin.SelectedIndex != skinIndex) row.Skin.SelectedIndex = skinIndex;
    }

    /// <summary>Puts a player's mains in the character slots, in order (PlayerWidgetMixin.ApplyMains).</summary>
    public void ApplyMains(JsonNode? mains)
    {
        var current = _rows.Where(r => Json.Truthy(r.CharacterData?["en_name"]))
            .Select(r => new JsonArray(r.CharacterData!["en_name"]!.DeepClone(), r.Skin.SelectedIndex, r.VariantData?["en_name"]?.DeepClone()));
        var arranged = PlayerMains.ArrangeMains(mains, _app.Games.SelectedGame, [.. current], _rows.Count);
        for (var i = 0; i < _rows.Count; i++)
        {
            var (character, skin, variant) = arranged[i];
            SetCharacter(i, character, skin);
            var variantIndex = Math.Max(0, _lists.Variants.FindIndex(o => variant is not null && Py.Str(o.Data?["en_name"]) == variant));
            if (_rows[i].Variant.SelectedIndex != variantIndex) _rows[i].Variant.SelectedIndex = variantIndex;
        }
    }

    // =====================================================
    // DISPLAY
    // =====================================================
    IEnumerable<Control> Elements(string name) => name switch
    {
        "real_name" => [RealName],
        "twitter" or "twitterLabel" or "socials" => [TwitterRow],
        "seed" or "seedLabel" => [SeedRow],
        "birthday" => [Birthday],
        "locationLabel" or "state" or "country" => [LocationRow],
        "characters" => [CharactersPanel],
        "pronoun" => [Pronoun],
        "custom_textbox" => [CustomText],
        _ => [],
    };

    /// <summary>Shows or hides one of the fields from the display options.</summary>
    public void SetElementVisible(string name, bool visible)
    {
        _display.Add(name);
        if (visible) _hidden.Remove(name);
        else _hidden.Add(name);
        UpdateVisibility();
    }

    public void SetDetailsShown(bool shown)
    {
        _detailsShown = shown;
        UpdateDetailsButton();
        UpdateVisibility();
    }

    public bool DetailsShown => _detailsShown;

    void UpdateDetailsButton()
    {
        DetailsIcon.Kind = _detailsShown ? "arrow_down" : "arrow_right";
        ToolTip.SetTip(DetailsButton, Tr.App(_detailsShown ? "Hide details" : "Show details"));
    }

    void UpdateVisibility()
    {
        foreach (var control in _display.Concat(DetailElements).SelectMany(Elements).Distinct()) control.IsVisible = true;
        foreach (var name in _display.Concat(DetailElements))
        {
            var folded = !_detailsShown && DetailElements.Contains(name);
            if (_hidden.Contains(name) || folded)
                foreach (var control in Elements(name)) control.IsVisible = false;
        }
        BottomButtons.IsVisible = _detailsShown;
        // Folded away, the rows the details are on aren't shown either
        Details.IsVisible = _detailsShown || Details.Children.Any(c => c.IsVisible && c != BottomButtons);
    }

    // =====================================================
    // PLAYER POSITION
    // =====================================================
    /// <summary>What a card holds, to give to another.</summary>
    sealed record Snapshot(string Team, string Name, string RealName, string Twitter, string Pronoun, string Custom, int Country, int State,
        int Seed, bool Birthday, List<(int Character, int Skin, int Variant)> Rows, JsonObject Extras, JsonObject Socials);

    static readonly string[] SwappedKeys = ["online_avatar", "id", "seed", "wins", "losses", "winPercentage", "city"];

    Snapshot Take() => new(SponsorText, GamerTag, RealName.Text ?? "", Twitter.Text ?? "", Pronoun.Text ?? "", CustomText.Text ?? "",
        Country.SelectedIndex, State.SelectedIndex, SeedValue, Birthday.IsChecked == true,
        [.. _rows.Select(r => (r.Character.SelectedIndex, r.Skin.SelectedIndex, r.Variant.SelectedIndex))],
        new JsonObject(SwappedKeys.Select(k => KeyValuePair.Create(k, _app.State.Get($"{Path}.{k}")))), _otherSocials.DeepClone().AsObject());

    void Put(Snapshot s)
    {
        Country.SelectedIndex = s.Country;
        State.SelectedIndex = s.State;
        for (var i = 0; i < Math.Min(_rows.Count, s.Rows.Count); i++) SetRow(_rows[i], s.Rows[i].Character, s.Rows[i].Skin, s.Rows[i].Variant);
        Seed.Value = s.Seed;
        Birthday.IsChecked = s.Birthday;
        CustomText.Text = s.Custom;
        // Only once every field is set, so the name handlers run on the final name
        Sponsor.Text = s.Team;
        TagBox.Text = s.Name;
        RealName.Text = s.RealName;
        Twitter.Text = s.Twitter;
        Pronoun.Text = s.Pronoun;
        foreach (var (key, text) in new[] { ("team", s.Team), ("name", s.Name), ("real_name", s.RealName), ("twitter", s.Twitter), ("pronoun", s.Pronoun) })
            CommitText(key, text);
        NameDone();
        ExportPlayerId(s.Extras["id"]);
        foreach (var key in SwappedKeys.Where(k => k != "id")) Put($"{Path}.{key}", s.Extras[key]);
        SetOtherSocials(s.Socials);
    }

    /// <summary>Swaps this player's data with other's. With emitIdChanged false, IdChanged isn't
    /// raised for the new ids, for callers that move the stats themselves.</summary>
    public void SwapWith(PlayerCard other, bool emitIdChanged = true)
    {
        if (other == this) return;
        var oldIds = new[] { _app.State.Get($"{Path}.id"), _app.State.Get($"{other.Path}.id") };
        using (_app.State.SaveBlock())
        {
            _swapping = other._swapping = true;
            try
            {
                var (mine, theirs) = (Take(), other.Take());
                other.Put(mine);
                Put(theirs);
            }
            finally { _swapping = other._swapping = false; }
        }
        if (!emitIdChanged) return;
        if (!Py.Same(_app.State.Get($"{Path}.id"), oldIds[0])) IdChanged?.Invoke();
        if (!Py.Same(_app.State.Get($"{other.Path}.id"), oldIds[1])) other.IdChanged?.Invoke();
    }

    public void EmitIdChanged() => IdChanged?.Invoke();

    // =====================================================
    // PLAYER DATA
    // =====================================================
    /// <summary>Loads a player (the provider's, the player database's or a web client's), over what
    /// the card has unless clear is false. What the player database has on them comes first unless
    /// dontLoadFromDb; their mains go in the character slots unless noMains.</summary>
    public void SetData(JsonObject data, bool dontLoadFromDb = false, bool clear = true, bool noMains = false, bool enrichBlocking = true)
    {
        if (_entry is not null)
        {
            _entry.SetData(data, !dontLoadFromDb, clear, noMains, enrichBlocking);
            return;
        }
        data = data.DeepClone().AsObject();
        using var _ = _app.State.SaveBlock();
        using var loading = LoadingData();
        if (clear) Clear(noMains);

        // The player database's data, which the incoming data overwrites
        if (!dontLoadFromDb && _app.Players.GetPlayer(PlayerDb.GetTag(data)) is { } item)
        {
            SetData(item, dontLoadFromDb: true, clear: false, noMains: noMains, enrichBlocking: enrichBlocking);
            if (_app.Settings.Get("general.disable_overwrite", false))
                foreach (var (key, value) in item) data[key] = value?.DeepClone();
        }

        // What the provider can add (mains of a linked account...), cached
        data = _app.Tournament.EnrichPlayer(data, enrichBlocking);
        var country = Py.Text(data["country_code"]);
        string Censored(string key) => _app.BadWords.Censor(Py.Str(data[key]), country) ?? "";

        void SetText(string key, TextBox box)
        {
            if (!Json.Truthy(data[key]) || Py.Str(data[key]) == (box.Text ?? "")) return;
            box.Text = Censored(key);
            CommitText(key, box.Text);
        }

        if (Json.Truthy(data["gamerTag"]) && Py.Str(data["gamerTag"]) != GamerTag)
        {
            TagBox.Text = _app.BadWords.Censor(Py.Str(data["gamerTag"]), country);
            CommitText("name", TagBox.Text);
            NameDone();
        }
        if (Json.Truthy(data["prefix"]) && Py.Str(data["prefix"]) != SponsorText)
        {
            Sponsor.Text = _app.BadWords.Censor(Py.Str(data["prefix"]), country);
            CommitText("team", Sponsor.Text);
            NameDone();
        }
        if (Json.Truthy(data["name"]) && Py.Str(data["name"]) != (RealName.Text ?? ""))
        {
            RealName.Text = Censored("name");
            CommitText("real_name", RealName.Text);
        }
        if (Json.Truthy(data["avatar"])) ExportPlayerImages(data["avatar"]);
        if (Json.Truthy(data["id"])) ExportPlayerId(data["id"]);
        if (Json.Truthy(data["city"])) ExportPlayerCity(data["city"]);
        if (Json.Truthy(data["twitter"]) && Py.Str(data["twitter"]) != (Twitter.Text ?? ""))
        {
            SetText("twitter", Twitter);
            ExportSocials();
        }
        if (Json.Truthy(data["socials"]))
        {
            // Added to the ones loaded from the database before, so accounts only typed in here stay
            var incoming = new JsonObject();
            foreach (var (platform, handle) in Socials.Clean(data["socials"]))
                incoming[platform] = _app.BadWords.Censor(Py.Str(handle), country);
            SetOtherSocials(Socials.Merge(_otherSocials, incoming));
        }
        if (Json.Truthy(data["custom_textbox"]) && Py.Str(data["custom_textbox"]) != (CustomText.Text ?? ""))
            CustomText.Text = Censored("custom_textbox").Replace("\\n", "\n");
        if (Json.Truthy(data["pronoun"]) && Py.Str(data["pronoun"]) != (Pronoun.Text ?? ""))
        {
            Pronoun.Text = Censored("pronoun");
            CommitText("pronoun", Pronoun.Text);
        }
        if (Json.Truthy(data["country_code"]))
        {
            var index = Math.Max(0, _lists.Countries.FindIndex(o => o.Data is { Count: > 0 } d && Py.Str(d["code"]) == country));
            if (Country.SelectedIndex != index) Country.SelectedIndex = index;
        }
        if (Json.Truthy(data["state_code"]) && State.ItemsSource is List<Option> states)
        {
            var code = Py.Str(data["state_code"]);
            var index = Math.Max(0, states.FindIndex(o => o.Data is { Count: > 0 } d && Py.Str(d["original_code"]) == code));
            if (State.SelectedIndex != index) State.SelectedIndex = index;
        }
        if (Json.Truthy(data["mains"]) && !noMains) ApplyMains(data["mains"]);
        if (data["seed"] is { } seed && Py.Int(seed) is { } seedValue)
        {
            if (seedValue > 0) Put($"{Path}.seed", seedValue);
            Seed.Value = Math.Max(0, seedValue);
        }
        foreach (var key in new[] { "wins", "losses", "winPercentage" })
            if (data[key] is { } value) Put($"{Path}.{key}", value.DeepClone());
        if (Json.Truthy(data["city"])) Put($"{Path}.city", data["city"]!.DeepClone());
        ApplySeedOverride(data);
    }

    public void SetLosers(bool value)
    {
        _losers = value;
        ExportMergedName();
    }

    public void Clear(bool noMains = false)
    {
        if (_entry is not null)
        {
            ClearEntry(noMains);
            return;
        }
        using (_app.State.SaveBlock())
        {
            foreach (var (key, box) in new (string, TextBox)[] { ("team", Sponsor), ("real_name", RealName), ("twitter", Twitter) })
                if (!string.IsNullOrEmpty(box.Text))
                {
                    box.Text = "";
                    CommitText(key, "");
                    if (key == "team") NameDone();
                    if (key == "twitter") ExportSocials();
                }
            foreach (var (key, box) in new (string, AutoCompleteBox)[] { ("name", TagBox), ("pronoun", Pronoun) })
                if (!string.IsNullOrEmpty(box.Text))
                {
                    box.Text = "";
                    CommitText(key, "");
                    if (key == "name") NameDone();
                }
            Seed.Value = 0;
            Put($"{Path}.seed", 0);
            if (!string.IsNullOrEmpty(CustomText.Text)) CustomText.Text = "";
            Country.SelectedIndex = 0;
            State.SelectedIndex = 0;
            Birthday.IsChecked = false;
            if (!noMains)
                foreach (var row in _rows)
                {
                    row.Character.SelectedIndex = 0;
                    row.Variant.SelectedIndex = 0;
                }
            SetOtherSocials([]);
        }
        foreach (var key in new[] { "online_avatar", "wins", "losses", "winPercentage" }) Drop($"{Path}.{key}");
    }

    // =====================================================
    // PLAYER DATABASE
    // =====================================================
    public void SavePlayerToDb()
    {
        var player = new JsonObject
        {
            ["prefix"] = SponsorText,
            ["gamerTag"] = GamerTag,
            ["name"] = RealName.Text ?? "",
            ["twitter"] = Twitter.Text ?? "",
            ["socials"] = SocialsJson(),
            ["pronoun"] = Pronoun.Text ?? "",
            ["custom_textbox"] = string.Join("\\n", (CustomText.Text ?? "").Split('\n').Select(l => l.TrimEnd('\r'))),
        };
        if (Json.Truthy(_app.Games.SelectedGame["codename"]))
        {
            var mains = new JsonArray();
            foreach (var row in _rows)
                if (Json.Truthy(row.CharacterData?["en_name"]))
                    mains.Add(new JsonArray(row.CharacterData!["en_name"]!.DeepClone(), Math.Max(0, row.Skin.SelectedIndex),
                        Py.Str(row.VariantData?["en_name"])));
            player["mains"] = new JsonObject { [Py.Str(_app.Games.SelectedGame["codename"])] = mains };
        }
        if (SelectedData(Country) is { Count: > 0 } country) player["country_code"] = country["code"]?.DeepClone();
        if (SelectedData(State) is { Count: > 0 } state) player["state_code"] = state["code"]?.DeepClone();
        _app.Players.AddPlayers([player], overwrite: true);
        _app.Pronouns.Add(Pronoun.Text);
        CharactersChanged(includeMains: true);
        ManageSaveText();
    }

    void ManageSaveText() => SaveText.Text = Tr.App(_app.Players.HasPlayer(CurrentPlayerTag) ? "Update player" : "Save new player");

    public string SaveButtonText => SaveText.Text ?? "";

    // =====================================================
    // EXPORTS
    // =====================================================
    JsonObject SocialsJson()
    {
        var socials = new JsonObject { ["twitter"] = Twitter.Text ?? "" };
        foreach (var (platform, handle) in _otherSocials) socials[platform] = handle?.DeepClone();
        return Socials.Clean(socials);
    }

    void SetOtherSocials(JsonObject others)
    {
        others = Socials.Clean(others);
        others.Remove("twitter");
        if (Core.Json.SameValue(others, _otherSocials)) return;
        _otherSocials = others;
        ExportSocials();
    }

    void ExportSocials()
    {
        Put($"{Path}.socials", SocialsJson());
        SyncSocialsButton();
        DataChanged?.Invoke();
    }

    void ExportPlayerImages(JsonNode? onlineAvatar = null)
    {
        Put($"{Path}.online_avatar", onlineAvatar);
        // Local avatar, sponsor logos and custom data, kept up to date
        if (_entry is null) _app.Export.ExportPlayerMedia(GamerTag, SponsorText, Path);
    }

    void NameChanged()
    {
        var merged = SponsorText + " " + GamerTag;
        if (merged != _lastExportedName)
        {
            ExportMergedName();
            ExportPlayerImages();
            ExportPlayerId();
        }
        _lastExportedName = merged;
    }

    void ExportMergedName()
    {
        var merged = (SponsorText != "" ? SponsorText + " | " : "") + GamerTag;
        var nameOnly = GamerTag;
        if (_losers)
        {
            merged += " [L]";
            nameOnly += " [L]";
        }
        Put($"{Path}.mergedName", merged);
        Put($"{Path}.mergedOnlyName", nameOnly);
    }

    void ExportPlayerId(JsonNode? id = null)
    {
        if (Py.Same(_app.State.Get($"{Path}.id"), id)) return;
        Put($"{Path}.id", id);
        // While swapping the id goes through other values: SwapWith says so once
        if (!_swapping) IdChanged?.Invoke();
    }

    void ExportPlayerCity(JsonNode? city)
    {
        if (!Py.Same(_app.State.Get($"{Path}.city"), city)) Put($"{Path}.city", city);
    }

    // =====================================================
    // FOR THE SCOREBOARD AND TESTS
    // =====================================================
    /// <summary>Types a field and finishes editing it, as the user does.</summary>
    public void Type(string field, string text)
    {
        switch (field)
        {
            case "team": Sponsor.Text = text; CommitText("team", text); NameDone(); break;
            case "name": TagBox.Text = text; CommitText("name", text); NameDone(); break;
            case "real_name": RealName.Text = text; CommitText("real_name", text); break;
            case "twitter": Twitter.Text = text; CommitText("twitter", text); ExportSocials(); break;
            case "pronoun": Pronoun.Text = text; CommitText("pronoun", text); break;
            case "custom_textbox": CustomText.Text = text; break;
        }
    }

    public void SetCountry(string? code) =>
        Country.SelectedIndex = Math.Max(0, _lists.Countries.FindIndex(o => code is not null && o.Data is { Count: > 0 } d && Py.Str(d["code"]) == code));

    public void SetState(string? code) => State.SelectedIndex = State.ItemsSource is List<Option> states
        ? Math.Max(0, states.FindIndex(o => code is not null && o.Data is { Count: > 0 } d && Py.Str(d["code"]) == code)) : 0;

    public void SetSeed(int seed) => Seed.Value = seed;
}
