using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace HyperDrive.App.Theming;

/// <summary>
/// One of the program's icons (assets/icons/&lt;Kind&gt;.svg), drawn in the text color around it
/// like Theme.py's ThemedIcon. As there, an icon is one of three kinds: colored (any saturated
/// color: drawn as it is), outlined (a white glyph with black parts: the white takes the
/// foreground and the black parts are cut out of it) or solid (dark only: all in the foreground).
/// <para>With <see cref="Source"/> instead, any SVG file (a country flag...) is drawn in its own
/// colors.</para>
/// Paths, circles, ellipses, rects, lines, polylines and polygons are drawn, with their
/// transforms, groups, &lt;use&gt; and &lt;defs&gt;, clip paths, opacity, linear and radial gradients
/// and class styles; text isn't. Avalonia draws no SVG without a package, and the one there is
/// needs another SkiaSharp than Avalonia's: the icons and flags are simple enough to draw here.
/// </summary>
public sealed class Icon : Control
{
    public static readonly StyledProperty<string?> KindProperty = AvaloniaProperty.Register<Icon, string?>(nameof(Kind));
    public static readonly StyledProperty<string?> SourceProperty = AvaloniaProperty.Register<Icon, string?>(nameof(Source));

    /// <summary>The folder of the icons; the program's assets/icons (App.Root) by default.</summary>
    public static string Folder { get; set; } = Path.Combine(App.Root, "assets", "icons");

    static readonly Dictionary<string, Drawing?> Cache = [];

    static Icon()
    {
        AffectsRender<Icon>(KindProperty, SourceProperty, TextElement.ForegroundProperty);
        AffectsMeasure<Icon>(KindProperty, SourceProperty);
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

    /// <summary>An SVG file drawn in its own colors: a full path, or one from the program's folder
    /// as the state has them ("./assets/country_flag/fr.svg").</summary>
    public string? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>Whether the file can be drawn (it's there and reads as SVG).</summary>
    public static bool CanDraw(string path) => Load(FullPath(path)) is not null;

    static string FullPath(string path) => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(App.Root, path));

    public override void Render(DrawingContext context)
    {
        var drawing = Source is { Length: > 0 } source ? Load(FullPath(source)) : Kind is null ? null : Load(Path.Combine(Folder, Kind + ".svg"));
        if (drawing is null) return;
        var asIs = Source is { Length: > 0 };
        var foreground = GetValue(TextElement.ForegroundProperty) ?? Brushes.Gray;
        var box = drawing.ViewBox;
        var scale = Math.Min(Bounds.Width / box.Width, Bounds.Height / box.Height);
        var offset = new Point((Bounds.Width - box.Width * scale) / 2, (Bounds.Height - box.Height * scale) / 2);
        using var _ = context.PushTransform(Matrix.CreateTranslation(-box.X, -box.Y)
            * Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offset.X, offset.Y));
        // Only what's in the view box shows
        using var __ = context.PushClip(box);
        if (!asIs && drawing.Outline is { } outline)
        {
            context.DrawGeometry(foreground, null, outline);
            return;
        }
        foreach (var area in drawing.Areas)
        {
            var brush = area.Brush ?? (asIs || drawing.Colored && !area.Paint.Current ? new SolidColorBrush(area.Paint.Color) : foreground);
            using var clip = area.Clip is { } c ? context.PushGeometryClip(c) : (IDisposable?)null;
            using var opacity = area.Opacity < 1 ? context.PushOpacity(area.Opacity) : (IDisposable?)null;
            context.DrawGeometry(brush, null, area.Geometry);
        }
    }

    // =====================================================
    // READING THE SVG
    // =====================================================
    readonly record struct Paint(Color Color, bool Current);

    /// <summary>An area to paint: a shape's fill, or its stroke made into an area; with a gradient
    /// (Brush), the clip and the opacity it's drawn with.</summary>
    sealed record Area(Geometry Geometry, Paint Paint, IBrush? Brush = null, Geometry? Clip = null, double Opacity = 1);

    /// <summary>Colored icons are drawn as they are; an outlined one is its light areas less its
    /// dark ones (Outline); a solid one is all its areas.</summary>
    sealed record Drawing(Rect ViewBox, List<Area> Areas, bool Colored, Geometry? Outline);

