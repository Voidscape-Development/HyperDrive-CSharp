using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Controls;
using HyperDrive.App.Services;
using HyperDrive.Core.Players;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>
/// The card on a <see cref="PlayerEntry"/>: the player list's players and the team battle's (with
/// their active and eliminated boxes and their counter) use the scoreboard's card as Python's
/// widgets did, but their data and the state keys they write are the entry's. The card shows what
/// the entry has and sends it what's edited; it writes nothing to the state itself.
/// </summary>
public partial class PlayerCard
{
    readonly PlayerEntry? _entry;
    // Showing the entry's values: the fields' events aren't sent back to it
    bool _loading;
    CheckBox? _active, _dead;
    NumericUpDown? _spinner;
    TextBlock? _spinnerLabel, _status;

    /// <summary>A card showing entry, and battle's battle part when it's a team battle player.</summary>
    public PlayerCard(AppServices app, PlayerEntry entry, BattlePlayer? battle = null)
        : this(app, ScoreboardLists.Shared(app), entry.Path, entry.Index, battle?.Team ?? 0, entry)
    {
        Battle = battle;
        if (battle is not null) AddBattleRow(battle);
    }

    public PlayerEntry? Entry => _entry;
    public BattlePlayer? Battle { get; }

    // On an entry, the entry writes the state
    void Put(string key, JsonNode? value)
    {
        if (_entry is null) _app.State.Set(key, value);
    }

    void Drop(string key)
    {
        if (_entry is null) _app.State.Unset(key);
    }

    /// <summary>The character dropdowns open the character grid, with the player's saved mains first.</summary>
    void AttachPicker(CharacterRow row) => CharacterPicker.Attach(_app, row.Character, row.Skin, row.Variant,
        () => CharacterPicker.MainsOf(_app.Players.GetPlayer(CurrentPlayerTag), _app.Games.SelectedGame));

    // =====================================================
    // FOLLOWING THE ENTRY
    // =====================================================
    void FollowEntry()
    {
        // The entry has no birthday, free text or variants
        SetElementVisible("birthday", false);
        SetElementVisible("custom_textbox", false);
        void Changed() => Panels.Py.OnUi(LoadEntry);
        AttachedToVisualTree += (_, _) =>
        {
            _entry!.Changed += Changed;
            LoadEntry();
        };
        DetachedFromVisualTree += (_, _) => _entry!.Changed -= Changed;
        LoadEntry();
        _loading = false;
    }

    /// <summary>A field was edited: sent to the entry.</summary>
    void ToEntry(string key)
    {
        if (_entry is not { } entry || _loading) return;
        switch (key)
        {
            case "name": entry.SetText(key, GamerTag); break;
            case "team": entry.SetText(key, SponsorText); break;
            case "real_name": entry.SetText(key, RealName.Text ?? ""); break;
            case "twitter": entry.SetText(key, Twitter.Text ?? ""); break;
            case "pronoun": entry.SetText(key, Pronoun.Text ?? ""); break;
            case "seed": entry.SetSeed(SeedValue); break;
            case "country":
                // The entry has countries by their key, which is their code but for countries named by initials
                var code = Py.Str(SelectedData(Country)?["code"]);
                entry.SetCountry(code == "" ? null : _app.Countries.All.FirstOrDefault(p => Py.Str(p.Value["code"]) == code).Key ?? code);
                break;
            case "state": entry.SetState(Py.Str(SelectedData(State)?["original_code"])); break;
            case "character":
                for (var i = 0; i < Math.Min(_rows.Count, entry.Characters.Count); i++)
                {
                    var character = Py.Str(_rows[i].CharacterData?["en_name"]);
                    (string?, int) slot = (character == "" ? null : character, Math.Max(0, _rows[i].Skin.SelectedIndex));
                    if (entry.Characters[i] != slot) entry.SetCharacter(i, slot.Item1, slot.Item2);
                }
                break;
        }
    }

    /// <summary>Shows what the entry has.</summary>
    public void LoadEntry()
    {
        if (_entry is not { } entry) return;
        var was = _loading;
        _loading = true;
        try
        {
            foreach (var (box, key) in new (Control, string)[] { (Sponsor, "team"), (TagBox, "name"), (RealName, "real_name"), (Twitter, "twitter"), (Pronoun, "pronoun") })
            {
                var value = entry.Text(key);
                if (box.IsKeyboardFocusWithin) continue;
                if (box is TextBox text && (text.Text ?? "") != value) text.Text = value;
                if (box is AutoCompleteBox auto && (auto.Text ?? "") != value) auto.Text = value;
            }
            var code = entry.Country is null ? "" : Py.Str(_app.Countries.GetBasicCountryInfo(entry.Country)?["code"]);
            var country = Math.Max(0, _lists.Countries.FindIndex(o => code != "" && Py.Str(o.Data?["code"]) == code));
            if (Country.SelectedIndex != country) Country.SelectedIndex = country;
            if (State.ItemsSource is List<Option> states)
            {
                var state = Math.Max(0, states.FindIndex(o => entry.State is not null && Py.Str(o.Data?["original_code"]) == entry.State));
                if (State.SelectedIndex != state) State.SelectedIndex = state;
            }
            if (SeedValue != entry.Seed) Seed.Value = entry.Seed;
            if (_rows.Count != entry.Characters.Count) SetCharactersPerPlayer(entry.Characters.Count);
            for (var i = 0; i < entry.Characters.Count; i++) SetCharacter(i, entry.Characters[i].Key, entry.Characters[i].Skin);
            // Its other socials, for saving it to the player database
            _otherSocials = Socials.Clean(_app.State.Get($"{Path}.socials"));
            _otherSocials.Remove("twitter");
            ManageSaveText();
            RefreshBattle();
        }
        finally { _loading = was; }
    }

