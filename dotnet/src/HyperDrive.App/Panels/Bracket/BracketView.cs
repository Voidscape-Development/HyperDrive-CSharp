using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using HyperDrive.App.Views;
using HyperDrive.Core.Brackets;
using static HyperDrive.Core.Brackets.Bracket;

namespace HyperDrive.App.Panels;

/// <summary>
/// Draws a bracket (BracketView.py) and lets it be edited: double click a set (or right click it)
/// to change its result or players, drag a player onto another slot to swap them, double click a
/// round's name to rename it. Ctrl+click sets and round names to pick what the bracket focus layout
/// zooms to. Dragging elsewhere pans, the wheel zooms; the bracket is fitted to the view until it's
/// zoomed or panned.
/// </summary>
public sealed class BracketView : Control
{
    public const double SetW = 240, RowH = 24, Gutter = 26, ScoreW = 32, SeedW = 26;
    public const double ColumnGap = 56, RowGap = 14, HeaderH = 28, SectionGap = 56;
    public const double SetH = RowH * 2 + 1;
    public const double MinZoom = 0.1, MaxZoom = 4;
    const double FontSize = 12, SmallSize = 10;

    // The world: what's drawn, before zooming
    readonly Dictionary<string, Point> _sets = [];
    readonly Dictionary<string, (Rect Box, string Side, int Column, string Name)> _headers = [];
    readonly List<(Point Start, Point Mid1, Point Mid2, Point End)> _lines = [];
    readonly List<(Point Start, Point End, string Text, Rect Box)> _progressions = [];
    readonly List<(Point At, string Text)> _byes = [];
    Rect _content;

    // Hovering, and dragging a player onto another slot or the view around
    (string Id, int Row)? _hovered, _dragFrom, _dropTarget;
    Point? _pressAt;
    bool _dragging, _panning;
    Vector _offset;
    bool _fitPending;
    Size _lastSize;

    public BracketView()
    {
        ClipToBounds = true;
        Focusable = true;
        ResourcesChanged += (_, _) => InvalidateVisual();
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        ToolTip.SetTip(this, Tr.App("Double click to edit. Drag a player onto another slot to swap them. Ctrl+click to select it for the bracket focus layout."));
    }

    public Bracket? Bracket { get; private set; }
    // Set by the panel
    public Func<int, string> PlayerName { get; set; } = _ => "";
    public Func<IEnumerable<int>> RosterIds { get; set; } = () => [];
    /// <summary>Name of the phase taking the player going on in nth place (from 1), or null.</summary>
    public Func<int, string?> ProgressionTarget { get; set; } = _ => null;
    public IReadOnlyDictionary<string, string>? MatchNames { get; set; }
    public int? ExportLimit { get; set; }

    /// <summary>Sets and rounds selected for the bracket focus layout, and the ones it shows now.</summary>
    public HashSet<string> Selected { get; private set; } = [];
    public HashSet<string> SelectedRounds { get; private set; } = [];
    public HashSet<string> Focused { get; private set; } = [];
    public HashSet<string> FocusedRounds { get; private set; } = [];

    /// <summary>Fitted to the view, and fitted again when the view is resized, until it's zoomed or panned.</summary>
    public bool AutoFit { get; private set; }
    public double Zoom { get; private set; } = 1;
    public Vector Offset => _offset;

    /// <summary>The bracket was edited in the view.</summary>
    public event Action? Edited;
    public event Action? SelectionChanged;
    /// <summary>Sets and rounds deselected, so they leave the focus if they're in it.</summary>
    public event Action<List<string>, List<string>>? Unselected;
    public event Action<List<string>>? FocusSets;
    public event Action<List<string>>? FocusRounds;
    public event Action<int>? FocusPlayer;
    public event Action? ZoomChanged;

    /// <summary>The ids of the sets drawn, in the bracket's order.</summary>
    public IEnumerable<string> SetIds => Bracket is null ? [] : Bracket.Matches.Keys.Where(_sets.ContainsKey);
    public IReadOnlyCollection<string> RoundKeys => _headers.Keys;
    /// <summary>Everything drawn, in the world.</summary>
    public Rect Content => _content;
    /// <summary>The part of the world the view shows.</summary>
    public Rect VisibleWorld => new(ToWorld(default), Bounds.Size / Zoom);

