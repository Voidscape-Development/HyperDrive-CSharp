using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HyperDrive.Core.Reporting;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>
/// The row of squares under a scoreboard's score, one per game of the set (GamesTracker.py). A game
/// won by a team is filled with its color, a draw is split between both colors, a game not played
/// yet is an outline. The game being played is outlined in the accent color. Clicking a square
/// asks for the game (GameClicked); right-clicking sets who won it (WinnerPicked).
/// </summary>
public sealed class GamesTracker : Control
{
    public const double Square = 22, Gap = 5;

    IReadOnlyList<Game> _games = [];
    int _hovered = -1;

    public int Current { get; private set; } = -1;
    public Color[] Colors { get; private set; } = [Color.Parse("#fe3636"), Color.Parse("#2e89ff")];
    /// <summary>A game's tooltip, and a team's name for the winner menu.</summary>
    public Func<int, string>? Tooltip { get; set; }
    public Func<int, string> TeamName { get; set; } = team => Py.App("Team {0}", team);

    public event Action<int>? GameClicked;
    /// <summary>Game index, and 1, 2, Draw or null.</summary>
    public event Action<int, int?>? WinnerPicked;

    public GamesTracker()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        IsVisible = false;
    }

    public IReadOnlyList<Game> Games => _games;

    public void SetGames(IEnumerable<Game> games, int current)
    {
        _games = [.. games];
        Current = current;
        IsVisible = _games.Count > 0;
        InvalidateMeasure();
        InvalidateVisual();
    }

    public void SetColors(Color team1, Color team2)
    {
        Colors = [team1, team2];
        InvalidateVisual();
    }

    // =====================================================
    // LAYOUT
    // =====================================================
    // Rows of squares, centered, wrapping when narrow
    static int PerRow(double width) => Math.Max(1, (int)((width + Gap) / (Square + Gap)));

    public List<Rect> Rects() => Rects(Bounds.Width);

    List<Rect> Rects(double width)
    {
        var rects = new List<Rect>();
        var perRow = PerRow(width);
        for (var i = 0; i < _games.Count; i++)
        {
            var (row, column) = (i / perRow, i % perRow);
            var inRow = Math.Min(perRow, _games.Count - row * perRow);
            var left = Math.Floor((width - (inRow * Square + (inRow - 1) * Gap)) / 2);
            rects.Add(new Rect(left + column * (Square + Gap), 2 + row * (Square + Gap), Square, Square));
        }
        return rects;
    }

    public double HeightForWidth(double width)
    {
        if (_games.Count == 0) return 0;
        var rows = (_games.Count + PerRow(width) - 1) / PerRow(width);
        return rows * Square + (rows - 1) * Gap + 4;
    }

    // As narrow as a square: the squares wrap to the width given, so many games don't widen the
    // score column
    protected override Size MeasureOverride(Size availableSize) =>
        new(Square, HeightForWidth(double.IsInfinity(availableSize.Width) ? 10_000 : Math.Max(availableSize.Width, Square)));

    public int IndexAt(Point point)
    {
        var rects = Rects();
        for (var i = 0; i < rects.Count; i++)
            if (rects[i].Inflate(2).Contains(point)) return i;
        return -1;
    }

    // =====================================================
    // DRAWING
    // =====================================================
    public static Color TextColorOn(Color color) =>
        (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255 > 0.6 ? Color.Parse("#111111") : Avalonia.Media.Colors.White;

    public override void Render(DrawingContext context)
    {
        var text = (this.FindResource("HdText") as ISolidColorBrush)?.Color ?? Avalonia.Media.Colors.Gray;
        var accent = (this.FindResource("HdAccent") as IBrush) ?? Brushes.DodgerBlue;
        var rects = Rects();
        for (var i = 0; i < rects.Count; i++)
        {
            var square = rects[i].Deflate(1);
            var winner = _games[i].Winner;
            Color textColor;
            if (winner is 1 or 2)
            {
                context.DrawRectangle(new SolidColorBrush(Colors[winner.Value - 1]), null, square, 4, 4);
                textColor = TextColorOn(Colors[winner.Value - 1]);
            }
            else if (winner == GameReport.Draw)
            {
                // Split diagonally between both teams' colors
                using (context.PushClip(new RoundedRect(square, 4)))
                {
                    context.DrawGeometry(new SolidColorBrush(Colors[0]), null, Triangle(square.TopLeft, square.TopRight, square.BottomLeft));
                    context.DrawGeometry(new SolidColorBrush(Colors[1]), null, Triangle(square.TopRight, square.BottomRight, square.BottomLeft));
                }
                textColor = Avalonia.Media.Colors.White;
            }
            else textColor = Color.FromArgb(150, text.R, text.G, text.B);
            // The current game in the accent color, unplayed ones faint, hovered ones a bit stronger
            var pen = i == Current ? new Pen(accent, 2)
                : new Pen(new SolidColorBrush(Color.FromArgb((byte)(i == _hovered ? 140 : 70), text.R, text.G, text.B)), 1);
            context.DrawRectangle(null, pen, square, 4, 4);
            var number = new FormattedText((i + 1).ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, new Typeface(FontFamily.Default, weight: FontWeight.Bold), 11, new SolidColorBrush(textColor));
            context.DrawText(number, new Point(square.Center.X - number.Width / 2, square.Center.Y - number.Height / 2));
        }
    }

    static StreamGeometry Triangle(Point a, Point b, Point c)
    {
        var geometry = new StreamGeometry();
        using var g = geometry.Open();
        g.BeginFigure(a, true);
        g.LineTo(b);
        g.LineTo(c);
        g.EndFigure(true);
        return geometry;
    }

    // =====================================================
    // MOUSE
    // =====================================================
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var index = IndexAt(e.GetPosition(this));
        if (index == _hovered) return;
        _hovered = index;
        ToolTip.SetTip(this, index >= 0 ? Tooltip?.Invoke(index) : null);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = -1;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var index = IndexAt(e.GetPosition(this));
        if (index < 0) return;
        if (e.InitialPressMouseButton == MouseButton.Right) WinnerMenu(index).Open(this);
        else GameClicked?.Invoke(index);
        e.Handled = true;
    }

    /// <summary>Who won game index: a team, a draw, or not played.</summary>
    public ContextMenu WinnerMenu(int index)
    {
        var menu = new ContextMenu();
        void Add(string header, int? winner)
        {
            var item = new MenuItem { Header = header };
            if (index < _games.Count && _games[index].Winner == winner)
            {
                item.ToggleType = MenuItemToggleType.Radio;
                item.IsChecked = true;
            }
            item.Click += (_, _) => WinnerPicked?.Invoke(index, winner);
            menu.Items.Add(item);
        }
        Add(Py.App("Won by {0}", TeamName(1)), 1);
        Add(Py.App("Won by {0}", TeamName(2)), 2);
        Add(Tr.App("Draw"), GameReport.Draw);
        Add(Tr.App("Not played"), null);
        return menu;
    }
}
