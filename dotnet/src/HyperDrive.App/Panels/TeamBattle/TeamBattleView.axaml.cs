using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Panels.Scoreboard;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

public partial class TeamBattleView : UserControl
{
    /// <summary>The player fields the eye button shows or hides.</summary>
    static readonly string[] DisplayKeys = ["show_social", "show_location", "show_characters", "show_pronouns"];

    /// <summary>Colors to pick from, besides typing one.</summary>
    static readonly string[] Swatches = ["#fe3636", "#2e89ff", "#ffb800", "#2ecc40", "#b10dc9", "#ff851b", "#ffffff", "#111111"];

    readonly AppServices _app;
    readonly TeamBattle _battle;
    readonly TeamColumn[] _columns;
    bool _filling;

    public TeamBattleView() : this(null!, null!) { }

    public TeamBattleView(AppServices app, TeamBattle battle)
    {
        InitializeComponent();
        (_app, _battle) = (app, battle);
        _columns = [];
        if (app is null) return;

        ModeCombo.ItemsSource = Enum.GetValues<TeamBattleMode>().Select(m => m.Text()).ToList();
        var playsTip = Tr.App("How many of a team's players play. The others wait on deck until the team picks them; a team is out once this many of its players are eliminated");
        ToolTip.SetTip(PlaysNumber, playsTip);
        ToolTip.SetTip(PlaysLabel, playsTip);
        ToolTip.SetTip(AutoAdvance, Tr.App("When the active player is eliminated, make the team's next player in line active"));
        ToolTip.SetTip(FirstPlayerStarts, Tr.App("After a reset, each team's first player is playing. Off, nobody is until the team picks their player"));
        PhaseBox.ItemsSource = app.Locale.PhaseNameOptions();
        MatchBox.ItemsSource = app.Locale.MatchNameOptions();
        app.Locale.TermsChanged += () => Py.OnUi(() =>
        {
            PhaseBox.ItemsSource = app.Locale.PhaseNameOptions();
            MatchBox.ItemsSource = app.Locale.MatchNameOptions();
        });

        PlayerNumber.ValueChanged += (_, _) => Edit(() => battle.SetPlayersPerTeam((int)(PlayerNumber.Value ?? 0)));
        CharacterNumber.ValueChanged += (_, _) => Edit(() => battle.SetCharacterCount((int)(CharacterNumber.Value ?? 0)));
        LivesNumber.ValueChanged += (_, _) => Edit(() => battle.SetBattleValue((int)(LivesNumber.Value ?? 0)));
        PlaysNumber.ValueChanged += (_, _) => Edit(() => battle.SetPlays((int)(PlaysNumber.Value ?? 1)));
        ModeCombo.SelectionChanged += (_, _) => Edit(() => battle.SwitchBattleMode((TeamBattleMode)Math.Max(ModeCombo.SelectedIndex, 0)));
        AutoAdvance.IsCheckedChanged += (_, _) => Edit(() => battle.AutoAdvance = AutoAdvance.IsChecked == true);
        FirstPlayerStarts.IsCheckedChanged += (_, _) => Edit(() => battle.FirstPlayerStartsOption = FirstPlayerStarts.IsChecked == true);
        ResetValues.Click += (_, _) => battle.ResetAllStocks();
        ResetEverything.Click += (_, _) => battle.ResetEverything();
        foreach (var (box, set) in new (AutoCompleteBox, Action<string>)[] { (PhaseBox, battle.SetPhase), (MatchBox, battle.SetMatch) })
        {
            box.LostFocus += (_, _) => set(box.Text ?? "");
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) set(box.Text ?? "");
            };
            box.SelectionChanged += (_, _) => Edit(() => set(box.Text ?? ""));
        }
        EyeButton.Flyout = PlayerDisplay.Menu(app, null, DisplayKeys, ApplyDisplay);

        _columns = [new TeamColumn(this, 1), new TeamColumn(this, 2)];
        Grid.SetColumn(_columns[1], 2);
        Teams.Children.AddRange(_columns);
        battle.Changed += () => Py.OnUi(Refresh);
        Refresh();
    }

    void Edit(Action fn)
    {
        if (!_filling) fn();
    }

    /// <summary>A team's player cards.</summary>
    public IReadOnlyList<PlayerCard> Cards(int team) => _columns[team - 1].Cards;

    public void Refresh()
    {
        _filling = true;
        try
        {
            PlayerNumber.Value = _battle.PlayersPerTeam;
            CharacterNumber.Value = _battle.CharacterCount;
            LivesNumber.Value = _battle.BattleValue;
            PlaysNumber.Maximum = Math.Max(_battle.PlayersPerTeam, 1);
            PlaysNumber.Value = _battle.PlaysValue;
            ModeCombo.SelectedIndex = (int)_battle.Mode;
            LifeLabel.Text = Tr.App(_battle.Mode.Base() == TeamBattleMode.FirstTo ? "First To" : "Stocks");
            // Plays and First player starts only matter when only some play
            PlaysLabel.IsVisible = PlaysNumber.IsVisible = FirstPlayerStarts.IsVisible = _battle.IsLimited;
            AutoAdvance.IsChecked = _battle.AutoAdvance;
            FirstPlayerStarts.IsChecked = _battle.FirstPlayerStartsOption;
            if (!PhaseBox.IsKeyboardFocusWithin) PhaseBox.Text = _battle.Phase;
            if (!MatchBox.IsKeyboardFocusWithin) MatchBox.Text = _battle.Match;
            foreach (var column in _columns) column.Refresh();
        }
        finally { _filling = false; }
    }

    void ApplyDisplay()
    {
        foreach (var column in _columns)
            foreach (var card in column.Cards) ApplyDisplay(card);
    }

    void ApplyDisplay(PlayerCard card)
    {
        foreach (var key in DisplayKeys) card.SetShown(key, PlayerDisplay.IsShown(_app, null, key));
        card.SetShown("show_name", false);
        card.SetShown("sponsor", _battle.SponsorsShown(card.Battle!.Team));
    }

    /// <summary>A team's column (BattleTeam.ui): color, name, short name, sponsors, score, players.</summary>
    sealed class TeamColumn : DockPanel
    {
        readonly TeamBattleView _view;
        readonly int _team;
        readonly TextBox _name = new() { PlaceholderText = Tr.T("Form", "Team Name"), MinWidth = 140 };
        readonly TextBox _shortName = new() { PlaceholderText = Tr.T("Form", "Short name"), Width = 110 };
        readonly CheckBox _sponsors = new() { Content = Tr.T("Form", "SPONSORS?"), FontSize = 11 };
        readonly NumericUpDown _score = new() { Minimum = 0, Maximum = TeamBattle.MaxValue, Width = 110, FormatString = "0", Increment = 1 };
        readonly Border _swatch = new() { Width = 18, Height = 18, CornerRadius = new CornerRadius(4) };
        readonly StackPanel _players = new() { Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };

        public List<PlayerCard> Cards { get; } = [];

        public TeamColumn(TeamBattleView view, int team)
        {
            (_view, _team) = (view, team);
            var battle = view._battle;
            ToolTip.SetTip(_shortName, Tr.T("Form", "A short name for the layouts with little room, like USCU. Empty, they make one from the team name"));
            var color = new Button { Content = _swatch, Padding = new Thickness(6) };
            ToolTip.SetTip(color, Tr.App("Color"));
            color.Flyout = ColorFlyout();
            void Commit(TextBox box, Action<int, string> set)
            {
                box.LostFocus += (_, _) => view.Edit(() => set(team, box.Text ?? ""));
                box.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Enter) view.Edit(() => set(team, box.Text ?? ""));
                };
            }
            Commit(_name, battle.SetTeamName);
            Commit(_shortName, battle.SetShortName);
            _sponsors.IsCheckedChanged += (_, _) => view.Edit(() => battle.SetSponsorsShown(team, _sponsors.IsChecked == true));
            _score.ValueChanged += (_, _) => view.Edit(() => battle.SetScore(team, (int)(_score.Value ?? 0)));
            ToolTip.SetTip(_score, Tr.App("Score"));

            var header = new WrapPanel { ItemSpacing = 6, LineSpacing = 6, Children = { color, _name, _shortName, _sponsors, _score } };
            DockPanel.SetDock(header, Avalonia.Controls.Dock.Top);
            Children.Add(header);
            Children.Add(_players);
        }

        Flyout ColorFlyout()
        {
            var battle = _view._battle;
            var hex = new TextBox { Width = 110, PlaceholderText = "#rrggbb" };
            var swatches = new WrapPanel { Width = 190, ItemSpacing = 4, LineSpacing = 4 };
            foreach (var color in Swatches)
            {
                var button = new Button { Width = 20, Height = 20, Padding = new Thickness(0), Background = new SolidColorBrush(Color.Parse(color)) };
                button.Click += (_, _) => battle.SetColor(_team, color);
                swatches.Children.Add(button);
            }
            hex.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter && Color.TryParse(hex.Text, out var c)) battle.SetColor(_team, $"#{c.R:x2}{c.G:x2}{c.B:x2}");
            };
            var flyout = new Flyout { Content = new StackPanel { Spacing = 8, Children = { swatches, hex } } };
            flyout.Opened += (_, _) => hex.Text = battle.Color(_team);
            return flyout;
        }

        public void Refresh()
        {
            var battle = _view._battle;
            if (!_name.IsFocused) _name.Text = battle.TeamName(_team);
            if (!_shortName.IsFocused) _shortName.Text = battle.ShortName(_team);
            _sponsors.IsChecked = battle.SponsorsShown(_team);
            _score.Value = battle.Score(_team);
            _swatch.Background = Color.TryParse(battle.Color(_team), out var c) ? new SolidColorBrush(c) : null;

            var players = battle.Players(_team);
            while (Cards.Count > players.Count)
            {
                _players.Children.Remove(Cards[^1]);
                Cards.RemoveAt(Cards.Count - 1);
            }
            while (Cards.Count < players.Count)
            {
                var player = players[Cards.Count];
                var card = new PlayerCard(_view._app, player.Entry, player);
                card.DetailsButton.IsVisible = false;
                card.MoveUpClicked += () => battle.MovePlayer(_team, player, -1);
                card.MoveDownClicked += () => battle.MovePlayer(_team, player, 1);
                // Dragged by its grip to another place, in this team or the other
                card.Dropped += (source, point) => PlayerCard.Drop([.. _view._columns.Select(c => (IReadOnlyList<PlayerCard>)c.Cards)], source, point,
                    (a, b) => battle.SwapPlayers(a.Battle!, b.Battle!));
                Cards.Add(card);
                _players.Children.Add(card);
            }
            foreach (var card in Cards) _view.ApplyDisplay(card);
        }
    }
}
