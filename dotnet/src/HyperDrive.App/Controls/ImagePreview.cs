using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace HyperDrive.App.Controls;

/// <summary>A square showing an image file, or a text when there's none (PlayerMediaTabs.py's
/// ImagePreview).</summary>
public sealed class ImagePreview : Border
{
    readonly Image _image = new() { Stretch = Stretch.Uniform };
    readonly TextBlock _empty = new()
    {
        TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Classes = { "muted" },
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    public ImagePreview(double size = 160, string emptyText = "")
    {
        Width = Height = size;
        Padding = new Thickness(4);
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(4);
        this[!BorderBrushProperty] = this.GetResourceObservable("HdBorder").ToBinding();
        this[!BackgroundProperty] = this.GetResourceObservable("HdWindow").ToBinding();
        _empty.Text = emptyText;
        Child = new Panel { Children = { _image, _empty } };
        SetImage(null);
    }

    /// <summary>The image file shown (a full path), or null.</summary>
    public string? Path { get; private set; }

    public bool HasImage => _image.Source is not null;

    public void SetImage(string? fullPath)
    {
        Path = fullPath;
        (_image.Source as IDisposable)?.Dispose();
        _image.Source = Load(fullPath);
        _empty.IsVisible = _image.Source is null;
    }

    /// <summary>The image at a full path, read without keeping the file open, or null.</summary>
    public static Bitmap? Load(string? fullPath, int? width = null)
    {
        if (fullPath is null || !File.Exists(fullPath)) return null;
        try
        {
            using var stream = new MemoryStream(File.ReadAllBytes(fullPath));
            return width is { } w ? Bitmap.DecodeToWidth(stream, w) : new Bitmap(stream);
        }
        catch (Exception) { return null; }
    }
}