    public Point ToWorld(Point p) => (p - _offset) * (1 / Zoom);
    public Point ToView(Point p) => p * Zoom + _offset;

    // =====================================================
    // PLAYERS
    // =====================================================
    string NameOf(int player)
    {
        try { return PlayerName(player); }
        catch (Exception) { return ""; }
    }

    bool InExport(BracketMatch m) => ExportLimit is null || Bracket is null || Bracket.IsPool() || Bracket.InTopN(m, ExportLimit);

    // =====================================================
    // BUILDING THE VIEW
    // =====================================================
    public void SetBracket(Bracket? bracket, bool fit = true)
    {
        Bracket = bracket;
        Rebuild();
        if (fit)
        {
            AutoFit = true;
            _fitPending = true;
            FitIfPending();
        }
    }

    // Not while the view has no size (behind another tab at startup): it's fitted once it has one
    void FitIfPending()
    {
        if (_fitPending && Bounds.Width > 0 && Bounds.Height > 0)
        {
            _fitPending = false;
            FitInView();
        }
    }

    public void Rebuild()
    {
        _sets.Clear();
        _headers.Clear();
        _lines.Clear();
        _progressions.Clear();
        _byes.Clear();
        _content = default;
        if (Bracket is null)
        {
            if (Selected.Count + SelectedRounds.Count > 0) ClearSelection();
            InvalidateVisual();
            return;
        }
        if (Bracket.IsPool()) LayOutPool();
        else LayOutElimination();

        var boxes = _sets.Values.Select(p => new Rect(p.X - 4, p.Y - 4, SetW + 8, SetH + 8))
            .Concat(_headers.Values.Select(h => h.Box)).Concat(_progressions.Select(p => p.Box))
            .Concat(_byes.Select(b => new Rect(b.At, Measure(b.Text, FontSize))));
        _content = boxes.Aggregate((Rect?)null, (all, box) => all is { } a ? a.Union(box) : box) is { } c ? c.Inflate(30) : default;

        // Sets and rounds that are gone can't stay selected
        var selected = Selected.Where(_sets.ContainsKey).ToHashSet();
        var rounds = SelectedRounds.Where(_headers.ContainsKey).ToHashSet();
        if (selected.Count != Selected.Count || rounds.Count != SelectedRounds.Count)
        {
            (Selected, SelectedRounds) = (selected, rounds);
            SelectionChanged?.Invoke();
        }
        Clamp();
        InvalidateVisual();
    }

    /// <summary>Results changed but the structure didn't.</summary>
    public void Refresh()
    {
        if (Bracket is null) return;
        // Byes and resets that aren't needed can change what's shown
        var shown = Sides.SelectMany(side => Bracket.Columns(side)).SelectMany(c => c).Select(m => m.Id).ToHashSet();
        if (!shown.SetEquals(_sets.Keys)) Rebuild();
        else InvalidateVisual();
    }

    Size Measure(string text, double size, bool bold = false)
    {
        var t = Text(text, size, Brushes.Black, bold);
        return new Size(t.WidthIncludingTrailingWhitespace, t.Height);
    }

    void AddHeader(string side, int column, double x, double y)
    {
        var name = Bracket!.RoundName(side, column, MatchNames);
        var size = Measure(name, FontSize, bold: true);
        _headers[RoundKey(side, column)] = (new Rect(x, y, Math.Max(size.Width, 1), size.Height), side, column, name);
    }

    IEnumerable<string> Prereqs(BracketMatch m) =>
        m.Sources.Where(s => s.Type is "winner" or "loser" or "slot" && s.Match is not null && Bracket!.Matches.ContainsKey(s.Match)).Select(s => s.Match!);

