using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HyperDrive.App.Theming;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>
/// The scoreboard's games pop-ups (GamesPopup.py): <see cref="GamePopup"/>, one game, opened from a
/// square of the games tracker, and <see cref="GamesSheetPopup"/>, every game of the set, opened
/// from the Games button. Both edit the scoreboard's <see cref="ScoreboardGames"/> and follow its
/// changes in place. Reporting is where the set ends: picking the winner of the game that takes the
/// set offers to report it, and the sheet's button says what it reports. What opens a dialog
/// (reporting, clearing, the token check) closes the pop-up first.
/// </summary>
public abstract class GamesPopupBase : UserControl
{
    protected readonly ScoreboardGames Controller;
    protected readonly ScoreboardLists Lists;

    /// <summary>The pop-up asks to be closed.</summary>
    public event Action? CloseRequested;

    protected GamesPopupBase(ScoreboardGames controller, ScoreboardLists lists)
    {
        (Controller, Lists) = (controller, lists);
        Focusable = true;
        Padding = new Thickness(10);
        AttachedToVisualTree += (_, _) =>
        {
            Controller.GamesChanged += GamesChanged;
            Controller.StatusChanged += Refresh;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            Controller.GamesChanged -= GamesChanged;
            Controller.StatusChanged -= Refresh;
        };
    }

    protected virtual void GamesChanged() => Refresh();

    public abstract void Refresh();

    public void Close() => CloseRequested?.Invoke();

    /// <summary>Closes, then runs action (which may open a dialog).</summary>
    protected void CloseThen(Func<Task> action)
    {
        Close();
        Dispatcher.UIThread.Post(() => _ = action());
    }

    public void ReportSet() => CloseThen(Controller.ReportSet);

    /// <summary>Shows content in a flyout under anchor.</summary>
    public static Flyout Show(Control anchor, GamesPopupBase content)
    {
        var flyout = new Flyout { Content = content, Placement = PlacementMode.Bottom, ShowMode = FlyoutShowMode.Standard };
        content.CloseRequested += flyout.Hide;
        flyout.Opened += (_, _) => content.Focus();
        flyout.ShowAt(anchor);
        return flyout;
    }

    // =====================================================
    // HELPERS
    // =====================================================
    protected static TextBlock Muted(string text = "", double size = 12) =>
        new() { Text = text, Classes = { "muted" }, FontSize = size, VerticalAlignment = VerticalAlignment.Center };

    protected static TextBlock Bold(string text = "") => new() { Text = text, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>One of the theme's brushes (the pop-ups are made before they're shown).</summary>
    public static IBrush Resource(string key, IBrush fallback) =>
        Application.Current is { } app && app.TryFindResource(key, app.ActualThemeVariant, out var brush) && brush is IBrush b ? b : fallback;

    public static IBrush StatusBrush(string kind) => kind switch
    {
        ScoreboardGames.StatusKindOk => Resource("HdStatusOk", Brushes.SeaGreen),
        ScoreboardGames.StatusKindError => Resource("SystemControlErrorTextForegroundBrush", Brushes.IndianRed),
        ScoreboardGames.StatusKindMuted => Resource("HdMuted", Brushes.Gray),
        _ => Resource("HdText", Brushes.White),
    };

    /// <summary>(shown, text, enabled, tooltip) of a button reporting the set.</summary>
    public static (bool Shown, string Text, bool Enabled, string Why) ReportButtonState(ScoreboardGames controller)
    {
        if (!controller.Reporting) return (false, "", false, "");
        if (controller.Reported()) return (true, Tr.App("Reported to start.gg"), false, "");
        var winner = controller.Report.BestOf <= 0 ? controller.Report.SetWinnerTeam() : controller.SetDecided();
        if (winner is not { } team) return (true, Tr.App("Report when the set ends"), false, "");
        var (t1, t2) = controller.Report.Score();
        var (ok, why) = controller.CanSend();
        return (true, Py.App("Report {0}–{1} · {2} wins", t1, t2, controller.TeamName(team)), ok && !controller.Sending(), why);
    }

