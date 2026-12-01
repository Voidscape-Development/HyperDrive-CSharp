using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using AppTheme = HyperDrive.App.Theming.Theme;
using HyperDrive.Core;
using Microsoft.Extensions.Logging;
using HyperDrive.App.Controls;

namespace HyperDrive.App.Windows.Settings;

/// <summary>
/// How HyperDrive's own windows look (Settings/AppearanceSettings.py): a gallery of themes (dark,
/// light, follow system, the presets and the custom ones), the accent, the interface size, the
/// editor of the custom theme in use, and the team colors new sets start with. Changes apply at
/// once, except the interface size, which applies at restart.
/// </summary>
public sealed class AppearanceSettings : SettingsPage
{
    // Edits are saved and applied after this long without another change, so dragging the
    // roundness slider doesn't restyle the app on every step
    const int ApplyDelayMs = 150;

    /// <summary>Accents offered next to the color picker, for the built-in themes.</summary>
    public static readonly string[] AccentSwatches = ["#ffb800", "#4f8cff", "#4ade80", "#ff4fd8", "#ff7a1a", "#a78bfa"];

    readonly AppServices _app;
    readonly SettingsManager _settings;
    readonly DispatcherTimer _applyTimer = new() { Interval = TimeSpan.FromMilliseconds(ApplyDelayMs) };
    readonly WrapPanel _gallery = new() { Margin = new Thickness(12, 6, 0, 0) };
    readonly List<(Button Button, string Color)> _swatches = [];
    readonly SettingRow _accentRow;
    readonly Dictionary<string, ColorButton> _colorButtons = [];
    readonly Dictionary<string, SettingRow> _colorRows = [];
    readonly Slider _radius = new() { Minimum = 0, Maximum = AppTheme.MaxRadius, Width = 180, IsSnapToTickEnabled = true, TickFrequency = 1 };
    readonly TextBlock _radiusLabel = new() { MinWidth = 40, VerticalAlignment = VerticalAlignment.Center };
    readonly ComboBox _spacing = new() { MinWidth = 160 };
    readonly ComboBox _font = new() { MinWidth = 220, MaxDropDownHeight = 420 };
    readonly Button _resetColors;
    // The custom theme being edited
    ThemeData? _editing;
    // Set while the controls are being filled in
    bool _updating;

    public ColorButton AccentButton { get; }
    public SettingsGroup Editor { get; }
    /// <summary>The settings saved as they're changed, for the settings window.</summary>
    public List<Setting> Settings { get; } = [];
    /// <summary>The theme cards (name, the theme they select or null for "New from current").</summary>
    public List<ThemeCard> Cards { get; } = [];
    /// <summary>Asks before resetting or deleting; replaced by tests.</summary>
    public Func<string, string, Task<bool>> Confirm { get; set; }
    /// <summary>Asks for a theme's name (title, suggested name); replaced by tests.</summary>
    public Func<string, string, Task<string?>> AskName { get; set; }

    static string T(string text) => Tr.T("settings.appearance", text);

    public static Dictionary<string, string> ColorLabels() => new()
    {
        ["window"] = T("Background"), ["surface"] = T("Panels and inputs"), ["raised"] = T("Buttons"), ["border"] = T("Borders"),
        ["text"] = T("Text"), ["muted"] = T("Secondary text"), ["accent"] = T("Accent"),
    };

    public static Dictionary<string, string> SpacingLabels() => new()
    {
        [AppTheme.Compact] = T("Compact"), [AppTheme.Normal] = T("Normal"), [AppTheme.Comfortable] = T("Comfortable"),
    };

    /// <summary>The colors a custom theme resets to: the built-in theme it is closest to, with the
    /// default accent.</summary>
    public static Dictionary<string, Color> DefaultColors(Dictionary<string, Color> colors) =>
        AppTheme.BuiltinTheme(AppTheme.Lightness(colors["window"]) >= 0.5 ? AppTheme.Light : AppTheme.Dark).Colors;

