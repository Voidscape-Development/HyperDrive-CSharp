using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HyperDrive.App.Controls;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using HyperDrive.Core;
using HyperDrive.Core.Players;
using Microsoft.Extensions.Logging;

namespace HyperDrive.App.Windows.PlayerDatabase;

/// <summary>
/// The players of the player database (PlayerDBWindow.py's PlayersTab): searched, deleted,
/// imported and exported on the left; the one picked edited on the right, with the loaded game's
/// mains. Saving goes through PlayerDb.UpdatePlayer, which handles renames.
/// </summary>
public partial class PlayersTab : UserControl
{
    /// <summary>A row of the list: the tag the player is saved under, and the columns' texts.</summary>
    public sealed record Row(string Tag, string RealName, string Pronoun, string Country, string Socials, string SocialsTip, string? Icon);

    static readonly double[] Widths = [170, 120, 80, 80];

    /// <summary>A main being edited: character, skin, and the variant kept as it is.</summary>
    sealed class MainRow
    {
        public required DockPanel Panel;
        public required ComboBox Character, Skin;
        public string Variant = "";

        public JsonArray? Main => Character.SelectedItem is Item { Data: var d } && Str(d["en_name"]) is { Length: > 0 } enName
            ? new JsonArray(enName, Math.Max(0, Skin.SelectedIndex), Variant) : null;
    }

    readonly AppServices _app;

    static string Str(System.Text.Json.Nodes.JsonNode? node) => node is null ? "" : Json.PyText(node);
    readonly List<MainRow> _mainRows = [];
    List<Row> _rows = [];
    readonly List<(TextBlock Text, string Name)> _headers = [];
    int _sortColumn;
    bool _sortDescending;
    List<Item> _characters = [];
    bool _loadingForm, _needsRefresh = true, _selecting;

    /// <summary>The tag of the player edited, null for a new one.</summary>
    public string? EditingTag { get; private set; }
    public bool Dirty { get; private set; }

    public PlayersTab() : this(null!) { }

