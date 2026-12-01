using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using HyperDrive.App.Theming;
using AppTheme = HyperDrive.App.Theming.Theme;

namespace HyperDrive.App.Windows.Settings;

// The pieces settings pages are built from (Settings/Controls.py): a page with a title, cards
// grouping rows, and rows with a label, a description under it, a control, and a dot and reset
// button shown once the value differs from its default. Their look is in SettingsStyles.axaml.

static class S
{
    public static string T(string text) => Tr.T("settings", text);

    public static TextBlock Description(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Classes = { "muted", "settingsDescription" } };

    public static TextBlock Badge(string text) => new() { Text = text, Classes = { "settingsBadge" }, VerticalAlignment = VerticalAlignment.Center };

    public static Button IconButton(string text, string icon, Action click, string? tip = null)
    {
        var button = new Button
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new Icon { Kind = icon }, new TextBlock { Text = text } } },
        };
        if (tip is not null) ToolTip.SetTip(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    public static StackPanel Row(params Control[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.AddRange(children);
        return panel;
    }

    /// <summary>A yes/no question; true for yes.</summary>
    public static async Task<bool> Confirm(Visual? from, string title, string text)
    {
        if (TopLevel.GetTopLevel(from) is not Window owner) return false;
        var yes = false;
        var window = new Window
        {
            Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, MaxWidth = 560,
        };
        var ok = new Button { Content = Tr.App("Yes"), IsDefault = true, Classes = { "accent" } };
        ok.Click += (_, _) => { yes = true; window.Close(); };
        var no = new Button { Content = Tr.App("No"), IsCancel = true };
        no.Click += (_, _) => window.Close();
        window.Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 12,
            Children =
            {
                new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, ok } },
            },
        };
        await window.ShowDialog(owner);
        return yes;
    }

    /// <summary>A message with an OK button.</summary>
    public static Task Warn(Visual? from, string title, string text) =>
        TopLevel.GetTopLevel(from) is Window owner ? Views.InputDialog.Show(owner, title, text) : Task.CompletedTask;
}

/// <summary>One setting: its label and description on the left, its control on the right, then a
/// reset button that shows while the value isn't the default. reset=false leaves it out.</summary>
public sealed class SettingRow : Border
{
    // How long a row found with the search stays highlighted
    const int HighlightMs = 1600;

    readonly Ellipse _dot;
    readonly Button? _reset;

    public string Title { get; }
    public string DescriptionText { get; }
    /// <summary>Words the search finds this row by, besides its title and description.</summary>
    public string Keywords { get; set; } = "";
    public Control? Control { get; }
    /// <summary>The line with the title, for badges after it.</summary>
    public StackPanel TitleLine { get; }
    public event Action? ResetClicked;

    public SettingRow(string title, Control? control, string? description = null, bool restart = false, bool indent = false, bool reset = true)
    {
        Classes.Add("settingRow");
        Title = title;
        DescriptionText = description ?? "";
        Control = control;
        Padding = new Thickness(indent ? 36 : 12, 9, 8, 9);
        var grid = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto"), ColumnSpacing = 8 };

        _dot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center, Opacity = 0 };
        _dot.Bind(Shape.FillProperty, _dot.GetResourceObservable("HdAccent"));
        ToolTip.SetTip(_dot, S.T("Changed from the default"));
        grid.Children.Add(_dot);

        var label = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
        TitleLine = S.Row(label);
        TitleLine.Spacing = 6;
        if (restart)
        {
            var badge = S.Badge(S.T("Restart"));
            ToolTip.SetTip(badge, S.T("Takes effect after HyperDrive restarts"));
            TitleLine.Children.Add(badge);
        }
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { TitleLine } };
        if (description is { Length: > 0 }) text.Children.Add(S.Description(description));
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        if (control is not null)
        {
            Avalonia.Automation.AutomationProperties.SetName(control, title);
            control.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(control, 2);
            grid.Children.Add(control);
        }
        if (reset)
        {
            _reset = new Button { Content = new Icon { Kind = "undo", Width = 14, Height = 14 }, Classes = { "bar" }, Padding = new Thickness(4), Opacity = 0, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(_reset, string.Format(S.T("Reset \"{0}\" to default"), title));
            _reset.Click += (_, _) => ResetClicked?.Invoke();
            Grid.SetColumn(_reset, 3);
            grid.Children.Add(_reset);
        }
        Child = grid;
    }

    /// <summary>Shows the dot and the reset button (their room is kept while hidden).</summary>
    public void SetChanged(bool changed)
    {
        _dot.Opacity = changed ? 1 : 0;
        if (_reset is not null)
        {
            _reset.Opacity = changed ? 1 : 0;
            _reset.IsHitTestVisible = changed;
        }
    }

    public bool Changed => _dot.Opacity > 0;

    public string SearchText() => string.Join(" ", Title, DescriptionText, Keywords).ToLowerInvariant();

    public void Highlight()
    {
        Classes.Add("highlight");
        DispatcherTimer.RunOnce(() => Classes.Remove("highlight"), TimeSpan.FromMilliseconds(HighlightMs));
    }
}