    protected static Button AccentButton(string text = "") => new() { Content = text, Classes = { "accent" }, FontWeight = FontWeight.Bold };

    /// <summary>A winner button: filled with the team's color once picked.</summary>
    protected sealed class WinnerButton : Border
    {
        readonly TextBlock _text = new() { FontWeight = FontWeight.Bold, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        bool _checked;
        Color _color = Colors.Gray;

        public event Action? Clicked;

        public WinnerButton(double minHeight)
        {
            Child = _text;
            MinHeight = minHeight;
            Padding = new Thickness(10, 2);
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(4);
            Cursor = new Cursor(StandardCursorType.Hand);
            _text.VerticalAlignment = VerticalAlignment.Center;
            Tapped += (_, e) =>
            {
                e.Handled = true;
                Clicked?.Invoke();
            };
            PointerEntered += (_, _) => Style();
            PointerExited += (_, _) => Style();
        }

        public bool IsChecked => _checked;
        public string Text => _text.Text ?? "";

        public void Set(string text, bool isChecked, bool enabled, string color)
        {
            _text.Text = text;
            _checked = isChecked;
            IsEnabled = enabled;
            _color = Color.TryParse(color, out var c) ? c : Colors.Gray;
            Style();
        }

        void Style()
        {
            Opacity = IsEnabled ? 1 : 0.45;
            if (_checked)
            {
                Background = new SolidColorBrush(_color);
                BorderBrush = Background;
                _text.Foreground = new SolidColorBrush(GamesTracker.TextColorOn(_color));
            }
            else
            {
                Background = Brushes.Transparent;
                BorderBrush = IsPointerOver ? new SolidColorBrush(_color) : Resource("HdBorder", Brushes.Gray);
                _text.Foreground = IsPointerOver ? Resource("HdText", Brushes.White) : Resource("HdMuted", Brushes.Gray);
            }
        }
    }

    /// <summary>A team's characters in a game: a character dropdown per character the team has
    /// (ScoreboardGames.CharactersPerTeam), side by side or one under the other. compact shows only
    /// their icons. A game without any shows the ones it would take (CarriedCharacters) faded, if
    /// it's the game being played.</summary>
    protected sealed class CharacterCombos : StackPanel
    {
        readonly ScoreboardGames _controller;
        readonly ScoreboardLists _lists;
        readonly int _team;
        readonly List<ComboBox> _combos = [];
        bool _refreshing;

        public int Index { get; private set; }
        public bool Carried { get; private set; }
        public IReadOnlyList<ComboBox> Combos => _combos;

        public CharacterCombos(ScoreboardGames controller, ScoreboardLists lists, int team, bool vertical, bool compact,
            HorizontalAlignment align = HorizontalAlignment.Stretch)
        {
            (_controller, _lists, _team) = (controller, lists, team);
            Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
            Spacing = 4;
            HorizontalAlignment = align;
            for (var i = 0; i < controller.CharactersPerTeam; i++)
            {
                var combo = new ComboBox
                {
                    ItemsSource = lists.Characters,
                    ItemTemplate = compact ? IconTemplate(lists) : lists.Template(24),
                    MaxDropDownHeight = 400,
                    HorizontalAlignment = vertical ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
                    MinWidth = compact ? 0 : 150,
                };
                combo.SelectionChanged += (_, _) => Changed();
                Children.Add(combo);
                _combos.Add(combo);
            }
        }

