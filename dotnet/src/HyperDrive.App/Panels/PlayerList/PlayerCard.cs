using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using HyperDrive.Core;

namespace HyperDrive.App.Panels;

/// <summary>The player fields that can be shown or hidden (DisplayOptions.py): text and setting key.</summary>
public static class PlayerDisplay
{
    public static readonly (string Text, string Key)[] Elements =
    [
        ("Real Name", "show_name"), ("Socials", "show_social"), ("Seed", "show_seed"),
        ("Location", "show_location"), ("Characters", "show_characters"), ("Pronouns", "show_pronouns"),
    ];

    /// <summary>Whether a field is shown: the choice under settingsKey, else display_options'.</summary>
    public static bool IsShown(AppServices app, string? settingsKey, string key) =>
        app.Settings.Get(settingsKey is null ? $"display_options.{key}" : $"{settingsKey}.{key}",
            app.Settings.Get($"display_options.{key}", true));

    /// <summary>The eye button's menu: the fields to show, kept under settingsKey (display_options
    /// itself when null).</summary>
    public static MenuFlyout Menu(AppServices app, string? settingsKey, IEnumerable<string> keys, Action changed)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuItem { Header = Tr.App("Players"), IsEnabled = false });
        foreach (var (text, key) in Elements.Where(e => keys.Contains(e.Key)))
        {
            var item = new MenuItem { Header = Tr.App(text), ToggleType = MenuItemToggleType.CheckBox, IsChecked = IsShown(app, settingsKey, key) };
            item.Click += (_, _) =>
            {
                app.Settings.Set(settingsKey is null ? $"display_options.{key}" : $"{settingsKey}.{key}", item.IsChecked);
                changed();
            };
            menu.Items.Add(item);
        }
        return menu;
    }
}

/// <summary>
/// A player's card in the player list and the team battle: sponsor and tag, characters, then
/// the details that can be folded away (location, socials, pronouns, seed). A team battle
/// player also has their active and eliminated boxes and their counter.
/// </summary>
public sealed class PlayerCard : Border
{
    readonly AppServices _app;
    readonly Dictionary<string, TextBox> _texts = [];
    readonly ComboBox _country = new() { HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 320 };
    readonly ComboBox _state = new() { HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 320 };
    readonly NumericUpDown _seed = new() { Minimum = 0, Maximum = 9999, FormatString = "0", Increment = 1, MinWidth = 100 };
    readonly StackPanel _characters = new() { Spacing = 4 };
    readonly StackPanel _details = new() { Spacing = 6 };
    readonly Dictionary<string, Control[]> _groups = [];
    readonly List<string> _countryCodes;
    List<string> _stateCodes = [];
    bool _filling;

    readonly TextBox _name;
    readonly CheckBox? _active, _dead;
    readonly NumericUpDown? _spinner;
    readonly TextBlock? _spinnerLabel, _status;

