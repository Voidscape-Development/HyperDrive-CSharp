using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Dock.Model.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Panels;
using HyperDrive.App.Services;
using HyperDrive.App.Windows;
using HyperDrive.Core.Tournament;
using AppTheme = HyperDrive.App.Theming.Theme;

namespace HyperDrive.App.Views;

/// <summary>
/// The main window (HyperDrive.py): the command bar on top, the panels in a dock layout under it.
/// The bar shows what's loaded (the tournament, the completed sets' auto pull) and has the window's
/// own controls: workspaces, the panels to show, the player database and the menu.
/// </summary>
public partial class MainWindow : Window
{
    readonly AppServices _app;
    /// <summary>Lists tournaments' events (tests swap in a fake).</summary>
    internal TournamentEventLookup EventLookup { get => field ??= new(_app.Root, http: _app.Http, logger: _app.Log); set; }
    readonly DockFactory _factory;
    readonly Workspaces _workspaces;
    readonly HashSet<string> _activities = [];

    public IRootDock Layout { get; private set; } = null!;

    public MainWindow(AppServices app)
    {
        InitializeComponent();
        _app = app;
        _factory = new DockFactory(PanelRegistry.Create(app));
        _workspaces = new Workspaces(app.Settings);
        Controls.WindowPlacement.Remember(this, app.Settings, "main_window");
        // The program starts with one scoreboard (the scoreboard panel makes them)
        app.Scoreboards.SetAmount(1);
        SetLayout(_workspaces.Last);
        Scaled.LayoutTransform = new ScaleTransform(AppTheme.UiScale(app.Settings), AppTheme.UiScale(app.Settings));

        TournamentChip.Click += (_, _) => ShowMenu(TournamentChip, TournamentMenu());
        CompletedSetsPill.Click += (_, _) => ShowMenu(CompletedSetsPill, CompletedSetsMenu());
        WorkspaceButton.Click += (_, _) => ShowMenu(WorkspaceButton, WorkspaceMenu());
        PanelsButton.Click += (_, _) => ShowMenu(PanelsButton, PanelsMenu());
        PlayerDbButton.Click += (_, _) => AppWindows.OpenPlayerDatabase(app, this);
        GameOptions.Click += (_, _) => ShowMenu(GameOptions, GameMenu());
        GameSelect.SelectionChanged += (_, _) =>
        {
            if (_fillingGames || GameSelect.SelectedItem is not GameItem item) return;
            _modsActive = false;
            _ = app.Games.LoadGameAssetsAsync(item.Codename);
        };
        app.Games.GamesLoaded += () => Dispatcher.UIThread.Post(FillGames);
        app.Games.GameLoaded += () => Dispatcher.UIThread.Post(ShowGame);
        FillGames();
        MenuButton.Click += (_, _) => ShowMenu(MenuButton, MainMenu());

        var tdm = app.Tournament;
        tdm.TournamentChanged += () => Dispatcher.UIThread.Post(() => { UpdateBar(); LoadTournamentEvents(); });
        tdm.TournamentDataUpdated += _ => Dispatcher.UIThread.Post(UpdateBar);
        tdm.ActivityStarted += a => Dispatcher.UIThread.Post(() => { _activities.Add(a); UpdateBar(); });
        tdm.ActivityFinished += a => Dispatcher.UIThread.Post(() => { _activities.Remove(a); UpdateBar(); });
        tdm.ShowTournamentError += (url, message, retry) => Dispatcher.UIThread.Post(() => _ = Message(Tr.App("Couldn't load the tournament"), $"{url}\n\n{message}"));
        _workspaces.Changed += UpdateBar;
        AppWindows.State(app).Changed += UpdateBar;
        UpdateBar();
        LoadTournamentEvents();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        _workspaces?.SaveLast(_factory.Describe(Layout));
        base.OnClosing(e);
    }

    void SetLayout(DockNode? node)
    {
        // Panels a saved layout doesn't know (added since) are shown in the first tool dock
        var layout = node is null ? _factory.CreateLayout() : _factory.Build(node);
        _factory.InitLayout(layout);
        if (node is not null)
            foreach (var panel in _factory.Panels.Where(p => !Known(node, p.Id))) _factory.Show(layout, panel);
        Layout = layout;
        Dock.Layout = layout;
    }

