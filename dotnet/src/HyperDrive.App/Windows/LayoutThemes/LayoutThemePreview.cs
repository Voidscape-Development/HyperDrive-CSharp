using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HyperDrive.App.Theming;
using AppTheme = HyperDrive.App.Theming.Theme;
using HyperDrive.Core.Layouts;

namespace HyperDrive.App.Windows;

/// <summary>
/// A small picture of what a layout theme looks like on stream, drawn from its values
/// (LayoutThemePreview.py): a scoreboard, a bracket, a stage strike, the stream queue, standings or
/// a versus screen. It's an approximation of the layouts, to see a change right away; the layouts
/// themselves update live too. It can point at what some fields change: that's outlined and the
/// rest dimmed.
/// </summary>
public sealed class LayoutThemePreview : Control
{
    // Drawn at this size and scaled to the control, 16:9 like a stream
    public const double W = 480, H = 270;

    public const string Scoreboard = "scoreboard", Bracket = "bracket", StageStrike = "stage_strike",
        StreamQueue = "stream_queue", Standings = "standings", Versus = "versus";

    /// <summary>The fields that change how all text looks.</summary>
    static readonly string[] TextKeys = ["general.text_color", "general.font_family", "general.text_case", "general.text_outline"];
    /// <summary>The bracket's focus glow fields, for every focus mode.</summary>
    static readonly string[] GlowKeys = [.. from mode in new[] { "sets", "rounds", "side", "player", "follow", "tour" }
                                            from kind in new[] { "", "_custom", "_color" } select $"bracket.focus_glow{kind}_{mode}"];

    // Gray stand-ins for pictures (stages, avatars, characters, flags)
    static readonly Color Picture = Color.Parse("#59607a"), PictureDark = Color.Parse("#3a3f52");

    static string T(string text) => Tr.T("layout_themes", text);

    public static IReadOnlyList<(string Kind, string Label)> KindLabels() =>
    [
        (Scoreboard, T("Scoreboard")), (Bracket, T("Bracket")), (StageStrike, T("Stage strike")),
        (StreamQueue, T("Stream queue")), (Standings, T("Standings")), (Versus, T("Versus")),
    ];

    /// <summary>The picture that shows a section best.</summary>
    public static readonly Dictionary<string, string> SectionKinds = new()
    {
        ["bracket"] = Bracket, ["stage_strike"] = StageStrike, ["stream_queue"] = StreamQueue, ["standings"] = Standings, ["versus"] = Versus,
    };

    static readonly Dictionary<string, (Point Start, Point End)> GradientPoints = new()
    {
        ["to top left"] = (new(1, 1), new(0, 0)), ["to top"] = (new(0, 1), new(0, 0)), ["to top right"] = (new(0, 1), new(1, 0)),
        ["to left"] = (new(1, 0), new(0, 0)), ["to right"] = (new(0, 0), new(1, 0)), ["to bottom left"] = (new(1, 0), new(0, 1)),
        ["to bottom"] = (new(0, 0), new(0, 1)), ["to bottom right"] = (new(0, 0), new(1, 1)),
    };

    public static Color ParseColor(JsonNode? color) =>
        ThemeColor.Parse((string?)color) is { } c ? Color.FromArgb(c.A, c.R, c.G, c.B) : Colors.Transparent;