        /// <summary>Only the character's icon, with its name as a tooltip.</summary>
        static FuncDataTemplate<Option> IconTemplate(ScoreboardLists lists) => new((option, _) =>
        {
            Control icon = option?.Icon is { } path && lists.Image(path) is { } bitmap
                ? new Image { Source = bitmap, Width = 24, Height = 24 }
                : new TextBlock { Text = option?.Text is { Length: > 0 } t ? t[..Math.Min(3, t.Length)] : "–", VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(icon, option?.Text is { Length: > 0 } name ? name : Tr.App("No character"));
            return icon;
        });

        public void SetGame(int index)
        {
            Index = index;
            Refresh();
        }

        public void Refresh()
        {
            var report = _controller.Report;
            var chars = report.Games[Index].Characters.GetValueOrDefault(_team) ?? [];
            // Only the game being played takes characters it doesn't have yet
            Carried = !chars.Any(c => !string.IsNullOrEmpty(c)) && Index == report.CurrentGameIndex();
            if (Carried) chars = _controller.CarriedCharacters(Index, _team).Characters;
            _refreshing = true;
            try
            {
                for (var p = 0; p < _combos.Count; p++)
                {
                    var key = p < chars.Count ? chars[p] : null;
                    _combos[p].SelectedIndex = Math.Max(0, _lists.Characters.FindIndex(o => !string.IsNullOrEmpty(key) && Py.Str(o.Data?["en_name"]) == key));
                    _combos[p].Opacity = Carried ? 0.5 : 1;
                    _combos[p].FontStyle = Carried ? FontStyle.Italic : FontStyle.Normal;
                }
            }
            finally { _refreshing = false; }
        }

        void Changed()
        {
            if (_refreshing) return;
            _controller.SetCharacters(Index, _team, _combos.Select(c => Py.Str((c.SelectedItem as Option)?.Data?["en_name"]) is { Length: > 0 } n ? n : null).ToList());
        }
    }
}

// =====================================================
// ONE GAME
// =====================================================
/// <summary>One game: who won it, with which characters (and on which stage, for a game with
/// stages). Arrows (or ← →) go to the other games, 1 and 2 pick the winner.</summary>
public sealed class GamePopup : GamesPopupBase
{
    // Widest a team's name is shown on the winner buttons
    const double WinnerNameWidth = 150;

    readonly Button _previous, _next, _report;
    readonly TextBlock _title = Bold(), _score = Muted(size: 13), _carried = Muted(), _setOverLabel = Bold(), _setOverStatus = Muted();
    readonly Border _now, _setOver;
    readonly Control _setOverButtons;
    readonly Dictionary<int, WinnerButton> _winners = [];
    readonly Dictionary<int, CharacterCombos> _characters = [];
    readonly ComboBox? _stage;
    readonly List<Option> _stages;
    bool _refreshing;

    public int Index { get; private set; }

    public GamePopup(ScoreboardGames controller, ScoreboardLists lists, int index, IReadOnlyList<Core.Assets.AssetItem> stages) : base(controller, lists)
    {
        Index = index;
        // Room for long characters' names, like Mr. Game & Watch
        MinWidth = 400;
        _stages = [new("", null), .. stages.Select(s => new Option(s.Text, s.Data))];

        Button Arrow(string icon, string tip, int step)
        {
            var button = new Button { Content = new Icon { Kind = icon }, Classes = { "bar" } };
            ToolTip.SetTip(button, Tr.App(tip));
            button.Click += (_, _) => Go(step);
            return button;
        }
        _previous = Arrow("arrow_left", "Previous game", -1);
        _next = Arrow("arrow_right", "Next game", 1);
        _now = new Border
        {
            Background = Resource("HdAccent", Brushes.DodgerBlue), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = Tr.App("NOW"), FontWeight = FontWeight.Bold, FontSize = 10, Foreground = Resource("HdOnAccent", Brushes.White) },
        };
        var header = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(_next, Avalonia.Controls.Dock.Right);
        DockPanel.SetDock(_score, Avalonia.Controls.Dock.Right);
        _score.Margin = new Thickness(0, 0, 6, 0);
        header.Children.AddRange([_next, _score, _previous,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(6, 0), Children = { _title, _now } }]);

        var teams = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };
        foreach (var team in new[] { 1, 2 })
        {
            var column = new StackPanel { Spacing = 6 };
            var button = new WinnerButton(48);
            button.Clicked += () => WinnerClicked(team, !button.IsChecked);
            column.Children.Add(button);
            _winners[team] = button;
            if (controller.HasCharacters)
            {
                var combos = new CharacterCombos(controller, lists, team, vertical: true, compact: false);
                column.Children.Add(combos);
                _characters[team] = combos;
            }
            Grid.SetColumn(column, team - 1);
            teams.Children.Add(column);
        }