    static bool Known(DockNode node, string id) =>
        node.Panels?.Contains(id) == true || node.Children?.Any(c => Known(c, id)) == true || node.Hidden?.Contains(id) == true;

    // =====================================================
    // THE BAR
    // =====================================================
    void UpdateBar()
    {
        var tdm = _app.Tournament;
        var name = (string?)(_app.State.Get("tournamentInfo.tournamentName") as JsonValue);
        TournamentTitle.Text = tdm.Provider is null ? Tr.App("Set tournament") : string.IsNullOrEmpty(name) ? tdm.Provider.Url : name;
        var eventName = (string?)(_app.State.Get("tournamentInfo.eventName") as JsonValue);
        TournamentDetail.Text = tdm.Provider is null ? Tr.App("No tournament loaded") : eventName ?? tdm.Provider.Name;
        TournamentDetail.IsVisible = TournamentDetail.Text != "";
        CompletedSetsPill.IsVisible = tdm.CompletedSetsSupported;
        CompletedSetsDot.Fill = (IBrush?)this.FindResource(AutoPull ? "HdStatusOk" : "HdDisabled");
        Activity.Text = _activities.Count > 0 ? string.Join(", ", _activities) + "…" : "";
        var workspace = _workspaces.Current;
        WorkspaceButtonText.Text = workspace == "" ? Tr.App("Workspace") : workspace;
        var hidden = _factory.Panels.Count - DockFactory.ShownPanels(Layout).Count;
        var state = AppWindows.State(_app);
        MenuBadge.IsVisible = state.NewVersion is not null || state.AssetUpdatesAvailable;
        PanelsButtonText.Text = hidden > 0 ? $"{Tr.App("Widgets")} ({hidden} {Tr.App("hidden")})" : Tr.App("Widgets");
    }

    /// <summary>Shows a panel and brings it forward (the guide's hyperdrive://open links).</summary>
    public void ShowPanel(string id)
    {
        if (_factory.Panels.FirstOrDefault(p => p.Id == id) is not { } panel) return;
        _factory.Show(Layout, panel);
        _factory.SetActiveDockable(panel);
        UpdateBar();
        Activate();
    }

    bool AutoPull => _app.Settings.Get("general.completed_sets_auto_pull", false);

    static void ShowMenu(Control target, MenuFlyout menu) => menu.ShowAt(target);

    static MenuItem Item(string header, Action action, bool? check = null, bool enabled = true)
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

