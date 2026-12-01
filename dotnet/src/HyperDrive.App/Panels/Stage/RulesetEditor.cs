using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using HyperDrive.App.Theming;

namespace HyperDrive.App.Panels.Stage;

// The parts of the ruleset editor (RulesetEditor.py): a segmented control for picking one of a few
// options, a stepper, the strike order's pips and the stage tiles.

/// <summary>One of a few options, as a row of buttons.</summary>
public sealed class Segmented : Border
{
    public Dictionary<string, ToggleButton> Buttons { get; } = [];
    public event Action<string>? Changed;

    public Segmented(params (string Key, string Label)[] options)
    {
        Classes.Add("segmented");
        var row = new UniformGrid { Rows = 1 };
        foreach (var (key, label) in options)
        {
            var button = new ToggleButton { Content = label, Classes = { "segment" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) =>
            {
                Value = key;
                Changed?.Invoke(key);
            };
            Buttons[key] = button;
            row.Children.Add(button);
        }
        Child = row;
        Value = options[0].Key;
    }

    public string Value
    {
        get => Buttons.FirstOrDefault(b => b.Value.IsChecked == true).Key ?? "";
        set
        {
            foreach (var (key, button) in Buttons) button.IsChecked = key == value;
        }
    }
}

/// <summary>A number with − and + buttons.</summary>
public sealed class Stepper : StackPanel
{
    readonly Button _less = new() { Content = "−", Classes = { "step" } };
    readonly Button _more = new() { Content = "+", Classes = { "step" } };
    readonly TextBlock _label = new() { MinWidth = 26, TextAlignment = TextAlignment.Center, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
    readonly int _min, _max;
    int _value;

    public event Action<int>? ValueChanged;

    public Stepper(int min, int max, int value, string name = "")
    {
        (_min, _max) = (min, max);
        Orientation = Orientation.Horizontal;
        Spacing = 4;
        Children.AddRange([_less, _label, _more]);
        _less.Click += (_, _) => Step(-1);
        _more.Click += (_, _) => Step(1);
        if (name != "")
        {
            ToolTip.SetTip(_less, string.Format(Tr.App("Fewer: {0}"), name));
            ToolTip.SetTip(_more, string.Format(Tr.App("More: {0}"), name));
            Avalonia.Automation.AutomationProperties.SetName(this, name);
        }
        Value = value;
    }

    public int Value
    {
        get => _value;
        set
        {
            _value = Math.Clamp(value, _min, _max);
            _label.Text = _value.ToString();
            _less.IsEnabled = _value > _min;
            _more.IsEnabled = _value < _max;
        }
    }

    public void Step(int delta)
    {
        var before = _value;
        Value = _value + delta;
        if (_value != before) ValueChanged?.Invoke(_value);
    }
}

/// <summary>The neutral stages in strike order: who strikes each one, and the one left to play.</summary>
public sealed class StrikePips : Control
{
    const double Size = 26, Gap = 6;
    IReadOnlyList<string> _pips = [];

    public IReadOnlyList<string> Pips
    {
        get => _pips;
        set
        {
            _pips = value;
            IsVisible = value.Count > 0;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    int PerRow(double width) => Math.Max(1, (int)((width + Gap) / (Size + Gap)));

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsInfinity(available.Width) ? _pips.Count * (Size + Gap) : available.Width;
        var rows = Math.Max(1, (int)Math.Ceiling(_pips.Count / (double)PerRow(width)));
        return new(Math.Min(width, _pips.Count * (Size + Gap)), rows * (Size + Gap) - Gap);
    }

    IBrush Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var b) && b is IBrush brush ? brush : Brushes.Gray;

    public StrikePips()
    {
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var perRow = PerRow(Bounds.Width);
        var font = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);
        for (var i = 0; i < _pips.Count; i++)
        {
            var pip = _pips[i];
            var rect = new Rect(i % perRow * (Size + Gap) + 0.5, i / perRow * (Size + Gap) + 0.5, Size - 1, Size - 1);
            var (fill, text, pen, label) = pip switch
            {
                "A" => (Brush("HdText"), Brush("HdWindow"), null, "A"),
                "B" => (Brush("HdRaised"), Brush("HdText"), new Pen(Brush("HdMuted")), "B"),
                "play" => ((IBrush)new SolidColorBrush(Color.Parse("#3fbf6f")), new SolidColorBrush(Color.Parse("#111111")), null, ""),
                "over" => (Brushes.Transparent, Brush("StageError"), new Pen(Brush("StageError")), "!"),
                _ => (Brushes.Transparent, Brush("HdMuted"), new Pen(Brush("HdBorder"), dashStyle: DashStyle.Dash), ""),
            };
            context.DrawRectangle(fill, pen, rect, 5, 5);
            if (pip == "play")
            {
                var c = rect.Center;
                var triangle = new PolylineGeometry([new(c.X - 4, c.Y - 6), new(c.X - 4, c.Y + 6), new(c.X + 6, c.Y)], true);
                context.DrawGeometry(text, null, triangle);
            }
            else if (label != "")
            {
                var formatted = new FormattedText(label, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, font, 12, text);
                context.DrawText(formatted, new Point(rect.Center.X - formatted.Width / 2, rect.Center.Y - formatted.Height / 2));
            }
        }
    }
}

/// <summary>Sets a property to one of the theme's brushes (the Hd* ones, and the Stage* ones of
/// StageView's resources), following theme changes; setting it again replaces the earlier one.</summary>
public static class ThemeBrush
{
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<StyledElement, Dictionary<AvaloniaProperty, IDisposable>> Bindings = [];