    /// <summary>Places a side's columns from left, top. Each set goes next to the sets that feed
    /// it. Returns the bottom.</summary>
    double LayOutSide(string side, double top, double left = 0)
    {
        var bottom = top;
        var columns = Bracket!.Columns(side);
        // Play-in rounds (fewer sets than the round after them) are placed last, each set level
        // with the slot its winner goes to
        var playIns = 0;
        while (playIns + 1 < columns.Count && columns[playIns].Count < columns[playIns + 1].Count) playIns++;
        foreach (var ci in Enumerable.Range(playIns, columns.Count - playIns).Concat(Enumerable.Range(0, playIns).Reverse()))
        {
            var column = columns[ci];
            var x = left + ci * (SetW + ColumnGap);
            AddHeader(side, column[0].Column, x, top);
            var cursor = top + HeaderH;
            foreach (var m in column)
            {
                var y = cursor;
                if (ci < playIns && m.NextWin is { } next && _sets.TryGetValue(next.Id, out var target))
                {
                    var slotCenter = target.Y + next.Slot * (RowH + 1);
                    y = Math.Max(cursor, slotCenter + RowH / 2 - SetH / 2);
                }
                else if (Prereqs(m).Where(_sets.ContainsKey).Select(p => _sets[p].Y).ToList() is { Count: > 0 } feeders)
                    y = Math.Max(cursor, feeders.Average());
                _sets[m.Id] = new Point(x, y);
                cursor = y + SetH + RowGap;
                bottom = Math.Max(bottom, cursor);
            }
        }
        return bottom;
    }

    void LayOutElimination()
    {
        var bracket = Bracket!;
        var bottom = LayOutSide(SideWinners, 0);
        var columns = bracket.Columns(SideWinners).Count;

        // Grand final and its reset after the winners side, level with the winners final
        var winnersFinal = bracket.Matches.Values.LastOrDefault(m => m.Side == SideWinners && _sets.ContainsKey(m.Id)
            && m.NextWin is { } next && bracket.Matches[next.Id].Side == SideGrandFinal);
        var gfY = winnersFinal is not null ? _sets[winnersFinal.Id].Y : HeaderH;
        var ci = 0;
        foreach (var column in bracket.Columns(SideGrandFinal, includeHidden: true))
        {
            var x = (columns + ci++) * (SetW + ColumnGap);
            AddHeader(SideGrandFinal, column[0].Column, x, gfY - HeaderH);
            foreach (var m in column) _sets[m.Id] = new Point(x, gfY);
        }

        // Third place match under the final
        if (bracket.Columns(SideThirdPlace) is [var third, ..])
        {
            var final = bracket.Matches.Values.FirstOrDefault(m => m.Side == SideWinners && m.NextWin is null && _sets.ContainsKey(m.Id));
            var (x, y) = final is not null ? (_sets[final.Id].X, _sets[final.Id].Y) : (0, bottom);
            y = Math.Max(y + SetH + SectionGap, bottom + RowGap);
            AddHeader(SideThirdPlace, third[0].Column, x, y);
            foreach (var m in third)
            {
                y += HeaderH;
                _sets[m.Id] = new Point(x, y);
                bottom = Math.Max(bottom, y + SetH);
            }
        }

        if (bracket.Columns(SideLosers).Count > 0) LayOutSide(SideLosers, bottom + SectionGap);

        // The lines from each set to where its winner goes
        foreach (var m in bracket.Matches.Values.Where(m => _sets.ContainsKey(m.Id)))
            for (var slot = 0; slot < 2; slot++)
            {
                var source = m.Sources[slot];
                if (source.Type is not ("winner" or "slot") || source.Match is null || !_sets.TryGetValue(source.Match, out var from)) continue;
                if (source.Type == "slot" && slot != 0) continue;
                var to = _sets[m.Id];
                if (to.X <= from.X) continue;
                var start = new Point(from.X + SetW, from.Y + SetH / 2);
                var end = new Point(to.X, to.Y + RowH / 2 + slot * (RowH + 1));
                var midX = start.X + (end.X - start.X) / 2;
                _lines.Add((start, new Point(midX, start.Y), new Point(midX, end.Y), end));
            }

        // An arrow out of each set whose winner goes on to another phase, and where to
        var place = 0;
        foreach (var m in bracket.ProgressionMatches())
        {
            place++;
            if (!_sets.TryGetValue(m.Id, out var at)) continue;
            var start = new Point(at.X + SetW, at.Y + SetH / 2);
            var end = new Point(start.X + 28, start.Y);
            string? target;
            try { target = ProgressionTarget(place); }
            catch (Exception) { target = null; }
            var text = target is { Length: > 0 } ? string.Format(Tr.App("To {0}"), target) : Tr.App("Goes on");
            var size = Measure(text, FontSize, bold: true);
            _progressions.Add((start, end, text, new Rect(end.X + 6, end.Y - size.Height / 2, size.Width, size.Height)));
        }
    }

