using System.Globalization;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace HyperDrive.App.Theming;

/// <summary>
/// One of the program's icons (assets/icons/&lt;Kind&gt;.svg), drawn in the text color around it
/// like Theme.py's ThemedIcon: black in the SVG takes the foreground, other colors (a status
/// dot's) stay. Paths, circles, ellipses, rects, lines, polylines and polygons are drawn, with
/// their transforms; text isn't. Avalonia draws no SVG without a package, and the one there is
/// needs another SkiaSharp than Avalonia's: the icons are simple enough to draw here.
/// </summary>
public sealed class Icon : Control
{
    public static readonly StyledProperty<string?> KindProperty = AvaloniaProperty.Register<Icon, string?>(nameof(Kind));

    /// <summary>The folder of the icons; the program's assets/icons (App.Root) by default.</summary>
    public static string Folder { get; set; } = Path.Combine(App.Root, "assets", "icons");

    static readonly Dictionary<string, Drawing?> Cache = [];

    static Icon()
    {
        AffectsRender<Icon>(KindProperty, TextElement.ForegroundProperty);
        AffectsMeasure<Icon>(KindProperty);
    }

    public Icon()
    {
        Width = Height = 16;
    }

    public string? Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Kind is null || Load(Kind) is not { } icon) return;
        var foreground = GetValue(TextElement.ForegroundProperty) ?? Brushes.Gray;
        var scale = Math.Min(Bounds.Width / icon.ViewBox.Width, Bounds.Height / icon.ViewBox.Height);
        var offset = new Point((Bounds.Width - icon.ViewBox.Width * scale) / 2, (Bounds.Height - icon.ViewBox.Height * scale) / 2);
        using (context.PushTransform(Matrix.CreateTranslation(-icon.ViewBox.X, -icon.ViewBox.Y) * Matrix.CreateScale(scale, scale)
                                     * Matrix.CreateTranslation(offset.X, offset.Y)))
            foreach (var shape in icon.Shapes)
                using (context.PushTransform(shape.Transform))
                using (context.PushOpacity(shape.Opacity))
                {
                    IBrush? Brush(Paint? paint) => paint switch { null => null, { Current: true } => foreground, _ => new SolidColorBrush(paint.Value.Color) };
                    var pen = Brush(shape.Stroke) is { } stroke
                        ? new Pen(stroke, shape.StrokeWidth, lineCap: shape.Cap, lineJoin: shape.Join) : null;
                    context.DrawGeometry(Brush(shape.Fill), pen, shape.Geometry);
                }
    }

    // =====================================================
    // READING THE SVG
    // =====================================================
    readonly record struct Paint(Color Color, bool Current);

    sealed record Shape(Geometry Geometry, Paint? Fill, Paint? Stroke, double StrokeWidth, PenLineCap Cap, PenLineJoin Join,
        double Opacity, Matrix Transform);

    sealed record Drawing(Rect ViewBox, List<Shape> Shapes);

    static Drawing? Load(string kind)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(kind, out var cached)) return cached;
            try
            {
                var svg = XDocument.Load(Path.Combine(Folder, kind + ".svg")).Root!;
                var box = Numbers(Attr(svg, "viewBox") ?? $"0 0 {Size(Attr(svg, "width"))} {Size(Attr(svg, "height"))}");
                var shapes = new List<Shape>();
                // The root's fill and stroke (fill="none" stroke="#000" in stroked icons) are inherited
                Walk(svg, Style(svg, []), Matrix.Identity, shapes);
                return Cache[kind] = new Drawing(new Rect(box[0], box[1], box[2], box[3]), shapes);
            }
            catch (Exception e) when (e is IOException or System.Xml.XmlException or FormatException or IndexOutOfRangeException)
            {
                return Cache[kind] = null;
            }
        }
    }

    static double Size(string? text) => double.TryParse((text ?? "24").Replace("px", ""), CultureInfo.InvariantCulture, out var v) ? v : 24;

    static string? Attr(XElement e, string name) => e.Attribute(name)?.Value;

    static double[] Numbers(string text) => [.. text.Split([' ', ',', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(n => double.Parse(n, CultureInfo.InvariantCulture))];

    /// <summary>Presentation attributes and style, inherited from the elements around.</summary>
    static Dictionary<string, string> Style(XElement e, Dictionary<string, string> inherited)
    {
        var style = new Dictionary<string, string>(inherited);
        style.Remove("opacity");
        style.Remove("transform");
        foreach (var a in e.Attributes()) style[a.Name.LocalName] = a.Value;
        foreach (var part in (Attr(e, "style") ?? "").Split(';'))
            if (part.Split(':', 2) is [var key, var value]) style[key.Trim()] = value.Trim();
        return style;
    }

    static void Walk(XElement element, Dictionary<string, string> inherited, Matrix transform, List<Shape> shapes)
    {
        foreach (var e in element.Elements())
        {
            var style = Style(e, inherited);
            var matrix = Transform(Attr(e, "transform")) * transform;
            var opacity = Number(style, "opacity", 1);
            if (opacity <= 0 || style.GetValueOrDefault("display") == "none") continue;
            if (e.Name.LocalName == "g")
            {
                Walk(e, style, matrix, shapes);
                continue;
            }
            if (Geometry(e) is not { } geometry) continue;
            var fill = PaintOf(style.GetValueOrDefault("fill", "#000000"));
            var stroke = PaintOf(style.GetValueOrDefault("stroke", "none"));
            if (fill is null && stroke is null) continue;
            if (geometry is StreamGeometry && style.GetValueOrDefault("fill-rule") == "evenodd")
                geometry = Avalonia.Media.Geometry.Parse("F0 " + Attr(e, "d"));
            shapes.Add(new Shape(geometry, fill, stroke, Number(style, "stroke-width", 1),
                style.GetValueOrDefault("stroke-linecap") switch { "round" => PenLineCap.Round, "square" => PenLineCap.Square, _ => PenLineCap.Flat },
                style.GetValueOrDefault("stroke-linejoin") switch { "round" => PenLineJoin.Round, "bevel" => PenLineJoin.Bevel, _ => PenLineJoin.Miter },
                opacity * Number(style, "fill-opacity", 1), matrix));
        }
    }

    static double Number(Dictionary<string, string> style, string key, double fallback) =>
        style.TryGetValue(key, out var text) && double.TryParse(text.Replace("px", ""), CultureInfo.InvariantCulture, out var v) ? v : fallback;

    /// <summary>Black (or currentColor) is the foreground; none is null.</summary>
    static Paint? PaintOf(string text)
    {
        text = text.Trim().ToLowerInvariant();
        if (text is "none" or "transparent" || text.StartsWith("url(")) return null;
        if (text is "currentcolor" or "black" or "#000" or "#000000") return new Paint(Colors.Black, true);
        return Color.TryParse(text, out var c) ? new Paint(c, false) : new Paint(Colors.Black, true);
    }

    static Geometry? Geometry(XElement e)
    {
        double N(string name) => double.TryParse(Attr(e, name), CultureInfo.InvariantCulture, out var v) ? v : 0;
        try
        {
            return e.Name.LocalName switch
            {
                "path" => Attr(e, "d") is { Length: > 0 } d ? Avalonia.Media.Geometry.Parse(d) : null,
                "circle" => new EllipseGeometry(new Rect(N("cx") - N("r"), N("cy") - N("r"), 2 * N("r"), 2 * N("r"))),
                "ellipse" => new EllipseGeometry(new Rect(N("cx") - N("rx"), N("cy") - N("ry"), 2 * N("rx"), 2 * N("ry"))),
                "rect" => new RectangleGeometry(new Rect(N("x"), N("y"), N("width"), N("height")), N("rx"), N("ry") is 0 ? N("rx") : N("ry")),
                "line" => Avalonia.Media.Geometry.Parse(FormattableString.Invariant($"M{N("x1")},{N("y1")} L{N("x2")},{N("y2")}")),
                "polyline" or "polygon" when Numbers(Attr(e, "points") ?? "") is { Length: >= 4 } p => Avalonia.Media.Geometry.Parse(
                    "M" + string.Join(" L", p.Chunk(2).Select(xy => FormattableString.Invariant($"{xy[0]},{xy[1]}"))) + (e.Name.LocalName == "polygon" ? " Z" : "")),
                _ => null,
            };
        }
        catch (Exception x) when (x is FormatException or InvalidDataException or IndexOutOfRangeException) { return null; }
    }

    /// <summary>translate(), scale(), rotate() and matrix() transforms.</summary>
    static Matrix Transform(string? text)
    {
        var result = Matrix.Identity;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text ?? "", @"(\w+)\s*\(([^)]*)\)"))
        {
            var v = Numbers(m.Groups[2].Value);
            var step = m.Groups[1].Value switch
            {
                "translate" => Matrix.CreateTranslation(v[0], v.Length > 1 ? v[1] : 0),
                "scale" => Matrix.CreateScale(v[0], v.Length > 1 ? v[1] : v[0]),
                "rotate" => Matrix.CreateRotation(v[0] * Math.PI / 180),
                "matrix" when v.Length == 6 => new Matrix(v[0], v[1], v[2], v[3], v[4], v[5]),
                _ => Matrix.Identity,
            };
            result = step * result;
        }
        return result;
    }
}