    void ClearEntry(bool noMains)
    {
        if (Battle is { } battle) battle.Clear();
        else _entry!.Clear(noMains);
    }

    void ReloadEntryCharacters()
    {
        _loading = true;
        try
        {
            foreach (var row in _rows)
            {
                row.Character.ItemsSource = _lists.Characters;
                row.Variant.ItemsSource = _lists.Variants;
            }
            UpdateVariantsShown();
        }
        finally { _loading = false; }
        LoadEntry();
    }

    // =====================================================
    // FOR THE PLAYER LIST AND THE TEAM BATTLE
    // =====================================================
    /// <summary>A text field by its key (name, team, real_name, twitter, pronoun).</summary>
    public Control Field(string key) => key switch
    {
        "name" => TagBox,
        "team" => Sponsor,
        "real_name" => RealName,
        "twitter" => Twitter,
        _ => Pronoun,
    };

    /// <summary>Shows or hides the fields of a display option (<see cref="PlayerDisplay"/>'s keys), or
    /// the sponsor ("sponsor").</summary>
    public void SetShown(string key, bool shown)
    {
        if (key == "sponsor")
        {
            // The tag takes the sponsor's room
            Sponsor.IsVisible = shown;
            Grid.SetColumn(TagBox, shown ? 1 : 0);
            Grid.SetColumnSpan(TagBox, shown ? 1 : 2);
            return;
        }
        // A team battle player has no seed
        if (key == "show_seed" && Battle is not null) shown = false;
        foreach (var name in key switch
        {
            "show_name" => ["real_name"],
            "show_social" => ["twitter"],
            "show_location" => ["country"],
            "show_pronouns" => ["pronoun"],
            "show_characters" => ["characters"],
            "show_seed" => new[] { "seed" },
            _ => [],
        })
            SetElementVisible(name, shown);
        // The pronouns take the real name's room
        Grid.SetColumn(Pronoun, RealName.IsVisible ? 1 : 0);
        Grid.SetColumnSpan(Pronoun, RealName.IsVisible ? 1 : 2);
    }

    /// <summary>Moves the card's player where its grip was let go (on another of groups' cards): in
    /// a group they move one place at a time, across groups they swap (PlayerDrag.py).</summary>
    public static void Drop(IReadOnlyList<IReadOnlyList<PlayerCard>> groups, PlayerCard source, Point point, Action<PlayerCard, PlayerCard> swap)
    {
        if (TopLevel.GetTopLevel(source) is not { } top) return;
        var target = groups.SelectMany(g => g).FirstOrDefault(c => c != source && c.IsEffectivelyVisible
            && c.TranslatePoint(new Point(), top) is { } at && new Rect(at, c.Bounds.Size).Contains(point));
        if (target is null) return;
        using (source._app.State.SaveBlock())
            foreach (var (a, b) in ScoreboardView.MovePairs(groups, source, target)) swap(a, b);
    }

    // =====================================================
    // TEAM BATTLE
    // =====================================================
    void AddBattleRow(BattlePlayer battle)
    {
        _status = new TextBlock { FontSize = 10, FontWeight = FontWeight.Bold, FontStyle = FontStyle.Italic, Classes = { "muted" } };
        _active = new CheckBox { Content = Tr.App("Active") };
        _dead = new CheckBox { Content = Tr.App("Eliminated") };
        _spinner = new NumericUpDown { Minimum = 0, FormatString = "0", Increment = 1, Width = 110 };
        _spinnerLabel = new TextBlock { Classes = { "muted" }, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        _active.IsCheckedChanged += (_, _) =>
        {
            if (!_loading) battle.SetActiveStatus(_active.IsChecked == true);
        };
        _dead.IsCheckedChanged += (_, _) =>
        {
            if (!_loading) battle.SetEliminatedStatus(_dead.IsChecked == true);
        };
        _spinner.ValueChanged += (_, _) =>
        {
            if (!_loading) battle.SetSpinner((int)(_spinner.Value ?? 0));
        };
        var content = (StackPanel)Card.Child!;
        content.Children.Insert(0, _status);
        content.Children.Insert(content.Children.IndexOf(CharactersPanel) + 1, new WrapPanel
        {
            ItemSpacing = 14, LineSpacing = 4,
            Children = { _active, _dead, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _spinnerLabel, _spinner } } },
        });
        SetShown("show_seed", false);
        battle.Changed += () => Panels.Py.OnUi(RefreshBattle);
        battle.ActiveChanged += _ => Panels.Py.OnUi(RefreshBattle);
        battle.EliminatedChanged += _ => Panels.Py.OnUi(RefreshBattle);
        battle.SpinnerChanged += () => Panels.Py.OnUi(RefreshBattle);
        RefreshBattle();
    }

    void RefreshBattle()
    {
        if (Battle is not { } b || _active is null) return;
        var was = _loading;
        _loading = true;
        try
        {
            _active.IsChecked = b.IsActive;
            _dead!.IsChecked = b.IsEliminated;
            _spinner!.Maximum = Math.Max(b.Default, 0);
            _spinner.Value = b.Spinner;
            _spinnerLabel!.Text = Tr.App(b.Mode == TeamBattleMode.StockPool ? "STOCKS/LIVES" : "GAMES WON");
            _status!.Text = b.StatusText;
            _status.IsVisible = b.StatusShown;
            Card[!Border.BorderBrushProperty] = this.GetResourceObservable(b.IsActive ? "HdAccent" : "HdBorder").ToBinding();
            Opacity = b.IsEliminated ? 0.6 : 1;
        }
        finally { _loading = was; }
    }
}
