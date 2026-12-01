using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using HyperDrive.App.Views;
using HyperDrive.Core;
using HyperDrive.Core.Layouts;
using Microsoft.Extensions.Logging;
using static HyperDrive.Core.Layouts.LayoutThemeSchema;
using ThemeStore = HyperDrive.Core.Layouts.LayoutThemes;

namespace HyperDrive.App.Windows;

/// <summary>
/// The layout themes window (LayoutThemeWindow.py): the user's themes and the built-in ones, the
/// options of the theme in use, and a preview of it. Editing a built-in theme makes the user's own
/// copy of it. Edits are saved and sent to the layouts shortly after they're made.
/// </summary>
public partial class LayoutThemeWindow : Window
{
    /// <summary>Edits are saved and exported after this long without another change.</summary>
    public static readonly TimeSpan ApplyDelay = TimeSpan.FromMilliseconds(150);
    /// <summary>Whether hovering an option points at what it changes in the preview.</summary>
    public const string HighlightSetting = "layout_themes.preview_highlight";
    /// <summary>The switch shown above the sections instead of in General.</summary>
    static readonly (string, string) ApplyColors = ("general", "apply_colors");

    static string T(string text) => Tr.T("layout_themes", text);

    /// <summary>The title of the group of a section's options that aren't colors or what's shown,
    /// for the sections that need one.</summary>
    static Dictionary<string, string> OtherTitles() => new() { ["general"] = T("Text and corners"), ["bracket"] = T("Bracket focus layout") };

    /// <summary>The labels of what layouts show, in the "Show" grid of each section.</summary>
    static Dictionary<string, string> ShortLabels() => new()
    {
        ["pronouns_display"] = T("Pronouns"), ["seed_display"] = T("Seed number"), ["social_media_display"] = T("Social media"),
        ["country_flag_display"] = T("Country flag"), ["state_flag_display"] = T("State flag"), ["avatar_display"] = T("Avatar"),
        ["losers_display"] = T("Losers [L] badge"), ["character_display"] = T("Character"), ["round_names_display"] = T("Round names"),
        ["identifier_display"] = T("Set letters (A, B...)"), ["pending_display"] = T("Where players come from"),
        ["dim_losers"] = T("Dim set losers"), ["game_diff_display"] = T("Game difference"), ["points_display"] = T("Points"),
        ["buchholz_display"] = T("Buchholz (swiss)"), ["stage_names_display"] = T("Stage names"),
        ["striker_display"] = T("Who struck or picked"), ["first_set_display"] = T("The set being played"),
        ["eta_display"] = T("When sets should start"), ["station_display"] = T("Stations"),
    };

    static bool IsShowField(ThemeField field) => field.Type == FieldType.Checkbox && field.Group is null && ShortLabels().ContainsKey(field.Key);

    readonly AppServices _app;
    readonly ThemeStore _themes;
    readonly Timer _applyTimer;
    /// <summary>The user theme being edited, or null for a built-in one.</summary>
    JsonObject? _editing;
    /// <summary>Set while the controls are being filled in.</summary>
    bool _updating;
    /// <summary>The built-in theme a copy was just made from, to undo it.</summary>
    string? _copiedFrom;
    readonly Dictionary<(string, string), SettingRow> _rows = [];
    /// <summary>The rows of each focus mode's glow.</summary>
    readonly List<(string Section, Border Dot, Button Reset, ThemeField[] Fields)> _glowRows = [];
    /// <summary>The labels of the fields that need the theme's colors on, and the notes saying so.</summary>
    readonly List<TextBlock> _colorLabels = [];
    readonly List<Control> _colorNotes = [];
    readonly List<SectionPage> _pages = [];
    /// <summary>Pointing the preview at the option under the mouse: the option's control, and the
    /// kind the preview showed before it switched to one that draws the option.</summary>
    Control? _pointingAt;
    string? _kindBeforePointing;

    /// <summary>Each field's control, by (section, field).</summary>
    public Dictionary<(string Section, string Field), FieldEditor> Editors { get; } = [];
    public LayoutThemePreview Preview { get; } = new();
    public List<LayoutThemePreview> ThumbnailPreviews { get; } = [];
    public Banner BuiltinBanner { get; }
    public Banner CopiedBanner { get; }
    public Banner ColorsBanner { get; }

