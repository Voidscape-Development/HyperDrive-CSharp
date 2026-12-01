using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using HyperDrive.App.Controls;
using HyperDrive.App.Panels.Scoreboard;
using HyperDrive.App.Services;
using HyperDrive.Core;

namespace HyperDrive.App.Panels.Commentary;

/// <summary>A commentator's card: shows a <see cref="Commentator"/> and sends it what's edited.
/// Text fields are taken once edited (on Enter or leaving them), as Qt's editingFinished.</summary>
public partial class CommentatorCard : UserControl
{
    readonly AppServices _app;
    readonly Commentators _all;
    List<string> _countryCodes = [];
    List<string> _stateCodes = [];
    bool _updating;

    public Commentator Commentator { get; }

    public CommentatorCard() : this(null!, null!, null!) { }

    public CommentatorCard(AppServices app, Commentators all, Commentator commentator)
    {
        (_app, _all, Commentator) = (app, all, commentator);
        InitializeComponent();
        if (app is null) return;

        Title.Text = $"{Tr.App("Commentator")} {commentator.Index}";
        SetupMedia();
        Commit(TeamBox, "team");
        Commit(RealNameBox, "real_name");
        Commit(TwitterBox, "twitter");
        Commit(CustomBox, "custom_textbox", enter: false);
        CommitAuto(NameBox, "name");
        CommitAuto(PronounBox, "pronoun");
        // A player picked from the player database
        NameBox.SelectionChanged += (_, _) =>
        {
            if (!_updating && NameBox.SelectedItem is string tag && _app.Players.GetPlayer(tag) is { } player)
                Commentator.SetData(player);
        };
        SeedBox.ValueChanged += (_, e) =>
        {
            if (!_updating) Commentator.SetSeed((int)(e.NewValue ?? 0));
        };
        BirthdayBox.IsCheckedChanged += (_, _) =>
        {
            if (!_updating) Commentator.SetBirthday(BirthdayBox.IsChecked == true);
        };
        CountryBox.SelectionChanged += (_, _) =>
        {
            if (!_updating) Commentator.SetCountry(CountryBox.SelectedIndex > 0 ? _countryCodes[CountryBox.SelectedIndex - 1] : "");
        };
        StateBox.SelectionChanged += (_, _) =>
        {
            if (!_updating) Commentator.SetState(StateBox.SelectedIndex > 0 ? _stateCodes[StateBox.SelectedIndex - 1] : "");
        };
        SaveButton.Click += (_, _) => Commentator.SaveToPlayerDb();
        ClearButton.Click += (_, _) => Commentator.Clear();
        DetailsButton.Click += (_, _) =>
        {
            Commentator.DetailsShown = !Commentator.DetailsShown;
            Refresh();
        };
        MoveUpButton.Click += (_, _) => _all.MoveUp(Commentator.Index - 1);
        MoveDownButton.Click += (_, _) => _all.MoveDown(Commentator.Index - 1);
        // Dragged by its grip onto another commentator: it takes their place
        DragReorder.Attach(Grip, () => (Parent as Panel)?.Children.OfType<CommentatorCard>().Select(c => ((Control)c, c.Commentator)) ?? [],
            target => _all.Move(Commentator.Index - 1, target.Index - 1));

        LoadLists();
        commentator.Changed += Refresh;
        // The lists change from other threads; only followed while the card is shown
        void ListsChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            LoadLists();
            Refresh();
        });
        AttachedToVisualTree += (_, _) =>
        {
            app.Players.DbUpdated += ListsChanged;
            app.Countries.Updated += ListsChanged;
            Lists.Changed += CharacterListsChanged;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            app.Players.DbUpdated -= ListsChanged;
            app.Countries.Updated -= ListsChanged;
            Lists.Changed -= CharacterListsChanged;
        };
        Refresh();
    }

    void Commit(TextBox box, string field, bool enter = true)
    {
        void Done()
        {
            if (!_updating && (box.Text ?? "") != Current(field)) Commentator.SetText(field, box.Text ?? "");
        }
        box.LostFocus += (_, _) => Done();
        if (enter) box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Done();
        };
    }

    void CommitAuto(AutoCompleteBox box, string field)
    {
        void Done()
        {
            if (!_updating && (box.Text ?? "") != Current(field)) Commentator.SetText(field, box.Text ?? "");
        }
        box.LostFocus += (_, _) => Done();
        box.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter) Done();
        }, RoutingStrategies.Tunnel);
    }

    string Current(string field) => field switch
    {
        "name" => Commentator.Name,
        "team" => Commentator.Team,
        "real_name" => Commentator.RealName,
        "twitter" => Commentator.Twitter,
        "pronoun" => Commentator.Pronoun,
        _ => Commentator.CustomText,
    };

    /// <summary>The player database's tags, the pronouns and the countries to pick from.</summary>
    void LoadLists()
    {
        _updating = true;
        try
        {
            NameBox.ItemsSource = _app.Players.Snapshot().Keys.Order(StringComparer.CurrentCultureIgnoreCase).ToList();
            PronounBox.ItemsSource = _app.Pronouns.List.ToList();
            var countries = _app.Countries.All;
            _countryCodes = [.. countries.Keys];
            // With their flags
            CountryBox.ItemTemplate = Lists.Template(16);
            CountryBox.ItemsSource = new List<Option> { new("", null) }.Concat(_countryCodes.Select(code => new Option(
                $"{countries[code]["display_name"]} / {countries[code]["en_name"]} ({code})", null, Json.PyText(_app.Countries.GetBasicCountryInfo(code)?["asset"] ?? "")))).ToList();
        }
        finally { _updating = false; }
    }

    /// <summary>Shows the commentator's data and which fields are shown.</summary>
    public void Refresh()
    {
        _updating = true;
        try
        {
            var c = Commentator;
            Title.Text = $"{Tr.App("Commentator")} {c.Index}";
            void Text(TextBox box, string value)
            {
                if ((box.Text ?? "") != value && !box.IsFocused) box.Text = value;
            }
            Text(TeamBox, c.Team);
            Text(RealNameBox, c.RealName);
            Text(TwitterBox, c.Twitter);
            Text(CustomBox, c.CustomText);
            if ((NameBox.Text ?? "") != c.Name) NameBox.Text = c.Name;
            if ((PronounBox.Text ?? "") != c.Pronoun) PronounBox.Text = c.Pronoun;
            SeedBox.Value = c.Seed;
            BirthdayBox.IsChecked = c.Birthday;

            CountryBox.SelectedIndex = c.CountryCode == "" ? 0 : _countryCodes.IndexOf(c.CountryCode) + 1;
            var states = c.CountryCode == "" ? null : _app.Countries.GetStates(c.CountryCode);
            _stateCodes = [.. (states ?? []).Select(s => s.Key)];
            StateBox.ItemsSource = new List<string> { "" }.Concat((states ?? []).Select(s => $"{Json.PyText(s.Value?["name"])} ({s.Key})")).ToList();
            StateBox.SelectedIndex = c.StateCode == "" ? 0 : _stateCodes.IndexOf(c.StateCode) + 1;

            UpdateCharacters();

            SaveText.Text = c.InPlayerDb ? Tr.App("Update player") : Tr.App("Save new player");
            DetailsIcon.Kind = c.DetailsShown ? "arrow_down" : "arrow_right";
            ToolTip.SetTip(DetailsButton, c.DetailsShown ? Tr.App("Hide details") : Tr.App("Show details"));
            foreach (var (field, controls) in new (string, Control[])[]
            {
                ("real_name", [RealNameBox]), ("pronoun", [PronounBox]), ("twitter", [TwitterBox]), ("twitterLabel", [TwitterLabel]),
                ("country", [CountryBox]), ("state", [StateBox]), ("locationLabel", [LocationLabel]), ("seed", [SeedBox]),
                ("seedLabel", [SeedLabel]), ("birthday", [BirthdayBox]), ("characters", [CharacterRows, CharactersLabel]),
                ("custom_textbox", [CustomBox]),
            })
                foreach (var control in controls) control.IsVisible = _all.IsShown(c, field);
            // A row's label goes when both its fields do
            RealNameLabel.IsVisible = RealNameRow.IsVisible = RealNameBox.IsVisible || PronounBox.IsVisible;
            Grid.SetColumnSpan(PronounBox, 1);
            Grid.SetColumn(PronounBox, RealNameBox.IsVisible ? 1 : 0);
            Grid.SetColumnSpan(PronounBox, RealNameBox.IsVisible ? 1 : 2);
            Grid.SetColumnSpan(RealNameBox, PronounBox.IsVisible ? 1 : 2);
            LocationRow.IsVisible = CountryBox.IsVisible || StateBox.IsVisible;
            ((Control)SeedBox.Parent!).IsVisible = SeedBox.IsVisible || BirthdayBox.IsVisible;
            BottomButtons.IsVisible = c.DetailsShown;
            RefreshMedia();
        }
        finally { _updating = false; }
    }

    ScoreboardLists Lists => ScoreboardLists.Shared(_app);

    void CharacterListsChanged(string list)
    {
        if (list != nameof(ScoreboardLists.Characters)) return;
        _updating = true;
        try { UpdateCharacters(); }
        finally { _updating = false; }
    }

    /// <summary>A row per character: the character, its skin and, for games that have them, its variant.</summary>
    void UpdateCharacters()
    {
        var slots = Commentator.Characters;
        var characters = _app.Games.CharacterItems;
        var hasVariants = _app.Games.VariantItems.Count > 0;
        while (CharacterRows.Children.Count > slots.Count) CharacterRows.Children.RemoveAt(CharacterRows.Children.Count - 1);
        while (CharacterRows.Children.Count < slots.Count)
        {
            var i = CharacterRows.Children.Count;
            var character = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, Name = $"character_{i + 1}", ItemTemplate = Lists.Template(24) };
            var skin = new ComboBox { Width = 120, Name = $"character_color_{i + 1}", ItemTemplate = Lists.Template(24) };
            var variant = new ComboBox { Width = 110, Name = "variants", ItemTemplate = Lists.Template(20) };
            // The character grid, with the commentator's saved mains first
            CharacterPicker.Attach(_app, character, skin, variant, () => CharacterPicker.MainsOf(
                _app.Players.GetPlayer(Core.Players.Tags.MakeTag(Commentator.Team, Commentator.Name)), _app.Games.SelectedGame));
            character.SelectionChanged += (_, _) =>
            {
                if (!_updating) Commentator.SetCharacter(i, character.SelectedIndex > 0 ? Json.PyText(_app.Games.CharacterItems[character.SelectedIndex - 1].Data["en_name"]) : null);
            };
            skin.SelectionChanged += (_, _) =>
            {
                if (!_updating && skin.SelectedIndex >= 0) Commentator.SetSkin(i, skin.SelectedIndex);
            };
            variant.SelectionChanged += (_, _) =>
            {
                if (!_updating) Commentator.SetVariant(i, variant.SelectedIndex > 0 ? Json.PyText(_app.Games.VariantItems[variant.SelectedIndex - 1].Data["en_name"]) : null);
            };
            var row = new DockPanel();
            DockPanel.SetDock(variant, Avalonia.Controls.Dock.Right);
            DockPanel.SetDock(skin, Avalonia.Controls.Dock.Right);
            skin.Margin = variant.Margin = new Avalonia.Thickness(4, 0, 0, 0);
            row.Children.AddRange([variant, skin, character]);
            CharacterRows.Children.Add(row);
        }

        for (var i = 0; i < slots.Count; i++)
        {
            var row = (DockPanel)CharacterRows.Children[i];
            var (variant, skin, character) = ((ComboBox)row.Children[0], (ComboBox)row.Children[1], (ComboBox)row.Children[2]);
            // The shared lists: the game's characters, a blank first, as GameAssetManager has them
            if (!ReferenceEquals(character.ItemsSource, Lists.Characters)) character.ItemsSource = Lists.Characters;
            var index = slots[i].Character is { } key ? characters.ToList().FindIndex(c => Json.PyText(c.Data["en_name"]) == key) : -1;
            character.SelectedIndex = index + 1;
            var skins = slots[i].Character is { } k ? _app.Games.SkinItems.GetValueOrDefault(k) ?? [] : [];
            var skinItems = slots[i].Character is { } sk ? Lists.Skins.GetValueOrDefault(sk) ?? [] : [];
            if (!ReferenceEquals(skin.ItemsSource, skinItems)) skin.ItemsSource = skinItems;
            skin.SelectedIndex = skins.Count == 0 ? -1 : Math.Min(slots[i].Skin, skins.Count - 1);
            skin.IsEnabled = skins.Count > 0;
            variant.IsVisible = hasVariants;
            if (hasVariants)
            {
                if (!ReferenceEquals(variant.ItemsSource, Lists.Variants)) variant.ItemsSource = Lists.Variants;
                variant.SelectedIndex = slots[i].Variant is { } v ? _app.Games.VariantItems.ToList().FindIndex(x => Json.PyText(x.Data["en_name"]) == v) + 1 : 0;
            }
        }
    }
}
