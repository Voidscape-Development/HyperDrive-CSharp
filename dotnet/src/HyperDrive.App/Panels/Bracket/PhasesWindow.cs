using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Services;
using HyperDrive.Core.Brackets;
using static HyperDrive.Core.Brackets.Bracket;

namespace HyperDrive.App.Panels;

/// <summary>
/// The phases and players, in a window of their own over the bracket panel (BracketWidget.py's
/// PhasesWindow): they're edited now and then, so they don't take room from the bracket. The
/// Phases tab has the current channel's phase: its name, type, options and seeds, rebuilding it
/// and pairing a Swiss phase's rounds. The Players tab has its player list: the local one, or the
/// start.gg phase group's.
/// </summary>
public sealed class PhasesWindow : Window
{
    public const string ShownSetting = "bracket_phases_window_shown";
    public const string DisplaySettings = "bracket_display_options";

    readonly AppServices _app;
    readonly BracketManager _manager;
    readonly Dictionary<string, PlayerListView> _playerViews = [];
    bool _updating;

    // Phases
    public ListBox PhaseList { get; } = new() { MaxHeight = 130, SelectionMode = SelectionMode.Single };
    public Button NewPhase { get; } = new() { Content = Tr.App("New phase") };
    public Button RemovePhase { get; } = new() { Content = Tr.App("Remove") };
    public TextBox PhaseName { get; } = new();
    public ComboBox PhaseType { get; } = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    public NumericUpDown SeedCount { get; } = Spin(2, 1024);
    public NumericUpDown LosersSeedCount { get; } = Spin(0, 512);
    public CheckBox GrandFinalReset { get; } = new();
    public CheckBox ThirdPlace { get; } = new();
    public NumericUpDown ProgressionsOut { get; } = Spin(0, 512);
    public NumericUpDown SwissRounds { get; } = Spin(1, 99);
    public Button PairNext { get; } = new() { Content = Tr.App("Pair next round") };
    public Button UnpairLast { get; } = new() { Content = Tr.App("Remove last round") };
    public ListBox Seeds { get; } = new() { SelectionMode = SelectionMode.Single, MinHeight = 120 };
    public Button SeedUp { get; } = new() { Content = "▲" };
    public Button SeedDown { get; } = new() { Content = "▼" };
    public Button SeedFromPhases { get; } = new() { Content = Tr.App("Take from phases...") };
    public Button SeedFromList { get; } = new() { Content = Tr.App("Player list order") };
    public Button Rebuild { get; } = new() { Content = Tr.App("Rebuild bracket"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
    public TextBlock ProviderNotice { get; } = new() { TextWrapping = TextWrapping.Wrap, Classes = { "muted" } };
    readonly Grid _options = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10, RowSpacing = 6 };
    readonly Dictionary<Control, TextBlock> _labels = [];
    readonly StackPanel _swissRow;

    // Players
    public TabControl Tabs { get; } = new();
    readonly TextBlock _rosterTitle = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 6), FontWeight = FontWeight.SemiBold };
    readonly ContentControl _roster = new();

    /// <summary>Asks a yes or no question (a dialog; the tests answer it).</summary>
    public Func<string, string, Task<bool>> Confirm { get; set; }

    public PhasesWindow(AppServices app, BracketManager manager)
    {
        (_app, _manager) = (app, manager);
        Title = Tr.App("Phases and players");
        Width = 420;
        Height = 700;
        Controls.WindowPlacement.Remember(this, app.Settings, "bracket_phases_window");
        this[!BackgroundProperty] = this.GetResourceObservable("HdWindow").ToBinding();
        Confirm = Ask;

        foreach (var type in BracketTypes) PhaseType.Items.Add(new ComboBoxItem { Content = BracketPanelView.TypeName(type), Tag = type });
        ToolTip.SetTip(LosersSeedCount, Tr.App("How many of the seeds start on the losers side (e.g. players coming from pools they didn't win). They're the last seeds."));
        ToolTip.SetTip(ProgressionsOut, Tr.App("How many players go on to another phase instead of playing to a champion. Double elimination sends half from each side."));
        ToolTip.SetTip(PairNext, Tr.App("Pairs the next round from the current standings, avoiding rematches. Every set of the last round has to be finished first."));
        ToolTip.SetTip(SeedUp, Tr.App("Move the seed up"));
        ToolTip.SetTip(SeedDown, Tr.App("Move the seed down"));
        ToolTip.SetTip(SeedFromPhases, Tr.App("Seeds this phase with the top players of other phases, spread out so players from the same pool don't meet early"));
        ToolTip.SetTip(SeedFromList, Tr.App("Seeds this phase with the player list, in its order"));
        ToolTip.SetTip(Rebuild, Tr.App("Builds the bracket again from the seeds, clearing its results"));
        ProviderNotice.Text = Tr.App("Loaded from start.gg: results come from start.gg. Changes made here only affect what's shown on stream.");

        _swissRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { SwissRounds, PairNext, UnpairLast } };
        foreach (var (label, field) in new (string, Control)[]
        {
            ("Name", PhaseName), ("Type", PhaseType), ("Players", SeedCount), ("Starting in losers", LosersSeedCount),
            ("Grand final reset", GrandFinalReset), ("3rd place match", ThirdPlace), ("Players going on", ProgressionsOut), ("Swiss rounds", _swissRow),
        })
        {
            var text = new TextBlock { Text = Tr.App(label), VerticalAlignment = VerticalAlignment.Center };
            _labels[field] = text;
            Grid.SetRow(text, _options.RowDefinitions.Count);
            Grid.SetRow(field, _options.RowDefinitions.Count);
            Grid.SetColumn(field, 1);
            _options.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            _options.Children.AddRange([text, field]);
        }

        var phases = new DockPanel { Margin = new Thickness(8) };
        var top = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                PhaseList,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { NewPhase, RemovePhase } },
                _options,
                new TextBlock { Text = Tr.App("Seeds"), FontWeight = FontWeight.Bold },
            },
        };
        var bottom = new StackPanel
        {
            Spacing = 8, Margin = new Thickness(0, 8, 0, 0),
            Children =
            {
                new WrapPanel { ItemSpacing = 6, LineSpacing = 6, Children = { SeedUp, SeedDown, SeedFromPhases, SeedFromList } },
                Rebuild, ProviderNotice,
            },
        };
        DockPanel.SetDock(top, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(bottom, Avalonia.Controls.Dock.Bottom);
        phases.Children.AddRange([top, bottom, Seeds]);

        var players = new DockPanel();
        DockPanel.SetDock(_rosterTitle, Avalonia.Controls.Dock.Top);
        players.Children.AddRange([_rosterTitle, _roster]);
        Tabs.Items.Add(new TabItem { Header = Tr.App("Phases"), Content = phases });
        Tabs.Items.Add(new TabItem { Header = Tr.App("Players"), Content = players });
        Content = Tabs;

        // Picking a phase shows it on the current channel
        PhaseList.SelectionChanged += (_, _) =>
        {
            if (!_updating && PhaseList.SelectedIndex is var i and >= 0 && i < manager.Tournament.Phases.Count)
                manager.Ch.SetPhase(manager.Tournament.Phases[i].Id);
        };
        NewPhase.Click += (_, _) => manager.NewPhase();
        RemovePhase.Click += async (_, _) => await RemoveCurrent();
        void Rename()
        {
            if (!_updating && manager.CurrentPhase is { } phase) manager.RenamePhase(phase, PhaseName.Text ?? "");
        }
        PhaseName.LostFocus += (_, _) => Rename();
        PhaseName.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Rename();
        };
        PhaseType.SelectionChanged += async (_, _) => await StructureChanged();
        LosersSeedCount.ValueChanged += async (_, _) => await StructureChanged();
        GrandFinalReset.IsCheckedChanged += async (_, _) => await StructureChanged();
        ThirdPlace.IsCheckedChanged += async (_, _) => await StructureChanged();
        ProgressionsOut.ValueChanged += async (_, _) => await StructureChanged();
        SeedCount.ValueChanged += async (_, _) =>
        {
            if (_updating || manager.CurrentPhase is not { } phase) return;
            manager.SetSeedCount(phase, (int)(SeedCount.Value ?? 2));
            await RebuildCurrent(ask: true);
        };
        SwissRounds.ValueChanged += (_, _) =>
        {
            if (!_updating && manager.CurrentPhase is { } phase) manager.SetSwissRounds(phase, (int)(SwissRounds.Value ?? 1));
        };
        PairNext.Click += (_, _) => { if (manager.CurrentPhase is { } p) manager.PairNextRound(p); };
        UnpairLast.Click += (_, _) => { if (manager.CurrentPhase is { } p) manager.UnpairLastRound(p); };
        SeedUp.Click += (_, _) => MoveSeed(-1);
        SeedDown.Click += (_, _) => MoveSeed(1);
        SeedFromList.Click += async (_, _) =>
        {
            if (manager.CurrentPhase is not { } phase) return;
            manager.SeedFromPlayerList(phase);
            await RebuildCurrent(ask: true);
        };
        SeedFromPhases.Click += async (_, _) => await TakeFromPhases();
        Rebuild.Click += async (_, _) => await RebuildCurrent(ask: true);

        manager.Updated += Sync;
        manager.Channels.ChannelsChanged += Sync;
        Closed += (_, _) =>
        {
            manager.Updated -= Sync;
            manager.Channels.ChannelsChanged -= Sync;
        };
        Sync();
    }

    static NumericUpDown Spin(int minimum, int maximum) =>
        new() { Minimum = minimum, Maximum = maximum, Increment = 1, FormatString = "0", Width = 120, HorizontalAlignment = HorizontalAlignment.Left };

    // =====================================================
    // SHOWING THE PHASE
    // =====================================================
    /// <summary>Shows the current channel's phase, the phases and its player list.</summary>
    public void Sync()
    {
        var phase = _manager.CurrentPhase;
        _updating = true;
        try
        {
            // The phases, with the channels showing each
            PhaseList.ItemsSource = _manager.Tournament.Phases.Select(p =>
            {
                var text = $"{p.Name} ({BracketPanelView.TypeName(p.Type)})" + (p.ProviderPhaseGroupId is not null ? " · start.gg" : "");
                var channels = _manager.Channels.ChannelsOn(p.Id);
                return channels.Count > 0 ? $"{text}  ◀ {string.Join(", ", channels.Select(BracketPanelView.ChannelLabel))}" : text;
            }).ToList();
            PhaseList.SelectedIndex = _manager.Tournament.Phases.FindIndex(p => p.Id == phase?.Id);
            RemovePhase.IsEnabled = _manager.Tournament.Phases.Count > 1;
            _options.IsEnabled = phase is not null;
            if (phase is null) return;

            var local = BracketManager.IsLocal(phase);
            if (!PhaseName.IsKeyboardFocusWithin) PhaseName.Text = phase.Name;
            PhaseType.SelectedIndex = Math.Max(0, Array.IndexOf(BracketTypes, phase.Type));
            SeedCount.Value = Math.Max(2, phase.SeedSources.Count);
            LosersSeedCount.Maximum = Math.Max(0, phase.SeedSources.Count - 2);
            LosersSeedCount.Value = phase.LosersSeedCount;
            GrandFinalReset.IsChecked = phase.GrandFinalReset;
            ThirdPlace.IsChecked = phase.ThirdPlace;
            ProgressionsOut.Value = phase.ProgressionsOut;
            SwissRounds.Value = Math.Max(1, phase.Bracket?.TotalRounds ?? (phase.SwissRounds > 0 ? phase.SwissRounds : 1));
            var (doubleElim, single, swiss) = (phase.Type == DoubleElimination, phase.Type == SingleElimination, phase.Type == Swiss);
            foreach (var (field, visible) in new (Control, bool)[]
            {
                (LosersSeedCount, doubleElim), (GrandFinalReset, doubleElim), (ThirdPlace, single), (ProgressionsOut, doubleElim || single), (_swissRow, swiss),
            })
                field.IsVisible = _labels[field].IsVisible = visible;
            foreach (var control in new Control[] { PhaseType, SeedCount, LosersSeedCount, GrandFinalReset, ThirdPlace, ProgressionsOut, SwissRounds, Seeds, SeedUp, SeedDown, SeedFromPhases, SeedFromList, Rebuild })
                control.IsEnabled = local;
            PairNext.IsEnabled = local && phase.Bracket is { } b && b.CanPairNextRound();
            UnpairLast.IsEnabled = local && phase.Bracket is { } b2 && b2.PoolRounds().Count > 1;
            ProviderNotice.IsVisible = !local;
            RefreshSeeds(phase);
        }
        finally { _updating = false; }
        ShowRoster(phase);
    }

    /// <summary>A row per seed: its label (1, 2... L1...) and who it is.</summary>
    void RefreshSeeds(BracketPhase phase)
    {
        var selected = Seeds.SelectedIndex;
        var options = _manager.SeedSourceOptions(phase);
        var labels = BracketManager.SeedLabels(phase);
        var rows = new List<Control>();
        for (var i = 0; i < phase.SeedSources.Count; i++)
        {
            var row = i;
            var source = phase.SeedSources[i];
            var combo = new ComboBox { ItemsSource = options, HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 360 };
            combo.SelectedIndex = Math.Max(0, options.FindIndex(o => Core.Json.SameValue(o.Source, source)));
            combo.SelectionChanged += (_, _) =>
            {
                if (!_updating && _manager.CurrentPhase is { } p && combo.SelectedItem is SeedOption option) _manager.SetSeedSource(p, row, option.Source);
            };
            var label = new TextBlock { Text = labels[i], MinWidth = 30, VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" } };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6, Children = { label, combo } };
            Grid.SetColumn(combo, 1);
            rows.Add(grid);
        }
        Seeds.ItemsSource = rows;
        Seeds.SelectedIndex = Math.Min(selected, rows.Count - 1);
    }

    /// <summary>The player list of the current phase: the local one, or its start.gg phase group's.</summary>
    void ShowRoster(BracketPhase? phase)
    {
        var key = BracketManager.RosterKey(phase);
        if (!_playerViews.TryGetValue(key, out var view))
            _playerViews[key] = view = new PlayerListView(_app, _manager.Roster(key), DisplaySettings, standings: false);
        if (_roster.Content != view) _roster.Content = view;
        _rosterTitle.IsVisible = key != BracketManager.Local;
        _rosterTitle.Text = phase is null ? "" : string.Format(Tr.App("{0}: its players, from start.gg"), phase.Name);
    }

    // =====================================================
    // EDITING THE PHASE
    // =====================================================
    async Task StructureChanged()
    {
        if (_updating || _manager.CurrentPhase is not { } phase) return;
        BracketManager.SetStructure(phase, (string)((ComboBoxItem)PhaseType.SelectedItem!).Tag!, (int)(LosersSeedCount.Value ?? 0),
            GrandFinalReset.IsChecked == true, ThirdPlace.IsChecked == true, (int)(ProgressionsOut.Value ?? 0));
        await RebuildCurrent(ask: true);
    }

    /// <summary>Builds the phase's bracket again; with ask, says first that its results will be lost.</summary>
    public async Task RebuildCurrent(bool ask)
    {
        if (_manager.CurrentPhase is not { } phase) return;
        if (ask && BracketManager.HasResults(phase) && !await Confirm(Tr.App("Rebuild bracket"),
                string.Format(Tr.App("This builds {0} again and clears its results. Continue?"), phase.Name)))
        {
            Sync();
            return;
        }
        _manager.Rebuild(phase);
    }

    void MoveSeed(int offset)
    {
        var row = Seeds.SelectedIndex;
        if (_manager.CurrentPhase is not { } phase || row < 0) return;
        if (_manager.MoveSeed(phase, row, offset)) Seeds.SelectedIndex = row + offset;
    }

    async Task RemoveCurrent()
    {
        if (_manager.CurrentPhase is not { } phase) return;
        var text = string.Format(Tr.App("Remove {0}? Its results will be lost."), phase.Name);
        var others = _manager.Channels.ChannelsOn(phase.Id).Where(n => n != _manager.Ch.Name).ToList();
        if (others.Count > 0)
            text += "\n\n" + string.Format(Tr.App("These channels show it too, and will show another phase: {0}"), string.Join(", ", others));
        if (await Confirm(Tr.App("Remove phase"), text)) _manager.RemovePhase(phase.Id);
    }

    /// <summary>Asks which phases the phase takes its players from, how many of each and whether
    /// the ones after the first start in losers.</summary>
    async Task TakeFromPhases()
    {
        if (_manager.CurrentPhase is not { } phase) return;
        var others = _manager.SeedablePhases(phase);
        if (others.Count == 0)
        {
            await Views.InputDialog.Show(this, Tr.App("Take from phases"), Tr.App("Add other phases (e.g. pools) first."));
            return;
        }
        var checks = others.Select(o => (Check: new CheckBox { Content = o.Name, IsChecked = PoolTypes.Contains(o.Type) || o.ProgressionsOut > 0 }, Phase: o)).ToList();
        var perPhase = Spin(1, 256);
        perPhase.Value = 2;
        var losers = new CheckBox { Content = Tr.App("Players after the first place of each phase start in losers"), IsVisible = phase.Type == DoubleElimination };
        var ok = false;
        var dialog = new Window { Title = Tr.App("Take from phases"), SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var okButton = new Button { Content = Tr.App("OK"), IsDefault = true, Classes = { "accent" } };
        okButton.Click += (_, _) => { ok = true; dialog.Close(); };
        var cancel = new Button { Content = Tr.App("Cancel"), IsCancel = true };
        cancel.Click += (_, _) => dialog.Close();
        var content = new StackPanel { Margin = new Thickness(16), Spacing = 8, Children = { new TextBlock { Text = Tr.App("Phases to take players from:") } } };
        content.Children.AddRange(checks.Select(c => (Control)c.Check));
        content.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { new TextBlock { Text = Tr.App("Players from each phase"), VerticalAlignment = VerticalAlignment.Center }, perPhase },
        });
        content.Children.Add(losers);
        content.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, okButton } });
        dialog.Content = content;
        await dialog.ShowDialog(this);
        var chosen = checks.Where(c => c.Check.IsChecked == true).Select(c => c.Phase.Id).ToList();
        if (!ok || chosen.Count == 0) return;
        _manager.SeedFromPhases(phase, chosen, (int)(perPhase.Value ?? 2), losers.IsChecked == true);
        await RebuildCurrent(ask: true);
    }

    async Task<bool> Ask(string title, string text)
    {
        var yes = false;
        var window = new Window
        {
            Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, MaxWidth = 520,
        };
        var ok = new Button { Content = Tr.App("Yes"), IsDefault = true, Classes = { "accent" } };
        ok.Click += (_, _) => { yes = true; window.Close(); };
        var no = new Button { Content = Tr.App("No"), IsCancel = true };
        no.Click += (_, _) => window.Close();
        window.Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 12,
            Children =
            {
                new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, ok } },
            },
        };
        await window.ShowDialog(this);
        return yes;
    }

    /// <summary>The label of a seed row, as shown.</summary>
    public string SeedLabel(int row) => ((TextBlock)((Grid)((List<Control>)Seeds.ItemsSource!)[row]).Children[0]).Text ?? "";

    /// <summary>The seed row's choice, as shown.</summary>
    public ComboBox SeedChoice(int row) => (ComboBox)((Grid)((List<Control>)Seeds.ItemsSource!)[row]).Children[1];
}