    public LayoutThemeWindow() : this(null!, null!) { }

    public LayoutThemeWindow(AppServices app, ThemeStore themes)
    {
        InitializeComponent();
        _app = app;
        _themes = themes;
        _applyTimer = new Timer(_ => Dispatcher.UIThread.Post(SaveEdits));
        Closed += (_, _) => _applyTimer.Dispose();
        BuiltinBanner = new Banner(T("Built-in themes stay as they are"),
            T("Change any option and HyperDrive makes it your own copy, and switches to it."), "lock");
        CopiedBanner = new Banner("", icon: "copy") { IsVisible = false };
        ColorsBanner = new Banner(T("Use this theme's colors, fonts and corners in layouts"),
            T("Off: each layout keeps its own look. What's shown and animations apply either way."), accent: true);
        if (app is null) return;

        YourThemes.Text = T("Your themes").ToUpper();
        PreviewHeading.Text = T("Preview").ToUpper();
        AlsoShown.Text = T("Also shown").ToUpper();
        ImportButton.Click += async (_, _) => await Import();
        NewButton.Click += async (_, _) => await NewTheme();
        DuplicateButton.Click += async (_, _) => await NewTheme();
        ExportButton.Click += async (_, _) => await Export();
        RenameButton.Click += async (_, _) => await Rename();
        DeleteButton.Click += async (_, _) => await Delete();
        BuiltinBanner.AddButton(T("Customize a copy"), primary: true).Click += (_, _) => CopyBuiltin();
        CopiedBanner.AddButton(T("Undo")).Click += (_, _) => UndoCopy();
        CopiedBanner.AddButton(T("OK")).Click += (_, _) => CopiedBanner.IsVisible = false;

        // "Use this theme's colors in layouts", above everything it affects
        var applyField = _themes.Schema.Single(s => s.Key == ApplyColors.Item1).Fields.Single(f => f.Key == ApplyColors.Item2);
        var applyEditor = new FieldEditor(applyField, () => Edited(ApplyColors.Item1, applyField));
        Editors[ApplyColors] = applyEditor;
        ColorsBanner.AddLeading(applyEditor.Control);
        Avalonia.Automation.AutomationProperties.SetName(applyEditor.Control, T("Use this theme's colors in layouts"));
        Banners.Children.AddRange([BuiltinBanner, CopiedBanner, ColorsBanner]);

        Search.TextChanged += (_, _) => DoSearch(Search.Text ?? "");
        foreach (var section in _themes.Schema)
        {
            var page = BuildSection(section);
            _pages.Add(page);
            Tabs.Items.Add(new TabItem { Header = section.Label, Content = page.View });
        }
        Tabs.SelectionChanged += (_, _) => TabChanged();

        BuildPreview();
        Closing += (_, _) => SaveEdits();
        Refresh();
    }

    // =====================================================
    // BUILDING
    // =====================================================
    static TextBlock Heading(string text) => new() { Text = text.ToUpper(), Classes = { "heading" } };

    /// <summary>A section's fields, in groups: what's shown, colors, the rest, and the bracket's
    /// focus glow table. Keeps what the search can find.</summary>
    public sealed class SectionPage(ThemeSection section)
    {
        public ThemeSection Section { get; } = section;
        public StackPanel Body { get; } = new() { Margin = new Thickness(0, 4, 0, 12) };
        public ScrollViewer View => _view ??= new ScrollViewer { Content = Body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        ScrollViewer? _view;
        /// <summary>(control, its group, the text the search looks in).</summary>
        readonly List<(Control Control, Border Group, string Text)> _searchable = [];
        /// <summary>What the search hides, kept hidden by whatever else shows controls.</summary>
        public HashSet<Control> HiddenBySearch { get; private set; } = [];

        public (Border Group, StackPanel Content, StackPanel Header) AddGroup(string? title, string? subtitle = null)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(4, 0, 4, 6) };
            if (title is not null) header.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            if (subtitle is not null) header.Children.Add(new TextBlock { Text = subtitle, Classes = { "muted" }, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            var content = new StackPanel();
            if (title is not null || subtitle is not null) content.Children.Add(header);
            var group = new Border { Classes = { "group" }, Child = content };
            Body.Children.Add(group);
            return (group, content, header);
        }

        public void Searchable(Control control, Border group, params string?[] texts) =>
            _searchable.Add((control, group, string.Join(" ", texts.Where(t => !string.IsNullOrEmpty(t))).ToLowerInvariant()));

        /// <summary>Hides what the words don't find, and says if anything is left.</summary>
        public bool Filter(string[] words)
        {
            var found = false;
            var shown = new Dictionary<Border, bool>();
            HiddenBySearch = [];
            foreach (var (control, group, text) in _searchable)
            {
                var match = words.All(text.Contains);
                control.IsVisible = match;
                if (!match) HiddenBySearch.Add(control);
                found |= match;
                shown[group] = shown.GetValueOrDefault(group) || match;
            }
            foreach (var (group, any) in shown) group.IsVisible = any;
            return found;
        }
    }