    internal MenuFlyout TournamentMenu()
    {
        var tdm = _app.Tournament;
        var menu = new MenuFlyout();
        menu.Items.Add(Item(Tr.App(tdm.Provider is null ? "Load a tournament..." : "Load a different tournament..."), async () =>
        {
            var url = await InputDialog.Ask(this, Tr.App("Set tournament"), Tr.App("The event's link (start.gg):"),
                _app.Settings.Get<string?>("TOURNAMENT_URL", null) ?? "");
            // A tournament, short link or slug picks one of its events first
            if (TournamentEventLookup.Parse(url) is { Kind: TournamentInput.TournamentKind } parsed) await PickEvent(parsed);
            else if (url is not null) _app.WebActions.LoadTournament(url);
        }));
        if (tdm.Provider is null) return menu;
        menu.Items.Add(Item(Tr.App("Repull entrants"), () => _app.DashboardActions.RepullEntrants()));
        menu.Items.Add(Item(Tr.App("Unload tournament"), () => _app.DashboardActions.UnloadTournament()));
        if (_events is not { } events) return menu;

        // The tournament's events, the loaded one checked. Without them (they couldn't be
        // fetched), the event picker instead, which says why.
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = Tr.App(events.Events is null ? "Loading events..." : "Events in this tournament"), IsEnabled = false });
        if (events.Events is [])
            menu.Items.Add(Item(Tr.App("Select event..."), () => { if (tdm.EventPickerLink() is { } parsed) _ = PickEvent(parsed); }));
        foreach (var e in events.Events ?? [])
        {
            var url = (string?)e["url"];
            var loaded = TournamentEventLookup.IsSameEvent(url, tdm.Provider.Url);
            var item = Item(Core.Json.PyText(e["name"] ?? url ?? ""), () => { if (!loaded && url is not null) _app.WebActions.LoadTournament(url); }, loaded);
            ToolTip.SetTip(item, EventDetails(e));
            menu.Items.Add(item);
        }
        return menu;
    }

    // The loaded tournament's events for its menu: null events while they're fetched, none if they couldn't be
    (string? Slug, List<JsonObject>? Events)? _events;

    /// <summary>Fetches the loaded tournament's events. Another event of the same tournament keeps them.</summary>
    void LoadTournamentEvents()
    {
        if (_app.Tournament.Provider?.Url is not { } url || TournamentEventLookup.ParseLink(url) is not { } parsed)
        {
            _events = null;
            return;
        }
        if (_events is { } current && current.Slug == parsed.Slug && current.Events is not []) return;
        _events = (parsed.Slug, null);
        FetchEvents(parsed).ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            // Not if another tournament was loaded meanwhile
            if (_events?.Slug == parsed.Slug)
                _events = (parsed.Slug, t.IsCompletedSuccessfully ? [.. t.Result["events"]!.AsArray().Select(e => e!.AsObject())] : []);
        }));
    }

    Task<JsonObject> FetchEvents(TournamentInput parsed)
    {
        var lookup = EventLookup;
        return Task.Run(() => lookup.FetchTournamentEvents(parsed));
    }

    static string EventDetails(JsonObject e) => string.Join(" · ", new[] { Core.Json.PyText(e["game"] ?? ""),
        Tr.App("{0} entrants").Replace("{0}", Core.Json.PyText(e["numEntrants"] ?? 0)) }.Where(s => s != ""));

    async Task PickEvent(TournamentInput parsed)
    {
        JsonObject result;
        try { result = await FetchEvents(parsed); }
        catch (TournamentLookupException e)
        {
            await Message(Tr.App("Select an event"), Tr.App(e.Code == TournamentEventLookup.ErrorNoEvents
                ? "This tournament has no events." : "The tournament could not be found. Check the link or slug and try again."));
            return;
        }
        var events = result["events"]!.AsArray().Select(e => e!.AsObject()).ToList();
        var labels = events.Select(e => $"{Core.Json.PyText(e["name"] ?? "")} · {EventDetails(e)}").ToList();
        var selected = Math.Max(0, events.FindIndex(e => TournamentEventLookup.IsSameEvent((string?)e["url"], parsed.EventUrl)));
        if (await InputDialog.Pick(this, Tr.App("Select an event"), Core.Json.PyText(result["tournamentName"] ?? ""), labels, selected) is { } i)
            _app.WebActions.LoadTournament((string)events[i]["url"]!);
    }

    MenuFlyout CompletedSetsMenu()
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Item(Tr.App("Auto pull"), () =>
        {
            _app.Tournament.SetCompletedSetsAutoPull(!AutoPull);
            UpdateBar();
        }, AutoPull));
        menu.Items.Add(Item(Tr.App("Pull Latest Completed Sets from StartGG"), () => _ = _app.Tournament.GetCompletedSets()));
        return menu;
    }

    MenuFlyout WorkspaceMenu()
    {
        var menu = new MenuFlyout();
        var saved = _workspaces.Saved();
        foreach (var name in saved.Keys.Order(StringComparer.OrdinalIgnoreCase))
            menu.Items.Add(Item(name, () => SetLayout(_workspaces.Load(name)), name == _workspaces.Current));
        if (saved.Count > 0) menu.Items.Add(new Separator());
        menu.Items.Add(Item(Tr.App("Save current arrangement..."), async () =>
        {
            var name = await InputDialog.Ask(this, Tr.App("Save workspace"), Tr.App("Name of this arrangement of the widgets:"), _workspaces.Current);
            if (!string.IsNullOrWhiteSpace(name)) _workspaces.Save(name.Trim(), _factory.Describe(Layout));
        }));
        if (saved.Count > 0)
        {
            var delete = new MenuItem { Header = Tr.App("Delete") };
            foreach (var name in saved.Keys.Order(StringComparer.OrdinalIgnoreCase)) delete.Items.Add(Item(name, () => _workspaces.Delete(name)));
            menu.Items.Add(delete);
        }
        menu.Items.Add(Item(Tr.App("Reset to default"), () =>
        {
            _workspaces.Reset();
            SetLayout(null);
        }));
        return menu;
    }

    MenuFlyout PanelsMenu()
    {
        var menu = new MenuFlyout();
        var shown = DockFactory.ShownPanels(Layout);
        foreach (var panel in _factory.Panels)
            menu.Items.Add(Item(panel.Title ?? panel.Id, () =>
            {
                if (shown.Contains(panel.Id)) _factory.CloseDockable(panel);
                else _factory.Show(Layout, panel);
                UpdateBar();
            }, shown.Contains(panel.Id)));
        return menu;
    }

    MenuFlyout MainMenu()
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Item(Tr.App("Guide"), () => AppWindows.OpenGuide(_app, this)));
        menu.Items.Add(Item(Tr.App("Always on top"), () => Topmost = !Topmost, Topmost));
        menu.Items.Add(Item(AppWindows.UpdatesMenuText(_app), () => _ = AppWindows.CheckForUpdates(_app, this)));
        menu.Items.Add(Item(AppWindows.AssetsMenuText(_app), () => AppWindows.OpenAssetDownloader(_app, this)));
        menu.Items.Add(Item(Tr.App("Player database"), () => AppWindows.OpenPlayerDatabase(_app, this)));
        menu.Items.Add(Item(Tr.App("Seed editor"), () => AppWindows.OpenPlayerDatabase(_app, this, 1)));
        menu.Items.Add(Item(Tr.T("layout_themes", "Layout themes"), () => AppWindows.OpenLayoutThemes(_app, this)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Languages("program_language", Tr.App("Program Language"), Tr.App("System language"),
            Tr.App("Program language changed successfully.")));
        menu.Items.Add(Languages("game_asset_language", Tr.App("Game Asset Language"), Tr.App("Same as program language"),
            Tr.App("Game Asset Language changed successfully.")));
        menu.Items.Add(Languages("fg_term_language", Tr.App("Tournament term language"), Tr.App("Same as program language"),
            Tr.App("Tournament term language changed successfully.")));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Tr.App("Report a bug"), () => Browse(AppWindows.ProjectUrl + "/issues")));
        menu.Items.Add(Item(Tr.App("Contribute to the Asset Database"), () => Browse("https://github.com/joaorb64/StreamHelperAssets/")));
        menu.Items.Add(Item(Tr.T("Settings", "Settings"), () => AppWindows.OpenSettings(_app, this)));
        menu.Items.Add(Item(Tr.T("About", "About"), () => AppWindows.OpenAbout(_app, this)));
        return menu;
    }

    /// <summary>A language setting's menu: "default" or one of the program's languages. They're
    /// used once the program restarts, as in Python.</summary>
    MenuItem Languages(string setting, string title, string defaultName, string changed)
    {
        var menu = new MenuItem { Header = title };
        var current = _app.Settings.Get<string?>(setting, null) ?? "default";
        void Set(string code)
        {
            _app.Settings.Set(setting, code);
            _ = Message(title, changed + "\n" + Tr.App("Please restart HyperDrive for the changes to take effect."));
        }
        menu.Items.Add(Item(defaultName, () => Set("default"), current == "default"));
        foreach (var (code, names) in _app.Locale.Languages)
            menu.Items.Add(Item($"{names?[0]} / {names?[1]}", () => Set(code), current == code));
        return menu;
    }

    void Browse(string url)
    {
        AppWindows.OpenUrl(this, url);
        _ = Message(Tr.App("Warning"), Tr.App("A new window has been opened in your default webbrowser."));
    }

    // =====================================================
    // THE GAME
    // =====================================================
    /// <summary>A game in the selector: its name, or nothing for "no game".</summary>
    sealed record GameItem(string? Codename, string Name)
    {
        public override string ToString() => Name;
    }

    bool _fillingGames, _modsActive;

    void FillGames()
    {
        _fillingGames = true;
        GameSelect.ItemsSource = new[] { new GameItem(null, "") }.Concat(_app.Games.Games
            .Select(p => new GameItem(p.Key, (string?)(p.Value?["name"] as JsonValue) ?? p.Key))).ToList();
        _fillingGames = false;
        ShowGame();
    }

    /// <summary>Shows the loaded game (one loaded by the tournament too).</summary>
    void ShowGame()
    {
        var codename = (string?)(_app.Games.SelectedGame["codename"] as JsonValue);
        _fillingGames = true;
        GameSelect.SelectedItem = (GameSelect.ItemsSource as List<GameItem>)?.FirstOrDefault(g => g.Codename == codename && codename is not null);
        _fillingGames = false;
    }

    MenuFlyout GameMenu()
    {
        var menu = new MenuFlyout();
        var codename = (string?)(_app.Games.SelectedGame["codename"] as JsonValue);
        menu.Items.Add(Item(Tr.App("Reload game assets"), () => _ = _app.Games.LoadGameAssetsAsync(codename, _modsActive, modsReloadMode: true),
            enabled: codename is not null));
        if (_app.Games.HasModdedContent)
            menu.Items.Add(Item(Tr.App("Modded content"), () =>
            {
                _modsActive = !_modsActive;
                _ = _app.Games.LoadGameAssetsAsync(codename, _modsActive);
            }, _modsActive));
        menu.Items.Add(Item(AppWindows.AssetsMenuText(_app), () => AppWindows.OpenAssetDownloader(_app, this)));
        return menu;
    }

    Task Message(string title, string text) => InputDialog.Show(this, title, text);
}