    public AppearanceSettings(AppServices app) : base(T("Appearance"), T("How HyperDrive's own windows look. Your layouts' look is set in Layout Themes."))
    {
        _app = app;
        _settings = app.Settings;
        Confirm = (title, text) => S.Confirm(this, title, text);
        AskName = async (title, name) => TopLevel.GetTopLevel(this) is Window owner ? await Views.InputDialog.Ask(owner, title, T("Theme name"), name) : null;
        _applyTimer.Tick += (_, _) => SaveEdits();

        // ---------------- Gallery ----------------
        var gallery = AddGroup(T("App theme"));
        gallery.HeaderButtons.Children.Add(S.IconButton(T("Import..."), "download", () => _ = Import()));
        gallery.HeaderButtons.Children.Add(S.IconButton(T("Export..."), "export", () => _ = Export(), T("Saves the theme in use to a file you can share")));
        gallery.AddWidget(_gallery);

        // ---------------- Accent and size ----------------
        var group = AddGroup();
        AccentButton = new ColorButton(_settings.Get<string?>("appearance.accent_color", AppTheme.DefaultAccent));
        ToolTip.SetTip(AccentButton, T("Pick any color"));
        AccentButton.ColorChanged += AccentChanged;
        var accent = S.Row();
        foreach (var color in AccentSwatches)
        {
            var swatch = new Button { Width = 26, Height = 26, Padding = new Thickness(0), CornerRadius = new CornerRadius(13), Background = new SolidColorBrush(Color.Parse(color)), BorderThickness = new Thickness(2), Classes = { "swatch" } };
            ToolTip.SetTip(swatch, color == AppTheme.DefaultAccent ? T("Default amber") : color);
            swatch.Click += (_, _) => AccentButton.SetColor(color);
            accent.Children.Add(swatch);
            _swatches.Add((swatch, color));
        }
        accent.Children.Add(AccentButton);
        _accentRow = group.AddRow(new SettingRow(T("Accent color"), accent, T("Selections, switches and highlights")));
        _accentRow.ResetClicked += () => AccentButton.SetColor(AppTheme.DefaultAccent);

        var scale = new Setting(_settings, "appearance.ui_scale", SettingType.Dropdown, AppTheme.DefaultUiScale, T("Interface size"),
            options: [.. AppTheme.UiScales.Select(s => ((JsonNode)s, $"{s}%"))], restart: true);
        group.AddRow(scale.Row);
        Settings.Add(scale);

        // ---------------- Custom theme editor ----------------
        Editor = AddGroup(" ");
        Editor.HeaderButtons.Children.Add(S.IconButton(T("Rename..."), "pencil", () => _ = Rename()));
        _resetColors = S.IconButton(T("Reset all colors"), "undo", () => _ = ResetAllColors(),
            T("Resets every color to the built-in Dark or Light theme, whichever this theme is closest to"));
        Editor.HeaderButtons.Children.Add(_resetColors);
        Editor.HeaderButtons.Children.Add(S.IconButton(T("Delete"), "cancel", () => _ = Delete()));

        var colors = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 8 };
        var labels = ColorLabels();
        for (var i = 0; i < AppTheme.ColorKeys.Length; i++)
        {
            var key = AppTheme.ColorKeys[i];
            var button = new ColorButton();
            button.ColorChanged += color => ColorEdited(key, color);
            var row = new SettingRow(labels[key], button);
            row.ResetClicked += () => ResetColor(key);
            if (i % 2 == 0) colors.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Grid.SetRow(row, i / 2);
            Grid.SetColumn(row, i % 2);
            colors.Children.Add(row);
            _colorButtons[key] = button;
            _colorRows[key] = row;
        }
        Editor.AddWidget(colors);

        _radius.ValueChanged += (_, _) =>
        {
            var value = (int)_radius.Value;
            _radiusLabel.Text = $"{value} px";
            Edit(theme => theme with { Radius = value });
        };
        Editor.AddRow(new SettingRow(T("Corner roundness"), S.Row(_radius, _radiusLabel), reset: false));