/// <summary>A card of rows under a title, with a line between rows.</summary>
public sealed class SettingsGroup : Border
{
    readonly StackPanel _body = new();
    // (the line above it or null, the row)
    readonly List<(Border? Line, Control Widget)> _entries = [];

    public TextBlock? TitleLabel { get; }
    /// <summary>Buttons on the right of the title.</summary>
    public StackPanel HeaderButtons { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 6 };

    public SettingsGroup(string? title = null, string? description = null)
    {
        Classes.Add("settingsGroup");
        Padding = new Thickness(4);
        if (title is not null)
        {
            var header = new DockPanel { Margin = new Thickness(12, 8, 12, 2) };
            DockPanel.SetDock(HeaderButtons, Avalonia.Controls.Dock.Right);
            header.Children.Add(HeaderButtons);
            TitleLabel = new TextBlock { Text = title, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            DockPanel.SetDock(TitleLabel, Avalonia.Controls.Dock.Left);
            header.Children.Add(TitleLabel);
            if (description is not null) header.Children.Add(S.Description(description));
            _body.Children.Add(header);
        }
        Child = _body;
    }

    public SettingRow AddRow(SettingRow row) => AddWidget(row);

    public T AddWidget<T>(T widget) where T : Control
    {
        var line = _entries.Count > 0 ? new Border { Height = 1, Classes = { "settingsSeparator" } } : null;
        if (line is not null) _body.Children.Add(line);
        _body.Children.Add(widget);
        _entries.Add((line, widget));
        widget.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) UpdateSeparators();
        };
        UpdateSeparators();
        return widget;
    }

    /// <summary>Shows a line only between rows that aren't hidden.</summary>
    void UpdateSeparators()
    {
        var first = true;
        foreach (var (line, widget) in _entries)
        {
            line?.IsVisible = widget.IsVisible && !first;
            if (widget.IsVisible) first = false;
        }
    }
}

/// <summary>A scrolling page: a title, a line about it, then groups. A page can instead hold one
/// widget that fills it (Fill).</summary>
public class SettingsPage : UserControl
{
    readonly StackPanel _body = new() { Spacing = 12 };
    readonly ScrollViewer _scroll;
    readonly Grid _grid = new() { RowDefinitions = new("Auto,*"), Margin = new Thickness(24, 18, 24, 18), RowSpacing = 12 };

    public string Title { get; }
    public string DescriptionText { get; }

    public SettingsPage(string? title = null, string? description = null)
    {
        Title = title ?? "";
        DescriptionText = description ?? "";
        var header = new StackPanel { Spacing = 3 };
        if (title is not null)
        {
            header.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.Bold, Classes = { "settingsPageTitle" } });
            if (description is not null) header.Children.Add(S.Description(description));
        }
        _body.Children.Add(header);
        _body.Margin = new Thickness(24, 18, 24, 18);
        _scroll = new ScrollViewer { Content = _body };
        Content = _scroll;
    }

    public SettingsGroup AddGroup(string? title = null, string? description = null) => AddWidget(new SettingsGroup(title, description));

    public T AddWidget<T>(T widget) where T : Control
    {
        _body.Children.Add(widget);
        return widget;
    }

    /// <summary>Makes widget fill the page under its title, without scrolling the page.</summary>
    public void Fill(Control widget)
    {
        var header = _body.Children[0];
        _body.Children.Clear();
        _grid.Children.Add(header);
        Grid.SetRow(widget, 1);
        _grid.Children.Add(widget);
        Content = _grid;
    }

    public IEnumerable<SettingRow> Rows() => this.GetLogicalDescendants().OfType<SettingRow>();

    public void ShowRow(SettingRow row)
    {
        row.BringIntoView();
        row.Highlight();
    }
}

