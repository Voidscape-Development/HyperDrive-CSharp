using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using HyperDrive.App.Panels.Scoreboard;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using HyperDrive.Core;

namespace HyperDrive.App.Controls;

/// <summary>
/// A grid to pick characters, skins and variants from, in place of the dropdowns' lists
/// (CharacterPicker.py). It's attached to a character dropdown and, optionally, its skin and
/// variant dropdowns: they keep the selection as before (their selected index, over the same
/// <see cref="Option"/> items), only what opens is the grid. Picking a character goes on to its
/// skins in the same popup, with the current one selected; variants have a grid of their own. The
/// player's mains and the characters picked last come first. Typing on a dropdown searches.
/// </summary>
public sealed class CharacterPicker
{
    // The characters picked last, by game: {game codename: [en_name, ...]}
    public const string RecentKey = "character_picker.recent";
    public const int RecentCount = 12;
    // Settings page "Character Select" turns the mains and recent rows on and off
    public const string ShowMainsKey = "character_picker.show_mains";
    public const string ShowRecentKey = "character_picker.show_recent";

    public const int Columns = 7;
    static readonly Size CharacterIcon = new(40, 40), CharacterTile = new(80, 84), SkinIcon = new(96, 72), SkinTile = new(112, 112);
    static readonly Dictionary<string, Bitmap?> Images = [];

    readonly Core.SettingsManager _settings;
    readonly Func<string?> _game;
    readonly string _root;
    Flyout? _flyout;
    // The tiles of the "all" section, and the one picked with Enter
    List<Tile> _all = [];
    int _current;

    public ComboBox Character { get; }
    public ComboBox? Skin { get; }
    public ComboBox? Variant { get; }
    /// <summary>The en_names shown first as the player's mains.</summary>
    public Func<IEnumerable<string>>? Mains { get; set; }

    /// <summary>"character", "skin" or "variant": what the grid shows.</summary>
    public string Step { get; private set; } = "character";
    public bool IsOpen => _flyout is not null;

    // The popup's parts
    public TextBox Search { get; } = new() { MinWidth = 160 };
    public TextBlock Title { get; } = new() { FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
    public Button Back { get; } = new() { Classes = { "bar" }, Padding = new Thickness(4) };
    /// <summary>Mains, recent and every character (or the skins, or the variants).</summary>
    public IReadOnlyList<(TextBlock Label, WrapPanel Tiles)> Sections { get; }
    public Control Content { get; }

    /// <summary>A tile: the dropdown's row it picks, its name, en_name and image.</summary>
    sealed record Tile(int Row, string Name, string? Key, string? Icon, string? Glyph = null);

    CharacterPicker(Core.SettingsManager settings, Func<string?> game, string root, ComboBox character, ComboBox? skin, ComboBox? variant)
    {
        (_settings, _game, _root, Character, Skin, Variant) = (settings, game, root, character, skin, variant);
        Back.Content = new Icon { Kind = "arrow_left" };
        ToolTip.SetTip(Back, Tr.App("Back to the characters"));
        Back.Click += (_, _) => ShowCharacters();
        // As it's typed (TextChanged comes later)
        Search.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) Filter(Search.Text ?? "");
        };
        Search.AddHandler(InputElement.KeyDownEvent, SearchKey, RoutingStrategies.Tunnel);
        Sections = [.. new[] { "Mains", "Recent", "All characters" }.Select(name => (
            new TextBlock { Text = Tr.App(name).ToUpperInvariant(), FontSize = 10, FontWeight = FontWeight.Bold, Classes = { "muted" }, Margin = new Thickness(2, 4, 0, 0) },
            new WrapPanel()))];
        var content = new StackPanel { Spacing = 2 };
        foreach (var (label, tiles) in Sections) content.Children.AddRange([label, tiles]);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(Back, Avalonia.Controls.Dock.Left);
        DockPanel.SetDock(Title, Avalonia.Controls.Dock.Left);
        Title.Margin = new Thickness(4, 0, 8, 0);
        header.Children.AddRange([Back, Title, Search]);
        var page = new DockPanel { Width = Columns * CharacterTile.Width + 40 };
        DockPanel.SetDock(header, Avalonia.Controls.Dock.Top);
        page.Children.AddRange([header, new ScrollViewer { Content = content, MaxHeight = 460, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }]);
        page.Styles.Add(TileStyles());
        Content = page;