    SectionPage BuildSection(ThemeSection section)
    {
        var page = new SectionPage(section);
        var show = section.Fields.Where(IsShowField).ToList();
        var colors = section.Fields.Where(f => ApplyColorsFields.Contains((section.Key, f.Key)) && !IsShowField(f)).ToList();
        var glow = section.Fields.Where(f => f.Group is not null).ToList();
        var other = section.Fields.Where(f => !show.Contains(f) && !colors.Contains(f) && !glow.Contains(f) && (section.Key, f.Key) != ApplyColors).ToList();

        if (show.Count >= 3)
        {
            var (group, content, _) = page.AddGroup(T("Show"));
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), Margin = new Thickness(12, 2, 12, 6), RowSpacing = 6, ColumnSpacing = 16 };
            var labels = ShortLabels();
            foreach (var (i, field) in show.Index())
            {
                var editor = new FieldEditor(field, () => Edited(section.Key, field), "check", label: labels[field.Key]);
                Editors[(section.Key, field.Key)] = editor;
                if (grid.RowDefinitions.Count <= i / 3) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Grid.SetRow(editor.Control, i / 3);
                Grid.SetColumn(editor.Control, i % 3);
                grid.Children.Add(editor.Control);
                Watch(editor.Control, section.Key, [field]);
                page.Searchable(editor.Control, group, labels[field.Key], field.Label, field.Tooltip);
            }
            content.Children.Add(grid);
        }
        else other = [.. show, .. other];

        if (colors.Count > 0)
        {
            var (group, content, header) = page.AddGroup(T("Colors"));
            var note = new TextBlock { Text = T("Used once this theme's colors are on"), Classes = { "muted" }, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            header.Children.Add(note);
            _colorNotes.Add(note);
            AddRows(page, group, content, section, colors);
        }
        if (other.Count > 0)
        {
            var (group, content, _) = page.AddGroup(OtherTitles().GetValueOrDefault(section.Key));
            AddRows(page, group, content, section, other);
        }
        if (glow.Count > 0) BuildGlowTable(page, section, glow);
        return page;
    }

    void AddRows(SectionPage page, Border group, StackPanel content, ThemeSection section, List<ThemeField> fields)
    {
        foreach (var field in fields)
        {
            var key = (section.Key, field.Key);
            var editor = new FieldEditor(field, () => Edited(section.Key, field));
            Editors[key] = editor;
            var row = new SettingRow(field.Label, editor.Control, field.Tooltip, indent: field.EnabledBy is not null);
            row.ResetClicked += () => Reset(section.Key, [field]);
            if (ApplyColorsFields.Contains(key)) _colorLabels.Add(row.Label);
            _rows[key] = row;
            content.Children.Add(row);
            Watch(row, section.Key, [field]);
            Watch(editor.Control, section.Key, [field]);
            page.Searchable(row, group, field.Label, field.Tooltip);
        }
    }