        var layout = new StackPanel { Spacing = 8, Children = { header, Muted(Tr.App("Who won?")), teams, _carried } };
        if (controller.HasStages)
        {
            _stage = new ComboBox { ItemsSource = _stages, HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 400 };
            _stage.SelectionChanged += (_, _) =>
            {
                if (!_refreshing) Controller.SetStage(Index, Py.Str((_stage.SelectedItem as Option)?.Data?["codename"]));
            };
            var row = new DockPanel();
            var label = Muted(Tr.App("Stage"));
            label.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(label, Avalonia.Controls.Dock.Left);
            row.Children.AddRange([label, _stage]);
            layout.Children.Add(row);
        }

        // The set was won: offers to report it
        _report = AccentButton(Tr.App("Report to start.gg"));
        _report.HorizontalAlignment = HorizontalAlignment.Stretch;
        _report.HorizontalContentAlignment = HorizontalAlignment.Center;
        _report.Click += (_, _) => ReportSet();
        var later = new Button { Content = Tr.App("Later") };
        later.Click += (_, _) => Close();
        var buttons = new DockPanel();
        DockPanel.SetDock(later, Avalonia.Controls.Dock.Right);
        later.Margin = new Thickness(6, 0, 0, 0);
        buttons.Children.AddRange([later, _report]);
        _setOverButtons = buttons;
        _setOverStatus.TextWrapping = TextWrapping.Wrap;
        _setOver = new Border
        {
            Background = Resource("HdAccentSoft", Brushes.Transparent), BorderBrush = Resource("HdAccent", Brushes.DodgerBlue),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8),
            Child = new StackPanel { Spacing = 6, Children = { _setOverLabel, buttons, _setOverStatus } },
        };
        layout.Children.Add(_setOver);
        layout.Children.Add(Muted(Tr.App("1 / 2 pick the winner · ← → other games"), 11));
        Content = layout;
        Refresh();
    }

    public string Title => _title.Text ?? "";
    public bool ShowsNow => _now.IsVisible;
    public string ScoreText => _score.Text ?? "";
    public string CarriedText => _carried.IsVisible ? _carried.Text ?? "" : "";
    public bool ShowsSetOver => _setOver.IsVisible;
    public string SetOverText => _setOverLabel.Text ?? "";
    public bool CanReport => _setOverButtons.IsVisible && _report.IsEnabled;
    public string SetOverStatus => _setOverStatus.IsVisible ? _setOverStatus.Text ?? "" : "";
    public string WinnerText(int team) => _winners[team].Text;
    public bool WinnerChecked(int team) => _winners[team].IsChecked;
    public ComboBox? Stage => _stage;
    public IReadOnlyList<ComboBox> CharacterBoxes(int team) => _characters.TryGetValue(team, out var c) ? c.Combos : [];

    public void Go(int step)
    {
        var index = Index + step;
        if (index < 0 || index >= Controller.Report.Games.Count) return;
        Index = index;
        Refresh();
    }

    public override void Refresh()
    {
        var report = Controller.Report;
        if (report.Games.Count == 0)
        {
            Close();
            return;
        }
        Index = Math.Clamp(Index, 0, report.Games.Count - 1);
        var game = report.Games[Index];
        _refreshing = true;
        try
        {
            _title.Text = Py.App("Game {0}", Index + 1);
            _now.IsVisible = Index == report.CurrentGameIndex() && Controller.SetDecided() is null;
            _score.Text = report.ScoreAfter(Index) is { } after ? $"{after.Team1}–{after.Team2}" : "";
            _previous.IsEnabled = Index > 0;
            _next.IsEnabled = Index < report.Games.Count - 1;

            var needed = Controller.GameNeeded(Index);
            foreach (var (team, button) in _winners)
            {
                var isChecked = game.Winner == team;
                var name = Controller.TeamName(team);
                // A long name (a doubles team's) ends in … instead of widening the pop-up
                button.MaxWidth = WinnerNameWidth + 40;
                button.Set(isChecked ? name + "\n" + Tr.App("Won") : name, isChecked, needed, Controller.TeamColor(team));
                ToolTip.SetTip(button, name);
            }

            var carried = new List<int?>();
            foreach (var (team, combos) in _characters)
            {
                combos.SetGame(Index);
                combos.IsEnabled = needed;
                if (combos.Carried && Controller.CarriedCharacters(Index, team) is var (chars, source) && chars.Any(c => !string.IsNullOrEmpty(c)))
                    carried.Add(source);
            }
            _carried.IsVisible = carried.Count > 0 && game.Winner is null;
            if (_carried.IsVisible)
                _carried.Text = carried[0] is { } from ? Py.App("Characters from game {0}", from + 1) : Tr.App("Characters from the scoreboard");

            if (_stage is not null)
            {
                _stage.SelectedIndex = Math.Max(0, _stages.FindIndex(s => !string.IsNullOrEmpty(game.Stage) && Py.Str(s.Data?["codename"]) == game.Stage));
                _stage.IsEnabled = needed;
            }

            var winner = Controller.SetDecided();
            _setOver.IsVisible = winner is not null;
            if (winner is { } w)
            {
                var (t1, t2) = report.Score();
                _setOverLabel.Text = Py.App("{0} wins the set {1}–{2}", Controller.TeamName(w), Math.Max(t1, t2), Math.Min(t1, t2));
                var (shown, _, enabled, why) = ReportButtonState(Controller);
                var reported = Controller.Reported();
                _setOverButtons.IsVisible = shown && !reported;
                _report.IsEnabled = enabled;
                var (status, kind) = Controller.Status();
                _setOverStatus.Text = shown && (reported || why != "") ? status : "";
                _setOverStatus.Foreground = StatusBrush(kind);
                _setOverStatus.IsVisible = _setOverStatus.Text != "";
            }
        }
        finally { _refreshing = false; }
    }

    void WinnerClicked(int team, bool isChecked) => Controller.SetWinner(Index, isChecked ? team : null);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.D1 or Key.D2 or Key.NumPad1 or Key.NumPad2 && Controller.GameNeeded(Index))
        {
            var team = e.Key is Key.D1 or Key.NumPad1 ? 1 : 2;
            WinnerClicked(team, Controller.Report.Games[Index].Winner != team);
        }
        else if (e.Key == Key.Left) Go(-1);
        else if (e.Key == Key.Right) Go(1);
        else if (e.Key == Key.Enter && _setOver.IsVisible && CanReport) ReportSet();
        else
        {
            base.OnKeyDown(e);
            return;
        }
        e.Handled = true;
    }
}