/// <summary>Small dialogs: a line of text to type, or a message.</summary>
public static class InputDialog
{
    /// <summary>What was typed, or null when cancelled.</summary>
    public static async Task<string?> Ask(Window owner, string title, string label, string text = "")
    {
        var box = new TextBox { Text = text, MinWidth = 380 };
        string? result = null;
        var dialog = Dialog(title, label, box, () => result = box.Text ?? "", cancel: true);
        box.AttachedToVisualTree += (_, _) => box.Focus();
        await dialog.ShowDialog(owner);
        return result;
    }

    /// <summary>The index of the item picked, or null when cancelled.</summary>
    public static async Task<int?> Pick(Window owner, string title, string label, IReadOnlyList<string> items, int selected = 0)
    {
        var list = new ListBox { ItemsSource = items, SelectedIndex = selected, MinWidth = 380, MaxHeight = 400 };
        int? result = null;
        var dialog = Dialog(title, label, list, () => result = list.SelectedIndex >= 0 ? list.SelectedIndex : null, cancel: true);
        list.DoubleTapped += (_, _) => { result = list.SelectedIndex >= 0 ? list.SelectedIndex : null; dialog.Close(); };
        list.AttachedToVisualTree += (_, _) => list.Focus();
        await dialog.ShowDialog(owner);
        return result;
    }

    public static Task Show(Window owner, string title, string text) => Dialog(title, text, null, null, cancel: false).ShowDialog(owner);

    static Window Dialog(string title, string label, Control? content, Action? ok, bool cancel)
    {
        var window = new Window
        {
            Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, MaxWidth = 560,
        };
        var okButton = new Button { Content = Tr.App("OK"), IsDefault = true, Classes = { "accent" } };
        okButton.Click += (_, _) => { ok?.Invoke(); window.Close(); };
        var buttons = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        if (cancel)
        {
            var cancelButton = new Button { Content = Tr.App("Cancel"), IsCancel = true };
            cancelButton.Click += (_, _) => window.Close();
            buttons.Children.Add(cancelButton);
        }
        buttons.Children.Add(okButton);
        var panel = new StackPanel { Spacing = 12, Margin = new Avalonia.Thickness(16) };
        panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        if (content is not null) panel.Children.Add(content);
        panel.Children.Add(buttons);
        window.Content = panel;
        return window;
    }
}