        foreach (var (value, label) in SpacingLabels()) _spacing.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        _spacing.SelectionChanged += (_, _) => Edit(theme => theme with { Spacing = (string)((ComboBoxItem)_spacing.SelectedItem!).Tag! });
        Editor.AddRow(new SettingRow(T("Spacing"), _spacing, reset: false));

        _font.Items.Add(new ComboBoxItem { Content = T("System default"), Tag = "" });
        foreach (var family in FontManager.Current.SystemFonts.Select(f => f.Name).Distinct().Order())
            _font.Items.Add(new ComboBoxItem { Content = family, Tag = family });
        _font.SelectionChanged += (_, _) => Edit(theme => theme with { Font = (string)((ComboBoxItem)_font.SelectedItem!).Tag! });
        Editor.AddRow(new SettingRow(T("Font"), _font, reset: false));

        // The colors teams start with. Stored under general, where they were before they moved here
        var teams = AddGroup(T("Team colors for new sets"));
        foreach (var (key, title, @default) in new[] { ("team_1_default_color", T("Team 1"), "#fe3636"), ("team_2_default_color", T("Team 2"), "#2e89ff") })
        {
            var setting = new Setting(_settings, "general." + key, SettingType.Color, @default, title);
            teams.AddRow(setting.Row);
            Settings.Add(setting);
        }