    /// <summary>A theme fill (a color, or a gradient between two) as a brush over rect.</summary>
    public static IBrush FillBrush(JsonNode? fill, Rect rect)
    {
        var color = ParseColor(fill?["color"]);
        if (fill?["gradient"] is not JsonValue g || !g.GetValue<bool>()) return new SolidColorBrush(color);
        var color2 = ParseColor(fill["color2"]);
        var (start, end) = GradientPoints.GetValueOrDefault((string?)fill["direction"] ?? "", GradientPoints["to right"]);
        Point At(Point p) => new(rect.X + rect.Width * p.X, rect.Y + rect.Height * p.Y);
        // Where the two colors meet: 50 is an even blend
        var position = Math.Clamp(Core.Json.Number(fill["position"]) ?? LayoutThemeSchema.DefaultGradientPosition, 1, 99) / 100;
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(At(start), RelativeUnit.Absolute),
            EndPoint = new RelativePoint(At(end), RelativeUnit.Absolute),
            GradientStops = { new(color, 0), new(AppTheme.Blend(color, color2, 0.5), position), new(color2, 1) },
        };
    }

    JsonObject _values = LayoutThemeSchema.DefaultValues();
    readonly JsonObject _defaults = LayoutThemeSchema.DefaultValues();
    HashSet<string> _highlight = [];
    string _note = "";
    List<Rect> _marks = [];
    // Null while finding what's drawn without drawing it
    DrawingContext? _dc;

    public string Kind { get; private set; } = Scoreboard;
    /// <summary>A small one that's clicked to show its kind in the big one.</summary>
    public bool Thumbnail { get; private set; }
    /// <summary>A thumbnail of the kind the big preview shows.</summary>
    public bool Selected { get; private set; }
    /// <summary>Where the highlighted fields were drawn, the last time it was drawn.</summary>
    public IReadOnlyList<Rect> Marks => _marks;
    public event Action? Clicked;

    public LayoutThemePreview(bool thumbnail = false)
    {
        Thumbnail = thumbnail;
        if (thumbnail)
        {
            Width = 128;
            Height = 72;
            Cursor = new Cursor(StandardCursorType.Hand);
        }
        else MinWidth = 240;
        Avalonia.Automation.AutomationProperties.SetName(this, T("Preview of the theme"));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Thumbnail) return new Size(128, 72);
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : 272;
        return new Size(width, Math.Round(width * H / W));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (Thumbnail && new Rect(Bounds.Size).Contains(e.GetPosition(this))) Clicked?.Invoke();
    }

    public void SetSelected(bool selected)
    {
        Selected = selected;
        InvalidateVisual();
    }

    public void SetValues(JsonObject values)
    {
        _values = values;
        InvalidateVisual();
    }

    public void SetKind(string kind)
    {
        Kind = kind;
        InvalidateVisual();
    }

    /// <summary>Points at what the fields ("section.field") change. note is said when none of them
    /// is drawn in this preview.</summary>
    public void SetHighlight(IEnumerable<string>? keys, string note = "")
    {
        _highlight = [.. keys ?? []];
        _note = note;
        InvalidateVisual();
    }

    Dictionary<string, Action> Drawers() => new()
    {
        [Scoreboard] = DrawScoreboard, [Bracket] = DrawBracket, [StageStrike] = DrawStageStrike,
        [StreamQueue] = DrawStreamQueue, [Standings] = DrawStandings, [Versus] = DrawVersus,
    };

    /// <summary>The kinds of preview that draw something from these fields, with the theme's values
    /// as they are.</summary>
    public List<string> KindsShowing(IEnumerable<string> keys)
    {
        var saved = (_highlight, _marks, Thumbnail, _dc);
        (_highlight, Thumbnail, _dc) = ([.. keys], false, null);
        var kinds = new List<string>();
        foreach (var (kind, draw) in Drawers())
        {
            _marks = [];
            draw();
            if (_marks.Count > 0) kinds.Add(kind);
        }
        (_highlight, _marks, Thumbnail, _dc) = saved;
        return kinds;
    }

    /// <summary>Says that rect was drawn from these fields.</summary>
    void Mark(Rect rect, params string[] keys)
    {
        if (_highlight.Count > 0 && !Thumbnail && keys.Any(_highlight.Contains)) _marks.Add(rect);
    }

    // =====================================================
    // THE THEME'S VALUES
    // =====================================================
    /// <summary>A value, or the layouts' own when the theme's colors are off.</summary>
    JsonNode? V(string section, string key) =>
        LayoutThemeSchema.ApplyColorsFields.Contains((section, key)) && !On("general", "apply_colors") ? _defaults[section]![key] : _values[section]![key];

    Color C(string section, string key) => ParseColor(V(section, key));

    bool On(string section, string key) => _values[section]?[key] is JsonValue v && v.TryGetValue(out bool b) && b;

    int Number(string section, string key) => (int)(Core.Json.Number(_values[section]?[key]) ?? 0);

    double Radius(bool small = false) => Core.Json.Number(V("general", small ? "chip_radius" : "border_radius")) ?? 0;

    Typeface Font(bool bold = true)
    {
        var family = (string?)_values["general"]!["font_family"];
        var fallback = this.TryFindResource("HdFont", out var f) && f is FontFamily font ? font : FontFamily.Default;
        return new Typeface(string.IsNullOrEmpty(family) ? fallback : new FontFamily(family + ", " + fallback.Name), FontStyle.Normal, bold ? FontWeight.Bold : FontWeight.Normal);
    }

    string Case(string text) => (string?)_values["general"]!["text_case"] != "none" ? text.ToUpperInvariant() : text;

    static FormattedText Formatted(string text, Typeface typeface, double size, IBrush? brush = null) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, brush ?? Brushes.White);

    double TextWidth(string text, double size, bool bold = true) => Formatted(Case(text), Font(bold), size).WidthIncludingTrailingWhitespace;

    static Color WithAlpha(Color color, double alpha) => Color.FromArgb((byte)Math.Round(alpha * 255), color.R, color.G, color.B);

    // =====================================================
    // DRAWING HELPERS
    // =====================================================
    DrawingContext.PushedState? PushOpacity(double opacity) => _dc?.PushOpacity(opacity);

    DrawingContext.PushedState? PushClip(Rect rect, double radius) => _dc?.PushClip(new RoundedRect(rect, radius));

    void Box(Rect rect, IBrush brush, double? radius = null)
    {
        var r = radius ?? Radius();
        _dc?.DrawRectangle(brush, null, rect, r, r);
    }

    void Box(Rect rect, Color color, double? radius = null) => Box(rect, new SolidColorBrush(color), radius);

    void Rectangle(Rect rect, Color color) => _dc?.FillRectangle(new SolidColorBrush(color), rect);

    void Text(Rect rect, string text, Color color, double size = 14, TextAlignment align = TextAlignment.Center, bool bold = true)
    {
        if (_dc is not { } dc) return;
        var typeface = Font(bold);
        text = Case(text);
        var formatted = Formatted(text, typeface, size);
        // Elided to the width, as Qt's elidedText
        while (formatted.WidthIncludingTrailingWhitespace > rect.Width && text.Length > 0)
        {
            text = text.TrimEnd('…')[..^1] + "…";
            if (text == "…") break;
            formatted = Formatted(text, typeface, size);
        }
        var width = formatted.WidthIncludingTrailingWhitespace;
        var x = align switch
        {
            TextAlignment.Left => rect.X,
            TextAlignment.Right => rect.Right - width,
            _ => rect.Center.X - width / 2,
        };
        var descent = formatted.Height - formatted.Baseline;
        var baseline = rect.Center.Y + (formatted.Baseline - descent) / 2;
        if (formatted.BuildGeometry(new Point(x, baseline - formatted.Baseline)) is not { } path) return;
        if (On("general", "text_outline"))
        {
            var outline = WithAlpha(AppTheme.Lightness(color) > 0.5 ? Colors.Black : Colors.White, 0.55);
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(outline), 2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), path);
        }
        dc.DrawGeometry(new SolidColorBrush(color), null, path);
    }

    void Avatar(Point center, double radius) => _dc?.DrawEllipse(new SolidColorBrush(Picture), null, center, radius, radius);

    double Flag(double x, double y, double h = 10)
    {
        Rectangle(new Rect(x, y, h * 1.5, h / 2), Color.Parse("#c8102e"));
        Rectangle(new Rect(x, y + h / 2, h * 1.5, h / 2), Color.Parse("#f2f2f2"));
        return h * 1.5 + 4;
    }

    void Glow(Rect rect, Color color)
    {
        if (_dc is not { } dc) return;
        for (var i = 5; i > 0; i--)
            dc.DrawRectangle(null, new Pen(new SolidColorBrush(WithAlpha(color, 0.07 * (6 - i))), i * 2.4), rect, Radius(), Radius());
        dc.DrawRectangle(null, new Pen(new SolidColorBrush(color), 2), rect, Radius(), Radius());
    }

    // =====================================================
    // PAINTING
    // =====================================================
    public override void Render(DrawingContext context)
    {
        var scale = Math.Min(Bounds.Width / W, Bounds.Height / H);
        if (scale <= 0) return;
        _dc = context;
        var frame = new Rect(0, 0, W, H);
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation((Bounds.Width - W * scale) / 2, (Bounds.Height - H * scale) / 2)))
        {
            using (context.PushClip(new RoundedRect(frame, 12)))
            {
                context.FillRectangle(FillBrush(V("general", "background"), frame), frame);
                _marks = [];
                Mark(frame, "general.background");
                Drawers().GetValueOrDefault(Kind, DrawScoreboard)();
                if (_highlight.Count > 0 && !Thumbnail) DrawHighlight(context, frame);
            }
            var accent = this.TryFindResource("HdAccent", out var a) && a is IBrush ab ? ab : Brushes.Orange;
            var border = this.TryFindResource("HdBorder", out var b) && b is IBrush bb ? bb : Brushes.Gray;
            context.DrawRectangle(null, Selected ? new Pen(accent, 2.5 / scale) : new Pen(border, 1 / scale), frame.Deflate(0.5), 12, 12);
        }
        _dc = null;
    }

    void DrawHighlight(DrawingContext dc, Rect frame)
    {
        var accent = this.TryFindResource("HdAccent", out var a) && a is IBrush ab ? ab : Brushes.Orange;
        if (_marks.Count == 0)
        {
            var note = Formatted(_note is "" ? T("Not in this preview") : _note, new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold), 15, Brushes.White);
            var box = new Rect(0, 0, note.WidthIncludingTrailingWhitespace + 28, 32);
            box = box.Translate(new Vector(frame.Center.X - box.Width / 2, frame.Bottom - 30 - box.Height / 2));
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)), new Pen(accent, 1.5), box, 8, 8);
            dc.DrawText(note, new Point(box.Center.X - note.WidthIncludingTrailingWhitespace / 2, box.Center.Y - note.Height / 2));
            return;
        }
        var inside = frame.Deflate(3);
        Geometry? holes = null;
        foreach (var rect in _marks)
        {
            var hole = new RectangleGeometry(rect.Inflate(3).Intersect(inside), 5, 5);
            holes = holes is null ? hole : new CombinedGeometry(GeometryCombineMode.Union, holes, hole);
        }
        // The holes are inside the frame and their union doesn't overlap itself: even-odd leaves them out
        dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), null,
            new GeometryGroup { FillRule = FillRule.EvenOdd, Children = { new RectangleGeometry(frame), holes! } });
        dc.DrawGeometry(null, new Pen(accent, 2.5), holes!);
    }

    void DrawScoreboard()
    {
        var secondary = C("general", "secondary_color");
        var text = C("general", "text_color");
        var primary = C("general", "primary_color");
        double y = 22, h = 44;
        Box(new Rect(24, y, 180, h), secondary);
        Box(new Rect(276, y, 180, h), secondary);
        foreach (var rect in new[] { new Rect(24, y, 180, h), new Rect(276, y, 180, h) })
            Mark(rect, [.. TextKeys, "general.secondary_color", "general.border_radius"]);
        foreach (var (x, team) in new[] { (204.0, "1"), (240.0, "2") })
        {
            Mark(new Rect(x, y, 36, h), $"teams.team{team}_color", $"teams.team{team}_score_color");
            Rectangle(new Rect(x, y, 36, h), C("teams", $"team{team}_color"));
            Text(new Rect(x, y, 36, h), team == "1" ? "2" : "1", C("teams", $"team{team}_score_color"), 24);
        }
        Text(new Rect(36, y, 160, h), "Kiyo", text, 18, TextAlignment.Left);
        Text(new Rect(284, y, 160, h), "Marlow", text, 18, TextAlignment.Right);
        var label = new Rect(165, y + h + 8, 150, 22);
        Box(label, primary, Radius(true));
        Text(label, T("Winners Final"), secondary, 12);
        Mark(label, [.. TextKeys, "general.primary_color", "general.chip_radius"]);

        // A player chip
        var chip = new Rect(24, 192, 250, 54);
        Box(chip, FillBrush(V("chip", "background"), chip));
        Mark(chip, "chip.background", "chip.text_color", "general.border_radius");
        var chipText = C("chip", "text_color");
        var cx = chip.X + 10;
        if (On("chip", "avatar_display"))
        {
            Avatar(new Point(cx + 16, chip.Center.Y), 16);
            Mark(new Rect(cx, chip.Center.Y - 16, 32, 32), "chip.avatar_display");
            cx += 40;
        }
        if (On("chip", "seed_display"))
        {
            var seed = new Rect(cx, chip.Y + 9, 24, 18);
            Box(seed, primary, Radius(true));
            Text(seed, "3", secondary, 11);
            Mark(seed, "chip.seed_display", "general.primary_color", "general.chip_radius");
            cx += 30;
        }
        if (On("chip", "country_flag_display"))
        {
            Mark(new Rect(cx, chip.Y + 13, 15, 10), "chip.country_flag_display");
            cx += Flag(cx, chip.Y + 13);
        }
        if (On("chip", "state_flag_display"))
        {
            Rectangle(new Rect(cx, chip.Y + 13, 10, 10), Picture);
            Mark(new Rect(cx, chip.Y + 13, 10, 10), "chip.state_flag_display");
            cx += 14;
        }
        Text(new Rect(cx, chip.Y + 6, 90, 24), "Kiyo", chipText, 16, TextAlignment.Left);
        cx += TextWidth("Kiyo", 16) + 8;
        if (On("chip", "losers_display"))
        {
            var badge = new Rect(cx, chip.Y + 10, 20, 16);
            Box(badge, primary, Radius(true));
            Text(badge, "L", secondary, 10);
            Mark(badge, "chip.losers_display", "general.primary_color");
            cx += 26;
        }
        if (On("chip", "pronouns_display"))
        {
            Text(new Rect(cx, chip.Y + 6, 60, 24), "he/him", WithAlpha(chipText, 0.65), 11, TextAlignment.Left, false);
            Mark(new Rect(cx, chip.Y + 9, 44, 18), "chip.pronouns_display");
        }
        if (On("chip", "social_media_display"))
        {
            var left = chip.X + (On("chip", "avatar_display") ? 50 : 10);
            Text(new Rect(left, chip.Y + 30, 150, 18), "@kiyo", WithAlpha(chipText, 0.7), 11, TextAlignment.Left, false);
            Mark(new Rect(left, chip.Y + 31, 44, 16), "chip.social_media_display");
        }
    }

    void BracketSet(Rect rect, (string? Name, string Score) top, (string? Name, string Score) bottom, int? winner, string? letter = null, double opacity = 1)
    {
        using (PushOpacity(opacity))
        using (PushClip(rect, Radius()))
        {
            var rowH = rect.Height / 2;
            var nameBrush = FillBrush(V("chip", "background"), rect);
            const double scoreW = 30;
            var textColor = C("chip", "text_color");
            foreach (var (i, (name, score)) in new[] { top, bottom }.Index())
            {
                var row = new Rect(rect.X, rect.Y + i * rowH, rect.Width, rowH);
                var lost = winner is not null && i != winner;
                using (PushOpacity(lost && On("bracket", "dim_losers") ? 0.45 : 1))
                {
                    _dc?.FillRectangle(nameBrush, new Rect(row.X, row.Y, row.Width - scoreW, rowH));
                    var scoreRect = new Rect(row.Right - scoreW, row.Y, scoreW, rowH);
                    _dc?.FillRectangle(FillBrush(V("bracket", "score_background"), scoreRect), scoreRect);
                    Mark(scoreRect, "bracket.score_background");
                    if (winner == i) Mark(scoreRect, "bracket.winner_color");
                    if (lost) Mark(row, "bracket.dim_losers");
                    var x = row.X + 6;
                    var pending = name is null;
                    if (!pending && On("bracket", "avatar_display"))
                    {
                        Avatar(new Point(x + 7, row.Center.Y), 7);
                        Mark(new Rect(x, row.Center.Y - 7, 14, 14), "bracket.avatar_display");
                        x += 18;
                    }
                    if (!pending && On("bracket", "character_display"))
                    {
                        Rectangle(new Rect(x, row.Center.Y - 7, 14, 14), PictureDark);
                        Mark(new Rect(x, row.Center.Y - 7, 14, 14), "bracket.character_display");
                        x += 18;
                    }
                    if (!pending && On("bracket", "country_flag_display"))
                    {
                        Mark(new Rect(x, row.Center.Y - 4, 12, 8), "bracket.country_flag_display");
                        x += Flag(x, row.Center.Y - 4, 8);
                    }
                    if (!pending && On("bracket", "state_flag_display"))
                    {
                        Rectangle(new Rect(x, row.Center.Y - 4, 8, 8), Picture);
                        Mark(new Rect(x, row.Center.Y - 4, 8, 8), "bracket.state_flag_display");
                        x += 12;
                    }
                    if (!pending && On("bracket", "seed_display"))
                    {
                        Text(new Rect(x, row.Y, 14, rowH), (i + 2).ToString(), WithAlpha(textColor, 0.6), 10, TextAlignment.Left, false);
                        Mark(new Rect(x - 1, row.Center.Y - 7, 10, 14), "bracket.seed_display");
                        x += 14;
                    }
                    if (pending)
                    {
                        if (On("bracket", "pending_display"))
                        {
                            Text(new Rect(x, row.Y, row.Width - scoreW - 12, rowH), T("Winner of B"), WithAlpha(textColor, 0.55), 11, TextAlignment.Left, false);
                            Mark(new Rect(x, row.Y + 4, 90, rowH - 8), "bracket.pending_display");
                        }
                    }
                    else Text(new Rect(x, row.Y, row.Right - scoreW - x - 4, rowH), name!, textColor, 14, TextAlignment.Left);
                    Text(scoreRect, score, winner == i ? C("bracket", "winner_color") : textColor, 15);
                }
            }
        }
        Mark(rect, "chip.background", "chip.text_color", "general.border_radius");
        if (opacity < 1) Mark(rect, "bracket.focus_dim");
        if (letter is not null && On("bracket", "identifier_display"))
        {
            Mark(new Rect(rect.X - 16, rect.Y + 4, 14, 20), "bracket.identifier_display");
            Text(new Rect(rect.X - 16, rect.Y, 14, rect.Height), letter, WithAlpha(C("general", "text_color"), 0.6), 11, TextAlignment.Right);
        }
    }

    void DrawBracket()
    {
        var primary = C("general", "primary_color");
        if (On("bracket", "round_names_display"))
        {
            Text(new Rect(32, 14, 180, 20), T("Winners Semis"), primary, 12, TextAlignment.Left);
            Text(new Rect(276, 14, 180, 20), T("Winners Final"), primary, 12, TextAlignment.Left);
            foreach (var x in new[] { 32, 276 }) Mark(new Rect(x, 14, 110, 20), "bracket.round_names_display");
        }
        Rect a = new(32, 42, 180, 64), b = new(32, 162, 180, 64), final = new(272, 102, 180, 64);

        var lines = new Pen(new SolidColorBrush(C("bracket", "lines_color")), 2);
        var mid = (a.Right + final.X) / 2;
        foreach (var rect in new[] { a, b }) _dc?.DrawLine(lines, new Point(rect.Right, rect.Center.Y), new Point(mid, rect.Center.Y));
        _dc?.DrawLine(lines, new Point(mid, a.Center.Y), new Point(mid, b.Center.Y));
        _dc?.DrawLine(lines, new Point(mid, final.Center.Y), new Point(final.X, final.Center.Y));
        Mark(new Rect(a.Right, a.Center.Y, final.X - a.Right, b.Center.Y - a.Center.Y), "bracket.lines_color");

        var dim = Number("bracket", "focus_dim") / 100.0;
        BracketSet(b, ("Vale", "2"), ("Marlow", "3"), 1, "B", dim);
        BracketSet(final, ("Kiyo", "-"), (null, "-"), null, "C", dim);
        BracketSet(a, ("Kiyo", "3"), ("Rook", "1"), 0, "A");
        if (On("bracket", "focus_glow_sets"))
            Glow(a.Inflate(2), ParseColor(_values["bracket"]![On("bracket", "focus_glow_custom_sets") ? "focus_glow_color_sets" : "focus_color"]));
        Mark(a.Inflate(4), ["bracket.focus_color", .. GlowKeys]);
        if (On("bracket", "focus_label_display"))
        {
            var caption = new Rect(W - 172, H - 40, 150, 24);
            Box(caption, C("general", "secondary_color"), Radius(true));
            Text(caption, T("Set A"), primary, 12);
            Mark(caption, "bracket.focus_label_display");
        }
    }

    void DrawStageStrike()
    {
        var primary = C("general", "primary_color");
        var secondary = C("general", "secondary_color");
        var text = C("general", "text_color");
        Text(new Rect(0, 14, W, 26), T("Game 2 · Strike"), primary, 16);
        Mark(new Rect(W / 2 - 90, 14, 180, 26), ["general.primary_color", .. TextKeys]);
        string[] names = ["Battlefield", "Final Dest.", "Town", "Smashville", "Pokémon St."];
        const double w = 80, gap = 10;
        var x0 = (W - (5 * w + 4 * gap)) / 2;
        for (var i = 0; i < names.Length; i++)
        {
            var tile = new Rect(x0 + i * (w + gap), 70, w, 120);
            Box(tile, new LinearGradientBrush
            {
                StartPoint = new RelativePoint(tile.TopLeft, RelativeUnit.Absolute),
                EndPoint = new RelativePoint(tile.BottomRight, RelativeUnit.Absolute),
                GradientStops = { new(Picture, 0), new(PictureDark, 1) },
            });
            if (i < 2)
            {
                Box(tile, C("stage_strike", "striked_color"));
                Mark(tile, "stage_strike.striked_color");
                if (On("stage_strike", "striker_display"))
                {
                    Text(new Rect(tile.X, tile.Y + 8, w, 16), "Kiyo", C("teams", "team1_color"), 11);
                    Mark(new Rect(tile.X + 16, tile.Y + 8, w - 32, 16), "stage_strike.striker_display");
                }
            }
            if (i == 3)
            {
                _dc?.DrawRectangle(null, new Pen(new SolidColorBrush(C("stage_strike", "selected_color")), 3), tile.Deflate(1.5), Radius(), Radius());
                Mark(tile, "stage_strike.selected_color");
            }
            if (On("stage_strike", "stage_names_display"))
            {
                var strip = new Rect(tile.X, tile.Bottom - 24, w, 24);
                using (PushClip(tile, Radius())) Rectangle(strip, secondary);
                Text(strip.Deflate(new Thickness(3, 0)), names[i], text, 10);
                Mark(strip, "stage_strike.stage_names_display");
            }
        }
    }

    void DrawStreamQueue()
    {
        var primary = C("general", "primary_color");
        var text = C("chip", "text_color");
        Text(new Rect(24, 14, 200, 26), T("Up next"), primary, 18, TextAlignment.Left);
        Mark(new Rect(24, 14, 100, 26), ["general.primary_color", .. TextKeys]);
        IEnumerable<(string Left, string Right, string Eta, string Station)> sets =
            [("Kiyo", "Marlow", "4:30 PM", "1"), ("Vale", "Rook", "4:55 PM", "2"), ("Juno", "Pax", "5:20 PM", "1"), ("Ash", "Teo", "5:45 PM", "3")];
        if (!On("stream_queue", "first_set_display")) sets = sets.Skip(1);
        if (Number("stream_queue", "sets_count") is var count and > 0) sets = sets.Take(count);
        double y = 52;
        foreach (var (i, (left, right, eta, station)) in sets.Take(4).Index())
        {
            var row = new Rect(24, y, W - 48, 44);
            Box(row, FillBrush(V("chip", "background"), row));
            Mark(row, "chip.background", "chip.text_color", "stream_queue.sets_count");
            if (i == 0) Mark(row, "stream_queue.first_set_display");
            var x = row.X + 12;
            if (On("stream_queue", "avatar_display"))
            {
                Avatar(new Point(x + 11, row.Center.Y), 11);
                Mark(new Rect(x, row.Center.Y - 11, 22, 22), "stream_queue.avatar_display");
                x += 28;
            }
            Text(new Rect(x, row.Y, 230, 44), $"{left}  vs  {right}", text, 15, TextAlignment.Left);
            if (On("stream_queue", "avatar_display"))
            {
                Avatar(new Point(x + 220, row.Center.Y), 11);
                Mark(new Rect(x + 209, row.Center.Y - 11, 22, 22), "stream_queue.avatar_display");
            }
            var details = new List<string>();
            var keys = new List<string>();
            if (On("stream_queue", "station_display"))
            {
                details.Add(string.Format(T("Station {0}"), station));
                keys.Add("stream_queue.station_display");
            }
            if (On("stream_queue", "eta_display"))
            {
                details.Add(eta);
                keys.Add("stream_queue.eta_display");
            }
            if (details.Count > 0)
            {
                Text(new Rect(row.Right - 170, row.Y, 158, 44), string.Join("  ·  ", details), primary, 12, TextAlignment.Right, false);
                Mark(new Rect(row.Right - 150, row.Y + 10, 138, 24), [.. keys]);
            }
            y += 52;
        }
    }

    void DrawStandings()
    {
        var primary = C("general", "primary_color");
        var secondary = C("general", "secondary_color");
        var text = C("chip", "text_color");
        var columns = new List<(string Label, string[] Values, string Key)>();
        if (On("standings", "points_display")) columns.Add((T("Pts"), ["9", "6", "6", "3", "0"], "standings.points_display"));
        if (On("standings", "game_diff_display")) columns.Add((T("Diff"), ["+6", "+2", "+1", "-3", "-6"], "standings.game_diff_display"));
        if (On("standings", "buchholz_display")) columns.Add((T("Buch."), ["12", "15", "9", "12", "9"], "standings.buchholz_display"));
        columns.Reverse();
        var top = Number("standings", "highlight_top");
        var header = new Rect(24, 18, W - 48, 30);
        Box(header, secondary);
        Mark(header, "general.secondary_color");
        Text(header.Deflate(new Thickness(12, 0, 0, 0)), T("Standings"), primary, 13, TextAlignment.Left);
        foreach (var (i, name) in new[] { "Kiyo", "Marlow", "Vale", "Rook", "Juno" }.Index())
        {
            var row = new Rect(24, 56 + i * 40, W - 48, 34);
            Box(row, FillBrush(V("chip", "background"), row));
            Mark(row, "chip.background", "chip.text_color");
            var highlighted = i < top;
            if (highlighted)
            {
                Mark(row, "standings.highlight_top");
                Rectangle(new Rect(row.X, row.Y, 5, row.Height), primary);
            }
            Text(new Rect(row.X + 14, row.Y, 24, 34), (i + 1).ToString(), highlighted ? primary : text, 13);
            Text(new Rect(row.X + 46, row.Y, 160, 34), name, text, 14, TextAlignment.Left);
            foreach (var (j, (label, values, key)) in columns.Index())
            {
                var cell = new Rect(row.Right - 60 * (j + 1), row.Y, 52, 34);
                Mark(cell, key);
                Text(cell, values[i], text, 13, TextAlignment.Right, false);
                if (i == 0) Text(new Rect(cell.X, header.Y, 52, 30), label, primary, 11, TextAlignment.Right);
            }
        }
    }

    void DrawVersus()
    {
        var text = C("general", "text_color");
        var primary = C("general", "primary_color");
        foreach (var (i, (name, sponsor)) in new[] { ("Kiyo", "TSM"), ("Marlow", "LG") }.Index())
        {
            var team = C("teams", $"team{i + 1}_color");
            var half = new Rect(i * W / 2, 0, W / 2, H);
            using (PushOpacity(0.85))
                _dc?.FillRectangle(new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(half.TopLeft, RelativeUnit.Absolute),
                    EndPoint = new RelativePoint(half.BottomLeft, RelativeUnit.Absolute),
                    GradientStops = { new(team, 0), new(AppTheme.Lighter(team, 1 / 2.2), 1) },
                }, half);
            Mark(half, $"teams.team{i + 1}_color");
            _dc?.DrawEllipse(new SolidColorBrush(PictureDark), null, new Point(half.Center.X, 105), 52, 52);
            var sponsorColor = On("versus", "custom_sponsor_colors") && On("general", "apply_colors")
                ? C("versus", $"team{i + 1}_sponsor_color") : AppTheme.Lighter(team, 1.6);
            var sponsorWidth = TextWidth(sponsor + " ", 20);
            var nameWidth = TextWidth(name, 26);
            var left = half.Center.X - (sponsorWidth + nameWidth) / 2;
            Text(new Rect(left, 180, sponsorWidth, 40), sponsor, sponsorColor, 20, TextAlignment.Left);
            Mark(new Rect(left, 186, sponsorWidth - 4, 28), "versus.custom_sponsor_colors", $"versus.team{i + 1}_sponsor_color");
            Text(new Rect(left + sponsorWidth, 178, nameWidth + 4, 44), name, text, 26, TextAlignment.Left);
        }
        var badge = new Rect(W / 2 - 28, 86, 56, 40);
        Box(badge, C("general", "secondary_color"), Radius(true));
        Text(badge, "VS", primary, 22);
        Mark(badge, "general.primary_color", "general.secondary_color", "general.chip_radius");
    }
}