    public static void Set(StyledElement control, AvaloniaProperty property, string key)
    {
        var bindings = Bindings.GetOrCreateValue(control);
        if (bindings.Remove(property, out var old)) old.Dispose();
        bindings[property] = control.Bind(property, control.GetResourceObservable(key));
    }
}

/// <summary>A stage of the game as a tile: its image, name and what it is in the ruleset. A click
/// goes from not used to neutral to counterpick and back; right-click picks one.</summary>
public sealed class StageTile : Border
{
    public const double TileWidth = 148, TileHeight = 130;
    readonly Image _image = new() { Stretch = Stretch.UniformToFill };
    readonly Border _thumb;
    readonly TextBlock _name = new() { FontWeight = FontWeight.Bold, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _badgeText = new() { FontSize = 10, FontWeight = FontWeight.Bold };
    readonly Border _badge;
    string _state = Rulesets.Off;

    public string Codename { get; }
    public string Title { get; }

    public StageTile(string codename, string title, Bitmap? image, Action<string> setState, Action cycle)
    {
        (Codename, Title) = (codename, title);
        Classes.Add("stageTile");
        Width = TileWidth;
        Height = TileHeight;
        Margin = new Thickness(0, 0, 8, 8);
        Padding = new Thickness(6);
        Cursor = new Cursor(StandardCursorType.Hand);
        Focusable = true;
        _image.Source = image;
        _thumb = new Border { Height = (TileWidth - 14) * 9 / 16, CornerRadius = new CornerRadius(4), ClipToBounds = true, Child = _image };
        ThemeBrush.Set(_thumb, BackgroundProperty, "HdRaised");
        _badge = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1), HorizontalAlignment = HorizontalAlignment.Left, BorderThickness = new Thickness(1), Child = _badgeText };
        _name.Text = title;
        Child = new StackPanel { Spacing = 5, Children = { _thumb, _name, _badge } };
        PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left) cycle();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key is Key.Space or Key.Enter)
            {
                cycle();
                e.Handled = true;
            }
        };
        var menu = new ContextMenu();
        foreach (var state in new[] { Rulesets.Neutral, Rulesets.Counterpick, Rulesets.Off })
        {
            var item = new MenuItem { Header = StateLabel(state), ToggleType = MenuItemToggleType.Radio };
            item.Click += (_, _) => setState(state);
            menu.Items.Add(item);
        }
        menu.Opening += (_, _) =>
        {
            foreach (var (item, state) in menu.Items.OfType<MenuItem>().Zip([Rulesets.Neutral, Rulesets.Counterpick, Rulesets.Off]))
                item.IsChecked = state == _state;
        };
        ContextMenu = menu;
        Update(Rulesets.Off);
    }

    public static string StateLabel(string state) => state switch
    {
        Rulesets.Neutral => Tr.App("Neutral"),
        Rulesets.Counterpick => Tr.App("Counterpick"),
        _ => Tr.App("Not used"),
    };

    public string State => _state;

    public void Update(string state)
    {
        _state = state;
        var on = state != Rulesets.Off;
        var ring = state switch { Rulesets.Neutral => "HdAccent", Rulesets.Counterpick => "StageCounterpick", _ => "HdBorder" };
        ThemeBrush.Set(this, BorderBrushProperty, ring);
        BorderThickness = new Thickness(on ? 2 : 1);
        _image.Opacity = on ? 1 : 0.35;
        ThemeBrush.Set(_name, TextBlock.ForegroundProperty, on ? "HdText" : "HdMuted");
        _badgeText.Text = StateLabel(state).ToUpperInvariant();
        ThemeBrush.Set(_badge, BackgroundProperty, on ? ring : "StageNone");
        ThemeBrush.Set(_badge, BorderBrushProperty, on ? ring : "HdBorder");
        ThemeBrush.Set(_badgeText, TextBlock.ForegroundProperty, state switch
        {
            Rulesets.Neutral => "HdOnAccent",
            Rulesets.Counterpick => "StageOnCounterpick",
            _ => "HdMuted",
        });
        ToolTip.SetTip(this, $"{Title}: {StateLabel(state)}\n{Tr.App("Click to change it, right-click to pick what it is")}");
    }
}