        Refresh();
    }

    // =====================================================
    // REFRESHING
    // =====================================================
    string? CustomThemeName() => AppTheme.Mode(_settings) is var mode && mode.StartsWith(AppTheme.CustomPrefix) ? mode[AppTheme.CustomPrefix.Length..] : null;

    void Apply() => AppTheme.Apply(Application.Current!, _settings);

    static bool SystemDark() => Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant != Avalonia.Platform.PlatformThemeVariant.Light;

    /// <summary>The cards of every theme, the one in use checked.</summary>
    void BuildGallery()
    {
        _gallery.Children.Clear();
        Cards.Clear();
        var mode = AppTheme.Mode(_settings);
        var accent = _settings.Get<string?>("appearance.accent_color", AppTheme.DefaultAccent);

        void Add(string name, string? data, ThemePreview preview, string? tooltip = null, string? custom = null)
        {
            var card = new ThemeCard(name, preview, data) { IsChecked = data == mode };
            if (tooltip is not null) ToolTip.SetTip(card, tooltip);
            card.Click += (_, _) =>
            {
                if (data is null) _ = NewTheme();
                else ThemeSelected(data);
            };
            if (custom is not null)
            {
                var menu = new ContextMenu();
                var rename = new MenuItem { Header = T("Rename..."), Icon = new Icon { Kind = "pencil" } };
                rename.Click += (_, _) => _ = Rename();
                var delete = new MenuItem { Header = T("Delete"), Icon = new Icon { Kind = "cancel" } };
                delete.Click += (_, _) => _ = Delete();
                menu.Items.Add(rename);
                menu.Items.Add(delete);
                menu.Opening += (_, _) =>
                {
                    if (CustomThemeName() != custom) SelectCustom(custom);
                };
                card.ContextMenu = menu;
            }
            Cards.Add(card);
            _gallery.Children.Add(card);
        }

        var dark = AppTheme.BuiltinTheme(AppTheme.Dark, accent).Colors;
        var light = AppTheme.BuiltinTheme(AppTheme.Light, accent).Colors;
        Add(T("Dark"), AppTheme.Dark, new ThemePreview(dark));
        Add(T("Light"), AppTheme.Light, new ThemePreview(light));
        Add(T("Follow system"), AppTheme.System, new ThemePreview(dark, light));
        foreach (var (key, name) in AppTheme.Presets) Add(name, AppTheme.PresetPrefix + key, new ThemePreview(AppTheme.PresetTheme(key).Colors));
        foreach (var (name, theme) in AppTheme.CustomThemes(_settings).OrderBy(t => t.Key.ToLowerInvariant()))
            Add(name, AppTheme.CustomPrefix + name, new ThemePreview(theme.Colors), string.Format(T("{0} (yours). Right-click to rename or delete it."), name), name);
        Add(T("New from current"), null, new ThemePreview(null), T("Starts a custom theme from the one in use"));
    }

    /// <summary>Fills the controls in from the settings.</summary>
    public void Refresh()
    {
        _updating = true;
        var mode = AppTheme.Mode(_settings);
        BuildGallery();

        _editing = CustomThemeName() is { } custom ? AppTheme.CustomThemes(_settings).GetValueOrDefault(custom) : null;
        // Presets and custom themes come with their own accent
        _accentRow.IsVisible = mode is AppTheme.Dark or AppTheme.Light or AppTheme.System;
        AccentButton.SetColor(_settings.Get<string?>("appearance.accent_color", AppTheme.DefaultAccent), notify: false);
        UpdateAccent();
        Editor.IsVisible = _editing is not null;

        if (_editing is not null)
        {
            Editor.TitleLabel!.Text = string.Format(T("Customize {0}"), _editing.Name);
            foreach (var (key, button) in _colorButtons) button.SetColor(AppTheme.Hex(_editing.Colors[key]), notify: false);
            UpdateResetButtons();
            _radius.Value = _editing.Radius;
            _radiusLabel.Text = $"{_editing.Radius} px";
            _spacing.SelectedItem = _spacing.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == _editing.Spacing);
            var font = _font.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == _editing.Font);
            if (font is null)
            {
                // A font from a shared theme that isn't installed here
                font = new ComboBoxItem { Content = _editing.Font, Tag = _editing.Font };
                _font.Items.Add(font);
            }
            _font.SelectedItem = font;
        }
        _updating = false;
    }

    void UpdateAccent()
    {
        var accent = Color.TryParse(_settings.Get<string?>("appearance.accent_color", AppTheme.DefaultAccent) ?? "", out var c) ? AppTheme.Hex(c) : AppTheme.DefaultAccent;
        foreach (var (button, color) in _swatches) button.Classes.Set("selected", color == accent);
        _accentRow.SetChanged(accent != AppTheme.DefaultAccent);
    }

    // Reset buttons only show for colors that differ from the default
    void UpdateResetButtons()
    {
        if (_editing is null) return;
        var defaults = DefaultColors(_editing.Colors);
        var changed = false;
        foreach (var (key, row) in _colorRows)
        {
            var differs = _editing.Colors[key] != defaults[key];
            row.SetChanged(differs);
            changed |= differs;
        }
        _resetColors.IsEnabled = changed;
    }

    // =====================================================
    // THEME SELECTION
    // =====================================================
    public void ThemeSelected(string mode)
    {
        if (_updating) return;
        SaveEdits();
        _settings.Set("appearance.theme", mode);
        Apply();
        Refresh();
    }

    void SelectCustom(string name)
    {
        _settings.Set("appearance.theme", AppTheme.CustomPrefix + name);
        Apply();
        Refresh();
    }

    void AccentChanged(string color)
    {
        if (_updating) return;
        _settings.Set("appearance.accent_color", color);
        UpdateAccent();
        Apply();
        // The cards of the built-in themes show the accent
        _updating = true;
        BuildGallery();
        _updating = false;
    }

    // =====================================================
    // EDITING COLORS
    // =====================================================
    /// <summary>The custom theme's color buttons, for tests.</summary>
    public ColorButton ColorButton(string key) => _colorButtons[key];

    void ColorEdited(string key, string color)
    {
        Edit(theme => theme with { Colors = new(theme.Colors) { [key] = Color.Parse(color) } });
        UpdateResetButtons();
    }

    void ResetColor(string key)
    {
        if (_editing is not null) _colorButtons[key].SetColor(AppTheme.Hex(DefaultColors(_editing.Colors)[key]));
    }

    public async Task ResetAllColors()
    {
        if (_editing is null || !await Confirm(T("Reset all colors"), string.Format(T("Reset every color of \"{0}\" to default?"), _editing.Name))) return;
        // Taken once up front: resetting the background could otherwise switch which built-in
        // theme the remaining colors come from
        var defaults = DefaultColors(_editing.Colors);
        foreach (var (key, button) in _colorButtons) button.SetColor(AppTheme.Hex(defaults[key]));
    }

    // Changes the custom theme being edited, then saves and applies it once the edits stop for a moment
    void Edit(Func<ThemeData, ThemeData> change)
    {
        if (_updating || _editing is null) return;
        _editing = change(_editing);
        _applyTimer.Stop();
        _applyTimer.Start();
    }

    /// <summary>Saves and applies the edits waiting on the timer.</summary>
    public void SaveEdits()
    {
        _applyTimer.Stop();
        if (_editing is null) return;
        AppTheme.SaveCustomTheme(_settings, _editing);
        Apply();
        // Its card shows its colors
        if (!_updating)
        {
            _updating = true;
            BuildGallery();
            _updating = false;
        }
    }

    // =====================================================
    // MANAGING THEMES
    // =====================================================
    async Task<string?> Ask(string title, string name) => (await AskName(title, name))?.Trim() is { Length: > 0 } n ? n : null;

    public async Task NewTheme()
    {
        SaveEdits();
        var current = AppTheme.Current(_settings, SystemDark());
        if (await Ask(T("New custom theme"), AppTheme.UniqueName(_settings, string.Format(T("{0} (custom)"), current.Name))) is not { } name) return;
        var theme = current with { Name = AppTheme.UniqueName(_settings, name), Colors = new(current.Colors) };
        AppTheme.SaveCustomTheme(_settings, theme);
        SelectCustom(theme.Name);
    }

    public async Task Rename()
    {
        if (_editing is null) return;
        SaveEdits();
        var oldName = _editing.Name;
        if (await Ask(T("Rename theme"), oldName) is not { } name || name == oldName) return;
        var theme = _editing with { Name = AppTheme.UniqueName(_settings, name) };
        AppTheme.SaveCustomTheme(_settings, theme, oldName);
        SelectCustom(theme.Name);
    }

    public async Task Delete()
    {
        if (_editing is null) return;
        var name = _editing.Name;
        if (!await Confirm(T("Delete theme"), string.Format(T("Delete the theme \"{0}\"?"), name))) return;
        _applyTimer.Stop();
        _editing = null;
        AppTheme.DeleteCustomTheme(_settings, name);
        _settings.Set("appearance.theme", AppTheme.Dark);
        Apply();
        Refresh();
    }

    // =====================================================
    // IMPORT AND EXPORT
    // =====================================================
    static FilePickerFileType ThemeFiles => new(T("HyperDrive theme")) { Patterns = ["*.json"] };

    async Task Import()
    {
        SaveEdits();
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = T("Import theme"), FileTypeFilter = [ThemeFiles] });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) await ImportFile(path);
    }

    /// <summary>Adds the theme in a file as a custom theme and uses it.</summary>
    public async Task ImportFile(string path)
    {
        ThemeData theme;
        try { theme = AppTheme.Import(path); }
        catch (FormatException e)
        {
            _app.Log.LogError("Could not import theme {Path}: {Error}", path, e.Message);
            await S.Warn(this, T("Import theme"), T("This file isn't a HyperDrive theme."));
            return;
        }
        theme = theme with { Name = AppTheme.UniqueName(_settings, theme.Name) };
        AppTheme.SaveCustomTheme(_settings, theme);
        SelectCustom(theme.Name);
    }

    async Task Export()
    {
        SaveEdits();
        var theme = AppTheme.Current(_settings, SystemDark());
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = T("Export theme"), SuggestedFileName = theme.Name + ".json", DefaultExtension = "json", FileTypeChoices = [ThemeFiles],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) path += ".json";
        try { AppTheme.Export(theme, path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _app.Log.LogError("Could not export theme to {Path}: {Error}", path, e.Message);
            await S.Warn(this, T("Export theme"), T("The theme could not be saved.") + $"\n\n{e.Message}");
        }
    }
}

