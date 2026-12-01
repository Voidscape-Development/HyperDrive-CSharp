using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HyperDrive.App.Panels;

/// <summary>A field's label, its "Edited" badge and its revert button, over the field (the
/// children given in XAML). Keys are the fields it shows, separated by commas.</summary>
public sealed class FieldBlock : StackPanel
{
    public static readonly StyledProperty<string> LabelProperty = AvaloniaProperty.Register<FieldBlock, string>(nameof(Label), "");

    readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center };

    public FieldBlock()
    {
        Spacing = 5;
        Badge = new Border
        {
            Classes = { "editedBadge" }, IsVisible = false, VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = Tr.App("Edited"), FontSize = 11, FontWeight = FontWeight.Bold },
        };
        Revert = new Button { Content = Tr.App("Revert"), Classes = { "link" }, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Right };
        var header = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(Revert, Avalonia.Controls.Dock.Right);
        header.Children.Add(Revert);
        header.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _title, Badge } });
        Children.Add(header);
    }

    public string Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public string Keys { get; set; } = "";
    public IEnumerable<string> KeyList => Keys.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public Border Badge { get; }
    public Button Revert { get; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LabelProperty) _title.Text = Label;
    }
}
