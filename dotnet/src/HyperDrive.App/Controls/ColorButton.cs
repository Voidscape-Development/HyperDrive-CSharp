using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.Core.Layouts;

namespace HyperDrive.App.Controls;

/// <summary>
/// A color, as a button showing it (ColorButton.py), picked with Avalonia's color picker in a
/// flyout: spectrum, palette and components with a hex field. With alpha (the layout themes'
/// colors) the opacity is picked too and the color is #rrggbb, or #aarrggbb when it isn't opaque, as
/// Qt's QColor.name() wrote it; without, it's #rrggbb.
/// </summary>
public sealed class ColorButton : Button
{
    readonly Border _swatch = new() { Width = 20, Height = 16, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1) };
    readonly TextBlock _hex = new() { VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Cascadia Mono, Consolas, DejaVu Sans Mono, monospace") };
    string _color = "#000000";

    public ColorButton(string? color = null, bool alpha = false)
    {
        Alpha = alpha;
        _swatch.Bind(BorderBrushProperty, _swatch.GetResourceObservable("HdBorder"));
        Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _swatch, _hex } };
        Padding = new Thickness(6, 3);
        SetColor(color, notify: false);
        Click += (_, _) => Picker().ShowAt(this);
    }

    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>Whether the opacity is picked too.</summary>
    public bool Alpha { get; }

    public string Color => _color;

    /// <summary>The color, when it was changed (by the user, or SetColor with notify).</summary>
    public event Action<string>? ColorChanged;

    /// <summary>Shows a color (any CSS or Qt color text); notify tells ColorChanged when it changed.
    /// Text that isn't a color is ignored.</summary>
    public void SetColor(string? color, bool notify = true)
    {
        if (ThemeColor.Parse(color?.Trim()) is not { } c) return;
        var name = Alpha ? c.Name : new ThemeColor(255, c.R, c.G, c.B).Name;
        var changed = name != _color;
        _color = name;
        _swatch.Background = new SolidColorBrush(Avalonia.Media.Color.FromArgb(Alpha ? c.A : (byte)255, c.R, c.G, c.B));
        _hex.Text = name;
        if (changed && notify) ColorChanged?.Invoke(name);
    }

    Flyout Picker()
    {
        var c = ThemeColor.Parse(_color)!.Value;
        var view = new ColorView
        {
            Color = Avalonia.Media.Color.FromArgb(c.A, c.R, c.G, c.B),
            IsAlphaEnabled = Alpha, IsAlphaVisible = Alpha,
        };
        var flyout = new Flyout { Content = view, Placement = PlacementMode.BottomEdgeAlignedLeft };
        // Picked when it closes, so dragging in the spectrum doesn't apply every color on the way
        flyout.Closed += (_, _) =>
        {
            var p = view.Color;
            SetColor(new ThemeColor(Alpha ? p.A : (byte)255, p.R, p.G, p.B).Name);
        };
        return flyout;
    }
}