/// <summary>A small window in a theme's colors, for its card. Two sets of colors draw "follow
/// system" (dark over light, split on the diagonal); none draws the "new theme" card.</summary>
public sealed class ThemePreview(Dictionary<string, Color>? colors, Dictionary<string, Color>? light = null) : Control
{
    public override void Render(DrawingContext context)
    {
        var rect = new Rect(Bounds.Size);
        if (colors is null)
        {
            var muted = this.FindResource("HdMuted") as IBrush ?? Brushes.Gray;
            context.DrawRectangle(null, new Pen(muted, 1.5, new DashStyle([3, 3], 0)), rect.Deflate(1), 6, 6);
            var center = rect.Center;
            var pen = new Pen(muted, 2);
            context.DrawLine(pen, center + new Vector(-8, 0), center + new Vector(8, 0));
            context.DrawLine(pen, center + new Vector(0, -8), center + new Vector(0, 8));
            return;
        }
        if (light is not null)
        {
            Draw(context, rect, light);
            var triangle = new PolylineGeometry([rect.TopLeft, rect.TopRight, rect.BottomLeft], true);
            using (context.PushGeometryClip(triangle)) Draw(context, rect, colors);
        }
        else Draw(context, rect, colors);
    }

    static void Draw(DrawingContext context, Rect rect, Dictionary<string, Color> c)
    {
        IBrush B(string key) => new SolidColorBrush(c[key]);
        context.FillRectangle(B("window"), rect);
        context.FillRectangle(new SolidColorBrush(AppTheme.Lighter(c["window"], 1 / 1.15)), new Rect(rect.X, rect.Y, rect.Width, 9));
        context.FillRectangle(B("surface"), new Rect(rect.X, rect.Y + 9, rect.Width * 0.3, rect.Height - 9));
        var x = rect.X + rect.Width * 0.38;
        context.DrawRectangle(B("border"), null, new Rect(x, rect.Y + 22, rect.Width * 0.46, 6), 3, 3);
        context.DrawRectangle(B("raised"), null, new Rect(x, rect.Y + 34, rect.Width * 0.32, 6), 3, 3);
        context.DrawRectangle(B("accent"), null, new Rect(x, rect.Bottom - 18, rect.Width * 0.22, 9), 3, 3);
    }
}