/// <summary>A message across the top of a page, with buttons on its right.</summary>
public sealed class Banner : Border
{
    readonly TextBlock _title = new() { FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _text = S.Description("");
    readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

    public Banner(string title, string? text = null, string? icon = null)
    {
        Classes.Add("settingsBanner");
        Padding = new Thickness(14, 10, 10, 10);
        var grid = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 12 };
        if (icon is not null) grid.Children.Add(new Icon { Kind = icon, Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center });
        var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _title, _text } };
        Grid.SetColumn(texts, 1);
        Grid.SetColumn(_buttons, 2);
        grid.Children.Add(texts);
        grid.Children.Add(_buttons);
        Child = grid;
        SetText(title, text);
    }

    public string Title => _title.Text ?? "";

    public void SetText(string title, string? text = null)
    {
        _title.Text = title;
        _text.Text = text ?? "";
        _text.IsVisible = !string.IsNullOrEmpty(text);
    }

    public Button AddButton(string text, bool primary = false)
    {
        var button = new Button { Content = text };
        if (primary) button.Classes.Add("accent");
        _buttons.Children.Add(button);
        return button;
    }
}

/// <summary>A color to pick, as a button showing it. Clicking opens a few colors to pick from and
/// a field for any other (#rrggbb).</summary>
public sealed class ColorButton : Button
{
    static readonly string[] Palette =
    [
        "#fe3636", "#ff7a1a", "#ffb800", "#f5c400", "#4ade80", "#36c25b", "#2e89ff", "#4f8cff",
        "#a78bfa", "#a24bff", "#ff4fd8", "#ff4fb3", "#ffffff", "#c9cdd9", "#7f7f7f", "#353a4a", "#14151b", "#000000",
    ];

    readonly Border _swatch = new() { Width = 18, Height = 18, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1) };
    readonly TextBlock _hex = new() { VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("monospace") };
    string _color = "#000000";

    public event Action<string>? ColorChanged;

    protected override Type StyleKeyOverride => typeof(Button);

    public ColorButton(string? color = null)
    {
        _swatch.Bind(BorderBrushProperty, _swatch.GetResourceObservable("HdBorder"));
        Content = S.Row(_swatch, _hex);
        SetColor(color ?? "#000000", notify: false);
        Click += (_, _) => Picker().ShowAt(this);
    }

    public string Color => _color;

    /// <summary>Shows the color and tells ColorChanged when it changed.</summary>
    public void SetColor(string? color, bool notify = true)
    {
        if (color is null || !Avalonia.Media.Color.TryParse(color.Trim(), out var c)) return;
        var hex = AppTheme.Hex(c);
        var changed = hex != _color;
        _color = hex;
        _swatch.Background = new SolidColorBrush(c);
        _hex.Text = hex;
        if (changed && notify) ColorChanged?.Invoke(hex);
    }

    Flyout Picker()
    {
        var flyout = new Flyout();
        var swatches = new WrapPanel { Width = 270 };
        foreach (var color in Palette)
        {
            var swatch = new Button
            {
                Width = 26, Height = 26, Margin = new Thickness(2), Padding = new Thickness(0),
                Background = new SolidColorBrush(Avalonia.Media.Color.Parse(color)),
            };
            ToolTip.SetTip(swatch, color);
            swatch.Click += (_, _) => { SetColor(color); flyout.Hide(); };
            swatches.Children.Add(swatch);
        }
        var field = new TextBox { Text = _color, PlaceholderText = "#rrggbb" };
        var ok = new Button { Content = Tr.App("OK"), IsDefault = true };
        ok.Click += (_, _) => { SetColor(field.Text); flyout.Hide(); };
        var line = new DockPanel { Children = { ok, field } };
        DockPanel.SetDock(ok, Avalonia.Controls.Dock.Right);
        flyout.Content = new StackPanel { Spacing = 8, Children = { swatches, line } };
        return flyout;
    }
}