    public PlayersTab(AppServices app)
    {
        _app = app;
        InitializeComponent();
        if (app is null) return;

        // Sorted by a column's header, and the other way round on a second click (Qt's sorting)
        string[] headers = ["Player", "Real Name", "Pronouns", "Country", "Socials"];
        Header.ColumnDefinitions = Columns();
        for (var i = 0; i < headers.Length; i++)
        {
            var column = i;
            var text = new TextBlock { FontWeight = FontWeight.SemiBold };
            var button = new Button { Content = text, Classes = { "bar" }, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Left };
            button.Click += (_, _) => SortBy(column);
            Grid.SetColumn(button, i);
            Header.Children.Add(button);
            _headers.Add((text, Tr.App(headers[i])));
        }
        ShowSort();
        Table.ItemTemplate = new FuncDataTemplate<Row>((row, _) => RowView(row));
        Table.SelectionChanged += (_, _) =>
        {
            if (!_selecting) _ = SelectionChanged();
        };
        Search.OnTextSet(() => Filter());

        ImportButton.Click += async (_, _) =>
        {
            var paths = await Ask.OpenFiles(this, Tr.App("Import JSON"), false,
                new FilePickerFileType("JSON") { Patterns = ["*.json", "*.json.bak"] }, new FilePickerFileType(Tr.App("All files")) { Patterns = ["*"] });
            if (paths.FirstOrDefault() is { } path) await ImportJson(path);
        };
        ExportButton.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Tr.App("Export JSON"), SuggestedFileName = "local_players_export.json", DefaultExtension = "json",
                SuggestedStartLocation = await storage.TryGetFolderFromPathAsync(Path.Combine(_app.Root, "user_data")),
                FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }],
            });
            if (file?.TryGetLocalPath() is { } path) await ExportJson(path);
        };
        NewButton.Click += (_, _) => _ = NewPlayer();
        DeleteButton.Click += (_, _) => _ = DeleteSelected();
        RevertButton.Click += (_, _) => Revert();
        SaveButton.Click += (_, _) => Save();
        AddMainButton.Click += (_, _) =>
        {
            AddMainRow(null);
            SetDirty();
        };

        Pronoun.ItemsSource = _app.Pronouns.List.ToList();
        Socials.TwitterBox = Twitter;
        Country.ItemTemplate = State.ItemTemplate = Item.Template(app, 16);
        foreach (var box in new TextBox[] { Prefix, GamerTag, RealName, Twitter, CustomText }) box.OnTextSet(() => SetDirty());
        Pronoun.OnTextSet(() => SetDirty());
        Twitter.LostFocus += (_, _) => Socials.UpdateText();
        Socials.Changed += SetDirty;
        Country.SelectionChanged += (_, _) =>
        {
            if (!_loadingForm) LoadStates();
            SetDirty();
        };
        State.SelectionChanged += (_, _) => SetDirty();

        // The database changes from other threads, and so does the game
        void Post(Action action) => Dispatcher.UIThread.Post(action);
        void DbUpdated() => Post(() =>
        {
            if (IsEffectivelyVisible && TopLevel.GetTopLevel(this) is not null) RefreshList();
            else _needsRefresh = true;
        });
        void GameChanged() => Post(() =>
        {
            // Character lists were replaced; reload the mains being edited
            _characters = Item.Characters(_app);
            if (!Dirty) LoadForm(EditingTag);
            DbUpdated();
        });
        void CountriesUpdated() => Post(SetupCombos);
        AttachedToVisualTree += (_, _) =>
        {
            app.Players.DbUpdated += DbUpdated;
            app.Games.GameLoaded += GameChanged;
            app.Countries.Updated += CountriesUpdated;
            if (_needsRefresh) RefreshList();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            app.Players.DbUpdated -= DbUpdated;
            app.Games.GameLoaded -= GameChanged;
            app.Countries.Updated -= CountriesUpdated;
        };

        _characters = Item.Characters(_app);
        SetupCombos();
        LoadForm(null);
    }

    static ColumnDefinitions Columns() => new(string.Join(",", Widths.Select(w => w.ToString(System.Globalization.CultureInfo.InvariantCulture))) + ",*");

    Control RowView(Row? row)
    {
        var grid = new Grid { ColumnDefinitions = Columns() };
        if (row is null) return grid;
        var tag = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (row.Icon is { } icon && ImagePreview.Load(_app.Media.Full(icon), 48) is { } image)
            tag.Children.Add(new Image { Source = image, Width = 24, Height = 24 });
        tag.Children.Add(new TextBlock { Text = row.Tag, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        grid.Children.Add(tag);
        string[] texts = [row.RealName, row.Pronoun, row.Country, row.Socials];
        for (var i = 0; i < texts.Length; i++)
        {
            var text = new TextBlock { Text = texts[i], VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0) };
            if (i == 3 && row.SocialsTip != "") ToolTip.SetTip(text, row.SocialsTip);
            Grid.SetColumn(text, i + 1);
            grid.Children.Add(text);
        }
        return grid;
    }

    // =====================================================
    // PLAYER LIST
    // =====================================================
    /// <summary>The rows shown (the search hides the others).</summary>
    public IReadOnlyList<Row> Rows => Table.ItemsSource as List<Row> ?? [];
    public string CountText => CountLabel.Text ?? "";

    public void RefreshList()
    {
        _needsRefresh = false;
        var game = Str(_app.Games.SelectedGame["codename"]);
        _rows = [.. _app.Players.Snapshot().Select(p =>
        {
            var player = p.Value;
            var country = Str(player["country_code"]);
            if (Str(player["state_code"]) is { Length: > 0 } state) country += " / " + state;
            var socials = Core.Players.Socials.Get(player);
            // The icon of their first main in the loaded game
            string? icon = null;
            if (game != "" && player["mains"]?[game] is JsonArray { Count: > 0 } mains && mains[0] is JsonArray { Count: > 0 } main)
                icon = Item.StockIcon(_app, Str(main[0]), main.Count > 1 && Json.Number(main[1]) is { } skin ? (int)skin : 0);
            return new Row(p.Key, Str(player["name"]), Str(player["pronoun"]), country,
                string.Join(", ", socials.Select(s => Str(s.Value))),
                string.Join("\n", socials.Select(s => $"{Core.Players.Socials.Label(s.Key)}: {Str(s.Value)}")), icon);
        })];
        Filter();

        // Deleted from somewhere else
        if (EditingTag is not null && !_app.Players.HasPlayer(EditingTag) && !Dirty) LoadForm(null);
    }

    /// <summary>Sorts by a column (0 the tag): by it again, the other way round.</summary>
    public void SortBy(int column)
    {
        _sortDescending = column == _sortColumn && !_sortDescending;
        _sortColumn = column;
        ShowSort();
        Filter();
    }

    void ShowSort()
    {
        for (var i = 0; i < _headers.Count; i++)
            _headers[i].Text.Text = _headers[i].Name + (i != _sortColumn ? "" : _sortDescending ? " ▼" : " ▲");
    }

    static string Column(Row r, int column) => column switch
    {
        1 => r.RealName, 2 => r.Pronoun, 3 => r.Country, 4 => r.Socials, _ => r.Tag,
    };

    void Filter()
    {
        var selected = SelectedTags();
        var search = Search.Text ?? "";
        var shown = _rows.Where(r => search == "" || new[] { r.Tag, r.RealName, r.Pronoun, r.Country, r.Socials }
            .Any(t => t.Contains(search, StringComparison.CurrentCultureIgnoreCase)));
        var sorted = _sortDescending
            ? shown.OrderByDescending(r => Column(r, _sortColumn), StringComparer.CurrentCultureIgnoreCase)
            : shown.OrderBy(r => Column(r, _sortColumn), StringComparer.CurrentCultureIgnoreCase);
        // Players with the same value stay in tag order
        Table.ItemsSource = sorted.ThenBy(r => r.Tag, StringComparer.CurrentCultureIgnoreCase).ToList();
        SelectTags(selected);
        CountLabel.Text = Rows.Count == _rows.Count ? string.Format(Tr.App("{0} players"), _rows.Count)
            : string.Format(Tr.App("{0} of {1} players"), Rows.Count, _rows.Count);
        DeleteButton.IsEnabled = SelectedTags().Count > 0;
    }

    public List<string> SelectedTags() => [.. Table.SelectedItems?.OfType<Row>().Select(r => r.Tag) ?? []];

    /// <summary>Selects these players without loading them in the form.</summary>
    void SelectTags(IEnumerable<string> tags)
    {
        var set = tags.ToHashSet();
        _selecting = true;
        Table.SelectedItems?.Clear();
        foreach (var row in Rows.Where(r => set.Contains(r.Tag))) Table.SelectedItems?.Add(row);
        _selecting = false;
    }

    /// <summary>Selects players as the user does: one loads it in the form.</summary>
    public async Task Select(params string[] tags)
    {
        SelectTags(tags);
        await SelectionChanged();
    }

    async Task SelectionChanged()
    {
        var tags = SelectedTags();
        DeleteButton.IsEnabled = tags.Count > 0;
        if (tags.Count != 1 || tags[0] == EditingTag) return;
        if (!await ConfirmDiscard())
        {
            SelectTags(EditingTag is not null ? [EditingTag] : []);
            return;
        }
        LoadForm(tags[0]);
        if (tags.Count == 1 && Table.SelectedItem is { } item) Table.ScrollIntoView(item);
    }

    // =====================================================
    // ADDING AND DELETING
    // =====================================================
    public async Task NewPlayer()
    {
        if (!await ConfirmDiscard()) return;
        SelectTags([]);
        LoadForm(null);
        GamerTag.Focus();
    }

    public async Task DeleteSelected()
    {
        var tags = SelectedTags();
        if (tags.Count == 0) return;
        var text = tags.Count == 1 ? string.Format(Tr.App("Delete {0} from the player database?"), tags[0])
            : string.Format(Tr.App("Delete {0} players from the player database?"), tags.Count);
        if (!await Ask.YesNo(this, Tr.App("Delete players"), text)) return;
        if (EditingTag is not null && tags.Contains(EditingTag))
        {
            Dirty = false;
            LoadForm(null);
        }
        _app.Players.DeletePlayers(tags);
    }

    // =====================================================
    // IMPORT AND EXPORT
    // =====================================================
    public async Task ImportJson(string path)
    {
        try
        {
            var count = _app.Players.ImportJSON(path);
            await Ask.Question(this, Tr.App("Import JSON"), string.Format(Tr.App("Imported {0} players."), count), "OK");
        }
        catch (Exception e)
        {
            _app.Log.LogError(e, "Couldn't import {Path}", path);
            await Ask.Question(this, Tr.App("Import JSON"), e.Message, "OK");
        }
    }

    public async Task ExportJson(string path)
    {
        try { _app.Players.ExportJSON(path); }
        catch (Exception e)
        {
            _app.Log.LogError(e, "Couldn't export {Path}", path);
            await Ask.Question(this, Tr.App("Export JSON"), e.Message, "OK");
        }
    }

    // =====================================================
    // FORM
    // =====================================================
    void SetupCombos()
    {
        _loadingForm = true;
        try
        {
            var code = (Country.SelectedItem as Item)?.Data["code"];
            var countries = Item.Countries(_app);
            Country.ItemsSource = countries;
            Country.SelectedIndex = Math.Max(0, countries.FindIndex(c => code is not null && Json.SameValue(c.Data["code"], code)));
        }
        finally { _loadingForm = false; }
    }

    void LoadStates()
    {
        State.ItemsSource = Item.States(_app, Str((Country.SelectedItem as Item)?.Data["code"]));
        State.SelectedIndex = 0;
    }

    void AddMainRow(JsonArray? main)
    {
        var row = new MainRow
        {
            Panel = new DockPanel(),
            Character = new ComboBox { ItemsSource = _characters, ItemTemplate = Item.Template(_app, 24), HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 420, IsTextSearchEnabled = true },
            Skin = new ComboBox { ItemTemplate = Item.Template(_app, 24), Width = 170, Margin = new Thickness(4, 0), MaxDropDownHeight = 420 },
        };
        var remove = new Button { Classes = { "bar" }, Content = new Icon { Kind = "cancel" } };
        ToolTip.SetTip(remove, Tr.App("Remove character"));
        remove.Click += (_, _) =>
        {
            _mainRows.Remove(row);
            Mains.Children.Remove(row.Panel);
            SetDirty();
        };
        DockPanel.SetDock(remove, Avalonia.Controls.Dock.Right);
        DockPanel.SetDock(row.Skin, Avalonia.Controls.Dock.Right);
        row.Panel.Children.AddRange([remove, row.Skin, row.Character]);
        row.Character.SelectionChanged += (_, _) =>
        {
            LoadSkins(row);
            SetDirty();
        };
        row.Skin.SelectionChanged += (_, _) => SetDirty();

        if (main is { Count: > 0 })
        {
            var enName = Str(main[0]);
            row.Character.SelectedIndex = Math.Max(0, _characters.FindIndex(c => Str(c.Data["en_name"]) == enName));
            var skin = main.Count > 1 && Json.Number(main[1]) is { } n ? (int)n : 0;
            if (skin >= 0 && skin < row.Skin.ItemCount) row.Skin.SelectedIndex = skin;
            if (main.Count > 2 && Str(main[2]) is { Length: > 0 } variant && main[2] is JsonValue) row.Variant = variant;
        }
        else LoadSkins(row);
        _mainRows.Add(row);
        Mains.Children.Add(row.Panel);
    }

    void LoadSkins(MainRow row)
    {
        var enName = Str((row.Character.SelectedItem as Item)?.Data["en_name"]);
        row.Skin.ItemsSource = enName != "" ? Item.Skins(_app, enName) : [];
        row.Skin.SelectedIndex = row.Skin.ItemCount > 0 ? 0 : -1;
    }

    /// <summary>Loads a player in the form (null for a new one).</summary>
    public void LoadForm(string? tag)
    {
        _loadingForm = true;
        try
        {
            var player = tag is not null ? _app.Players.GetPlayer(tag) : null;
            if (player is null) tag = null;
            player ??= [];
            EditingTag = tag;
            ErrorLabel.Text = "";

            string S(string key) => Str(player[key]);
            Prefix.Text = S("prefix");
            GamerTag.Text = S("gamerTag");
            RealName.Text = S("name");
            Pronoun.Text = S("pronoun");
            Twitter.Text = S("twitter");
            Socials.SetOthers(Core.Players.Socials.Get(player), notify: false);
            CustomText.Text = S("custom_textbox").Replace("\\n", "\n");

            var countries = (List<Item>)Country.ItemsSource!;
            var countryCode = S("country_code");
            Country.SelectedIndex = Math.Max(0, countries.FindIndex(c => countryCode != "" && Str(c.Data["code"]) == countryCode));
            LoadStates();
            var stateCode = S("state_code");
            State.SelectedIndex = Math.Max(0, ((List<Item>)State.ItemsSource!).FindIndex(s =>
                stateCode != "" && (Str(s.Data["code"]) == stateCode || Str(s.Data["original_code"]) == stateCode)));

            _mainRows.Clear();
            Mains.Children.Clear();
            var game = Str(_app.Games.SelectedGame["codename"]);
            MainsLabel.Text = game != "" ? string.Format(Tr.App("Characters ({0})"), Str(_app.Games.SelectedGame["name"]))
                : Tr.App("Select a game to edit the player's characters");
            AddMainButton.IsEnabled = game != "";
            if (game != "" && player["mains"] is JsonObject mains)
                foreach (var main in mains[game] as JsonArray ?? [])
                    if (main is JsonArray { Count: > 0 } m) AddMainRow(m);
        }
        catch (Exception e) { _app.Log.LogError(e, "Couldn't load {Tag} in the form", tag); }
        finally
        {
            _loadingForm = false;
            Dirty = false;
            UpdateButtons();
        }
    }

    /// <summary>The player as the form has it, as PlayerDb.UpdatePlayer takes it.</summary>
    public JsonObject GetFormData()
    {
        var country = (Country.SelectedItem as Item)?.Data;
        var state = (State.SelectedItem as Item)?.Data;
        var data = new JsonObject
        {
            ["prefix"] = (Prefix.Text ?? "").Trim(),
            ["gamerTag"] = (GamerTag.Text ?? "").Trim(),
            ["name"] = (RealName.Text ?? "").Trim(),
            ["pronoun"] = (Pronoun.Text ?? "").Trim(),
            ["twitter"] = (Twitter.Text ?? "").Trim(),
            ["socials"] = Socials.Socials(),
            ["custom_textbox"] = string.Join("\\n", (CustomText.Text ?? "").Split('\n').Select(l => l.TrimEnd('\r'))),
            ["country_code"] = Str(country?["code"]),
            ["state_code"] = Str(state?["code"]),
        };
        var game = Str(_app.Games.SelectedGame["codename"]);
        if (game != "")
        {
            // Only the loaded game's mains are edited; keep the others
            var old = EditingTag is not null ? _app.Players.GetPlayer(EditingTag) : null;
            var mains = old?["mains"] is JsonObject m ? m.DeepClone().AsObject() : [];
            mains[game] = new JsonArray([.. _mainRows.Select(r => r.Main).OfType<JsonArray>()]);
            data["mains"] = mains;
        }
        return data;
    }

    /// <summary>Fills the form's fields, as the user types them.</summary>
    public void Type(string field, string text)
    {
        TextBox box = field switch
        {
            "prefix" => Prefix, "gamerTag" => GamerTag, "name" => RealName, "twitter" => Twitter, _ => CustomText,
        };
        if (field == "pronoun") Pronoun.Text = text;
        else box.Text = text;
    }

    public SocialsButton SocialsEditor => Socials;

    public void SetCountry(string code, string? state = null)
    {
        Country.SelectedIndex = Math.Max(0, ((List<Item>)Country.ItemsSource!).FindIndex(c => Str(c.Data["code"]) == code));
        if (state is not null)
            State.SelectedIndex = Math.Max(0, ((List<Item>)State.ItemsSource!).FindIndex(s => Str(s.Data["code"]) == state));
    }

    public void AddMain(string enName, int skin = 0)
    {
        AddMainRow(new JsonArray(enName, skin, ""));
        SetDirty();
    }

    public int MainCount => _mainRows.Count;

    // =====================================================
    // SAVING
    // =====================================================
    void SetDirty()
    {
        if (_loadingForm) return;
        Dirty = true;
        UpdateButtons();
    }

    void UpdateButtons()
    {
        SaveButton.IsEnabled = Dirty || EditingTag is null;
        RevertButton.IsEnabled = Dirty;
        FormTitle.Text = EditingTag is null ? Tr.App("New player") : EditingTag + (Dirty ? " *" : "");
    }

    public string Title => FormTitle.Text ?? "";
    public string Error => ErrorLabel.Text ?? "";

    public async Task<bool> ConfirmDiscard() => !Dirty
        || await Ask.YesNo(this, Tr.App("Unsaved changes"), Tr.App("Discard the changes made to this player?"));

    public void Revert()
    {
        Dirty = false;
        LoadForm(EditingTag);
    }

    public void Save()
    {
        var data = GetFormData();
        if (Str(data["gamerTag"]) == "")
        {
            ErrorLabel.Text = Tr.App("The player needs a tag.");
            return;
        }
        var oldTag = EditingTag;
        if (_app.Players.UpdatePlayer(oldTag, data) is not { } newTag)
        {
            ErrorLabel.Text = string.Format(Tr.App("There is already a player called {0}."), PlayerDb.GetTag(data));
            return;
        }
        if (oldTag is not null) _app.Seeds.RenamePlayer(oldTag, newTag);
        _app.Pronouns.Add(Str(data["pronoun"]));

        Dirty = false;
        RefreshList();
        LoadForm(newTag);
        SelectTags([newTag]);
        if (Table.SelectedItem is { } item) Table.ScrollIntoView(item);
    }
}
