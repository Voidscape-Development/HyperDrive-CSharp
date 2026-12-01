using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using HyperDrive.Core.Brackets;
using HyperDrive.Core.Tournament;
using static HyperDrive.Core.Brackets.BracketFocus;

namespace HyperDrive.App.Panels;

/// <summary>The focus bar's controls (BracketFocusBar.py): they act on the channel of the panel's
/// current tab.</summary>
public partial class BracketFocusBar : UserControl
{
    readonly BracketChannels _channels;
    readonly BracketView _view;
    readonly Dictionary<string, (ToggleButton Button, string Mode)> _segments;
    readonly Dictionary<string, ToggleButton> _sides;
    bool _updating;

    sealed record PlayerChoice(string Label, int? Id)
    {
        public override string ToString() => Label;
    }

    public BracketFocusBar() : this(null!, null!) { }

    public BracketFocusBar(BracketChannels channels, BracketView view)
    {
        InitializeComponent();
        _channels = channels;
        _view = view;
        _segments = new()
        {
            ["all"] = (ModeAll, BracketFocus.ModeAll), ["selected"] = (ModeSelected, ModeSets), ["round"] = (ModeRound, ModeRounds),
            ["side"] = (ModeSide, BracketFocus.ModeSide), ["player"] = (ModePlayer, BracketFocus.ModePlayer),
            ["follow"] = (ModeFollow, BracketFocus.ModeFollow), ["tour"] = (ModeTour, BracketFocus.ModeTour),
        };
        _sides = new() { [BracketFocus.SideWinners] = SideWinners, [BracketFocus.SideLosers] = SideLosers };
        var topTip = Tr.App("Only the sets of players that can still finish in the top N are sent to this channel's layouts");
        ToolTip.SetTip(LimitCheck, topTip);
        ToolTip.SetTip(LimitNumber, topTip);
        ToolTip.SetTip(ProjectedCheck, Tr.App("Sets not played yet show the players projected by seeding, like start.gg's projected bracket"));
        Interval.Minimum = MinInterval;
        Interval.Maximum = MaxInterval;
        Interval.FormatString = "0" + Tr.App(" s");
        if (channels is null) return;
        Interval.Value = channels.Settings.Get("bracket_focus_tour_interval", DefaultInterval);

        LimitCheck.IsCheckedChanged += (_, _) => LimitChanged();
        LimitNumber.ValueChanged += (_, _) => LimitChanged();
        ProjectedCheck.IsCheckedChanged += (_, _) => { if (!_updating) Ch.SetProjected(ProjectedCheck.IsChecked == true); };
        foreach (var (key, (button, _)) in _segments) button.Click += (_, _) => SegmentClicked(key);
        foreach (var (side, button) in _sides) button.Click += (_, _) => { Ch.FocusSide(side); UpdateFocus(); };
        Previous.Click += (_, _) => Ch.MoveRound(-1);
        Next.Click += (_, _) => Ch.MoveRound(1);
        Player.SelectionChanged += (_, _) => PlayerPicked();
        Scoreboard.ValueChanged += (_, _) => { if (!_updating && Ch.Mode == BracketFocus.ModeFollow) Ch.Follow((int)(Scoreboard.Value ?? 1)); };
        Interval.ValueChanged += (_, _) => { if (!_updating && Ch.Mode == BracketFocus.ModeTour) Ch.Tour((int)(Interval.Value ?? DefaultInterval)); };
        ClearSelection.Click += (_, _) => _view.ClearSelection();

        view.SelectionChanged += UpdateSelection;
        view.Unselected += Unselected;
        view.FocusSets += ids => Ch.FocusSets(ids);
        view.FocusRounds += keys => Ch.FocusRounds(keys);
        view.FocusPlayer += player => Ch.FocusPlayer(player);
        UpdateFocus();
    }

    FocusChannel Ch => _channels.CurrentChannel;

    void LimitChanged()
    {
        // The channel's top N
        if (!_updating) Ch.SetLimit(LimitCheck.IsChecked == true ? (int)(LimitNumber.Value ?? 8) : null);
    }

    // =====================================================
    // FOCUS
    // =====================================================
    public void SegmentClicked(string key)
    {
        var channel = Ch;
        var mode = channel.Mode;
        switch (key)
        {
            case "all":
                channel.ShowAll();
                break;
            case "selected":
                FocusSelected();
                break;
            case "round" when mode != ModeRounds:
                // The round already in focus, else the first one
                var focus = channel.Focus ?? [];
                var picked = focus["sets"] is JsonArray { Count: > 0 } || focus["rounds"] is JsonArray { Count: > 0 };
                channel.Set(NextRound(channel.Bracket(), focus, picked ? 0 : 1));
                break;
            case "side" when mode != BracketFocus.ModeSide:
                channel.FocusSide(HasSide(channel.Bracket(), BracketFocus.SideWinners) ? BracketFocus.SideWinners : BracketFocus.SideLosers);
                break;
            case "player" when mode != BracketFocus.ModePlayer:
                // Pick whose run: the segment shows as on once one is picked
                UpdateFocus();
                Settings.IsVisible = Player.IsVisible = true;
                Player.IsDropDownOpen = true;
                return;
            case "follow" when mode != BracketFocus.ModeFollow:
                channel.Follow((int)(Scoreboard.Value ?? 1));
                break;
            case "tour" when mode != BracketFocus.ModeTour:
                channel.Tour((int)(Interval.Value ?? DefaultInterval));
                break;
        }
        // The channel's mode decides which segment is on
        UpdateFocus();
    }

