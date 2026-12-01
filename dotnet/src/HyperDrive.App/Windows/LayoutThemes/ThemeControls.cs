using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Theming;
using HyperDrive.Core.Layouts;

namespace HyperDrive.App.Windows;

/// <summary>A color, with alpha, picked from a flyout (ThemeColorButton.py): swatches, a hex code
/// (#rrggbb or #aarrggbb) and an opacity slider.</summary>
public sealed class ThemeColorButton : Button
{
    static readonly string[] Swatches =
    [
        "#ffffff", "#c0c0c0", "#808080", "#404040", "#121212", "#000000", "#e53935", "#ff7043", "#ffb800", "#fdd835",
        "#43a047", "#00bfa5", "#00e5ff", "#1e88e5", "#3949ab", "#8e24aa", "#ff2bd6", "#a87c0c", "#0b1f3a", "#0f172a",
    ];

    readonly Border _swatch = new() { Width = 22, Height = 16, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1) };
    readonly TextBlock _hex = new() { VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Cascadia Mono, Consolas, DejaVu Sans Mono, monospace") };
    string _color = "#000000";

    public event Action? ColorChanged;

    protected override Type StyleKeyOverride => typeof(Button);

    public ThemeColorButton()
    {
        _swatch[!Border.BorderBrushProperty] = _swatch.GetResourceObservable("HdBorder").ToBinding();
        Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _swatch, _hex } };
        Padding = new Thickness(6, 3);
        Click += (_, _) => MakeFlyout().ShowAt(this);
        Show();
    }

    /// <summary>The color, as the theme saves it.</summary>
    public string Color => _color;

    /// <summary>Shows the color, without ColorChanged.</summary>
    public void SetColor(string? color)
    {
        _color = ThemeColor.Parse(color)?.Name ?? "#000000";
        Show();
    }

    /// <summary>Picks the color, as the user does.</summary>
    public void Pick(string color)
    {
        var name = ThemeColor.Parse(color.Trim())?.Name;
        if (name is null || name == _color) return;
        _color = name;
        Show();
        ColorChanged?.Invoke();
    }

    void Show()
    {
        _swatch.Background = new SolidColorBrush(LayoutThemePreview.ParseColor(_color));
        _hex.Text = _color;
    }

    Flyout MakeFlyout()
    {
        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        var parsed = ThemeColor.Parse(_color)!.Value;
        var wrap = new WrapPanel { Width = 250 };
        foreach (var color in Swatches)
        {
            var swatch = new Button
            {
                Width = 22, Height = 22, Margin = new Thickness(1), Padding = new Thickness(0),
                Background = new SolidColorBrush(Avalonia.Media.Color.Parse(color)),
            };
            ToolTip.SetTip(swatch, color);
            // Keeps the opacity picked
            swatch.Click += (_, _) =>
            {
                var c = ThemeColor.Parse(color)!.Value;
                Pick(new ThemeColor(ThemeColor.Parse(_color)!.Value.A, c.R, c.G, c.B).Name);
                flyout.Hide();
            };
            wrap.Children.Add(swatch);
        }
        var hex = new TextBox { Text = _color, PlaceholderText = "#rrggbb / #aarrggbb", Width = 170 };
        var opacity = new Slider { Minimum = 0, Maximum = 255, Value = parsed.A, Width = 170 };
        opacity.ValueChanged += (_, e) =>
        {
            if (ThemeColor.Parse(hex.Text?.Trim()) is { } c) hex.Text = new ThemeColor((byte)Math.Round(e.NewValue), c.R, c.G, c.B).Name;
        };
        var ok = new Button { Content = Tr.App("OK"), IsDefault = true };
        ok.Click += (_, _) =>
        {
            Pick(hex.Text ?? "");
            flyout.Hide();
        };
        hex.KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter) return;
            Pick(hex.Text ?? "");
            flyout.Hide();
        };
        flyout.Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                wrap,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { hex, ok } },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 6,
                    Children = { new TextBlock { Text = Tr.T("layout_themes", "Opacity"), VerticalAlignment = VerticalAlignment.Center, Width = 60 }, opacity },
                },
            },
        };
        return flyout;
    }
}