    static Drawing? Load(string path)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(path, out var cached)) return cached;
            try
            {
                var svg = XDocument.Load(path).Root!;
                var box = Numbers(Attr(svg, "viewBox") ?? $"0 0 {Size(Attr(svg, "width"))} {Size(Attr(svg, "height"))}");
                var reader = new Reader(svg);
                // The root's fill and stroke (fill="none" stroke="#000" in stroked icons) are inherited
                reader.Children(svg, reader.Style(svg, []), Matrix.Identity, null, 1);
                var areas = reader.Areas;
                var colored = areas.Any(a => a.Brush is not null || !a.Paint.Current && a.Paint.Color.ToHsv().S > 0.15);
                Geometry? outline = null;
                if (!colored && areas.Any(a => global::HyperDrive.App.Theming.Theme.Lightness(a.Paint.Color) > 0.6 && !a.Paint.Current))
                    foreach (var area in areas)
                        outline = global::HyperDrive.App.Theming.Theme.Lightness(area.Paint.Color) > 0.6 && !area.Paint.Current
                            ? outline is null ? area.Geometry : new CombinedGeometry(GeometryCombineMode.Union, outline, area.Geometry)
                            : outline is null ? null : new CombinedGeometry(GeometryCombineMode.Exclude, outline, area.Geometry);
                return Cache[path] = new Drawing(new Rect(box[0], box[1], box[2], box[3]), areas, colored, outline);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException or FormatException
                                           or IndexOutOfRangeException or NullReferenceException)
            {
                return Cache[path] = null;
            }
        }
    }

    static double Size(string? text) => double.TryParse((text ?? "24").Replace("px", ""), CultureInfo.InvariantCulture, out var v) ? v : 24;

    static string? Attr(XElement e, string name) => e.Attribute(name)?.Value;

    static double[] Numbers(string text) => [.. Regex.Matches(text, @"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")
        .Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture))];

    /// <summary>A length, or a fraction of whole for a percentage.</summary>
    static double Length(string? text, double fallback, double whole = 1)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        text = text.Trim().Replace("px", "");
        if (text.EndsWith('%')) return double.TryParse(text[..^1], CultureInfo.InvariantCulture, out var p) ? p / 100 * whole : fallback;
        return double.TryParse(text, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }

    // Elements that only hold what others refer to
    static readonly HashSet<string> NotDrawn = ["defs", "clipPath", "linearGradient", "radialGradient", "symbol", "mask", "pattern",
        "title", "desc", "metadata", "style", "text", "filter", "marker"];

    /// <summary>Reads one SVG into areas: its elements by id (for use, clip paths and gradients) and
    /// its class styles.</summary>
    sealed class Reader
    {
        readonly Dictionary<string, XElement> _ids = [];
        readonly Dictionary<string, Dictionary<string, string>> _classes = [];
        readonly Dictionary<string, Geometry?> _clips = [];
        public readonly List<Area> Areas = [];

        public Reader(XElement svg)
        {
            foreach (var e in svg.DescendantsAndSelf())
                if (Attr(e, "id") is { } id) _ids.TryAdd(id, e);
            // Simple class rules: .a{fill:#fff}.b,.c{stroke:#000}
            foreach (var style in svg.Descendants().Where(e => e.Name.LocalName == "style"))
                foreach (Match rule in Regex.Matches(style.Value, @"([^{}]+)\{([^}]*)\}"))
                    foreach (var selector in rule.Groups[1].Value.Split(','))
                        if (selector.Trim() is ['.', .. var name])
                        {
                            var decls = _classes.TryGetValue(name, out var d) ? d : _classes[name] = [];
                            foreach (var (key, value) in Declarations(rule.Groups[2].Value)) decls[key] = value;
                        }
        }

        static IEnumerable<(string, string)> Declarations(string text) =>
            text.Split(';').Select(p => p.Split(':', 2)).Where(p => p.Length == 2).Select(p => (p[0].Trim(), p[1].Trim()));

        XElement? Ref(string? text)
        {
            if (text is null) return null;
            var m = Regex.Match(text, @"#([^)\s'""]+)");
            return m.Success ? _ids.GetValueOrDefault(m.Groups[1].Value) : null;
        }

        static string? Href(XElement e) => e.Attributes().FirstOrDefault(a => a.Name.LocalName == "href")?.Value;

        /// <summary>Presentation attributes, class rules and style, inherited from the elements around.</summary>
        public Dictionary<string, string> Style(XElement e, Dictionary<string, string> inherited)
        {
            var style = new Dictionary<string, string>(inherited);
            foreach (var key in new[] { "opacity", "transform", "clip-path", "x", "y", "width", "height", "id", "class", "d", "points" })
                style.Remove(key);
            foreach (var a in e.Attributes()) style[a.Name.LocalName] = a.Value;
            foreach (var name in (Attr(e, "class") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                foreach (var (key, value) in _classes.GetValueOrDefault(name) ?? [])
                    style[key] = value;
            foreach (var (key, value) in Declarations(Attr(e, "style") ?? "")) style[key] = value;
            return style;
        }

        public void Children(XElement parent, Dictionary<string, string> inherited, Matrix transform, Geometry? clip, double opacity)
        {
            foreach (var e in parent.Elements()) Element(e, inherited, transform, clip, opacity);
        }

        void Element(XElement e, Dictionary<string, string> inherited, Matrix transform, Geometry? clip, double opacity, int depth = 0)
        {
            var name = e.Name.LocalName;
            if (NotDrawn.Contains(name) || depth > 20) return;
            var style = Style(e, inherited);
            if (style.GetValueOrDefault("display") == "none" || style.GetValueOrDefault("visibility") == "hidden") return;
            opacity *= Number(style, "opacity", 1);
            if (opacity <= 0) return;
            var matrix = Transform(Attr(e, "transform")) * transform;
            if (Ref(Attr(e, "clip-path")) is { } clipPath && ClipOf(clipPath) is { } own)
            {
                var placed = Placed(own, matrix);
                clip = clip is null ? placed : new CombinedGeometry(GeometryCombineMode.Intersect, clip, placed);
            }
            switch (name)
            {
                case "g" or "svg" or "a" or "switch":
                    Children(e, style, matrix, clip, opacity);
                    return;
                case "use":
                    if (Ref(Href(e)) is not { } target || target.AncestorsAndSelf().Contains(e)) return;
                    var moved = Matrix.CreateTranslation(Length(Attr(e, "x"), 0), Length(Attr(e, "y"), 0)) * matrix;
                    // A symbol is drawn like a group
                    if (target.Name.LocalName == "symbol") Children(target, Style(target, style), moved, clip, opacity);
                    else Element(target, style, moved, clip, opacity, depth + 1);
                    return;
            }
            if (Geometry(e, style.GetValueOrDefault("fill-rule") == "evenodd") is not { } geometry) return;
            if (PaintOf(style.GetValueOrDefault("fill", "#000000"), geometry, matrix) is { } fill)
                Areas.Add(new Area(Placed(geometry, matrix), fill.Paint, fill.Brush, clip, opacity * Number(style, "fill-opacity", 1)));
            if (PaintOf(style.GetValueOrDefault("stroke", "none"), geometry, matrix) is { } stroke && Number(style, "stroke-width", 1) > 0)
            {
                var pen = new Pen(Brushes.Black, Number(style, "stroke-width", 1),
                    lineCap: style.GetValueOrDefault("stroke-linecap") switch { "round" => PenLineCap.Round, "square" => PenLineCap.Square, _ => PenLineCap.Flat },
                    lineJoin: style.GetValueOrDefault("stroke-linejoin") switch { "round" => PenLineJoin.Round, "bevel" => PenLineJoin.Bevel, _ => PenLineJoin.Miter },
                    miterLimit: Number(style, "stroke-miterlimit", 4));
                Areas.Add(new Area(Placed(geometry.GetWidenedGeometry(pen), matrix), stroke.Paint, stroke.Brush, clip,
                    opacity * Number(style, "stroke-opacity", 1)));
            }
        }

        /// <summary>A clip path's shapes, in the user space of what it clips.</summary>
        Geometry? ClipOf(XElement clipPath)
        {
            var id = Attr(clipPath, "id") ?? "";
            if (_clips.TryGetValue(id, out var known)) return known;
            _clips[id] = null;
            Geometry? result = null;
            var own = Transform(Attr(clipPath, "transform"));
            foreach (var child in clipPath.Elements())
            {
                var target = child.Name.LocalName == "use" ? Ref(Href(child)) : child;
                if (target is null) continue;
                var matrix = Transform(Attr(target, "transform")) * (child == target ? Matrix.Identity
                    : Matrix.CreateTranslation(Length(Attr(child, "x"), 0), Length(Attr(child, "y"), 0)) * Transform(Attr(child, "transform"))) * own;
                if (Geometry(target, Style(target, []).GetValueOrDefault("clip-rule") == "evenodd") is not { } g) continue;
                var placed = Placed(g, matrix);
                result = result is null ? placed : new CombinedGeometry(GeometryCombineMode.Union, result, placed);
            }
            return _clips[id] = result;
        }

        /// <summary>Black (or currentColor) is the foreground; none is null; url(#gradient) a brush.</summary>
        (Paint Paint, IBrush? Brush)? PaintOf(string text, Geometry geometry, Matrix matrix)
        {
            text = text.Trim();
            if (text.StartsWith("url(", StringComparison.OrdinalIgnoreCase))
                return Ref(text) is { } gradient && Gradient(gradient, geometry, matrix) is { } brush
                    ? (new Paint(brush.GradientStops.Count > 0 ? brush.GradientStops[0].Color : Colors.Gray, false), brush)
                    : FallbackPaint(text);
            return ColorPaint(text) is { } paint ? (paint, null) : null;
        }

        // url(#a) red: the color after the url when there's no such gradient
        static (Paint, IBrush?)? FallbackPaint(string text) =>
            text.IndexOf(')') is var i and >= 0 && ColorPaint(text[(i + 1)..]) is { } p ? (p, null) : null;

        static Paint? ColorPaint(string text)
        {
            text = text.Trim().ToLowerInvariant();
            if (text is "" or "none" or "transparent") return null;
            if (text is "currentcolor" or "black" or "#000" or "#000000") return new Paint(Colors.Black, true);
            return Color.TryParse(text, out var c) ? new Paint(c, false) : new Paint(Colors.Black, true);
        }

        /// <summary>The attributes of a gradient, taken from those it refers to (href) when it doesn't have them.</summary>
        string? GradientAttr(XElement gradient, string name)
        {
            for (var (e, n) = (gradient, 0); e is not null && n < 10; e = Ref(Href(e))!, n++)
                if (Attr(e, name) is { } v) return v;
            return null;
        }

        GradientBrush? Gradient(XElement gradient, Geometry geometry, Matrix matrix)
        {
            var stopsOwner = gradient;
            for (var n = 0; stopsOwner is not null && !stopsOwner.Elements().Any(s => s.Name.LocalName == "stop") && n < 10; n++)
                stopsOwner = Ref(Href(stopsOwner));
            var stops = new GradientStops();
            foreach (var stop in stopsOwner?.Elements().Where(s => s.Name.LocalName == "stop") ?? [])
            {
                var style = Style(stop, []);
                var color = ColorPaint(style.GetValueOrDefault("stop-color", "#000"))?.Color ?? Colors.Black;
                var alpha = Number(style, "stop-opacity", 1);
                var offset = Math.Clamp(Length(Attr(stop, "offset"), 0), stops.Count > 0 ? stops[^1].Offset : 0, 1);
                stops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(color.A * alpha), color.R, color.G, color.B), offset));
            }
            if (stops.Count == 0) return null;
            var userSpace = GradientAttr(gradient, "gradientUnits") == "userSpaceOnUse";
            // The gradient's coordinates, then its transform, then the box (or the shape's user space), then the shape's transform
            var bounds = geometry.Bounds;
            var space = Transform(GradientAttr(gradient, "gradientTransform"))
                * (userSpace ? Matrix.Identity : Matrix.CreateScale(bounds.Width, bounds.Height) * Matrix.CreateTranslation(bounds.X, bounds.Y))
                * matrix;
            double Coordinate(string name, double fallback) => Length(GradientAttr(gradient, name), fallback);
            var spread = GradientAttr(gradient, "spreadMethod") switch { "reflect" => GradientSpreadMethod.Reflect, "repeat" => GradientSpreadMethod.Repeat, _ => GradientSpreadMethod.Pad };
            GradientBrush brush;
            if (gradient.Name.LocalName == "radialGradient")
            {
                double cx = Coordinate("cx", userSpace ? 0 : 0.5), cy = Coordinate("cy", userSpace ? 0 : 0.5), r = Coordinate("r", userSpace ? 0 : 0.5);
                brush = new RadialGradientBrush
                {
                    Center = new RelativePoint(cx, cy, RelativeUnit.Absolute),
                    GradientOrigin = new RelativePoint(Coordinate("fx", cx), Coordinate("fy", cy), RelativeUnit.Absolute),
                    RadiusX = new RelativeScalar(r, RelativeUnit.Absolute),
                    RadiusY = new RelativeScalar(r, RelativeUnit.Absolute),
                };
            }
            else
                brush = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(Coordinate("x1", 0), Coordinate("y1", 0), RelativeUnit.Absolute),
                    EndPoint = new RelativePoint(Coordinate("x2", userSpace ? 0 : 1), Coordinate("y2", 0), RelativeUnit.Absolute),
                };
            brush.GradientStops = stops;
            brush.SpreadMethod = spread;
            brush.Transform = new MatrixTransform(space);
            brush.TransformOrigin = new RelativePoint(0, 0, RelativeUnit.Absolute);
            return brush;
        }
    }

    // In a group: a stroke's widened geometry ignores a transform of its own
    static Geometry Placed(Geometry geometry, Matrix matrix) =>
        matrix.IsIdentity ? geometry : new GeometryGroup { Children = { geometry }, Transform = new MatrixTransform(matrix) };

    static double Number(Dictionary<string, string> style, string key, double fallback) =>
        style.TryGetValue(key, out var text) ? Length(text, fallback) : fallback;

    static Geometry? Geometry(XElement e, bool evenOdd)
    {
        double N(string name, double fallback = 0) => Length(Attr(e, name), fallback);
        try
        {
            return e.Name.LocalName switch
            {
                "path" => Attr(e, "d") is { Length: > 0 } d ? Avalonia.Media.Geometry.Parse((evenOdd ? "F0 " : "") + d) : null,
                "circle" => new EllipseGeometry(new Rect(N("cx") - N("r"), N("cy") - N("r"), 2 * N("r"), 2 * N("r"))),
                "ellipse" => new EllipseGeometry(new Rect(N("cx") - N("rx"), N("cy") - N("ry"), 2 * N("rx"), 2 * N("ry"))),
                "rect" => new RectangleGeometry(new Rect(N("x"), N("y"), N("width"), N("height")), N("rx", N("ry")), N("ry", N("rx"))),
                "line" => Avalonia.Media.Geometry.Parse(FormattableString.Invariant($"M{N("x1")},{N("y1")} L{N("x2")},{N("y2")}")),
                "polyline" or "polygon" when Numbers(Attr(e, "points") ?? "") is { Length: >= 4 } p => Avalonia.Media.Geometry.Parse(
                    (evenOdd ? "F0 " : "") + "M" + string.Join(" L", p.Chunk(2).Where(xy => xy.Length == 2).Select(xy => FormattableString.Invariant($"{xy[0]},{xy[1]}")))
                    + (e.Name.LocalName == "polygon" ? " Z" : "")),
                _ => null,
            };
        }
        catch (Exception x) when (x is FormatException or InvalidDataException or IndexOutOfRangeException or InvalidOperationException) { return null; }
    }

    /// <summary>translate(), scale(), rotate() (around a point too), skewX(), skewY() and matrix() transforms.</summary>
    static Matrix Transform(string? text)
    {
        var result = Matrix.Identity;
        foreach (Match m in Regex.Matches(text ?? "", @"(\w+)\s*\(([^)]*)\)"))
        {
            var v = Numbers(m.Groups[2].Value);
            if (v.Length == 0) continue;
            var step = m.Groups[1].Value switch
            {
                "translate" => Matrix.CreateTranslation(v[0], v.Length > 1 ? v[1] : 0),
                "scale" => Matrix.CreateScale(v[0], v.Length > 1 ? v[1] : v[0]),
                "rotate" when v.Length >= 3 => Matrix.CreateTranslation(-v[1], -v[2]) * Matrix.CreateRotation(v[0] * Math.PI / 180) * Matrix.CreateTranslation(v[1], v[2]),
                "rotate" => Matrix.CreateRotation(v[0] * Math.PI / 180),
                "skewX" => new Matrix(1, 0, Math.Tan(v[0] * Math.PI / 180), 1, 0, 0),
                "skewY" => new Matrix(1, Math.Tan(v[0] * Math.PI / 180), 0, 1, 0, 0),
                "matrix" when v.Length == 6 => new Matrix(v[0], v[1], v[2], v[3], v[4], v[5]),
                _ => Matrix.Identity,
            };
            result = step * result;
        }
        return result;
    }
}