    /// <summary>The texts of the arrows out of the phase ("To Top 8", "Goes on").</summary>
    public IEnumerable<string> ProgressionLabels => _progressions.Select(p => p.Text);

    void LayOutPool()
    {
        var bracket = Bracket!;
        var ci = 0;
        foreach (var column in bracket.Columns(SidePool))
        {
            var x = ci++ * (SetW + ColumnGap);
            AddHeader(SidePool, column[0].Column, x, 0);
            var y = HeaderH;
            foreach (var m in column)
            {
                _sets[m.Id] = new Point(x, y);
                y += SetH + RowGap;
            }
            if (bracket.Byes.GetValueOrDefault(column[0].Round.ToString(CultureInfo.InvariantCulture)) is { Count: > 0 } byes)
                _byes.Add((new Point(x, y), string.Format(Tr.App("Bye: {0}"), string.Join(", ", byes.Select(p => NameOf(p) is { Length: > 0 } n ? n : p.ToString(CultureInfo.InvariantCulture))))));
        }
    }

    // =====================================================
    // DRAWING
    // =====================================================
    IBrush Brush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : fallback;

    static IBrush WithAlpha(IBrush brush, double alpha) =>
        brush is ISolidColorBrush s ? new SolidColorBrush(s.Color, alpha) : brush;