/// <summary>A color, or a linear gradient between two colors, meeting at a position. The
/// gradient's controls only show while it's on.</summary>
public sealed class FillEditor : WrapPanel
{
    public ThemeColorButton First { get; } = new();
    public CheckBox Gradient { get; } = new() { Content = Tr.T("layout_themes", "Gradient") };
    public ThemeColorButton Second { get; } = new();
    public ComboBox Direction { get; } = new() { MinWidth = 130 };
    public NumericUpDown Position { get; } = new()
    {
        Minimum = 0, Maximum = 100, Increment = 1, FormatString = "0", Width = 120, VerticalContentAlignment = VerticalAlignment.Center,
        Value = LayoutThemeSchema.DefaultGradientPosition, InnerRightContent = new TextBlock { Text = "%", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) },
    };
    bool _filling;

    public event Action? Changed;

    public FillEditor()
    {
        ItemSpacing = 6;
        LineSpacing = 4;
        foreach (var (value, label) in LayoutThemeSchema.GradientDirectionLabels(t => Tr.T("layout_themes", t)))
            Direction.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        ToolTip.SetTip(Position, Tr.T("layout_themes",
            "Where the two colors meet, from the first color's side: 50% is an even blend. Lower keeps the first color closer to its side, higher spreads it further."));
        void Edited()
        {
            UpdateEnabled();
            if (!_filling) Changed?.Invoke();
        }
        First.ColorChanged += Edited;
        Second.ColorChanged += Edited;
        Gradient.IsCheckedChanged += (_, _) => Edited();
        Direction.SelectionChanged += (_, _) => Edited();
        Position.ValueChanged += (_, _) => Edited();
        Children.AddRange([First, Gradient, Second, Direction, Position]);
        UpdateEnabled();
    }

    public JsonObject Value() => LayoutThemeSchema.Fill(First.Color, Second.Color, Gradient.IsChecked == true,
        (string?)(Direction.SelectedItem as ComboBoxItem)?.Tag ?? "to right", (int)(Position.Value ?? LayoutThemeSchema.DefaultGradientPosition));

    public void SetValue(JsonNode? value)
    {
        _filling = true;
        try
        {
            First.SetColor((string?)value?["color"]);
            Second.SetColor((string?)value?["color2"]);
            Gradient.IsChecked = (bool?)value?["gradient"] == true;
            var direction = (string?)value?["direction"];
            Direction.SelectedItem = Direction.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == direction) ?? Direction.Items[0];
            Position.Value = (decimal)(Core.Json.Number(value?["position"]) ?? LayoutThemeSchema.DefaultGradientPosition);
        }
        finally { _filling = false; }
        UpdateEnabled();
    }

    void UpdateEnabled()
    {
        foreach (var control in new Control[] { Second, Direction, Position }) control.IsVisible = Gradient.IsChecked == true;
    }
}

/// <summary>The control for one theme field, with a way to read and fill it. A checkbox field is
/// a switch, or with style "check" a checkbox with its label, or with style "choice" a dropdown of
/// choices (off, on).</summary>
public sealed class FieldEditor
{
    readonly Func<JsonNode?> _get;
    readonly Action<JsonNode?> _set;
    bool _filling;

    public ThemeField Field { get; }
    public Control Control { get; }