    public PlayerCard(AppServices app, PlayerEntry entry, BattlePlayer? battle = null)
    {
        (_app, Entry, Battle) = (app, entry, battle);
        Classes.Add("playerCard");
        Padding = new Thickness(10);
        CornerRadius = new CornerRadius(6);
        BorderThickness = new Thickness(1);
        this[!BackgroundProperty] = this.GetResourceObservable("HdRaised").ToBinding();
        this[!BorderBrushProperty] = this.GetResourceObservable("HdBorder").ToBinding();
        MinWidth = 220;

        _countryCodes = ["", .. app.Countries.All.OrderBy(c => Json.PyText(c.Value["display_name"] ?? c.Value["name"])).Select(c => c.Key)];
        _country.ItemsSource = _countryCodes.Select(c => c == "" ? "" : $"{Json.PyText(app.Countries.All[c]["display_name"] ?? app.Countries.All[c]["name"])} ({c})").ToList();
        _country.SelectionChanged += (_, _) =>
        {
            if (!_filling && _country.SelectedIndex >= 0) Entry.SetCountry(_countryCodes[_country.SelectedIndex]);
        };
        _state.SelectionChanged += (_, _) =>
        {
            if (!_filling && _state.SelectedIndex >= 0 && _state.SelectedIndex < _stateCodes.Count) Entry.SetState(_stateCodes[_state.SelectedIndex]);
        };
        _seed.ValueChanged += (_, _) =>
        {
            if (!_filling) Entry.SetSeed((int)(_seed.Value ?? 0));
        };

        // Title row: status, number, clear, move up and down, fold
        Title = new TextBlock { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Clear = IconButton("undo", Tr.App("Clear"));
        MoveUp = IconButton("arrow_up", Tr.App("Move up"));
        MoveDown = IconButton("arrow_down", Tr.App("Move down"));
        DetailsButton = IconButton("chevron_down", Tr.App("Show details"));
        Clear.Click += (_, _) =>
        {
            if (battle is not null) battle.Clear();
            else Entry.Clear();
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { Clear, MoveUp, MoveDown, DetailsButton } };
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Right);
        var title = new DockPanel { Children = { buttons } };
        if (battle is not null)
        {
            _status = new TextBlock { FontSize = 10, FontWeight = FontWeight.Bold, FontStyle = FontStyle.Italic, Classes = { "muted" }, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(_status, Avalonia.Controls.Dock.Left);
            title.Children.Add(_status);
        }
        title.Children.Add(Title);

        var names = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,6,3*") };
        var team = Text("team", Tr.T("Form", "Sponsor"));
        var name = Text("name", Tr.T("Form", "Player tag"));
        Grid.SetColumn(name, 2);
        names.Children.Add(team);
        names.Children.Add(name);
        _groups["sponsor"] = [team];
        _name = name;

        var location = Row(new Icon { Kind = "location", VerticalAlignment = VerticalAlignment.Center }, _country, _state);
        var twitter = Text("twitter", "Twitter");
        var pronoun = Text("pronoun", Tr.App("Pronouns"));
        var realName = Text("real_name", Tr.T("Form", "Real name"));
        var seed = Row(new TextBlock { Text = Tr.App("Seed"), VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" } }, _seed);
        _details.Children.AddRange([realName, location, twitter, pronoun, seed]);
        _groups["show_name"] = [realName];
        _groups["show_location"] = [location];
        _groups["show_social"] = [twitter];
        _groups["show_pronouns"] = [pronoun];
        _groups["show_characters"] = [_characters];
        _groups["show_seed"] = [seed];
        seed.IsVisible = false;

        var content = new StackPanel { Spacing = 6, Children = { title, names, _characters } };
        if (battle is not null)
        {
            _active = new CheckBox { Content = Tr.App("Active") };
            _dead = new CheckBox { Content = Tr.App("Eliminated") };
            _spinner = new NumericUpDown { Minimum = 0, FormatString = "0", Increment = 1, Width = 110 };
            _spinnerLabel = new TextBlock { Classes = { "muted" }, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            _active.IsCheckedChanged += (_, _) =>
            {
                if (!_filling) battle.SetActiveStatus(_active.IsChecked == true);
            };
            _dead.IsCheckedChanged += (_, _) =>
            {
                if (!_filling) battle.SetEliminatedStatus(_dead.IsChecked == true);
            };
            _spinner.ValueChanged += (_, _) =>
            {
                if (!_filling) battle.SetSpinner((int)(_spinner.Value ?? 0));
            };
            content.Children.Add(new WrapPanel
            {
                ItemSpacing = 14, LineSpacing = 4,
                Children = { _active, _dead, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _spinnerLabel, _spinner } } },
            });
            battle.Changed += () => Py.OnUi(Refresh);
            battle.ActiveChanged += _ => Py.OnUi(Refresh);
            battle.EliminatedChanged += _ => Py.OnUi(Refresh);
            battle.SpinnerChanged += () => Py.OnUi(Refresh);
        }
        content.Children.Add(_details);
        Child = content;

        DetailsButton.Click += (_, _) => SetDetailsShown(!DetailsShown);
        entry.Changed += () => Py.OnUi(Refresh);
        Refresh();
    }

    public PlayerEntry Entry { get; }
    public BattlePlayer? Battle { get; }
    public TextBlock Title { get; }
    public Button Clear { get; }
    public Button MoveUp { get; }
    public Button MoveDown { get; }
    public Button DetailsButton { get; }
    public bool DetailsShown { get; private set; } = true;

    /// <summary>The text field of a key (name, team, twitter...).</summary>
    public TextBox Field(string key) => _texts[key];

    static Button IconButton(string icon, string tip)
    {
        var button = new Button { Content = new Icon { Kind = icon }, Padding = new Thickness(4), Classes = { "bar" } };
        ToolTip.SetTip(button, tip);
        return button;
    }

    static StackPanel Row(params Control[] controls)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(",", controls.Select((c, i) => c is ComboBox ? "*" : "Auto"))) };
        for (var i = 0; i < controls.Length; i++)
        {
            Grid.SetColumn(controls[i], i);
            if (i > 0) controls[i].Margin = new Thickness(6, 0, 0, 0);
            grid.Children.Add(controls[i]);
        }
        return new StackPanel { Children = { grid } };
    }

    TextBox Text(string key, string placeholder)
    {
        var box = new TextBox { PlaceholderText = placeholder };
        ToolTip.SetTip(box, placeholder);
        box.LostFocus += (_, _) => Commit(key);
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Commit(key);
        };
        _texts[key] = box;
        return box;
    }

    void Commit(string key)
    {
        if (!_filling) Entry.SetText(key, _texts[key].Text ?? "");
    }

    /// <summary>Shows or hides a field group (a display option's key, or "sponsor").</summary>
    public void SetShown(string group, bool shown)
    {
        foreach (var control in _groups.GetValueOrDefault(group) ?? []) control.IsVisible = shown;
        if (group != "sponsor") return;
        // The tag takes the sponsor's room
        Grid.SetColumn(_name, shown ? 2 : 0);
        Grid.SetColumnSpan(_name, shown ? 1 : 3);
    }

    /// <summary>Folds the details away, keeping the tag, sponsor and characters.</summary>
    public void SetDetailsShown(bool shown)
    {
        DetailsShown = shown;
        _details.IsVisible = shown;
        DetailsButton.Content = new Icon { Kind = shown ? "chevron_down" : "arrow_right" };
        ToolTip.SetTip(DetailsButton, Tr.App(shown ? "Hide details" : "Show details"));
    }

    /// <summary>Shows the seed field (the player list's players have one).</summary>
    public void ShowSeed(bool shown) => SetShown("show_seed", shown);

    // =====================================================
    // SHOWING THE VALUES
    // =====================================================
    public void Refresh()
    {
        _filling = true;
        try
        {
            Title.Text = $"{Tr.App("Player")} {Entry.Index}";
            foreach (var (key, box) in _texts)
                if (box.Text != Entry.Text(key) && !box.IsFocused) box.Text = Entry.Text(key);
            _country.SelectedIndex = Math.Max(_countryCodes.IndexOf(Entry.Country ?? ""), 0);
            var states = Entry.Country is null ? [] : (_app.Countries.GetStates(Entry.Country) ?? []).Select(p => p.Value).OfType<JsonObject>().ToList();
            var codes = states.Select(s => Json.PyText(s["original_code"])).Prepend("").ToList();
            if (!codes.SequenceEqual(_stateCodes))
            {
                _stateCodes = codes;
                _state.ItemsSource = states.Select(s => $"{Json.PyText(s["name"])} ({Json.PyText(s["code"])})").Prepend("").ToList();
            }
            _state.SelectedIndex = Math.Max(_stateCodes.IndexOf(Entry.State ?? ""), 0);
            if (_seed.Value != Entry.Seed) _seed.Value = Entry.Seed;
            RefreshCharacters();
            if (Battle is { } b)
            {
                _active!.IsChecked = b.IsActive;
                _dead!.IsChecked = b.IsEliminated;
                _spinner!.Maximum = Math.Max(b.Default, 0);
                _spinner.Value = b.Spinner;
                _spinnerLabel!.Text = Tr.App(b.Mode == TeamBattleMode.StockPool ? "STOCKS/LIVES" : "GAMES WON");
                _status!.Text = b.StatusText;
                _status.IsVisible = b.StatusShown;
                this[!BorderBrushProperty] = this.GetResourceObservable(b.IsActive ? "HdAccent" : "HdBorder").ToBinding();
                Opacity = b.IsEliminated ? 0.6 : 1;
            }
        }
        finally { _filling = false; }
    }

    void RefreshCharacters()
    {
        var items = _app.Games.CharacterItems;
        var keys = items.Select(i => Json.PyText(i.Data["en_name"])).Prepend("").ToList();
        while (_characters.Children.Count > Entry.Characters.Count) _characters.Children.RemoveAt(_characters.Children.Count - 1);
        while (_characters.Children.Count < Entry.Characters.Count)
        {
            var slot = _characters.Children.Count;
            var character = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 320, PlaceholderText = Tr.App("Character") };
            var skin = new ComboBox { Width = 90, MaxDropDownHeight = 320 };
            ToolTip.SetTip(skin, Tr.App("Skin"));
            character.SelectionChanged += (_, _) =>
            {
                if (!_filling && character.SelectedIndex >= 0) Entry.SetCharacter(slot, ((List<string>)character.Tag!)[character.SelectedIndex], 0);
            };
            skin.SelectionChanged += (_, _) =>
            {
                if (!_filling && skin.SelectedIndex >= 0) Entry.SetCharacter(slot, Entry.Characters[slot].Key, skin.SelectedIndex);
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,Auto"), Children = { character, skin } };
            Grid.SetColumn(skin, 2);
            _characters.Children.Add(grid);
        }
        for (var i = 0; i < Entry.Characters.Count; i++)
        {
            var grid = (Grid)_characters.Children[i];
            var (character, skin) = ((ComboBox)grid.Children[0], (ComboBox)grid.Children[1]);
            if (character.Tag is not List<string> known || !known.SequenceEqual(keys))
            {
                character.Tag = keys;
                character.ItemsSource = items.Select(c => c.Text).Prepend("").ToList();
            }
            var (key, skinIndex) = Entry.Characters[i];
            character.SelectedIndex = Math.Max(keys.IndexOf(key ?? ""), 0);
            var skins = key is null ? [] : _app.Games.SkinItems.GetValueOrDefault(key) ?? [];
            skin.ItemsSource = skins.Count > 0 ? skins.Select(s => s.Text).ToList() : ["0"];
            skin.SelectedIndex = Math.Clamp(skinIndex, 0, Math.Max(skins.Count - 1, 0));
            skin.IsEnabled = skins.Count > 1;
        }
    }
}
