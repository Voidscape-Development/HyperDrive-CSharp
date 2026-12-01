using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Panels.Scoreboard;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;

namespace HyperDrive.App.Panels;

public partial class PlayerListView : UserControl
{
    /// <summary>Where the eye button keeps its choices (DisplayOptionsButton's key).</summary>
    public const string DisplaySettings = "player_list_display_options";

    readonly AppServices _app;
    readonly PlayerList _list;
    readonly List<SlotView> _slots = [];
    readonly string _displaySettings = DisplaySettings;
    bool _filling;

    public PlayerListView() : this(null!, null!) { }

    /// <param name="displaySettings">Where the eye button keeps its choices.</param>
    /// <param name="standings">With the standings and results buttons (the bracket's lists have neither).</param>
    public PlayerListView(AppServices app, PlayerList list, string displaySettings = DisplaySettings, bool standings = true)
    {
        InitializeComponent();
        (_app, _list, _displaySettings) = (app, list, displaySettings);
        if (app is null) return;
        LoadStandings.IsVisible = ResultsButton.IsVisible = standings;

        ToolTip.SetTip(StartCollapsed, Tr.App("Slots start collapsed to their title when HyperDrive opens. Off: they open as you left them"));
        ToolTip.SetTip(CompactPlayers, Tr.App("Folds every player's details away, keeping their tag, sponsor and characters"));
        ToolTip.SetTip(ExpandAll, Tr.App("Show every slot's players"));
        ToolTip.SetTip(ResultsButton, Tr.App("Text describing the results, e.g. for the alt text of a results image"));
        SlotNumber.ValueChanged += (_, _) => Edit(() => list.SetSlotNumber((int)(SlotNumber.Value ?? 0)));
        PlayerPerTeam.ValueChanged += (_, _) => Edit(() => list.SetPlayersPerTeam((int)(PlayerPerTeam.Value ?? 0)));
        CharNumber.ValueChanged += (_, _) => Edit(() => list.SetCharactersPerPlayer((int)(CharNumber.Value ?? 0)));
        ShowScores.IsCheckedChanged += (_, _) => Edit(() => list.SetScoresVisible(ShowScores.IsChecked == true));
        StartCollapsed.IsCheckedChanged += (_, _) => Edit(() => list.SetStartCollapsed(StartCollapsed.IsChecked == true));
        CompactPlayers.IsCheckedChanged += (_, _) => Edit(() => list.SetCompactPlayers(CompactPlayers.IsChecked == true));
        CollapseAll.Click += (_, _) => list.SetAllCollapsed(true);
        ExpandAll.Click += (_, _) => list.SetAllCollapsed(false);
        LoadStandings.Click += (_, _) => list.LoadStandings();
        ResultsButton.Click += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window owner) _ = new ResultsWindow(app).ShowDialog(owner);
        };
        EyeButton.Flyout = PlayerDisplay.Menu(app, displaySettings, PlayerDisplay.Elements.Select(e => e.Key), ApplyDisplay);
        list.StandingsProgress += progress => Py.OnUi(() =>
        {
            LoadStandingsText.Text = progress is { } p
                ? Tr.App("Loading standings...") + (p.Total > 0 ? $" {p.Done}/{p.Total}" : "") : Tr.App("Load tournament standings");
            Refresh();
        });
        list.Changed += () => Py.OnUi(Refresh);
        app.Tournament.TournamentChanged += () => Py.OnUi(Refresh);
        Refresh();
    }

    void Edit(Action fn)
    {
        if (!_filling) fn();
    }

    public IReadOnlyList<SlotView> Slots => _slots;

    public void Refresh()
    {
        _filling = true;
        try
        {
            SlotNumber.Value = _list.Slots.Count;
            PlayerPerTeam.Value = _list.PlayersPerTeam;
            CharNumber.Value = _list.CharactersPerPlayer;
            ShowScores.IsChecked = _list.ScoresVisible;
            StartCollapsed.IsChecked = _list.StartCollapsed;
            CompactPlayers.IsChecked = _list.CompactPlayers;
            LoadStandings.IsEnabled = _app.Tournament.Provider is not null && !_list.LoadingStandings;
            while (_slots.Count > _list.Slots.Count)
            {
                SlotsPanel.Children.Remove(_slots[^1]);
                _slots.RemoveAt(_slots.Count - 1);
            }
            for (var i = 0; i < _list.Slots.Count; i++)
            {
                if (i < _slots.Count && _slots[i].Slot == _list.Slots[i]) continue;
                var view = new SlotView(this, _list.Slots[i]);
                if (i < _slots.Count)
                {
                    SlotsPanel.Children[i] = view;
                    _slots[i] = view;
                }
                else
                {
                    SlotsPanel.Children.Add(view);
                    _slots.Add(view);
                }
            }
            foreach (var slot in _slots) slot.Refresh();
        }
        finally { _filling = false; }
    }

    void ApplyDisplay()
    {
        foreach (var slot in _slots)
            foreach (var card in slot.Cards) ApplyDisplay(card);
    }

    void ApplyDisplay(PlayerCard card)
    {
        foreach (var (_, key) in PlayerDisplay.Elements) card.SetShown(key, PlayerDisplay.IsShown(_app, _displaySettings, key));
    }

    /// <summary>A slot (PlayerListSlotWidget.py): its title row, still shown (and edited) when
    /// it's collapsed, over its players.</summary>
    public sealed class SlotView : Border
    {
        readonly PlayerListView _view;
        readonly TextBox _name = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
        readonly NumericUpDown _score = new() { Minimum = 0, Maximum = 999999, FormatString = "0", Increment = 1, Width = 130 };
        readonly WrapPanel _players = new() { ItemSpacing = 8, LineSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };

        public SlotView(PlayerListView view, PlayerListSlot slot)
        {
            (_view, Slot) = (view, slot);
            Classes.Add("card");
            CollapseButton = new Button { Classes = { "bar" }, Padding = new Thickness(4) };
            CollapseButton.Click += (_, _) => slot.ToggleCollapsed();
            ToolTip.SetTip(_name, Tr.T("Form", "Team Name"));
            void Commit() => view.Edit(() => slot.SetName(_name.Text ?? ""));
            _name.LostFocus += (_, _) => Commit();
            _name.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) Commit();
            };
            _score.ValueChanged += (_, _) => view.Edit(() => slot.SetScore((int)(_score.Value ?? 0)));
            Score = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { new TextBlock { Text = Tr.App("Score"), VerticalAlignment = VerticalAlignment.Center }, _score },
            };
            var number = new TextBlock
            {
                Text = $"{slot.Index}.", FontWeight = FontWeight.Bold, MinWidth = 26, TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 6, Children = { CollapseButton, number, _name, Score } };
            Grid.SetColumn(number, 1);
            Grid.SetColumn(_name, 2);
            Grid.SetColumn(Score, 3);
            Child = new StackPanel { Children = { header, _players } };
            slot.Changed += () => Py.OnUi(() =>
            {
                view._filling = true;
                try { Refresh(); }
                finally { view._filling = false; }
            });
        }

        public PlayerListSlot Slot { get; }
        public Button CollapseButton { get; }
        public StackPanel Score { get; }
        public TextBox NameBox => _name;
        public bool PlayersShown => _players.IsVisible;
        public List<PlayerCard> Cards { get; } = [];

        public void Refresh()
        {
            if (!_name.IsFocused) _name.Text = Slot.Name;
            // With no team name, the players' tags hint at who is in the slot
            _name.PlaceholderText = Slot.Placeholder;
            _score.Value = Slot.Score;
            Score.IsVisible = _view._list.ScoresVisible;
            _players.IsVisible = !Slot.Collapsed;
            CollapseButton.Content = new Icon { Kind = Slot.Collapsed ? "arrow_right" : "arrow_down" };
            ToolTip.SetTip(CollapseButton, Tr.App(Slot.Collapsed ? "Show players" : "Hide players"));

            var players = Slot.Players;
            while (Cards.Count > players.Count || Cards.Count > 0 && Cards.Where((c, i) => i < players.Count && c.Entry != players[i]).Any())
            {
                _players.Children.Remove(Cards[^1]);
                Cards.RemoveAt(Cards.Count - 1);
            }
            while (Cards.Count < players.Count)
            {
                var player = players[Cards.Count];
                var card = new PlayerCard(_view._app, player) { Width = 340 };
                card.MoveUpClicked += () => Slot.MovePlayer(player, -1);
                card.MoveDownClicked += () => Slot.MovePlayer(player, 1);
                // Dragged by its grip to another place, in this slot or another
                card.Dropped += (source, point) => PlayerCard.Drop([.. _view._slots.Select(s => (IReadOnlyList<PlayerCard>)s.Cards)], source, point,
                    (a, b) => a.Entry!.SwapWith(b.Entry!));
                // Folded as it was last time, or as "compact players" says
                card.SetDetailsShown(_view._list.PlayerDetailsShown(Slot.Index, player.Index));
                card.DetailsButton.Click += (_, _) => _view._list.SavePlayerDetailsShown(Slot.Index, player.Index, card.DetailsShown);
                _view.ApplyDisplay(card);
                Cards.Add(card);
                _players.Children.Add(card);
            }
            foreach (var card in Cards) card.SetDetailsShown(_view._list.PlayerDetailsShown(Slot.Index, card.Entry!.Index));
        }
    }
}