    FormattedText Text(string text, double size, IBrush brush, bool bold = false, bool italic = false, double maxWidth = 0)
    {
        var family = GetValue(TextElement.FontFamilyProperty);
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(family, italic ? FontStyle.Italic : FontStyle.Normal, bold ? FontWeight.Bold : FontWeight.Normal), size, brush)
        { MaxLineCount = 1 };
        if (maxWidth > 0)
        {
            formatted.MaxTextWidth = maxWidth;
            formatted.Trimming = TextTrimming.CharacterEllipsis;
        }
        return formatted;
    }

    static void DrawCentered(DrawingContext context, FormattedText text, Rect rect) =>
        context.DrawText(text, new Point(rect.X + (rect.Width - text.Width) / 2, rect.Y + (rect.Height - text.Height) / 2));

    static void DrawLeft(DrawingContext context, FormattedText text, Rect rect) =>
        context.DrawText(text, new Point(rect.X, rect.Y + (rect.Height - text.Height) / 2));

    public override void Render(DrawingContext context)
    {
        var window = Brush("HdWindow", Brushes.Black);
        context.FillRectangle(window, new Rect(Bounds.Size));
        if (Bracket is null) return;
        var c = new Colors(Brush("HdSurface", Brushes.DimGray), Brush("HdRaised", Brushes.Gray), Brush("HdText", Brushes.White),
            Brush("HdMuted", Brushes.Gray), Brush("HdBorder", Brushes.Gray), Brush("HdAccent", Brushes.Orange));

        using (context.PushTransform(Matrix.CreateScale(Zoom, Zoom) * Matrix.CreateTranslation(_offset)))
        {
            var linePen = new Pen(c.Border, 2);
            foreach (var (start, mid1, mid2, end) in _lines)
            {
                context.DrawLine(linePen, start, mid1);
                context.DrawLine(linePen, mid1, mid2);
                context.DrawLine(linePen, mid2, end);
            }
            var accentPen = new Pen(c.Accent, 2);
            foreach (var (start, end, text, box) in _progressions)
            {
                context.DrawLine(accentPen, start, end);
                context.DrawLine(accentPen, new Point(end.X - 7, end.Y - 6), end);
                context.DrawLine(accentPen, new Point(end.X - 7, end.Y + 6), end);
                context.DrawText(Text(text, FontSize, c.Accent, bold: true), box.Position);
            }
            foreach (var (at, text) in _byes) context.DrawText(Text(text, FontSize, c.Muted), at);
            foreach (var (key, (box, _, _, name)) in _headers)
            {
                var highlighted = SelectedRounds.Contains(key) || FocusedRounds.Contains(key);
                context.DrawText(Text(name, FontSize, highlighted ? c.Accent : c.Text, bold: true), box.Position);
                if (SelectedRounds.Contains(key))
                    context.DrawLine(accentPen, new Point(box.X, box.Bottom + 1), new Point(box.Right, box.Bottom + 1));
            }
            foreach (var (id, at) in _sets) DrawSet(context, Bracket.Matches[id], at, c);
        }
    }

    readonly record struct Colors(IBrush Surface, IBrush Raised, IBrush Text, IBrush Muted, IBrush Border, IBrush Accent);

    void DrawSet(DrawingContext context, BracketMatch m, Point at, Colors c)
    {
        var bracket = Bracket!;
        using var translate = context.PushTransform(Matrix.CreateTranslation(at.X, at.Y));
        var rect = new Rect(0, 0, SetW, SetH);
        var faded = m.NotNeeded || !InExport(m);
        var shape = new RoundedRect(rect.Deflate(0.5), 4);
        using (context.PushOpacity(faded ? 0.45 : 1))
        {
            context.DrawRectangle(c.Surface, null, shape);
            // Identifier gutter
            var gutter = new Rect(0, 0, Gutter, SetH);
            using (context.PushGeometryClip(new RectangleGeometry(rect, 4, 4)))
                context.FillRectangle(c.Raised, gutter);
            DrawCentered(context, Text(m.Identifier, SmallSize, c.Muted), gutter);

            for (var slot = 0; slot < 2; slot++)
            {
                var row = new Rect(Gutter, slot * (RowH + 1), SetW - Gutter, RowH);
                var player = m.Players[slot];
                var byeInSet = m.Players.Contains(Bye);
                var won = m.WinnerSlot == slot && m.Finished && !byeInSet;
                var lost = m.WinnerSlot == 1 - slot && m.Finished && !byeInSet;

                if (_dropTarget == (m.Id, slot)) context.FillRectangle(WithAlpha(c.Accent, 0.35), row);
                else if (_hovered == (m.Id, slot)) context.FillRectangle(WithAlpha(c.Accent, 0.12), row);
                if (won) context.FillRectangle(c.Accent, new Rect(row.X, row.Y + 3, 3, row.Height - 6));

                // Seed
                var seedRect = new Rect(row.X + 5, row.Y, SeedW, row.Height);
                if (player > 0 && bracket.SeedOf(player) is var seed and not 9999)
                    DrawLeft(context, Text(seed.ToString(CultureInfo.InvariantCulture), SmallSize, c.Muted), seedRect);

                // Name
                var nameRect = new Rect(seedRect.Right + 2, row.Y, row.Width - SeedW - ScoreW - 12, row.Height);
                string name;
                var italic = player <= 0;
                if (player > 0) name = NameOf(player) is { Length: > 0 } n ? n : string.Format(Tr.App("Player {0}"), player);
                else if (player == Bye) name = Tr.App("Bye");
                else name = SourceText(bracket, m.Sources[slot]);
                if (m.Override[slot] is not null) name = "✎ " + name;
                DrawLeft(context, Text(name, FontSize, player > 0 && !lost ? c.Text : c.Muted, bold: won, italic: italic, maxWidth: nameRect.Width), nameRect);

                // Score
                var scoreRect = new Rect(row.Right - ScoreW, row.Y, ScoreW, row.Height);
                context.FillRectangle(won ? WithAlpha(c.Accent, 0.3) : c.Raised, scoreRect);
                var score = m.Score[slot];
                if (player > 0 && (m.Finished || m.Score.Any(s => s != 0)))
                {
                    var scoreText = score == -1 ? Tr.App("DQ")
                        : m.Finished && m.WinnerOverride is not null && m.Score.All(s => s == 0) ? Tr.App(won ? "W" : "L")
                        : score.ToString(CultureInfo.InvariantCulture);
                    DrawCentered(context, Text(scoreText, FontSize, lost ? c.Muted : c.Text, bold: won), scoreRect);
                }
            }
            // Line between the slots
            context.DrawLine(new Pen(c.Border, 1), new Point(Gutter, RowH + 0.5), new Point(SetW, RowH + 0.5));
        }
        if (m.NotNeeded) DrawCentered(context, Text(Tr.App("Not needed"), SmallSize, c.Text), rect);
        context.DrawRectangle(null, new Pen(_hovered?.Id == m.Id ? c.Accent : c.Border, 1), shape);

        // In focus on the bracket focus layout, and selected to be
        if (Focused.Contains(m.Id)) context.DrawRectangle(null, new Pen(c.Accent, 3), shape);
        if (Selected.Contains(m.Id))
            context.DrawRectangle(null, new Pen(c.Text, 2, new DashStyle([3, 2], 0)), new RoundedRect(rect.Inflate(3), 6));
    }

    /// <summary>What a slot waiting for its player says, like start.gg does.</summary>
    public static string SourceText(Bracket bracket, MatchSource? source)
    {
        var other = source?.Match is { } id && bracket.Matches.TryGetValue(id, out var o) ? o : null;
        return (source?.Type, other) switch
        {
            // Same player as in the grand final
            ("slot", { } gf) => SourceText(bracket, gf.Sources[source!.Slot]),
            ("winner", { } w) => string.Format(Tr.App("Winner of {0}"), w.Identifier),
            ("loser", { } l) => string.Format(Tr.App("Loser of {0}"), l.Identifier),
            ("seed", _) => string.Format(Tr.App("Seed {0}"), source!.Seed),
            _ => Tr.App("TBD"),
        };
    }

    // =====================================================
    // HIT TESTING
    // =====================================================
    /// <summary>The set at a point of the view, and its row (null in its gutter or margin).</summary>
    public (BracketMatch Match, int? Row)? SetAt(Point viewPoint)
    {
        if (Bracket is null) return null;
        var p = ToWorld(viewPoint);
        foreach (var (id, at) in _sets)
        {
            var local = p - at;
            if (local.X < 0 || local.Y < 0 || local.X > SetW || local.Y > SetH) continue;
            return (Bracket.Matches[id], local.X < Gutter ? null : local.Y < RowH ? 0 : 1);
        }
        return null;
    }

    public string? RoundAt(Point viewPoint)
    {
        var p = ToWorld(viewPoint);
        return _headers.FirstOrDefault(h => h.Value.Box.Inflate(2).Contains(p)).Key;
    }

    /// <summary>Where a set is drawn, in the view (for tests and menus).</summary>
    public Point SlotPoint(string id, int row) => ToView(_sets[id] + new Vector(Gutter + 40, RowH / 2 + row * (RowH + 1)));
    public Point HeaderPoint(string key) => ToView(_headers[key].Box.Center);

    // =====================================================
    // EDITING
    // =====================================================
    void OnEdited()
    {
        Refresh();
        Edited?.Invoke();
    }

    public async void EditMatch(BracketMatch m)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var editor = new MatchEditor(this, m);
        if (await editor.ShowDialog(owner))
        {
            editor.Apply();
            OnEdited();
        }
    }

    /// <summary>Names a round (empty: its default name).</summary>
    public void SetRoundName(string key, string? name)
    {
        if (Bracket is null) return;
        if (string.IsNullOrWhiteSpace(name)) Bracket.RoundNames.Remove(key);
        else Bracket.RoundNames[key] = name.Trim();
        Rebuild();
        Edited?.Invoke();
    }

    async void RenameRound(string key)
    {
        if (Bracket is null || TopLevel.GetTopLevel(this) is not Window owner) return;
        var name = await InputDialog.Ask(owner, Tr.App("Round name"), Tr.App("Name (leave empty for the default one):"),
            Bracket.RoundNames.GetValueOrDefault(key) ?? "");
        if (name is not null) SetRoundName(key, name);
    }

    static MenuItem Item(string header, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    MenuFlyout RoundMenu(string key) => new()
    {
        Items =
        {
            Item(Tr.App("Focus the layout on this round"), () => FocusRounds?.Invoke([key])),
            Item(Tr.App(SelectedRounds.Contains(key) ? "Unselect this round" : "Select this round"), () => ToggleSelectedRound(key)),
        },
    };

    /// <summary>A set's menu: edit it, focus the layout on it, pick who won.</summary>
    public MenuFlyout MatchMenu(BracketMatch m, int? row)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Item(Tr.App("Edit..."), () => EditMatch(m)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Tr.App("Focus the layout on this set"), () => FocusSets?.Invoke([m.Id])));
        menu.Items.Add(Item(Tr.App(Selected.Contains(m.Id) ? "Unselect this set" : "Select this set"), () => ToggleSelected(m.Id)));
        if (row is { } r && m.Players[r] > 0)
        {
            var player = m.Players[r];
            menu.Items.Add(Item(string.Format(Tr.App("Focus the layout on {0}'s run"), NameOf(player) is { Length: > 0 } n ? n : player.ToString(CultureInfo.InvariantCulture)),
                () => FocusPlayer?.Invoke(player)));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Tr.App("Top player won"), () => { Bracket!.SetWinner(m.Id, 0); OnEdited(); }, m.Players[0] > 0));
        menu.Items.Add(Item(Tr.App("Bottom player won"), () => { Bracket!.SetWinner(m.Id, 1); OnEdited(); }, m.Players[1] > 0));
        menu.Items.Add(Item(Tr.App("Clear result"), () => { Bracket!.ClearResult(m.Id); OnEdited(); }));
        if (m.Override.Any(o => o is not null))
            menu.Items.Add(Item(Tr.App("Use the bracket's players"), () =>
            {
                m.Override = [null, null];
                Bracket!.Resolve();
                OnEdited();
            }));
        return menu;
    }

    // =====================================================
    // SELECTION
    // =====================================================
    // Selecting for the bracket focus layout
    public void ToggleSelected(string id)
    {
        if (!Selected.Remove(id)) Selected.Add(id);
        InvalidateVisual();
        SelectionChanged?.Invoke();
        if (!Selected.Contains(id)) Unselected?.Invoke([id], []);
    }

    public void ToggleSelectedRound(string key)
    {
        if (!SelectedRounds.Remove(key)) SelectedRounds.Add(key);
        InvalidateVisual();
        SelectionChanged?.Invoke();
        if (!SelectedRounds.Contains(key)) Unselected?.Invoke([], [key]);
    }

    /// <summary>Selects these sets and rounds (e.g. a channel's, coming back to it).</summary>
    public void SetSelection(IEnumerable<string>? sets, IEnumerable<string>? rounds)
    {
        Selected = (sets ?? []).Where(_sets.ContainsKey).ToHashSet();
        SelectedRounds = (rounds ?? []).Where(_headers.ContainsKey).ToHashSet();
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    public void ClearSelection() => SetSelection([], []);

    /// <summary>Shows which sets and rounds the bracket focus layout shows.</summary>
    public void SetFocused(IEnumerable<string>? sets, IEnumerable<string>? rounds)
    {
        var (s, r) = ((sets ?? []).ToHashSet(), (rounds ?? []).ToHashSet());
        if (s.SetEquals(Focused) && r.SetEquals(FocusedRounds)) return;
        (Focused, FocusedRounds) = (s, r);
        InvalidateVisual();
    }

    // =====================================================
    // MOUSE
    // =====================================================
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        var pos = point.Position;
        var hit = SetAt(pos);
        var round = hit is null ? RoundAt(pos) : null;
        if (point.Properties.IsRightButtonPressed)
        {
            if (hit is { } h) MatchMenu(h.Match, h.Row).ShowAt(this, showAtPointer: true);
            else if (round is not null) RoundMenu(round).ShowAt(this, showAtPointer: true);
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        // Ctrl+click selects sets and rounds for the bracket focus layout
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))
        {
            if (hit is { } h) ToggleSelected(h.Match.Id);
            else if (round is not null) ToggleSelectedRound(round);
            return;
        }
        if (e.ClickCount == 2)
        {
            if (hit is { } h) EditMatch(h.Match);
            else if (round is not null) RenameRound(round);
            return;
        }
        _pressAt = pos;
        _dragging = false;
        _panning = false;
        _dragFrom = hit is { Row: { } row } s && s.Match.Players[row] != Bye ? (s.Match.Id, row) : null;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        var hit = SetAt(pos);
        (string, int)? hovered = hit is { Row: { } row } h ? (h.Match.Id, row) : null;
        if (hovered != _hovered)
        {
            _hovered = hovered;
            Cursor = hit is not null ? new Cursor(StandardCursorType.Hand) : RoundAt(pos) is not null ? new Cursor(StandardCursorType.Ibeam) : Cursor.Default;
            InvalidateVisual();
        }
        if (_pressAt is not { } pressed) return;
        if (_dragFrom is not null)
        {
            if (!_dragging && Math.Abs(pos.X - pressed.X) + Math.Abs(pos.Y - pressed.Y) > 4) _dragging = true;
            if (!_dragging) return;
            var target = hovered != _dragFrom ? hovered : null;
            if (target != _dropTarget)
            {
                _dropTarget = target;
                InvalidateVisual();
            }
            return;
        }
        // Panning with the hand
        if (!_panning && Math.Abs(pos.X - pressed.X) + Math.Abs(pos.Y - pressed.Y) > 2) _panning = true;
        if (_panning)
        {
            StopAutoFit();
            _offset += pos - pressed;
            _pressAt = pos;
            Clamp();
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        e.Pointer.Capture(null);
        var (from, target, dragging) = (_dragFrom, _dropTarget, _dragging);
        (_pressAt, _dragFrom, _dropTarget, _dragging, _panning) = (null, null, null, false, false);
        if (dragging && from is { } f && target is { } t && Bracket is not null)
        {
            Bracket.SwapSlots(f.Id, f.Row, t.Id, t.Row);
            OnEdited();
        }
        else InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = null;
        InvalidateVisual();
    }

    // =====================================================
    // ZOOM
    // =====================================================
    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        if (size != _lastSize)
        {
            _lastSize = size;
            if (_fitPending) Avalonia.Threading.Dispatcher.UIThread.Post(FitIfPending);
            else if (AutoFit && size.Width > 0 && size.Height > 0) Avalonia.Threading.Dispatcher.UIThread.Post(FitInView);
            else Clamp();
        }
        return size;
    }

    public void StopAutoFit() => AutoFit = false;

    /// <summary>Zooms so the whole bracket fills the view (not bigger than life size).</summary>
    public void FitInView()
    {
        if (_content.Width <= 0 || _content.Height <= 0 || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        AutoFit = true;
        Zoom = Math.Min(Math.Min(Bounds.Width / _content.Width, Bounds.Height / _content.Height), 1);
        _offset = new Vector(-_content.X * Zoom, -_content.Y * Zoom);
        Clamp();
        InvalidateVisual();
        ZoomChanged?.Invoke();
    }

    /// <summary>Keeps the bracket in view like a scroll area: a bracket smaller than the view sits
    /// in its top left corner, a bigger one can't be scrolled past its edges.</summary>
    void Clamp()
    {
        if (_content.Width <= 0) return;
        double Axis(double offset, double start, double length, double view) =>
            length * Zoom <= view ? -start * Zoom : Math.Clamp(offset, view - (start + length) * Zoom, -start * Zoom);
        _offset = new Vector(Axis(_offset.X, _content.X, _content.Width, Bounds.Width), Axis(_offset.Y, _content.Y, _content.Height, Bounds.Height));
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = true;
        StopAutoFit();
        var factor = e.Delta.Y > 0 ? 1.15 : 1 / 1.15;
        if (Zoom * factor is > MinZoom and < MaxZoom) ZoomAround(factor, e.GetPosition(this));
    }

    /// <summary>Zooms in (factor &gt; 1) or out around the middle of the view.</summary>
    public void ZoomBy(double factor)
    {
        StopAutoFit();
        factor = Math.Clamp(Zoom * factor, MinZoom, MaxZoom) / Zoom;
        ZoomAround(factor, new Point(Bounds.Width / 2, Bounds.Height / 2));
    }

    void ZoomAround(double factor, Point anchor)
    {
        var world = ToWorld(anchor);
        Zoom *= factor;
        _offset = anchor - world * Zoom;
        Clamp();
        InvalidateVisual();
        ZoomChanged?.Invoke();
    }

    /// <summary>Back to a zoom and scroll left earlier (a channel's view, coming back to it).</summary>
    public void SetView(double zoom, Vector offset)
    {
        StopAutoFit();
        _fitPending = false;
        Zoom = zoom;
        _offset = offset;
        Clamp();
        InvalidateVisual();
        ZoomChanged?.Invoke();
    }
}