    public FieldEditor(ThemeField field, Action onChange, string? style = null, (string Off, string On)? choices = null, string? label = null)
    {
        Field = field;
        void Changed()
        {
            if (!_filling) onChange();
        }
        switch (field.Type)
        {
            case FieldType.Checkbox when style == "check":
            {
                var box = new CheckBox { Content = label ?? field.Label };
                box.IsCheckedChanged += (_, _) => Changed();
                (Control, _get, _set) = (box, () => box.IsChecked == true, v => box.IsChecked = (bool?)v == true);
                break;
            }
            case FieldType.Checkbox when style == "choice":
            {
                var combo = new ComboBox { Items = { choices!.Value.Off, choices.Value.On }, MinWidth = 140 };
                combo.SelectionChanged += (_, _) => Changed();
                (Control, _get, _set) = (combo, () => combo.SelectedIndex == 1, v => combo.SelectedIndex = (bool?)v == true ? 1 : 0);
                break;
            }
            case FieldType.Checkbox:
            {
                var toggle = new ToggleSwitch { OnContent = null, OffContent = null, MinWidth = 0 };
                toggle.IsCheckedChanged += (_, _) => Changed();
                (Control, _get, _set) = (toggle, () => toggle.IsChecked == true, v => toggle.IsChecked = (bool?)v == true);
                break;
            }
            case FieldType.Color:
            {
                var button = new ThemeColorButton();
                button.ColorChanged += Changed;
                (Control, _get, _set) = (button, () => button.Color, v => button.SetColor((string?)v));
                break;
            }
            case FieldType.Fill:
            {
                var editor = new FillEditor();
                editor.Changed += Changed;
                (Control, _get, _set) = (editor, editor.Value, editor.SetValue);
                break;
            }
            case FieldType.Dropdown:
            {
                var combo = new ComboBox { MinWidth = 160 };
                foreach (var (value, text) in field.Options) combo.Items.Add(new ComboBoxItem { Content = text, Tag = value });
                combo.SelectionChanged += (_, _) => Changed();
                (Control, _get, _set) = (combo, () => (string?)(combo.SelectedItem as ComboBoxItem)?.Tag,
                    v => combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == (string?)v) ?? combo.Items[0]);
                break;
            }
            case FieldType.Number:
            {
                var number = new NumericUpDown
                {
                    Minimum = field.Minimum, Maximum = field.Maximum, Increment = 1, FormatString = "0", Width = 120,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                if (field.Suffix != "")
                    number.InnerRightContent = new TextBlock { Text = field.Suffix, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
                number.ValueChanged += (_, _) => Changed();
                (Control, _get, _set) = (number, () => (int)(number.Value ?? field.Minimum), v => number.Value = (decimal)(Core.Json.Number(v) ?? 0));
                break;
            }
            case FieldType.Font:
            {
                var combo = new ComboBox { MinWidth = 200, MaxDropDownHeight = 420 };
                combo.Items.Add(new ComboBoxItem { Content = Tr.T("layout_themes", "Layout default"), Tag = "" });
                foreach (var family in FontManager.Current.SystemFonts.Select(f => f.Name).Distinct().Order())
                    combo.Items.Add(new ComboBoxItem { Content = family, Tag = family });
                combo.SelectionChanged += (_, _) => Changed();
                (Control, _get, _set) = (combo, () => (string?)(combo.SelectedItem as ComboBoxItem)?.Tag ?? "", v =>
                {
                    var family = (string?)v ?? "";
                    var item = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == family);
                    if (item is null)
                    {
                        // A font from a shared theme that isn't installed here
                        item = new ComboBoxItem { Content = family, Tag = family };
                        combo.Items.Add(item);
                    }
                    combo.SelectedItem = item;
                });
                break;
            }
            default:
            {
                var text = new TextBox { MinWidth = 200 };
                text.TextChanged += (_, _) => Changed();
                (Control, _get, _set) = (text, () => text.Text ?? "", v => text.Text = (string?)v);
                break;
            }
        }
        if (field.Tooltip is not null && style == "check") ToolTip.SetTip(Control, field.Tooltip);
    }

    public JsonNode? Get() => _get();

    /// <summary>Shows the value, without calling onChange.</summary>
    public void Fill(JsonNode? value)
    {
        _filling = true;
        try { _set(value); }
        finally { _filling = false; }
    }
}

/// <summary>One option: a dot when it isn't at its default, its label, its control and a button
/// to put the default back (Settings/Controls.py's SettingRow).</summary>
public sealed class SettingRow : Grid
{
    public TextBlock Label { get; }
    public Control Editor { get; }
    public Border Dot { get; } = ChangedDot();
    public Button ResetButton { get; }

    public event Action? ResetClicked;

    public SettingRow(string label, Control editor, string? tooltip, bool indent)
    {
        ColumnDefinitions = new ColumnDefinitions("14,220,*,Auto");
        Margin = new Thickness(indent ? 22 : 4, 3, 4, 3);
        MinHeight = 34;
        Label = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 10, 0) };
        if (tooltip is not null)
        {
            ToolTip.SetTip(Label, tooltip);
            ToolTip.SetTip(this, tooltip);
        }
        Editor = editor;
        editor.HorizontalAlignment = HorizontalAlignment.Left;
        editor.VerticalAlignment = VerticalAlignment.Center;
        ResetButton = Reset(string.Format(Tr.T("layout_themes", "Reset \"{0}\" to default"), label));
        ResetButton.Click += (_, _) => ResetClicked?.Invoke();
        SetColumn(Label, 1);
        SetColumn(editor, 2);
        SetColumn(ResetButton, 3);
        Children.AddRange([Dot, Label, editor, ResetButton]);
        SetChanged(false);
    }

    public void SetChanged(bool changed)
    {
        Dot.IsVisible = changed;
        ResetButton.IsVisible = changed;
    }

    public static Border ChangedDot()
    {
        var dot = new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        dot[!Border.BackgroundProperty] = dot.GetResourceObservable("HdAccent").ToBinding();
        ToolTip.SetTip(dot, Tr.T("layout_themes", "Changed from the default"));
        return dot;
    }

    public static Button Reset(string tip)
    {
        var button = new Button { Content = "↶", Classes = { "bar" }, Padding = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 15 };
        ToolTip.SetTip(button, tip);
        Avalonia.Automation.AutomationProperties.SetName(button, tip);
        return button;
    }
}