    void FocusSelected() => Ch.FocusSets(_view.SetIds.Where(_view.Selected.Contains), _view.SelectedRounds.Order(StringComparer.Ordinal));

    // Deselecting a set or round in focus takes it out of the focus too, so its highlight here and
    // on the layout goes away
    void Unselected(List<string> sets, List<string> rounds)
    {
        if (WithoutPicks(Ch.Request, sets, rounds) is { } request) Ch.Set(request);
    }

    void PlayerPicked()
    {
        if (_updating) return;
        if ((Player.SelectedItem as PlayerChoice)?.Id is { } player) Ch.FocusPlayer(player);
        else if (Ch.Mode == BracketFocus.ModePlayer) Ch.ShowAll();
        UpdateFocus();
    }

    // =====================================================
    // UPDATING
    // =====================================================
    public void UpdateSelection()
    {
        var count = _view.Selected.Count + _view.SelectedRounds.Count;
        ModeSelected.Content = count > 0 ? string.Format(Tr.App("Selected ({0})"), count) : Tr.App("Selected");
        ModeSelected.IsEnabled = count > 0 || Ch.Mode == ModeSets;
        ClearSelection.IsVisible = count > 0;
    }

    /// <summary>The player list, from the sets sent to the layouts.</summary>
    public void UpdatePlayers()
    {
        var current = Ch.Mode == BracketFocus.ModePlayer ? SeedPerformance.ToInt(Ch.Request["player"]) : null;
        List<PlayerChoice> choices = [new(Tr.App("Player's run..."), null)];
        foreach (var p in _channels.StateOf()["players"] as JsonArray ?? [])
        {
            var name = (string?)p?["name"] ?? "";
            var seed = SeedPerformance.ToInt(p?["seed"]);
            choices.Add(new(seed is > 0 ? $"{seed}. {name}" : name, SeedPerformance.ToInt(p?["id"])));
        }
        _updating = true;
        Player.ItemsSource = choices;
        Player.SelectedIndex = Math.Max(0, current is null ? 0 : choices.FindIndex(c => c.Id == current));
        _updating = false;
    }

    public void UpdateFocus()
    {
        var channel = Ch;
        var request = channel.Request;
        var focus = channel.Focus ?? [];
        var mode = channel.Mode;
        _updating = true;
        foreach (var (button, segmentMode) in _segments.Values) button.IsChecked = mode == segmentMode;
        if (SeedPerformance.ToInt(request["scoreboard"]) is { } scoreboard and > 0) Scoreboard.Value = scoreboard;
        if (SeedPerformance.ToInt(request["interval"]) is { } interval and > 0) Interval.Value = interval;
        ProjectedCheck.IsChecked = channel.Projected;
        LimitCheck.IsChecked = channel.Limit is not null;
        if (channel.Limit is { } limit) LimitNumber.Value = limit;
        _updating = false;
        UpdatePlayers();

        // The sides the bracket has: no losers side in single elimination
        var bracket = channel.Bracket();
        var pool = bracket["type"] is JsonValue t && Core.Brackets.Bracket.PoolTypes.Contains((string?)t);
        LimitCheck.IsEnabled = LimitNumber.IsEnabled = ProjectedCheck.IsEnabled = !pool;
        var hasSide = _sides.Keys.ToDictionary(side => side, side => HasSide(bracket, side));
        ModeSide.IsEnabled = hasSide.Values.Any(h => h) || mode == BracketFocus.ModeSide;
        foreach (var (side, button) in _sides)
        {
            button.IsChecked = mode == BracketFocus.ModeSide && (string?)request["side"] == side;
            button.IsEnabled = hasSide[side] || button.IsChecked == true;
        }

        // Only the setting of the mode in use
        Previous.IsVisible = Next.IsVisible = mode is ModeRounds or BracketFocus.ModeTour;
        ToolTip.SetTip(Previous, Tr.App(mode == BracketFocus.ModeTour ? "Previous step" : "Previous round"));
        ToolTip.SetTip(Next, Tr.App(mode == BracketFocus.ModeTour ? "Next step" : "Next round"));
        Sides.IsVisible = mode == BracketFocus.ModeSide;
        Player.IsVisible = mode == BracketFocus.ModePlayer;
        ScoreboardLabel.IsVisible = Scoreboard.IsVisible = mode == BracketFocus.ModeFollow;
        IntervalLabel.IsVisible = Interval.IsVisible = mode == BracketFocus.ModeTour;
        Settings.IsVisible = mode is not (BracketFocus.ModeAll or ModeSets);

        var sets = focus["sets"] as JsonArray ?? [];
        var label = (string?)focus["label"];
        Status.Text = sets.Count == 0
            ? mode == BracketFocus.ModeFollow
                ? string.Format(Tr.App("Scoreboard {0}'s set isn't in this bracket: showing the whole bracket"), SeedPerformance.ToInt(request["scoreboard"]) ?? 1)
                : Tr.App("Showing the whole bracket")
            : mode == BracketFocus.ModeTour
                ? string.Format(Tr.App("Tour {0}/{1}: {2}"), (SeedPerformance.ToInt(focus["step"]) ?? 0) + 1, SeedPerformance.ToInt(focus["steps"]) ?? 1, label ?? "")
                : string.Format(Tr.App("Showing: {0}"), label is { Length: > 0 } ? label : string.Format(Tr.App("{0} sets"), sets.Count));
        ToolTip.SetTip(StatusPill, Status.Text);

        UpdateSelection();
        _view.SetFocused(sets.Select(s => Core.Json.PyText(s)), (focus["rounds"] as JsonArray ?? []).Select(r => Core.Json.PyText(r)));
    }
}