// =====================================================
// EVERY GAME
// =====================================================
/// <summary>Every game of the set, a row each: the teams' characters, who won it and the score once
/// it was played. The game being played is highlighted and games the set won't need are greyed
/// out. 1 and 2 pick the winner of the game being played; Ctrl+Enter reports the set.</summary>
public sealed class GamesSheetPopup : GamesPopupBase
{
    sealed record Row(Border Highlight, TextBlock Label, Dictionary<int, CharacterCombos> Characters, Dictionary<int, WinnerButton> Winners, TextBlock Score);

    readonly Grid _grid = new() { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto,*"), ColumnSpacing = 8, RowSpacing = 2 };
    readonly TextBlock _status = Muted(), _hint = Muted(size: 11);
    readonly Button _report = AccentButton(), _more;
    readonly List<Row> _rows = [];
    readonly Dictionary<int, TextBlock> _teamHeaders = [];

    public GamesSheetPopup(ScoreboardGames controller, ScoreboardLists lists) : base(controller, lists)
    {
        MinWidth = 420;
        var header = new DockPanel();
        DockPanel.SetDock(_status, Avalonia.Controls.Dock.Right);
        _status.Margin = new Thickness(12, 0, 0, 0);
        header.Children.AddRange([_status, Bold(Tr.App("Games"))]);

        _more = new Button { Content = new Icon { Kind = "menu" }, Classes = { "bar" } };
        ToolTip.SetTip(_more, Tr.App("More"));
        _more.Click += (_, _) => Menu().ShowAt(_more);
        _report.Click += (_, _) => ReportSet();
        var footer = new DockPanel();
        DockPanel.SetDock(_more, Avalonia.Controls.Dock.Left);
        DockPanel.SetDock(_report, Avalonia.Controls.Dock.Right);
        _hint.Margin = new Thickness(8, 0);
        footer.Children.AddRange([_more, _report, _hint]);

        Content = new StackPanel
        {
            Spacing = 6,
            Children = { header, _grid, new Border { Height = 1, Background = Resource("HdBorder", Brushes.Gray) }, footer },
        };
        BuildRows();
        Refresh();
    }

    public string StatusText => _status.Text ?? "";
    public bool ShowsReport => _report.IsVisible;
    public string ReportText => _report.Content as string ?? "";
    public bool CanReport => _report.IsVisible && _report.IsEnabled;
    public int RowCount => _rows.Count;
    public string ScoreText(int index) => _rows[index].Score.Text ?? "";
    public bool Highlighted(int index) => _rows[index].Highlight.IsVisible;
    public bool WinnerChecked(int index, int team) => _rows[index].Winners[team].IsChecked;
    public bool RowEnabled(int index) => _rows[index].Label.Opacity > 0.5;

    void BuildRows()
    {
        _grid.Children.Clear();
        _grid.RowDefinitions.Clear();
        _rows.Clear();
        _teamHeaders.Clear();
        var hasCharacters = Controller.HasCharacters;
        var games = Controller.Report.Games.Count;
        for (var r = 0; r <= Math.Max(1, games); r++) _grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        void Place(Control control, int row, int column, int span = 1)
        {
            Grid.SetRow(control, row);
            Grid.SetColumn(control, column);
            Grid.SetColumnSpan(control, span);
            _grid.Children.Add(control);
        }
        var headers = new List<(int, TextBlock, HorizontalAlignment)>
        {
            (0, Muted(Tr.App("Game"), 11), HorizontalAlignment.Left),
            (2, Muted(Tr.App("Winner"), 11), HorizontalAlignment.Center),
        };
        if (hasCharacters)
        {
            _teamHeaders[1] = Muted(size: 11);
            _teamHeaders[2] = Muted(size: 11);
            headers.Add((1, _teamHeaders[1], HorizontalAlignment.Right));
            headers.Add((3, _teamHeaders[2], HorizontalAlignment.Left));
        }
        foreach (var (column, label, align) in headers)
        {
            label.HorizontalAlignment = align;
            Place(label, 0, column);
        }
        if (games == 0)
        {
            var empty = Muted(Tr.App("Set the best of to keep track of games"));
            empty.Margin = new Thickness(6, 8);
            Place(empty, 1, 0, 5);
        }

        var compact = Controller.CharactersPerTeam > 1;
        for (var i = 0; i < games; i++)
        {
            var r = i + 1;
            var index = i;
            // Behind the row's widgets, for the game being played
            var highlight = new Border { Background = Resource("HdAccentSoft", Brushes.Transparent), CornerRadius = new CornerRadius(4) };
            Place(highlight, r, 0, 5);
            var label = Bold(Py.App("G{0}", i + 1));
            label.Margin = new Thickness(6, 4, 0, 4);
            Place(label, r, 0);

            var characters = new Dictionary<int, CharacterCombos>();
            if (hasCharacters)
                foreach (var (team, column, align) in new[] { (1, 1, HorizontalAlignment.Right), (2, 3, HorizontalAlignment.Left) })
                {
                    // Several characters a team: only their icons, so the pop-up doesn't grow as wide as four dropdowns
                    var combos = new CharacterCombos(Controller, Lists, team, vertical: false, compact, align) { VerticalAlignment = VerticalAlignment.Center };
                    combos.SetGame(i);
                    Place(combos, r, column);
                    characters[team] = combos;
                }

            var winners = new Dictionary<int, WinnerButton>();
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2), VerticalAlignment = VerticalAlignment.Center };
            foreach (var team in new[] { 1, 2 })
            {
                var button = new WinnerButton(26) { MinWidth = 72 };
                button.Clicked += () => Controller.SetWinner(index, button.IsChecked ? null : team);
                panel.Children.Add(button);
                winners[team] = button;
            }
            Place(panel, r, 2);

            var score = Muted(size: 13);
            score.HorizontalAlignment = HorizontalAlignment.Right;
            score.Margin = new Thickness(0, 0, 6, 0);
            Place(score, r, 4);
            _rows.Add(new Row(highlight, label, characters, winners, score));
        }
        _hint.Text = hasCharacters ? Tr.App("Click a character to change it") : "";
    }

    protected override void GamesChanged()
    {
        if (_rows.Count != Controller.Report.Games.Count) BuildRows();
        Refresh();
    }

    public override void Refresh()
    {
        var report = Controller.Report;
        var current = report.CurrentGameIndex();
        var decided = Controller.SetDecided() is not null;
        foreach (var (team, label) in _teamHeaders) label.Text = Controller.TeamName(team);

        for (var i = 0; i < _rows.Count && i < report.Games.Count; i++)
        {
            var row = _rows[i];
            var game = report.Games[i];
            var needed = Controller.GameNeeded(i);
            row.Highlight.IsVisible = i == current && !decided;
            row.Label.Opacity = needed ? 1 : 0.45;
            foreach (var combos in row.Characters.Values)
            {
                combos.SetGame(i);
                combos.IsEnabled = needed;
            }
            foreach (var (team, button) in row.Winners)
            {
                // The columns' headers name the teams, which can be too long for the buttons
                button.Set(Tr.App("Won"), game.Winner == team, needed, Controller.TeamColor(team));
                ToolTip.SetTip(button, Py.App("Won by {0}", Controller.TeamName(team)));
            }
            row.Score.Text = report.ScoreAfter(i) is { } after ? $"{after.Team1}–{after.Team2}" : !needed ? Tr.App("Not needed") : "";
        }

        var (text, kind) = Controller.Status();
        _status.Text = Controller.Reporting ? text : "";
        _status.Foreground = StatusBrush(kind);

        var (shown, reportText, enabled, why) = ReportButtonState(Controller);
        _report.IsVisible = shown;
        _report.Content = reportText;
        _report.IsEnabled = enabled;
        ToolTip.SetTip(_report, why == "" ? null : why);
    }

    /// <summary>The More menu: retry, send now, the token check, clearing and resetting.</summary>
    public MenuFlyout Menu()
    {
        var menu = new MenuFlyout();
        var (ok, _) = Controller.CanSend();
        var busy = Controller.Sending();
        void Add(string text, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = Tr.App(text), IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (Controller.CanRetry()) Add("Retry", Controller.RetryLast);
        if (!Controller.LiveUpdates) Add("Send games now", Controller.SendLiveUpdate, ok && !busy);
        Add("Check start.gg token", () => CloseThen(Controller.CheckToken));
        menu.Items.Add(new Separator());
        Add("Clear games", () => CloseThen(Controller.ClearGames), Controller.Report.HasResults());
        Add("Reset set on start.gg...", () => CloseThen(Controller.ResetSet), ok && !busy);
        return menu;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var report = Controller.Report;
        var current = report.CurrentGameIndex();
        if (e.Key is Key.D1 or Key.D2 or Key.NumPad1 or Key.NumPad2 && current < report.Games.Count && Controller.SetDecided() is null)
            Controller.SetWinner(current, e.Key is Key.D1 or Key.NumPad1 ? 1 : 2);
        else if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control) && CanReport) ReportSet();
        else
        {
            base.OnKeyDown(e);
            return;
        }
        e.Handled = true;
    }
}