    /// <summary>The focus glow fields, one row per focus mode: the glow, and its color (the focus
    /// highlight, or its own).</summary>
    void BuildGlowTable(SectionPage page, ThemeSection section, List<ThemeField> fields)
    {
        var (group, content, _) = page.AddGroup(T("Focus glow"), T("Bracket focus layout, per focus mode"));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("14,Auto,Auto,*,Auto"), Margin = new Thickness(12, 4, 8, 6), ColumnSpacing = 12, RowSpacing = 6 };
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        foreach (var (column, text) in new[] { T("Mode"), T("Glow"), T("Color") }.Index())
        {
            var heading = Heading(text);
            Grid.SetColumn(heading, column + 1);
            grid.Children.Add(heading);
        }
        foreach (var (index, modeFields) in fields.GroupBy(f => f.Group!).Select(g => g.ToArray()).Index())
        {
            var row = index + 1;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var (glowField, customField, colorField) = (modeFields[0], modeFields[1], modeFields[2]);
            var name = glowField.Group!;
            // "Focus glow: round mode" -> "Round mode"
            var title = name.Split(':', 2)[^1].Trim();
            title = title[..1].ToUpper() + title[1..];
            var label = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center };
            var dot = SettingRow.ChangedDot();
            dot.IsVisible = false;
            var glowEditor = new FieldEditor(glowField, () => Edited(section.Key, glowField));
            Avalonia.Automation.AutomationProperties.SetName(glowEditor.Control, string.Format(T("Glow: {0}"), title));
            var custom = new FieldEditor(customField, () => Edited(section.Key, customField), "choice", (T("Focus highlight"), T("Own color")));
            var color = new FieldEditor(colorField, () => Edited(section.Key, colorField));
            var cell = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { custom.Control, color.Control } };
            var reset = SettingRow.Reset(string.Format(T("Reset \"{0}\" to default"), title));
            reset.IsVisible = false;
            reset.Click += (_, _) => Reset(section.Key, modeFields);
            foreach (var (control, column) in new (Control, int)[] { (dot, 0), (label, 1), (glowEditor.Control, 2), (cell, 3), (reset, 4) })
            {
                Grid.SetRow(control, row);
                Grid.SetColumn(control, column);
                grid.Children.Add(control);
            }
            foreach (var (field, editor) in modeFields.Zip([glowEditor, custom, color])) Editors[(section.Key, field.Key)] = editor;
            _glowRows.Add((section.Key, dot, reset, modeFields));
            foreach (var control in new Control[] { dot, label, glowEditor.Control, custom.Control, color.Control, reset })
                page.Searchable(control, group, title, name, T("Focus glow"));
            foreach (var control in new Control[] { label, glowEditor.Control, custom.Control, color.Control })
                Watch(control, section.Key, modeFields);
        }
        content.Children.Add(grid);
    }

    void BuildPreview()
    {
        foreach (var (kind, label) in LayoutThemePreview.KindLabels()) PreviewKind.Items.Add(new ComboBoxItem { Content = label, Tag = kind });
        PreviewKind.SelectedIndex = 0;
        PreviewKind.SelectionChanged += (_, _) => PreviewKindChanged();
        PreviewHost.Content = Preview;
        // The other kinds, small: clicking one shows it above
        foreach (var (kind, label) in LayoutThemePreview.KindLabels())
        {
            var thumbnail = new LayoutThemePreview(thumbnail: true) { Margin = new Thickness(0, 0, 8, 8) };
            thumbnail.SetKind(kind);
            ToolTip.SetTip(thumbnail, label);
            Avalonia.Automation.AutomationProperties.SetName(thumbnail, label);
            thumbnail.Clicked += () => SelectKind(kind);
            ThumbnailPreviews.Add(thumbnail);
            Thumbnails.Children.Add(thumbnail);
        }
        PreviewKindChanged();
        HighlightCheck.IsChecked = _app.Settings.Get(HighlightSetting, true);
        HighlightCheck.IsCheckedChanged += (_, _) => HighlightToggled(HighlightCheck.IsChecked == true);
    }

    string? CurrentKind => (string?)(PreviewKind.SelectedItem as ComboBoxItem)?.Tag;

    void SelectKind(string kind) => PreviewKind.SelectedItem = PreviewKind.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == kind) ?? PreviewKind.Items[0];

    // =====================================================
    // POINTING AT AN OPTION
    // =====================================================
    /// <summary>Tells the window when an option is under the mouse or has the keyboard focus, so
    /// the preview can point at what it changes.</summary>
    void Watch(Control control, string sectionKey, ThemeField[] fields)
    {
        control.PointerEntered += (_, _) => PointAt(control, sectionKey, fields);
        control.PointerExited += (_, _) => StopPointing(control);
        control.GotFocus += (_, _) => PointAt(control, sectionKey, fields);
        control.LostFocus += (_, _) => StopPointing(control);
    }

    bool _restoringKind;

    public void PointAt(Control control, string sectionKey, ThemeField[] fields)
    {
        if (HighlightCheck.IsChecked != true) return;
        var keys = fields.Select(f => $"{sectionKey}.{f.Key}").ToList();
        var kinds = Preview.KindsShowing(keys);
        var current = CurrentKind!;
        if (kinds.Count > 0 && !kinds.Contains(current))
        {
            // Shows the option in a preview that draws it, until the mouse leaves it
            _kindBeforePointing ??= current;
            ShowKind(kinds[0]);
        }
        else if (kinds.Count == 0 && _kindBeforePointing is not null) RestoreKind();
        var values = ShownTheme()["values"]![sectionKey]!;
        var off = fields.Length == 1 && fields[0].Type == FieldType.Checkbox && (bool?)values[fields[0].Key] != true;
        _pointingAt = control;
        Preview.SetHighlight(keys, off ? T("Off, so it isn't shown") : T("Not in the preview"));
    }

    public void StopPointing(Control control)
    {
        if (control != _pointingAt) return;
        _pointingAt = null;
        Preview.SetHighlight(null);
        // Not at once: moving to the next option shouldn't flicker
        Task.Delay(250).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            if (_pointingAt is null) RestoreKind();
        }));
    }

    /// <summary>Shows a kind in the preview without it counting as picked by hand.</summary>
    void ShowKind(string kind)
    {
        _restoringKind = true;
        try { SelectKind(kind); }
        finally { _restoringKind = false; }
        Preview.SetKind(kind);
    }

    void RestoreKind()
    {
        if (_kindBeforePointing is not { } kind) return;
        ShowKind(kind);
        _kindBeforePointing = null;
    }

    void HighlightToggled(bool on)
    {
        _app.Settings.Set(HighlightSetting, on);
        if (on) return;
        _pointingAt = null;
        Preview.SetHighlight(null);
        RestoreKind();
    }

    void PreviewKindChanged()
    {
        if (_restoringKind || CurrentKind is not { } kind) return;
        // Picked by hand: stays when the mouse leaves an option
        _kindBeforePointing = null;
        Preview.SetKind(kind);
        foreach (var thumbnail in ThumbnailPreviews) thumbnail.SetSelected(thumbnail.Kind == kind);
    }

    // =====================================================
    // REFRESHING
    // =====================================================
    /// <summary>The theme on screen: the one being edited, or the built-in one.</summary>
    public JsonObject ShownTheme() => _editing ?? _themes.Active();

    /// <summary>Fills the controls in from the saved themes.</summary>
    public void Refresh()
    {
        _updating = true;
        var active = _themes.ActiveName();
        var theme = _themes.Active();
        var builtin = ThemeStore.IsBuiltin(active);
        _editing = builtin ? null : (JsonObject)theme.DeepClone();

        RefreshGallery();
        NameLabel.Text = _themes.DisplayName(active);
        BuiltinBadge.IsVisible = builtin;
        RenameButton.IsVisible = !builtin;
        DeleteButton.IsVisible = !builtin;
        BuiltinBanner.IsVisible = builtin;

        foreach (var ((section, field), editor) in Editors) editor.Fill(theme["values"]![section]![field]);
        UpdateStates(theme);
        _updating = false;
    }

    public IEnumerable<ThemeCard> ThemeCards => Cards.Children.OfType<ThemeCard>();

    void RefreshGallery()
    {
        Cards.Children.Clear();
        var active = _themes.ActiveName();
        var inUse = T("● In use");

        void Add(string name, JsonObject theme, string subtitle = "")
        {
            var card = new ThemeCard(name, _themes.DisplayName(name), (JsonObject)theme["values"]!, name == active ? inUse : subtitle) { IsChecked = name == active };
            card.Click += (_, _) => SelectTheme(name);
            if (!ThemeStore.IsBuiltin(name))
            {
                MenuItem Item(string text, string icon, Func<Task> action)
                {
                    var item = new MenuItem { Header = text, Icon = new Icon { Kind = icon } };
                    item.Click += async (_, _) => await action();
                    return item;
                }
                card.ContextMenu = new ContextMenu
                {
                    Items =
                    {
                        Item(T("Rename..."), "pencil", Rename), Item(T("Duplicate"), "copy", NewTheme), Item(T("Export..."), "export", Export),
                        new Separator(), Item(T("Delete"), "cancel", Delete),
                    },
                };
                card.ContextRequested += (_, _) =>
                {
                    if (_themes.ActiveName() != name) SelectTheme(name);
                };
            }
            Cards.Children.Add(card);
        }

        var userThemes = _themes.UserThemes();
        foreach (var name in userThemes.Keys.OrderBy(n => n.ToLowerInvariant(), StringComparer.Ordinal)) Add(name, userThemes[name]);
        if (userThemes.Count == 0)
            Cards.Children.Add(new TextBlock { Text = T("Change any option of a built-in theme to make your own."), Classes = { "muted" }, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(6, 0, 6, 6) });
        var heading = Heading(T("Built-in"));
        heading.Margin = new Thickness(6, 14, 0, 4);
        Cards.Children.Add(heading);
        foreach (var name in ThemeStore.BuiltinNames())
            Add(name, _themes.BuiltinTheme(name), name == DefaultTheme ? T("Each layout's own look") : "");
    }

    /// <summary>Everything that follows the values: dimmed and disabled fields, the changed dots
    /// and the preview.</summary>
    void UpdateStates(JsonObject theme)
    {
        var values = (JsonObject)theme["values"]!;
        var applyColors = (bool?)values["general"]!["apply_colors"] == true;
        foreach (var label in _colorLabels) label.Opacity = applyColors ? 1 : 0.5;
        foreach (var note in _colorNotes) note.IsVisible = !applyColors;
        // Fields with enabled_by are only editable while their switch is on. A glow's own color
        // only shows while it's picked.
        foreach (var ((section, field), editor) in Editors)
        {
            if (editor.Field.EnabledBy is not { } enabledBy) continue;
            var on = (bool?)values[section]![enabledBy] == true;
            if (_rows.TryGetValue((section, field), out var row)) row.IsEnabled = on;
            else editor.Control.IsVisible = on && !_pages.Single(p => p.Section.Key == section).HiddenBySearch.Contains(editor.Control);
        }
        foreach (var ((section, field), row) in _rows) row.SetChanged(!IsDefault(values, section, Editors[(section, field)].Field));
        foreach (var (section, dot, reset, fields) in _glowRows)
        {
            var changed = fields.Any(f => !IsDefault(values, section, f));
            dot.IsVisible = changed;
            reset.IsVisible = changed;
        }
        Preview.SetValues(values);
        foreach (var thumbnail in ThumbnailPreviews) thumbnail.SetValues(values);
    }

    /// <summary>Saved values are normalized (colors as #aarrggbb), defaults aren't.</summary>
    static bool IsDefault(JsonObject values, string section, ThemeField field) =>
        Json.SameValue(values[section]![field.Key], LayoutTheme.NormalizeValue(field, field.Default));

    /// <summary>Whether an option shows it isn't at its default.</summary>
    public bool ShowsChanged(string section, string field) =>
        _rows.TryGetValue((section, field), out var row) ? row.Dot.IsVisible : _glowRows.Single(g => g.Section == section && g.Fields.Any(f => f.Key == field)).Dot.IsVisible;

    // =====================================================
    // THEME SELECTION
    // =====================================================
    public void SelectTheme(string name)
    {
        if (_updating) return;
        SaveEdits();
        CopiedBanner.IsVisible = false;
        _themes.SetActive(name);
        Refresh();
    }

    void TabChanged()
    {
        if (Tabs.SelectedIndex is var index && index >= 0 && index < _pages.Count)
            SelectKind(LayoutThemePreview.SectionKinds.GetValueOrDefault(_pages[index].Section.Key, LayoutThemePreview.Scoreboard));
    }

    // =====================================================
    // SEARCH
    // =====================================================
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            Search.Focus();
            Search.SelectAll();
            e.Handled = true;
        }
    }

    void DoSearch(string text)
    {
        var words = text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int? first = null;
        foreach (var (i, page) in _pages.Index())
        {
            var found = page.Filter(words);
            ((TabItem)Tabs.Items[i]!).IsEnabled = found || words.Length == 0;
            if (found) first ??= i;
        }
        if (words.Length > 0 && first is { } f && Tabs.SelectedItem is TabItem { IsEnabled: false }) Tabs.SelectedIndex = f;
        // The search showed the glows' own colors again
        UpdateStates(ShownTheme());
    }

    // =====================================================
    // EDITING FIELDS
    // =====================================================
    void Edited(string sectionKey, ThemeField field)
    {
        if (_updating) return;
        var value = LayoutTheme.NormalizeValue(field, Editors[(sectionKey, field.Key)].Get());
        // A built-in theme: the change goes to a copy of it
        if (_editing is null) CopyBuiltin();
        _editing!["values"]![sectionKey]![field.Key] = value;
        UpdateStates(_editing);
        _applyTimer.Change(ApplyDelay, Timeout.InfiniteTimeSpan);
    }

    void StopApplying() => _applyTimer.Change(Timeout.Infinite, Timeout.Infinite);

    public void Reset(string sectionKey, IEnumerable<ThemeField> fields)
    {
        var list = fields.ToList();
        foreach (var field in list) Editors[(sectionKey, field.Key)].Fill(field.Default);
        foreach (var field in list) Edited(sectionKey, field);
    }

    /// <summary>Saves the theme being edited now, instead of shortly.</summary>
    public void SaveEdits()
    {
        StopApplying();
        if (_editing is null) return;
        _themes.SaveTheme(_editing);
        // Its card shows its colors
        foreach (var card in ThemeCards.Where(c => c.IsChecked == true)) card.Swatch.SetValues((JsonObject)_editing["values"]!);
    }

    /// <summary>Makes the built-in theme in use the user's own copy, and switches to it. The
    /// controls keep what they show.</summary>
    public void CopyBuiltin()
    {
        var builtin = _themes.ActiveName();
        if (!ThemeStore.IsBuiltin(builtin)) return;
        var current = _themes.Active();
        var name = _themes.UniqueName(string.Format(T("{0} (custom)"), _themes.DisplayName(builtin)));
        var theme = _themes.SaveTheme(new JsonObject { ["name"] = name, ["values"] = current["values"]!.DeepClone() });
        _themes.SetActive((string)theme["name"]!);
        _editing = (JsonObject)theme.DeepClone();
        _copiedFrom = builtin;
        CopiedBanner.SetText(string.Format(T("Made your own copy, \"{0}\""), (string)theme["name"]!),
            string.Format(T("{0} stays as it was. Your changes go to the copy."), _themes.DisplayName(builtin)));
        CopiedBanner.IsVisible = true;
        BuiltinBanner.IsVisible = false;
        BuiltinBadge.IsVisible = false;
        RenameButton.IsVisible = true;
        DeleteButton.IsVisible = true;
        NameLabel.Text = (string)theme["name"]!;
        var updating = _updating;
        _updating = true;
        RefreshGallery();
        _updating = updating;
    }

    public void UndoCopy()
    {
        if (_editing is null || _copiedFrom is null) return;
        StopApplying();
        var name = (string)_editing["name"]!;
        _editing = null;
        _themes.DeleteTheme(name);
        _themes.SetActive(_copiedFrom);
        _copiedFrom = null;
        CopiedBanner.IsVisible = false;
        Refresh();
    }

    // =====================================================
    // MANAGING THEMES
    // =====================================================
    async Task<string?> AskName(string title, string name) =>
        (await InputDialog.Ask(this, title, T("Theme name"), name))?.Trim() is { Length: > 0 } answer ? answer : null;

    public async Task NewTheme()
    {
        SaveEdits();
        var current = _themes.Active();
        var name = await AskName(T("New theme"), _themes.UniqueName(string.Format(T("{0} (custom)"), _themes.DisplayName((string)current["name"]!))));
        if (name is not null) NewTheme(name);
    }

    /// <summary>A new theme from the one in use, named name (or name (2)...).</summary>
    public void NewTheme(string name)
    {
        SaveEdits();
        var current = _themes.Active();
        var theme = _themes.SaveTheme(new JsonObject { ["name"] = _themes.UniqueName(name), ["values"] = current["values"]!.DeepClone() });
        SelectTheme((string)theme["name"]!);
    }

    public async Task Rename()
    {
        if (_editing is null) return;
        SaveEdits();
        var name = await AskName(T("Rename theme"), (string)_editing["name"]!);
        if (name is not null) Rename(name);
    }

    public void Rename(string name)
    {
        if (_editing is null) return;
        SaveEdits();
        var oldName = (string)_editing["name"]!;
        if (name == oldName) return;
        var renamed = (JsonObject)_editing.DeepClone();
        renamed["name"] = _themes.UniqueName(name);
        var theme = _themes.SaveTheme(renamed, oldName);
        // Not saved again under its old name when switching to it
        _editing = null;
        CopiedBanner.IsVisible = false;
        SelectTheme((string)theme["name"]!);
    }

    public async Task Delete()
    {
        if (_editing is null) return;
        var name = (string)_editing["name"]!;
        if (await Confirm(T("Delete theme"), string.Format(T("Delete the theme \"{0}\"?"), name))) Delete(name);
    }

    public void Delete(string name)
    {
        StopApplying();
        _editing = null;
        CopiedBanner.IsVisible = false;
        _themes.DeleteTheme(name);
        Refresh();
    }

    async Task<bool> Confirm(string title, string text)
    {
        var answer = false;
        var dialog = new Window
        {
            Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var yes = new Button { Content = Tr.App("Yes"), IsDefault = true, Classes = { "accent" } };
        var no = new Button { Content = Tr.App("No"), IsCancel = true };
        yes.Click += (_, _) => { answer = true; dialog.Close(); };
        no.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel
        {
            Spacing = 12, Margin = new Thickness(16),
            Children =
            {
                new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, yes } },
            },
        };
        await dialog.ShowDialog(this);
        return answer;
    }

    // =====================================================
    // IMPORT AND EXPORT
    // =====================================================
    static FilePickerFileType FileType => new(T("HyperDrive layout theme")) { Patterns = ["*.json"] };

    public async Task Import()
    {
        SaveEdits();
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = T("Import theme"), FileTypeFilter = [FileType] });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) await Import(path);
    }

    public async Task Import(string path)
    {
        SaveEdits();
        JsonObject theme;
        try { theme = LayoutTheme.Import(path); }
        catch (InvalidDataException e)
        {
            _app.Log.LogError("Could not import layout theme {Path}: {Error}", path, e.Message);
            await InputDialog.Show(this, T("Import theme"), T("This file isn't a HyperDrive layout theme."));
            return;
        }
        theme["name"] = _themes.UniqueName((string?)theme["name"]);
        _themes.SaveTheme(theme);
        SelectTheme((string)theme["name"]!);
    }

    public async Task Export()
    {
        SaveEdits();
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = T("Export theme"), SuggestedFileName = _themes.DisplayName(_themes.ActiveName()) + ".json",
            DefaultExtension = "json", FileTypeChoices = [FileType],
        });
        if (file?.TryGetLocalPath() is { } path) await Export(path);
    }

    /// <summary>Saves the theme in use to path (.json added if it has no such extension).</summary>
    public async Task Export(string path)
    {
        SaveEdits();
        var theme = _themes.Active();
        theme["name"] = _themes.DisplayName((string)theme["name"]!);
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) path += ".json";
        try { LayoutTheme.Export(theme, path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _app.Log.LogError("Could not export layout theme to {Path}: {Error}", path, e.Message);
            await InputDialog.Show(this, T("Export theme"), T("The theme could not be saved.") + $"\n\n{e.Message}");
        }
    }
}