/// <summary>A note across the editor, with buttons (Settings/Controls.py's Banner).</summary>
public sealed class Banner : Border
{
    readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, Classes = { "muted" } };
    readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
    readonly DockPanel _row = new() { LastChildFill = true };

    public Banner(string title, string text = "", string? icon = null, bool accent = false)
    {
        Padding = new Thickness(12, 8);
        CornerRadius = new CornerRadius(6);
        BorderThickness = new Thickness(1);
        this[!BackgroundProperty] = this.GetResourceObservable(accent ? "HdAccentSoft" : "HdRaised").ToBinding();
        this[!BorderBrushProperty] = this.GetResourceObservable("HdBorder").ToBinding();
        if (icon is not null)
        {
            var image = new Icon { Kind = icon, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(image, Avalonia.Controls.Dock.Left);
            _row.Children.Add(image);
        }
        DockPanel.SetDock(_buttons, Avalonia.Controls.Dock.Right);
        _row.Children.Add(_buttons);
        _row.Children.Add(new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _title, _text } });
        Child = _row;
        SetText(title, text);
    }

    public string Title => _title.Text ?? "";

    public void SetText(string title, string text = "")
    {
        _title.Text = title;
        _text.Text = text;
        _text.IsVisible = text != "";
    }

    /// <summary>A control at the start of the banner (a switch).</summary>
    public void AddLeading(Control control)
    {
        control.Margin = new Thickness(0, 0, 10, 0);
        control.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(control, Avalonia.Controls.Dock.Left);
        _row.Children.Insert(0, control);
    }

    public Button AddButton(string text, bool primary = false)
    {
        var button = new Button { Content = text };
        if (primary) button.Classes.Add("accent");
        _buttons.Children.Add(button);
        return button;
    }
}

/// <summary>A small sample of a layout theme, for its card: its background, primary color and
/// team colors (LayoutThemeWindow.py's DrawLayoutTheme).</summary>
public sealed class ThemeSwatch : Control
{
    JsonObject _values;

    public ThemeSwatch(JsonObject values)
    {
        _values = values;
        Width = 54;
        Height = 32;
    }

    public void SetValues(JsonObject values)
    {
        _values = values;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var rect = new Rect(Bounds.Size);
        using var _ = context.PushClip(new RoundedRect(rect, 4));
        context.FillRectangle(LayoutThemePreview.FillBrush(_values["general"]!["background"], rect), rect);
        var radius = Math.Min(Core.Json.Number(_values["general"]!["chip_radius"]) ?? 0, 3);
        context.DrawRectangle(new SolidColorBrush(LayoutThemePreview.ParseColor(_values["general"]!["primary_color"])), null,
            new Rect(rect.X + 6, rect.Y + 6, 15, 5), radius, radius);
        context.FillRectangle(new SolidColorBrush(LayoutThemePreview.ParseColor(_values["teams"]!["team1_color"])), new Rect(0, rect.Bottom - 6, rect.Width / 2, 6));
        context.FillRectangle(new SolidColorBrush(LayoutThemePreview.ParseColor(_values["teams"]!["team2_color"])), new Rect(rect.Width / 2, rect.Bottom - 6, rect.Width / 2, 6));
    }
}

/// <summary>A theme in the gallery: its sample, name and a line under it; checked when in use.</summary>
public sealed class ThemeCard : ToggleButton
{
    public string ThemeName { get; }
    public ThemeSwatch Swatch { get; }

    protected override Type StyleKeyOverride => typeof(ToggleButton);

    public ThemeCard(string name, string label, JsonObject values, string subtitle)
    {
        ThemeName = name;
        Swatch = new ThemeSwatch(values);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Left;
        Padding = new Thickness(6);
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis } } };
        if (subtitle != "") text.Children.Add(new TextBlock { Text = subtitle, Classes = { "muted" }, FontSize = 11 });
        Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { Swatch, text } };
        Avalonia.Automation.AutomationProperties.SetName(this, label);
    }
}