        // Opening the dropdown opens the grid, as long as there's something to pick from
        Pickers.AddOrUpdate(character, this);
        Hook(character, "character");
        if (skin is not null) Hook(skin, "skin");
        if (variant is not null) Hook(variant, "variant");
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ComboBox, CharacterPicker> Pickers = [];

    /// <summary>The grid on a character dropdown, if it has one.</summary>
    public static CharacterPicker? Of(ComboBox character) => Pickers.TryGetValue(character, out var picker) ? picker : null;

    /// <summary>Puts the grid on a character dropdown and its skin and variant dropdowns.</summary>
    public static CharacterPicker Attach(AppServices app, ComboBox character, ComboBox? skin = null, ComboBox? variant = null,
        Func<IEnumerable<string>>? mains = null) =>
        new(app.Settings, () => Json.PyText(app.Games.SelectedGame["codename"] ?? ""), app.Root, character, skin, variant) { Mains = mains };

    /// <summary>For the tests: the settings and the game the recent characters are kept by.</summary>
    public static CharacterPicker Attach(Core.SettingsManager settings, Func<string?> game, ComboBox character, ComboBox? skin = null, ComboBox? variant = null) =>
        new(settings, game, App.Root, character, skin, variant);

    void Hook(ComboBox combo, string step)
    {
        // A click opens the grid without the list; the list opened another way (the keyboard) is
        // closed for it, once it's done opening
        combo.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!HasChoices(step) || !e.GetCurrentPoint(combo).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            Open(step);
        }, RoutingStrategies.Tunnel);
        combo.DropDownOpened += (_, _) =>
        {
            if (HasChoices(step))
                Dispatcher.UIThread.Post(() =>
                {
                    combo.IsDropDownOpen = false;
                    Open(step);
                });
        };
        // Typing on the dropdown searches in the grid
        combo.AddHandler(InputElement.TextInputEvent, (_, e) =>
        {
            if (e.Text is not { Length: > 0 } text || string.IsNullOrWhiteSpace(text) || char.IsControl(text[0]) || !HasChoices(step)) return;
            e.Handled = true;
            Open(step, text);
        }, RoutingStrategies.Tunnel);
    }

    bool HasChoices(string step) => (step == "variant" ? Variant : Character)?.ItemCount > 1;

    // =====================================================
    // OPENING AND CLOSING
    // =====================================================
    public void Open(string step = "character", string text = "")
    {
        Close();
        if (step == "variant" && Variant is not null) ShowVariants();
        else if (step == "skin" && CurrentCharacter() is not null && Skin is not null) ShowSkins();
        else ShowCharacters();
        if (text != "")
        {
            Search.Text = text;
            Search.CaretIndex = text.Length;
        }
        var anchor = Step switch { "skin" => Skin, "variant" => Variant, _ => null } ?? Character;
        _flyout = new Flyout
        {
            Content = Content, Placement = PlacementMode.BottomEdgeAlignedLeft, ShowMode = FlyoutShowMode.Standard,
            FlyoutPresenterTheme = PresenterTheme(),
        };
        var flyout = _flyout;
        flyout.Closed += (_, _) =>
        {
            if (_flyout == flyout) _flyout = null;
        };
        flyout.ShowAt(anchor);
        Dispatcher.UIThread.Post(() => Search.Focus());
    }

    // The flyout's, as wide as the grid (flyouts are kept narrow otherwise)
    static ControlTheme? _presenterTheme;
    static ControlTheme? PresenterTheme()
    {
        if (_presenterTheme is not null) return _presenterTheme;
        if (Application.Current?.FindResource(typeof(FlyoutPresenter)) is not ControlTheme basis) return null;
        return _presenterTheme = new ControlTheme(typeof(FlyoutPresenter))
        {
            BasedOn = basis,
            Setters = { new Setter(Layoutable.MaxWidthProperty, double.PositiveInfinity), new Setter(Layoutable.MaxHeightProperty, 560.0) },
        };
    }

    public void Close()
    {
        var flyout = _flyout;
        _flyout = null;
        flyout?.Hide();
        // Taken back from the flyout, to go in the next one
        if (Content.Parent is ContentControl presenter) presenter.Content = null;
    }

    void SearchKey(object? sender, KeyEventArgs e)
    {
        var perRow = PerRow();
        switch (e.Key)
        {
            case Key.Enter or Key.Return:
                if (_all.Count > 0) Picked(_all[Math.Clamp(_current, 0, _all.Count - 1)].Row);
                break;
            case Key.Down: Move(perRow); break;
            case Key.Up: Move(-perRow); break;
            case Key.PageDown: Move(perRow * 4); break;
            case Key.PageUp: Move(-perRow * 4); break;
            case Key.Right when string.IsNullOrEmpty(Search.Text): Move(1); break;
            case Key.Left when string.IsNullOrEmpty(Search.Text): Move(-1); break;
            case Key.Back when string.IsNullOrEmpty(Search.Text) && Step == "skin": ShowCharacters(); break;
            case Key.Escape: Close(); break;
            default: return;
        }
        e.Handled = true;
    }

    int PerRow()
    {
        var tile = Step == "skin" ? SkinTile : CharacterTile;
        var width = Sections[2].Tiles.Bounds.Width is > 0 and var w ? w : Columns * tile.Width;
        return Math.Max(1, (int)(width / tile.Width));
    }

    void Move(int offset)
    {
        if (_all.Count == 0) return;
        _current = Math.Clamp(_current + offset, 0, _all.Count - 1);
        UpdateCurrent();
    }

    // =====================================================
    // PAGES
    // =====================================================
    void Reset(string step, string placeholder, bool back)
    {
        Step = step;
        Back.IsVisible = back;
        Title.IsVisible = back;
        Search.PlaceholderText = Tr.App(placeholder);
        Search.Text = "";
        Filter("");
        Search.Focus();
    }

    public void ShowCharacters()
    {
        Reset("character", "Search characters...", back: false);
        SelectRow(Character.SelectedIndex);
    }

    public void ShowSkins()
    {
        if (Skin is null || CurrentCharacter() is not { } data)
        {
            Close();
            return;
        }
        Title.Text = Json.PyText(data["display_name"] ?? data["en_name"]);
        Reset("skin", "Search skins...", back: true);
        SelectRow(Math.Max(0, Skin.SelectedIndex));
    }

    public void ShowVariants()
    {
        Reset("variant", "Search variants...", back: false);
        SelectRow(Math.Max(0, Variant!.SelectedIndex));
    }

    JsonObject? CurrentCharacter() => (Character.SelectedItem as Option)?.Data is { } d && Py(d["en_name"]) != "" ? d : null;

    static string Py(JsonNode? node) => node is null ? "" : Json.PyText(node);

    void SelectRow(int row)
    {
        _current = Math.Max(0, _all.FindIndex(t => t.Row == row));
        UpdateCurrent();
    }

    // =====================================================
    // TILES
    // =====================================================
    static IEnumerable<(int Row, Option Item)> Items(ComboBox? combo) =>
        ((System.Collections.IEnumerable?)combo?.ItemsSource ?? combo?.Items ?? (System.Collections.IEnumerable)Array.Empty<object>()).Cast<object?>().Select((item, row) => (row, item as Option ?? new Option(item?.ToString() ?? "", null)));

    /// <summary>The character (or variant) dropdown's items matching text; its empty first row is the "None" tile.</summary>
    List<Tile> NamedTiles(ComboBox? combo, string text)
    {
        text = text.Trim().ToLowerInvariant();
        var tiles = new List<Tile>();
        foreach (var (row, item) in Items(combo))
        {
            var key = Py(item.Data?["en_name"]);
            if (key == "")
            {
                if (row == 0 && text == "") tiles.Add(new Tile(row, Tr.App("None"), null, null, "cancel"));
                continue;
            }
            var name = Py(item.Data?["display_name"]) is { Length: > 0 } display ? display : item.Text != "" ? item.Text : key;
            if (text != "" && !$"{name} {key}".Contains(text, StringComparison.InvariantCultureIgnoreCase)) continue;
            tiles.Add(new Tile(row, name, key, item.Icon));
        }
        return tiles;
    }

    List<Tile> SkinTiles(string text)
    {
        text = text.Trim();
        return [.. Items(Skin).Select(i => new Tile(i.Row, i.Item.Text != "" ? i.Item.Text : (i.Row + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), null, i.Item.Icon))
            .Where(t => text == "" || t.Name.Contains(text, StringComparison.InvariantCultureIgnoreCase))];
    }

    void Filter(string text)
    {
        var searching = text.Trim() != "";
        var ((mainsLabel, mains), (recentLabel, recent), (allLabel, all)) = (Sections[0], Sections[1], Sections[2]);
        if (Step != "character")
        {
            mainsLabel.IsVisible = mains.IsVisible = recentLabel.IsVisible = recent.IsVisible = allLabel.IsVisible = false;
            _all = Step == "skin" ? SkinTiles(text) : NamedTiles(Variant, text);
            SetTiles(all, _all, Step == "skin");
            _current = 0;
            UpdateCurrent();
            return;
        }
        _all = NamedTiles(Character, text);
        SetTiles(all, _all, false);
        if (searching) _current = 0;
        // The mains and recent rows are left out while searching
        var everything = NamedTiles(Character, "").Where(t => t.Key is not null).GroupBy(t => t.Key!).ToDictionary(g => g.Key, g => g.First());
        var showMains = _settings.Get(ShowMainsKey, true) && !searching;
        var showRecent = _settings.Get(ShowRecentKey, true) && !searching;
        var anyShown = false;
        foreach (var (label, panel, names) in new[]
        {
            (mainsLabel, mains, showMains ? Mains?.Invoke() ?? [] : []),
            (recentLabel, recent, showRecent ? RecentCharacters().Take(Columns) : []),
        })
        {
            var tiles = names.Distinct().Where(everything.ContainsKey).Select(n => everything[n]).ToList();
            SetTiles(panel, tiles, false);
            label.IsVisible = panel.IsVisible = tiles.Count > 0;
            anyShown |= tiles.Count > 0;
        }
        allLabel.IsVisible = anyShown;
        all.IsVisible = true;
        UpdateCurrent();
    }

    void SetTiles(WrapPanel panel, List<Tile> tiles, bool skins)
    {
        panel.Children.Clear();
        var (icon, size) = skins ? (SkinIcon, SkinTile) : (CharacterIcon, CharacterTile);
        foreach (var tile in tiles)
        {
            Control image = tile.Glyph is { } glyph ? new Icon { Kind = glyph, Width = 28, Height = 28 }
                : Image(tile.Icon) is { } bitmap ? new Image { Source = bitmap, Stretch = Stretch.Uniform }
                : Placeholder(tile.Name);
            image.Width = Math.Min(image.Width is > 0 and var w ? w : icon.Width, icon.Width);
            image.Height = Math.Min(image.Height is > 0 and var h ? h : icon.Height, icon.Height);
            var button = new Button
            {
                Classes = { "tile" }, Width = size.Width, Height = size.Height, Tag = tile.Row,
                Content = new DockPanel
                {
                    Children =
                    {
                        new Panel { Height = icon.Height, [DockPanel.DockProperty] = Avalonia.Controls.Dock.Top, Children = { image } },
                        new TextBlock
                        {
                            Text = tile.Name, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2,
                            TextAlignment = TextAlignment.Center, FontSize = 11, Margin = new Thickness(0, 3, 0, 0),
                        },
                    },
                },
            };
            ToolTip.SetTip(button, tile.Name);
            button.Click += (_, _) => Picked(tile.Row);
            panel.Children.Add(button);
        }
    }

    static Control Placeholder(string name) => new Border
    {
        CornerRadius = new CornerRadius(6), Classes = { "placeholder" },
        Child = new TextBlock
        {
            Text = string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(w => char.ToUpperInvariant(w[0]))),
            FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        },
    };

    Bitmap? Image(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) return null;
        var full = Path.Combine(_root, path);
        lock (Images)
        {
            if (Images.TryGetValue(full, out var image)) return image;
            try { image = File.Exists(full) && new FileInfo(full).Length > 0 ? new Bitmap(full) : null; }
            catch (Exception) { image = null; }
            return Images[full] = image;
        }
    }

    /// <summary>The selected tile is the one Enter picks.</summary>
    void UpdateCurrent()
    {
        var row = _current >= 0 && _current < _all.Count ? _all[_current].Row : -1;
        foreach (var button in Sections[2].Tiles.Children.OfType<Button>())
        {
            var selected = (int?)button.Tag == row;
            button.Classes.Set("selected", selected);
            if (selected) button.BringIntoView();
        }
    }

    static Styles TileStyles() =>
    [
        new Style(x => x.OfType<Button>().Class("tile"))
        {
            Setters =
            {
                new Setter(Button.BackgroundProperty, Brushes.Transparent), new Setter(Button.PaddingProperty, new Thickness(2, 4)),
                new Setter(Button.CornerRadiusProperty, new CornerRadius(6)), new Setter(Button.MarginProperty, new Thickness(0)),
                new Setter(Button.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
                new Setter(Button.VerticalContentAlignmentProperty, VerticalAlignment.Stretch),
            },
        },
        new Style(x => x.OfType<Button>().Class("tile").Class("selected").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters =
            {
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("HdAccent")),
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("HdOnAccent")),
            },
        },
        new Style(x => x.OfType<Border>().Class("placeholder"))
        {
            Setters = { new Setter(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("HdRaised")) },
        },
    ];

    // =====================================================
    // PICKING
    // =====================================================
    public void Picked(int row)
    {
        switch (Step)
        {
            case "character":
                // Picking the character already set still goes on to its skins
                if (Character.SelectedIndex != row) Character.SelectedIndex = row;
                if (CurrentCharacter() is not { } data)
                {
                    Close();
                    return;
                }
                AddRecentCharacter(Py(data["en_name"]));
                if (Skin is null || Skin.ItemCount <= 1)
                {
                    Close();
                    return;
                }
                ShowSkins();
                break;
            case "variant":
                if (Variant!.SelectedIndex != row) Variant.SelectedIndex = row;
                Close();
                break;
            default:
                if (Skin!.SelectedIndex != row) Skin.SelectedIndex = row;
                Close();
                break;
        }
    }

    /// <summary>The names on a section's tiles, in order.</summary>
    public static List<string> Names(WrapPanel section) =>
        [.. section.Children.OfType<Button>().Select(b => ((TextBlock)((DockPanel)b.Content!).Children[1]).Text ?? "")];

    /// <summary>The dropdown row of the tile Enter picks.</summary>
    public int CurrentRow => _current >= 0 && _current < _all.Count ? _all[_current].Row : -1;

    // =====================================================
    // RECENT CHARACTERS AND MAINS
    // =====================================================
    string RecentPath => $"{RecentKey}.{_game()}";

    public List<string> RecentCharacters() => string.IsNullOrEmpty(_game()) ? []
        : [.. (_settings.Get(RecentPath) as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue(out string? s) ? s : null).OfType<string>()];

    void AddRecentCharacter(string enName)
    {
        if (string.IsNullOrEmpty(_game()) || enName == "") return;
        var recent = new[] { enName }.Concat(RecentCharacters().Where(c => c != enName)).Take(RecentCount);
        _settings.Set(RecentPath, new JsonArray([.. recent.Select(c => (JsonNode?)c)]));
    }

    /// <summary>The en_names of a player's (a player database entry's) mains in the game, in order.</summary>
    public static List<string> MainsOf(JsonObject? player, JsonObject game)
    {
        if (player?["mains"] is not JsonObject mains) return [];
        var codename = Py(game["codename"]);
        var entries = mains[codename] as JsonArray is { Count: > 0 } a ? a : mains[Py(game["base_game_dir"] ?? game["codename"])] as JsonArray ?? [];
        return [.. entries.OfType<JsonArray>().Select(m => m.Count > 0 && m[0] is JsonValue v && v.TryGetValue(out string? s) ? s : null)
            .OfType<string>().Where(s => s != "").Distinct()];
    }
}