/// <summary>A theme to pick from the gallery: a picture of it over its name.</summary>
public sealed class ThemeCard : Button
{
    readonly Border _picture;
    readonly TextBlock _name;
    bool _checked;

    /// <summary>The theme it selects (appearance.theme), or null for "New from current".</summary>
    public string? Mode { get; }
    public string Title => _name.Text ?? "";

    protected override Type StyleKeyOverride => typeof(Button);

    public ThemeCard(string name, ThemePreview preview, string? mode)
    {
        Mode = mode;
        Classes.Add("themeCard");
        Width = 124;
        Height = 100;
        Padding = new Thickness(0);
        Margin = new Thickness(0, 0, 12, 12);
        ToolTip.SetTip(this, name);
        _picture = new Border { Height = 66, CornerRadius = new CornerRadius(6), ClipToBounds = true, BorderThickness = new Thickness(1), Child = preview };
        _name = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(1, 6, 0, 0), FontWeight = FontWeight.Medium };
        Content = new StackPanel { Children = { _picture, _name } };
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Top;
        Update();
    }

    public bool IsChecked
    {
        get => _checked;
        set
        {
            _checked = value;
            Update();
        }
    }

    void Update()
    {
        _picture.BorderThickness = new Thickness(_checked ? 2 : 1);
        _picture.Bind(Border.BorderBrushProperty, _picture.GetResourceObservable(_checked ? "HdAccent" : "HdBorder"));
        _name.FontWeight = _checked ? FontWeight.SemiBold : FontWeight.Medium;
    }
}
