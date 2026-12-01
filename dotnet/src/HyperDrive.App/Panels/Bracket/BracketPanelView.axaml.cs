using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.App.Views;
using HyperDrive.Core.Brackets;
using static HyperDrive.Core.Brackets.Bracket;

namespace HyperDrive.App.Panels;

/// <summary>
/// The bracket panel's view (BracketWidget.py's): a tab per channel, the channel's phase (its menu
/// shows another one) and where it comes from (loading start.gg's phase groups, in a flyout), the
/// focus bar, and the bracket; the phases are built in the phases and players window.
/// </summary>
public partial class BracketPanelView : UserControl
{
    readonly AppServices _app;
    readonly BracketManager _manager;
    // The channel and phase shown, to keep each channel's view when another tab is picked
    string? _shownChannel, _shownPhase;
    bool _updating;

    /// <summary>A channel's view of the bracket, kept while another channel is shown.</summary>
    sealed record ViewState(string? Phase, double Zoom, Vector Offset, bool AutoFit, List<string> Selected, List<string> Rounds);

    public BracketView View { get; }
    public BracketFocusBar FocusBar { get; }

    public BracketPanelView() : this(null!, null!) { }

    public BracketPanelView(AppServices app, BracketManager manager)
    {
        InitializeComponent();
        _app = app;
        _manager = manager;
        View = new BracketView();
        ViewArea.Children.Insert(0, View);
        if (manager is null)
        {
            FocusBar = new BracketFocusBar();
            return;
        }
        View.PlayerName = manager.PlayerName;
        View.RosterIds = () => manager.RosterIds();
        View.ProgressionTarget = place => manager.CurrentPhase is { } phase ? manager.ProgressionTargets(phase).GetValueOrDefault(place) : null;
        View.MatchNames = app.Locale.MatchNames;
        View.Edited += manager.Edited;
        View.ZoomChanged += UpdateZoomLabel;
        FocusBar = new BracketFocusBar(manager.Channels, View);
        OnStream.Child = FocusBar;

        ChannelTabs.SelectionChanged += (_, _) => ChannelTabPicked();
        AddChannel.Click += (_, _) => _ = NewChannel();
        ToolTip.SetTip(AddChannel, Tr.App("New channel: shows a phase on its own, e.g. on another screen. Right-click a tab to rename or remove it."));
        PhaseButton.Click += (_, _) => PhaseMenu().ShowAt(PhaseButton);
        PhaseSelection.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            manager.SourcePhase = Math.Max(0, PhaseSelection.SelectedIndex);
            manager.SourceGroup = 0;
            UpdateGroups();
        };
        GroupSelection.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            manager.SourceGroup = Math.Max(0, GroupSelection.SelectedIndex);
            UpdateGroups();
        };
        RefreshPhases.Click += (_, _) => _ = app.Tournament.GetTournamentPhases();
        LoadButton.Click += (_, _) =>
        {
            manager.LoadPhaseGroup();
            SourceButton.Flyout?.Hide();
        };
        ToolTip.SetTip(LoadButton, Tr.App("Load the phase group, its players and its sets into the phases, and show it on this channel. Loading it again reloads it."));
        SourceNote.Text = Tr.App("Results come from start.gg. Changes made here only affect what's shown on stream.");
        RefreshSets.Click += (_, _) => manager.RefreshSets();
        AutoUpdate.IsChecked = manager.AutoUpdate;
        AutoUpdate.IsCheckedChanged += (_, _) => { if (!_updating) manager.SetAutoUpdate(AutoUpdate.IsChecked == true); };
        ToolTip.SetTip(AutoUpdate, Tr.App("Update the set results of the loaded phase groups periodically. The interval can be changed in Settings > General."));
        ClearEdits.Click += (_, _) => manager.ClearManualChanges();
        ZoomOut.Click += (_, _) => View.ZoomBy(1 / 1.25);
        ZoomIn.Click += (_, _) => View.ZoomBy(1.25);
        Fit.Click += (_, _) => View.FitInView();

        manager.Updated += Sync;
        manager.SourcesChanged += UpdateSources;
        manager.Channels.ChannelsChanged += () =>
        {
            UpdateTabs();
            Sync();
        };
        manager.Channels.SettingsChanged += _ => Sync();
        manager.Channels.Changed += name => { if (name == manager.Channels.Current) FocusBar.UpdateFocus(); };
        app.Scheduler.Tick += () => Dispatcher.UIThread.Post(UpdateAutoUpdateTimer);
        app.Scheduler.JobStateChanged += name => { if (name == BracketManager.Job) Dispatcher.UIThread.Post(UpdateAutoUpdateTimer); };

        UpdateTabs();
        UpdateSources();
        Sync();
        FollowPhasesWindow();
    }

    // =====================================================
    // PHASES AND PLAYERS WINDOW
    // =====================================================
    /// <summary>The phases and players window, while it's open.</summary>
    public PhasesWindow? PhasesWindow { get; private set; }

    /// <summary>The header's button opens and closes the window; it comes back with the panel if it was open.</summary>
    void FollowPhasesWindow()
    {
        PhasesButton.IsCheckedChanged += (_, _) => SetPhasesWindowShown(PhasesButton.IsChecked == true);
        AttachedToVisualTree += (_, _) =>
        {
            if (_app.Settings.Get(PhasesWindow.ShownSetting, false)) Dispatcher.UIThread.Post(() => SetPhasesWindowShown(true));
        };
        DetachedFromVisualTree += (_, _) =>
        {
            var window = PhasesWindow;
            PhasesWindow = null;
            window?.Close();
        };
    }

    public void SetPhasesWindowShown(bool shown)
    {
        if (shown && PhasesWindow is null && TopLevel.GetTopLevel(this) is Window owner)
        {
            var window = PhasesWindow = new PhasesWindow(_app, _manager);
            window.Closed += (_, _) =>
            {
                // Closed by the user, not with the panel
                if (PhasesWindow != window) return;
                PhasesWindow = null;
                SetPhasesWindowShown(false);
            };
            window.Show(owner);
        }
        else if (!shown && PhasesWindow is { } open)
        {
            PhasesWindow = null;
            open.Close();
        }
        PhasesButton.IsChecked = PhasesWindow is not null;
        if (_app.Settings.Get(PhasesWindow.ShownSetting, false) != (PhasesWindow is not null))
            _app.Settings.Set(PhasesWindow.ShownSetting, PhasesWindow is not null);
    }

    FocusChannel Ch => _manager.Ch;

    public static string TypeName(string type) => type switch
    {
        DoubleElimination => Tr.App("Double Elimination"),
        SingleElimination => Tr.App("Single Elimination"),
        RoundRobin => Tr.App("Round Robin"),
        Swiss => Tr.App("Swiss"),
        _ => type,
    };

    /// <summary>A channel's name as shown: the main channel is "Main" (translated), while its key
    /// and ?channel= value stay "main".</summary>
    public static string ChannelLabel(string name) => name == BracketFocus.MainChannel ? Tr.App("Main") : name;

    // =====================================================
    // SHOWING THE CHANNEL
    // =====================================================
    /// <summary>Shows what changed: another channel or phase, a new bracket, or new results.</summary>
    public void Sync()
    {
        var channel = Ch;
        var phase = _manager.CurrentPhase;
        View.ExportLimit = channel.Limit;
        if (channel.Name != _shownChannel || phase?.Id != _shownPhase) ShowChannel();
        else if (View.Bracket != phase?.Bracket) View.SetBracket(phase?.Bracket, fit: false);
        else View.Refresh();
        UpdateHeader();
        UpdateOverlays();
        UpdateStandings();
        FocusBar.UpdateFocus();
    }

    /// <summary>Shows the current channel: its phase, its top N and its view (zoom, scroll and
    /// selection, as it was left).</summary>
    void ShowChannel()
    {
        if (_shownChannel is not null && _manager.Channels.Channel(_shownChannel) is { } old && old.Name == _shownChannel && old.Phase == _shownPhase)
            old.ViewState = new ViewState(old.Phase, View.Zoom, View.Offset, View.AutoFit, [.. View.Selected], [.. View.SelectedRounds]);
        var channel = Ch;
        var phase = _manager.CurrentPhase;
        (_shownChannel, _shownPhase) = (channel.Name, phase?.Id);
        var state = channel.ViewState is ViewState s && s.Phase == channel.Phase ? s : null;
        View.SetBracket(phase?.Bracket, fit: state is null || state.AutoFit);
        if (state is not null && !state.AutoFit) View.SetView(state.Zoom, state.Offset);
        View.SetSelection(state?.Selected, state?.Rounds);
    }

    void UpdateZoomLabel() => ZoomLabel.Text = $"{Math.Round(View.Zoom * 100).ToString(CultureInfo.InvariantCulture)}%";

    void UpdateHeader()
    {
        var phase = _manager.CurrentPhase;
        PhaseName.Text = phase?.Name ?? Tr.App("No phase");
        PhaseTypeText.Text = phase is null ? "" : TypeName(phase.Type);
        PhaseType.IsVisible = phase is not null;

        // Where the channel's phase comes from
        const string source = "start.gg";
        var loaded = _manager.ProviderPhases();
        var detail = _app.Tournament.Provider is null ? Tr.App("No tournament loaded")
            : phase?.ProviderPhaseGroupId is not null ? phase.Name
            : loaded.Count > 0 ? string.Format(Tr.App("{0} loaded"), loaded.Count)
            : Tr.App("Load a bracket");
        SourceText.Text = $"{source} · {detail}";
        SourceTitle.Text = string.Format(Tr.App("Load from {0}"), source);
        SourceDot[!Avalonia.Controls.Shapes.Shape.FillProperty] = this.GetResourceObservable(loaded.Count > 0 ? "HdAccent" : "HdMuted").ToBinding();
    }

    void UpdateOverlays()
    {
        var bracket = _manager.CurrentPhase?.Bracket;
        EditsNotice.IsVisible = bracket is not null && bracket.HasOverrides();
        // Updating the sets, once a start.gg phase group is loaded
        UpdateBar.IsVisible = _manager.ProviderPhases().Count > 0;
        RefreshSets.IsEnabled = _manager.Fetching == 0;
        _updating = true;
        AutoUpdate.IsChecked = _manager.AutoUpdate;
        _updating = false;
        UpdateAutoUpdateTimer();
        UpdateZoomLabel();
    }

    void UpdateAutoUpdateTimer()
    {
        var scheduler = _app.Scheduler;
        var enabled = scheduler.HasJob(BracketManager.Job) && scheduler.IsEnabled(BracketManager.Job);
        AutoUpdateTimer.IsVisible = enabled;
        if (!enabled) return;
        if (_manager.ProviderPhases().Count == 0) AutoUpdateTimer.Text = Tr.App("Waiting for a loaded bracket");
        else if (scheduler.IsRunning(BracketManager.Job)) AutoUpdateTimer.Text = Tr.App("Updating...");
        else if (scheduler.RemainingMs(BracketManager.Job) is { } remaining)
            AutoUpdateTimer.Text = string.Format(Tr.App("Next update in {0}s"), Math.Round(remaining / 1000.0).ToString(CultureInfo.InvariantCulture));
    }

    void UpdateStandings()
    {
        var bracket = _manager.CurrentPhase?.Bracket;
        Standings.IsVisible = bracket is not null && bracket.IsPool();
        StandingsGrid.Children.Clear();
        StandingsGrid.RowDefinitions.Clear();
        StandingsGrid.ColumnDefinitions.Clear();
        if (!Standings.IsVisible) return;
        List<(string Key, string Label)> columns =
        [
            ("rank", Tr.App("Rank")), ("seed", Tr.App("Seed")), ("playerName", Tr.App("Name")), ("wins", Tr.App("W")),
            ("losses", Tr.App("L")), ("draws", Tr.App("D")), ("points", Tr.App("Points")), ("games", Tr.App("Games")),
            ("gameDiff", Tr.App("Game diff.")),
        ];
        if (bracket!.Type == Swiss) columns.Add(("buchholz", Tr.App("Buchholz")));
        foreach (var (key, _) in columns)
            StandingsGrid.ColumnDefinitions.Add(new ColumnDefinition(key == "playerName" ? new GridLength(1, GridUnitType.Star) : GridLength.Auto));
        var rows = bracket.GetStandings();
        void Cell(string text, int row, int column, bool header = false)
        {
            var cell = new TextBlock
            {
                Text = text, Margin = new Thickness(8, 3), FontWeight = header ? FontWeight.Bold : FontWeight.Normal,
                HorizontalAlignment = columns[column].Key == "playerName" ? HorizontalAlignment.Left : HorizontalAlignment.Center,
            };
            if (header) cell.Classes.Add("muted");
            Grid.SetRow(cell, row);
            Grid.SetColumn(cell, column);
            StandingsGrid.Children.Add(cell);
        }
        for (var r = 0; r <= rows.Count; r++) StandingsGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var c = 0; c < columns.Count; c++) Cell(columns[c].Label, 0, c, header: true);
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            var data = row.ToJson();
            for (var c = 0; c < columns.Count; c++)
                Cell(columns[c].Key switch
                {
                    "games" => $"{row.GameWins}-{row.GameLosses}",
                    "gameDiff" => row.GameDiff.ToString("+0;-0;+0", CultureInfo.InvariantCulture),
                    "playerName" => _manager.PlayerName(row.PlayerId),
                    "seed" => bracket.SeedOf(row.PlayerId).ToString(CultureInfo.InvariantCulture),
                    var key => data[key] is { } value ? Core.Json.PyText(value) : "",
                }, r + 1, c);
        }
    }

    // =====================================================
    // CHANNELS
    // =====================================================
    // A tab each. The panel shows the current channel's phase, its top N and its view.
    void UpdateTabs()
    {
        _updating = true;
        var items = new List<TabStripItem>();
        foreach (var name in _manager.Channels.Names)
        {
            var item = new TabStripItem { Content = ChannelLabel(name), Tag = name };
            ToolTip.SetTip(item, name != BracketFocus.MainChannel
                ? string.Format(Tr.App("Layouts show this channel with ?channel={0} in their URL"), name)
                : Tr.App("Layouts without ?channel= in their URL show this channel"));
            item.ContextFlyout = ChannelMenu(name);
            item.DoubleTapped += (_, _) => _ = RenameChannel();
            items.Add(item);
        }
        ChannelTabs.ItemsSource = items;
        ChannelTabs.SelectedIndex = _manager.Channels.Names.ToList().IndexOf(_manager.Channels.Current);
        _updating = false;
    }

    void ChannelTabPicked()
    {
        if (_updating || (ChannelTabs.SelectedItem as TabStripItem)?.Tag is not string name) return;
        _manager.Channels.SetCurrent(name);
    }

    MenuFlyout ChannelMenu(string name)
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) => _manager.Channels.SetCurrent(name);
        menu.Items.Add(Item(Tr.App("New channel..."), () => _ = NewChannel()));
        menu.Items.Add(Item(Tr.App("Rename channel..."), () => _ = RenameChannel(), enabled: name != BracketFocus.MainChannel));
        menu.Items.Add(Item(Tr.App("Remove channel"), () => _ = RemoveChannel(), enabled: name != BracketFocus.MainChannel));
        return menu;
    }

    static MenuItem Item(string header, Action action, bool enabled = true, bool? check = null)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        if (check is { } c)
        {
            item.ToggleType = MenuItemToggleType.CheckBox;
            item.IsChecked = c;
        }
        item.Click += (_, _) => action();
        return item;
    }

    Window? Owner => TopLevel.GetTopLevel(this) as Window;

    async Task<string?> AskName(string title, string text = "")
    {
        if (Owner is not { } owner) return null;
        var name = await InputDialog.Ask(owner, title, Tr.App("Name (layouts show it with ?channel=<name> in their URL):"), text);
        return name is null ? null : BracketFocus.NormalizeChannelName(name);
    }

    async Task NameTaken(string name)
    {
        if (Owner is { } owner) await InputDialog.Show(owner, Tr.App("Channel"), string.Format(Tr.App("There's already a channel named \"{0}\"."), name));
    }

    async Task NewChannel()
    {
        var name = await AskName(Tr.App("New channel"));
        if (!string.IsNullOrEmpty(name) && _manager.Channels.AddChannel(name) is null) await NameTaken(name);
    }

    async Task RenameChannel()
    {
        var old = _manager.Channels.Current;
        if (old == BracketFocus.MainChannel) return;
        var name = await AskName(Tr.App("Rename channel"), old);
        if (!string.IsNullOrEmpty(name) && name != old && _manager.Channels.RenameChannel(old, name) is null) await NameTaken(name);
    }

    async Task RemoveChannel()
    {
        var name = _manager.Channels.Current;
        if (name == BracketFocus.MainChannel) return;
        if (await Confirm(Tr.App("Remove channel"), string.Format(Tr.App("Remove the channel \"{0}\"? Layouts showing it will show nothing."), name)))
            _manager.Channels.RemoveChannel(name);
    }

    async Task<bool> Confirm(string title, string text)
    {
        if (Owner is not { } owner) return false;
        var yes = false;
        var window = new Window
        {
            Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, MaxWidth = 560,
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
        await window.ShowDialog(owner);
        return yes;
    }

    // =====================================================
    // PHASES
    // =====================================================
    MenuFlyout PhaseMenu()
    {
        var menu = new MenuFlyout();
        foreach (var phase in _manager.Tournament.Phases)
        {
            var text = $"{phase.Name} ({TypeName(phase.Type)})" + (phase.ProviderPhaseGroupId is not null ? " · start.gg" : "");
            var id = phase.Id;
            menu.Items.Add(Item(text, () => Ch.SetPhase(id), check: phase.Id == Ch.Phase));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Tr.App("New phase"), () => _manager.NewPhase()));
        if (_manager.CurrentPhase is { } current)
            menu.Items.Add(Item(Tr.App("Remove phase"), () => _ = RemovePhase(current), enabled: _manager.Tournament.Phases.Count > 1));
        return menu;
    }

    async Task RemovePhase(BracketPhase phase)
    {
        var text = string.Format(Tr.App("Remove {0}? Its results will be lost."), phase.Name);
        var others = _manager.Channels.ChannelsOn(phase.Id).Where(n => n != Ch.Name).ToList();
        if (others.Count > 0)
            text += "\n\n" + string.Format(Tr.App("These channels show it too, and will show another phase: {0}"), string.Join(", ", others));
        if (await Confirm(Tr.App("Remove phase"), text)) _manager.RemovePhase(phase.Id);
    }

    // =====================================================
    // LOADING FROM START.GG
    // =====================================================
    void UpdateSources()
    {
        _updating = true;
        PhaseSelection.ItemsSource = new[] { "" }.Concat(_manager.Sources.Select(p => (string?)p?["name"] ?? "")).ToList();
        PhaseSelection.SelectedIndex = _manager.SourcePhase;
        _updating = false;
        UpdateGroups();
        UpdateHeader();
    }

    void UpdateGroups()
    {
        _updating = true;
        var groups = _manager.SourceGroups();
        GroupSelection.ItemsSource = groups.Select(g => new ComboBoxItem { Content = (string?)g["name"] ?? "", IsEnabled = _manager.CanLoad(g) }).ToList();
        GroupSelection.SelectedIndex = groups.Count > 0 ? Math.Min(_manager.SourceGroup, groups.Count - 1) : -1;
        LoadButton.IsEnabled = _manager.SourceGroup < groups.Count && _manager.CanLoad(groups[_manager.SourceGroup]);
        _updating = false;
    }
}
