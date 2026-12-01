using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using HyperDrive.Core;
using HyperDrive.Core.Assets;
using Microsoft.Extensions.Logging;

using DockSide = Avalonia.Controls.Dock;

namespace HyperDrive.App.Windows;

/// <summary>
/// The asset downloader (AssetDownloaderWindow.py): the games of the asset catalog on the left, the
/// selected game's packs on the right to pick and download, update or remove, and the downloads at
/// the bottom. Downloads go on when it's closed. Without the catalog (no connection), it shows what's
/// installed.
/// </summary>
public sealed class AssetDownloaderWindow : Window
{
    public const string FilterAll = "all", FilterInstalled = "installed", FilterUpdates = "updates";

    readonly AppServices _app;
    public AssetDownloader Downloader { get; }
    public JsonObject Catalog { get; private set; } = [];
    public JsonObject InstalledGames { get; private set; } = [];
    public bool Offline { get; private set; } = true;
    public List<(string Game, string Pack)> Updates { get; private set; } = [];
    public Dictionary<string, HashSet<string>> Selection { get; private set; } = [];
    public string? CurrentGame { get; private set; }
    public string FilterMode { get; private set; } = FilterAll;
    public Dictionary<string, ListBoxItem> GameItems { get; } = [];
    public Dictionary<string, PackRow> PackRows { get; } = [];
    readonly Dictionary<string, GameRow> _gameRows = [];
    readonly List<(ListBoxItem Header, List<string> Games)> _sections = [];
    readonly Dictionary<string, Bitmap> _logos = [];
    bool _selecting;

    // Readable as text on the window, in dark and light themes
    internal readonly IBrush Ok, Warn, Info;
    internal IBrush? MutedBrush => this.FindResource("HdMuted") as IBrush;

    public TextBox Search { get; }
    public Dictionary<string, ToggleButton> FilterButtons { get; } = [];
    public Button RefreshButton { get; }
    public Button ReviewButton { get; }
    public Border Banner { get; }
    readonly TextBlock _bannerTitle, _bannerBody;
    readonly Button _retryButton;
    public ListBox GameList { get; }
    readonly Control _header;
    readonly Image _headerLogo;
    readonly TextBlock _headerTitle, _headerMeta;
    readonly Button _openFolderButton;
    readonly Border _baseBanner;
    readonly TextBlock _baseTitle, _baseBody;
    readonly ScrollViewer _packScroll;
    public TextBlock EmptyLabel { get; }
    public TextBlock SelectionLabel { get; }
    readonly TextBlock _freeLabel;
    readonly Button _clearButton;
    public Button DownloadButton { get; }
    public DownloadsPanel Downloads { get; }

    public AssetDownloaderWindow(AppServices app, AssetDownloader downloader)
    {
        _app = app;
        Downloader = downloader;
        Title = Tr.App("Download assets");
        Width = 1240;
        Height = 780;
        MinWidth = 960;
        MinHeight = 560;
        this[!BackgroundProperty] = this.GetResourceObservable("HdWindow").ToBinding();
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://HyperDrive.App/Assets/icon.ico")));
        var dark = Application.Current?.ActualThemeVariant != ThemeVariant.Light;
        (Ok, Warn, Info) = (Brush.Parse(dark ? "#4cc38a" : "#15803d"), Brush.Parse(dark ? "#f0b44c" : "#b45309"), Brush.Parse(dark ? "#7aa2ff" : "#1d4ed8"));

        // Search, filters and updates
        Search = new TextBox { MinWidth = 340 };
        AutomationName(Search, Tr.App("Search games and packs"));
        Search.TextChanged += (_, _) => ApplyFilter();
        var top = new DockPanel { LastChildFill = false };
        var left = Row(12, Search);
        foreach (var mode in new[] { FilterAll, FilterInstalled, FilterUpdates })
        {
            var button = new ToggleButton { IsChecked = mode == FilterAll };
            button.Click += (_, _) => SetFilter(mode);
            FilterButtons[mode] = button;
            left.Children.Add(button);
        }
        RefreshButton = new Button { Content = new Icon { Kind = "refresh" } };
        ToolTip.SetTip(RefreshButton, Tr.App("Check for new packs and updates"));
        AutomationName(RefreshButton, Tr.App("Check for new packs and updates"));
        RefreshButton.Click += (_, _) => _ = Downloader.LoadCatalog(force: true);
        ReviewButton = new Button();
        ReviewButton.Click += async (_, _) => await ReviewUpdates();
        var right = Row(12, RefreshButton, ReviewButton);
        DockPanel.SetDock(right, DockSide.Right);
        top.Children.AddRange([right, left]);
        var topBar = Lined(new Border { Padding = new Thickness(20, 12), Child = top }, new Thickness(0, 0, 0, 1));

        // Loading and connection problems
        _bannerTitle = Label("", bold: true);
        _bannerBody = Muted(Label("", wrap: true));
        _retryButton = new Button { Content = Tr.App("Try again") };
        _retryButton.Click += (_, _) => _ = Downloader.LoadCatalog(force: true);
        var bannerLayout = new DockPanel();
        DockPanel.SetDock(_retryButton, DockSide.Right);
        bannerLayout.Children.AddRange([_retryButton, Column(2, _bannerTitle, _bannerBody)]);
        Banner = Themed(new Border { Padding = new Thickness(20, 10), Child = bannerLayout, BorderThickness = new Thickness(0, 0, 0, 2) }, Border.BackgroundProperty, "HdSurface");

        // Games
        GameList = new ListBox { Width = 300, ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel()), BorderThickness = new Thickness(0, 0, 1, 0) };
        Themed(GameList, BackgroundProperty, "HdSurface");
        Themed(GameList, BorderBrushProperty, "HdBorder");
        AutomationName(GameList, Tr.App("Games"));
        SoftSelection(GameList);
        GameList.SelectionChanged += (_, _) =>
        {
            if (!_selecting && GameList.SelectedItem is ListBoxItem { Tag: string game }) ShowGame(game);
        };

        // The selected game's packs
        _headerLogo = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(8, 6) };
        _headerTitle = Label("", scale: 1.45, bold: true);
        _headerMeta = Muted(Label(""));
        _openFolderButton = new Button { Content = Tr.App("Open folder"), VerticalAlignment = VerticalAlignment.Center };
        _openFolderButton.Click += (_, _) => OpenFolder(CurrentGame);
        var header = new DockPanel { Margin = new Thickness(24, 18, 24, 14) };
        DockPanel.SetDock(_openFolderButton, DockSide.Right);
        var headerTile = LogoTile(112, 48, _headerLogo);
        headerTile.Margin = new Thickness(0, 0, 16, 0);
        DockPanel.SetDock(headerTile, DockSide.Left);
        var headerText = Column(4, _headerTitle, _headerMeta);
        headerText.VerticalAlignment = VerticalAlignment.Center;
        header.Children.AddRange([_openFolderButton, headerTile, headerText]);
        _header = header;

        _baseTitle = Label("", Info, bold: true);
        _baseBody = Muted(Label("", wrap: true));
        _baseBanner = Lined(new Border
        {
            Padding = new Thickness(16, 12), Margin = new Thickness(24, 0, 24, 14), CornerRadius = new CornerRadius(8),
            Child = Column(4, _baseTitle, _baseBody),
        }, new Thickness(1));
        Themed(_baseBanner, Border.BackgroundProperty, "HdSurface");

        _packScroll = new ScrollViewer();
        EmptyLabel = Muted(new TextBlock { TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center });
        var packs = Lined(new Border { Child = new Panel { Children = { _packScroll, EmptyLabel } } }, new Thickness(0, 1, 0, 0));

        // What's selected, and the button to download it
        SelectionLabel = Label("", bold: true);
        _freeLabel = Muted(Label("", scale: 0.9));
        _clearButton = new Button { Content = Tr.App("Clear") };
        _clearButton.Click += (_, _) => ClearSelection();
        DownloadButton = new Button { Classes = { "accent" }, IsDefault = true };
        DownloadButton.Click += (_, _) => DownloadSelected();
        var bar = new DockPanel();
        var barButtons = Row(12, _clearButton, DownloadButton);
        DockPanel.SetDock(barButtons, DockSide.Right);
        bar.Children.AddRange([barButtons, Column(2, SelectionLabel, _freeLabel)]);
        var selectionBar = Lined(new Border { Padding = new Thickness(24, 12), Child = bar }, new Thickness(0, 1, 0, 0));
        Themed(selectionBar, Border.BackgroundProperty, "HdSurface");

        var packSide = new DockPanel();
        DockPanel.SetDock(_header, DockSide.Top);
        DockPanel.SetDock(_baseBanner, DockSide.Top);
        DockPanel.SetDock(selectionBar, DockSide.Bottom);
        packSide.Children.AddRange([_header, _baseBanner, selectionBar, packs]);
        var body = new DockPanel();
        DockPanel.SetDock(GameList, DockSide.Left);
        body.Children.AddRange([GameList, packSide]);

        Downloads = new DownloadsPanel(this);
        var root = new DockPanel();
        DockPanel.SetDock(topBar, DockSide.Top);
        DockPanel.SetDock(Banner, DockSide.Top);
        DockPanel.SetDock(Downloads, DockSide.Bottom);
        root.Children.AddRange([topBar, Banner, Downloads, body]);
        Content = root;

        void CatalogChanged() => Dispatcher.UIThread.Post(RefreshAll);
        void JobsChanged() => Dispatcher.UIThread.Post(OnJobsChanged);
        void JobProgress(DownloadJob job) => Dispatcher.UIThread.Post(() => OnJobProgress(job));
        Downloader.CatalogChanged += CatalogChanged;
        Downloader.JobsChanged += JobsChanged;
        Downloader.JobProgress += JobProgress;
        _app.Games.GamesLoaded += CatalogChanged;
        Closed += (_, _) =>
        {
            Downloader.CatalogChanged -= CatalogChanged;
            Downloader.JobsChanged -= JobsChanged;
            Downloader.JobProgress -= JobProgress;
            _app.Games.GamesLoaded -= CatalogChanged;
        };
        RefreshAll();
        Opened += (_, _) => Search.Focus();
    }

    // =====================================================
    // HELPERS
    // =====================================================
    /// <summary>Python's "{0} of {1}".format(...).</summary>
    internal static string F(string text, params object[] args)
    {
        for (var i = 0; i < args.Length; i++) text = text.Replace("{" + i + "}", Convert.ToString(args[i], CultureInfo.CurrentCulture));
        return text;
    }

    internal static TextBlock Label(string text, IBrush? color = null, double scale = 1, bool bold = false, bool wrap = false, bool elide = false)
    {
        var label = new TextBlock
        {
            Text = text, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = elide ? TextTrimming.CharacterEllipsis : TextTrimming.None,
        };
        if (scale != 1) label.FontSize = 14 * scale;
        if (color is not null) label.Foreground = color;
        return label;
    }

    internal static T Themed<T>(T element, AvaloniaProperty property, string key) where T : StyledElement
    {
        element.Bind(property, element.GetResourceObservable(key));
        return element;
    }

    internal static TextBlock Muted(TextBlock label) => Themed(label, TextBlock.ForegroundProperty, "HdMuted");

    internal static Border Lined(Border border, Thickness thickness)
    {
        border.BorderThickness = thickness;
        return Themed(border, Border.BorderBrushProperty, "HdBorder");
    }

    internal static StackPanel Row(double spacing, params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        row.Children.AddRange(children);
        return row;
    }

    internal static StackPanel Column(double spacing, params Control[] children)
    {
        var column = new StackPanel { Spacing = spacing };
        column.Children.AddRange(children);
        return column;
    }

    internal static Border LogoTile(double width, double height, Image image) =>
        Themed(new Border { Width = width, Height = height, CornerRadius = new CornerRadius(6), Child = image }, Border.BackgroundProperty, "HdWindow");

    internal static Border Pill(string text)
    {
        var pill = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 1), Child = Label(text, scale: 0.85), VerticalAlignment = VerticalAlignment.Center };
        return Themed(pill, Border.BorderBrushProperty, "HdBorder");
    }

    /// <summary>The selected item in the soft accent (Theme.py's lists), not the full one.</summary>
    internal static void SoftSelection(ListBox list)
    {
        foreach (var selector in new Func<Selector?, Selector>[]
        {
            x => x.OfType<ListBoxItem>().Class(":selected").Template().OfType<ContentPresenter>(),
            x => x.OfType<ListBoxItem>().Class(":selected").Class(":pointerover").Template().OfType<ContentPresenter>(),
        })
            list.Styles.Add(new Style(selector)
            {
                Setters =
                {
                    new Setter(ContentPresenter.BackgroundProperty, new DynamicResourceExtension("HdAccentSoft")),
                    new Setter(ContentPresenter.ForegroundProperty, new DynamicResourceExtension("HdText")),
                },
            });
    }

    internal static void AutomationName(Control control, string name) => Avalonia.Automation.AutomationProperties.SetName(control, name);

    /// <summary>The catalog names base files after the game.</summary>
    internal static string PackName(JsonObject catalog, string game, string pack) =>
        pack == AssetCatalog.BaseFiles ? Tr.App("Base files") : Json.PyText(catalog[game]?["assets"]?[pack]?["name"] ?? pack);

    /// <summary>A version (26.10.02.40910) as its date, e.g. Oct 2.</summary>
    internal static string FormatVersion(JsonNode? version)
    {
        if (AssetCatalog.VersionDate(version) is not { } date) return version is null ? "" : Json.PyText(version);
        return date.ToString(date.Year == DateTime.Now.Year ? "MMM d" : "MMM d, yyyy", CultureInfo.CurrentCulture);
    }

    internal static string FormatDuration(double? seconds)
    {
        if (seconds is not { } s) return "";
        if (s < 60) return Tr.App("less than a minute left");
        var minutes = (int)Math.Round(s / 60);
        return minutes < 60 ? F(Tr.App("about {0} min left"), minutes) : F(Tr.App("about {0} h {1} min left"), minutes / 60, minutes % 60);
    }

    internal static string PackCount(int n) => n == 1 ? Tr.App("1 pack") : F(Tr.App("{0} packs"), n);

    /// <summary>A catalog of what's installed, shown when the real one can't be loaded.</summary>
    public static JsonObject InstalledCatalog(JsonObject games)
    {
        var catalog = new JsonObject();
        foreach (var (game, info) in games)
        {
            // Alternate versions share their game's folder
            if (info is null || info["base_game_dir"] is JsonValue dir && Json.PyText(dir) != "") continue;
            var packs = new JsonObject();
            foreach (var (pack, config) in info["assets"] as JsonObject ?? [])
                // Folders inside base_files are part of it, not packs
                if (!pack.Contains('/'))
                    packs[pack] = new JsonObject
                    {
                        ["name"] = config?["name"]?.DeepClone() ?? pack, ["version"] = config?["version"]?.DeepClone() ?? "",
                        ["description"] = config?["description"]?.DeepClone() ?? "", ["credits"] = config?["credits"]?.DeepClone(),
                        ["files"] = new JsonObject(),
                    };
            catalog[game] = new JsonObject { ["name"] = info["name"]?.DeepClone() ?? game, ["assets"] = packs };
        }
        return catalog;
    }

    // =====================================================
    // DATA
    // =====================================================
    public void RefreshAll()
    {
        try
        {
            InstalledGames = _app.Games.Games;
            Offline = Downloader.Catalog is null;
            Catalog = Offline ? InstalledCatalog(InstalledGames) : Downloader.Catalog!;
            Updates = Offline ? [] : Downloader.Updates();
            // Packs that got installed or can't be picked any more leave the selection
            Selection = Selection.ToDictionary(s => s.Key, s => s.Value.Where(p =>
                Catalog[s.Key]?["assets"]?[p] is not null
                && AssetCatalog.PackState(Catalog, InstalledGames, s.Key, p) != AssetCatalog.StateInstalled).ToHashSet());
            RefreshBanner();
            RebuildGameList();
            RefreshFilterButtons();
            ApplyFilter();
            RefreshSelectionBar();
        }
        catch (Exception e) { _app.Log.LogError(e, "Couldn't show the asset packs"); }
    }

    public string PackState(string game, string pack) => Downloader.JustInstalled(game, pack)
        ? AssetCatalog.StateInstalled : AssetCatalog.PackState(Catalog, InstalledGames, game, pack);

    bool IsInstalledGame(string game) => AssetCatalog.InstalledPacks(Catalog, InstalledGames, game).Count > 0;

    List<string> GameUpdates(string game) => [.. Updates.Where(u => u.Game == game).Select(u => u.Pack)];

    /// <summary>Base files the game needs for the packs picked for it.</summary>
    public bool IsAutoBase(string game, string pack) =>
        !Offline && pack == AssetCatalog.BaseFiles
        && Catalog[game]?["assets"]?[AssetCatalog.BaseFiles] is not null
        && !AssetCatalog.HasBaseFiles(InstalledGames, game)
        && !Downloader.JustInstalled(game, AssetCatalog.BaseFiles)
        && Selection.GetValueOrDefault(game)?.Count > 0
        && Downloader.ActiveJob(game, AssetCatalog.BaseFiles) is null;

    /// <summary>The packs to download, with the base files games need.</summary>
    public List<(string Game, string Pack)> SelectedPacks()
    {
        var packs = new List<(string, string)>();
        foreach (var (game, chosen) in Selection)
        {
            if (chosen.Count > 0 && IsAutoBase(game, AssetCatalog.BaseFiles) && !chosen.Contains(AssetCatalog.BaseFiles))
                packs.Add((game, AssetCatalog.BaseFiles));
            packs.AddRange(AssetCatalog.Packs(Catalog, game).Where(chosen.Contains).Select(p => (game, p)));
        }
        return packs;
    }

    /// <summary>The game's logo: the installed one, else the one loaded from the catalog's repository.</summary>
    internal Bitmap? GameLogo(string game)
    {
        if (_logos.TryGetValue(game, out var logo)) return logo;
        var path = InstalledGames[game]?["logo_path"] is JsonValue p ? Path.Combine(_app.Root, Json.PyText(p)) : null;
        try
        {
            if (path is not null && File.Exists(path)) return _logos[game] = new Bitmap(path);
        }
        catch (Exception e) { _app.Log.LogDebug("Couldn't read {Path}: {Error}", path, e.Message); }
        return null;
    }

    void RequestLogo(string game)
    {
        _ = Downloader.GetLogoAsync(game).ContinueWith(task => Dispatcher.UIThread.Post(() =>
        {
            if (!task.IsCompletedSuccessfully || task.Result is not { } data || _logos.ContainsKey(game)) return;
            try { _logos[game] = new Bitmap(new MemoryStream(data)); }
            catch (Exception) { return; }  // Not an image
            if (_gameRows.TryGetValue(game, out var row)) row.Logo.Source = _logos[game];
            if (game == CurrentGame) _headerLogo.Source = _logos[game];
        }), TaskScheduler.Default);
    }

    internal string FreeSpaceText()
    {
        try { return F(Tr.App("{0} free"), AssetCatalog.FormatSize(AssetCatalog.FreeSpace(AssetCatalog.GamesDir(_app.Root)))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return ""; }
    }

    // =====================================================
    // BANNER AND FILTERS
    // =====================================================
    void RefreshBanner()
    {
        string title, body;
        IBrush color;
        if (Downloader.Catalog is null && Downloader.CatalogLoading)
            (title, body, color) = (Tr.App("Loading the pack list…"), "", Info);
        else if (Downloader.Catalog is null && Downloader.CatalogError is not null)
            (title, body, color) = (Tr.App("Can't reach the asset server"),
                Tr.App("Showing the packs you already have. New packs and updates need a connection."), Warn);
        else if (Downloader.CatalogError is not null)
            (title, body, color) = (Tr.App("Couldn't check for new packs"), Tr.App("Showing the list from earlier."), Warn);
        else
        {
            Banner.IsVisible = false;
            return;
        }
        _bannerTitle.Text = title;
        _bannerTitle.Foreground = color;
        _bannerBody.Text = body;
        _bannerBody.IsVisible = body != "";
        ToolTip.SetTip(Banner, Downloader.CatalogError);
        _retryButton.IsVisible = !Downloader.CatalogLoading;
        Banner.BorderBrush = color;
        Banner.IsVisible = true;
    }

    void RefreshFilterButtons()
    {
        var counts = new Dictionary<string, int>
        {
            [FilterAll] = Catalog.Count,
            [FilterInstalled] = Catalog.Count(g => IsInstalledGame(g.Key)),
            [FilterUpdates] = Updates.Select(u => u.Game).Distinct().Count(),
        };
        var names = new Dictionary<string, string> { [FilterAll] = Tr.App("All games"), [FilterInstalled] = Tr.App("Installed"), [FilterUpdates] = Tr.App("Updates") };
        foreach (var (mode, button) in FilterButtons) button.Content = $"{names[mode]}  {counts[mode]}";
        FilterButtons[FilterUpdates].IsVisible = !Offline;
        if (Offline && FilterMode == FilterUpdates) FilterMode = FilterAll;
        foreach (var (mode, button) in FilterButtons) button.IsChecked = mode == FilterMode;
        Search.PlaceholderText = F(Tr.App("Search {0} games and their packs"), Catalog.Count);
        ReviewButton.Content = Row(6, new Icon { Kind = "update_available" },
            new TextBlock { Text = Updates.Count == 1 ? Tr.App("Review 1 update") : F(Tr.App("Review {0} updates"), Updates.Count) });
        ReviewButton.IsVisible = Updates.Count > 0;
        RefreshButton.IsEnabled = !Downloader.CatalogLoading;
    }

    public void SetFilter(string mode)
    {
        FilterMode = mode;
        foreach (var (m, button) in FilterButtons) button.IsChecked = m == mode;
        ApplyFilter();
    }

    // =====================================================
    // GAME LIST
    // =====================================================
    void RebuildGameList()
    {
        var current = CurrentGame;
        GameItems.Clear();
        _gameRows.Clear();
        _sections.Clear();
        var names = Catalog.ToDictionary(g => g.Key, g => Json.PyText(g.Value?["name"] ?? g.Key));
        var ordered = names.Keys.OrderBy(g => names[g].ToLowerInvariant(), StringComparer.Ordinal).ToList();
        var installed = ordered.Where(IsInstalledGame).ToList();
        var items = new List<ListBoxItem>();
        foreach (var (title, games) in new[] { (Tr.App("INSTALLED"), installed), (Tr.App("MORE GAMES"), ordered.Except(installed).ToList()) })
        {
            if (games.Count == 0) continue;
            var header = new ListBoxItem
            {
                Content = Muted(Label(title, scale: 0.85, bold: true)), IsHitTestVisible = false, Focusable = false,
                Padding = new Thickness(14, 12, 8, 4),
            };
            items.Add(header);
            _sections.Add((header, games));
            foreach (var game in games)
            {
                var row = new GameRow(names[game], this);
                RefreshGameRow(game, row);
                var item = new ListBoxItem { Content = row, Tag = game, Padding = new Thickness(0), Margin = new Thickness(6, 1) };
                ToolTip.SetTip(item, names[game]);
                items.Add(item);
                GameItems[game] = item;
                _gameRows[game] = row;
                if (GameLogo(game) is { } logo) row.Logo.Source = logo;
                else if (!Offline) RequestLogo(game);
            }
        }
        _selecting = true;
        GameList.ItemsSource = items;
        _selecting = false;
        CurrentGame = current;
    }

    void RefreshGameRow(string game, GameRow row)
    {
        var packs = AssetCatalog.Packs(Catalog, game);
        if (Offline) row.SetInfo(F(Tr.App("{0} installed"), PackCount(packs.Count)));
        else if (IsInstalledGame(game))
        {
            var updates = GameUpdates(game).Count;
            row.SetInfo(F(Tr.App("{0} of {1} installed"), AssetCatalog.InstalledPacks(Catalog, InstalledGames, game).Count, PackCount(packs.Count)),
                updates == 1 ? Tr.App("1 update") : updates > 1 ? F(Tr.App("{0} updates"), updates) : "");
        }
        else row.SetInfo($"{PackCount(packs.Count)} · {AssetCatalog.FormatSize(packs.Sum(p => AssetCatalog.PackSize(Catalog, game, p)))}");
    }

    bool GameVisible(string game)
    {
        if (FilterMode == FilterInstalled && !IsInstalledGame(game)) return false;
        if (FilterMode == FilterUpdates && GameUpdates(game).Count == 0) return false;
        return AssetCatalog.MatchingPacks(Catalog, game, Search.Text ?? "").Count > 0;
    }

    void ApplyFilter()
    {
        foreach (var (game, item) in GameItems) item.IsVisible = GameVisible(game);
        foreach (var (header, games) in _sections) header.IsVisible = games.Any(g => GameItems[g].IsVisible);
        var game2 = CurrentGame;
        if (game2 is null || !GameItems.TryGetValue(game2, out var current) || !current.IsVisible)
            game2 = _sections.SelectMany(s => s.Games).FirstOrDefault(g => GameItems[g].IsVisible);
        SelectGame(game2);
    }

    public void SelectGame(string? game)
    {
        _selecting = true;
        GameList.SelectedItem = game is null ? null : GameItems.GetValueOrDefault(game);
        _selecting = false;
        ShowGame(game);
    }

    // =====================================================
    // PACKS
    // =====================================================
    void ShowGame(string? game)
    {
        CurrentGame = game;
        PackRows.Clear();
        _packScroll.Content = null;
        if (game is null)
        {
            _header.IsVisible = _baseBanner.IsVisible = _packScroll.IsVisible = false;
            var query = (Search.Text ?? "").Trim();
            EmptyLabel.Text = Downloader.Catalog is null && Downloader.CatalogLoading ? Tr.App("Loading the pack list…")
                : query != "" ? F(Tr.App("No games or packs match “{0}”."), query)
                : Offline ? Tr.App("No packs installed yet. Connect to download some.")
                : Tr.App("Nothing to show here.");
            EmptyLabel.IsVisible = true;
            return;
        }
        EmptyLabel.IsVisible = false;
        _header.IsVisible = _packScroll.IsVisible = true;
        var info = Catalog[game]!;
        var name = Json.PyText(info["name"] ?? game);
        _headerTitle.Text = name;
        _headerLogo.Source = GameLogo(game) ?? _logos.GetValueOrDefault(game);
        _openFolderButton.IsEnabled = Directory.Exists(Path.Combine(AssetCatalog.GamesDir(_app.Root), game));
        RefreshHeaderMeta();

        var needsBase = !Offline && info["assets"]?[AssetCatalog.BaseFiles] is not null && !AssetCatalog.HasBaseFiles(InstalledGames, game);
        _baseBanner.IsVisible = needsBase;
        if (needsBase)
        {
            _baseTitle.Text = F(Tr.App("{0} needs its base files first"), name);
            _baseBody.Text = F(Tr.App("They hold the game's characters and stages ({0}). They're added for you when you pick any pack."),
                AssetCatalog.FormatSize(AssetCatalog.PackSize(Catalog, game, AssetCatalog.BaseFiles)));
        }

        var content = new StackPanel { Margin = new Thickness(8, 0) };
        foreach (var pack in AssetCatalog.MatchingPacks(Catalog, game, Search.Text ?? ""))
        {
            var row = PackRows[pack] = new PackRow(this, game, pack);
            content.Children.Add(row);
        }
        _packScroll.Content = content;
        _packScroll.Offset = default;
    }

    void RefreshHeaderMeta()
    {
        if (CurrentGame is not { } game) return;
        var packs = AssetCatalog.Packs(Catalog, game);
        _headerMeta.Text = Offline ? F(Tr.App("{0} installed"), PackCount(packs.Count))
            : F(Tr.App("{0} · {1} installed"), PackCount(packs.Count), AssetCatalog.InstalledPacks(Catalog, InstalledGames, game).Count);
    }

    void RefreshPackRows()
    {
        foreach (var row in PackRows.Values) row.Refresh();
    }

    public void SetSelected(string game, string pack, bool selected)
    {
        if (!Selection.TryGetValue(game, out var chosen)) Selection[game] = chosen = [];
        if (selected) chosen.Add(pack);
        else chosen.Remove(pack);
        if (game == CurrentGame) RefreshPackRows();
        RefreshSelectionBar();
    }

    void ClearSelection()
    {
        Selection = [];
        RefreshPackRows();
        RefreshSelectionBar();
    }

    void RefreshSelectionBar()
    {
        var packs = SelectedPacks();
        var chosen = Selection.Values.Sum(s => s.Count);
        var withBase = packs.Any(p => p.Pack == AssetCatalog.BaseFiles && Selection.GetValueOrDefault(p.Game)?.Contains(p.Pack) != true);
        var size = packs.Sum(p => AssetCatalog.PackSize(Catalog, p.Game, p.Pack));
        if (Offline) SelectionLabel.Text = Tr.App("Downloads need a connection");
        else if (chosen == 0) SelectionLabel.Text = Tr.App("Pick the packs to download");
        else
        {
            var text = chosen == 1 ? Tr.App("1 pack selected") : F(Tr.App("{0} packs selected"), chosen);
            if (withBase) text += " " + Tr.App("+ base files");
            SelectionLabel.Text = $"{text} · {AssetCatalog.FormatSize(size)}";
        }
        _freeLabel.Text = FreeSpaceText();
        _clearButton.IsVisible = chosen > 0;
        DownloadButton.IsEnabled = !Offline && chosen > 0;
        DownloadButton.Content = Row(6, new Icon { Kind = "download" },
            new TextBlock { Text = chosen > 0 ? F(Tr.App("Download {0}"), PackCount(chosen)) : Tr.App("Download") });
    }

    // =====================================================
    // ACTIONS
    // =====================================================
    public void DownloadSelected()
    {
        var packs = SelectedPacks();
        if (packs.Count == 0) return;
        Selection = [];
        Downloader.Enqueue(packs);
        RefreshSelectionBar();
    }

    async Task ReviewUpdates()
    {
        if (Updates.Count == 0) return;
        var dialog = new UpdatesDialog(this, Updates);
        if (await dialog.ShowDialog<bool>(this) && dialog.Selected() is { Count: > 0 } selected) Downloader.Enqueue(selected);
    }

    internal void OpenFolder(string? game, string? pack = null)
    {
        if (game is null) return;
        var gamesDir = AssetCatalog.GamesDir(_app.Root);
        var path = pack is null ? Path.Combine(gamesDir, game) : AssetCatalog.PackPath(gamesDir, game, pack);
        if (Directory.Exists(path)) AppWindows.OpenUrl(this, Path.GetFullPath(path));
    }

    internal async Task ConfirmRemove(string game, string pack)
    {
        var name = PackName(Catalog, game, pack);
        var question = F(Tr.App("Remove {0} from {1}? You can download it again at any time."), name, Json.PyText(Catalog[game]?["name"] ?? game));
        if (!await Dialogs.Ask(this, Tr.App("Remove pack"), question, Tr.App("Yes"), Tr.App("No"))) return;
        try { Downloader.RemovePack(game, pack); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _app.Log.LogError(e, "Couldn't remove {Game}/{Pack}", game, pack);
            await Dialogs.Message(this, Tr.App("Remove pack"), F(Tr.App("Couldn't remove {0}:"), name) + $"\n{e.Message}");
        }
    }

    // =====================================================
    // DOWNLOADS
    // =====================================================
    void OnJobsChanged()
    {
        RefreshPackRows();
        RefreshSelectionBar();
        Downloads.Refresh();
    }

    void OnJobProgress(DownloadJob job)
    {
        if (job.Game == CurrentGame && PackRows.TryGetValue(job.Pack, out var row)) row.RefreshJob(job);
        Downloads.UpdateJob(job);
    }
}

/// <summary>A game in the list: its logo, its name, and what's installed or its size.</summary>
public sealed class GameRow : Grid
{
    public Image Logo { get; } = new() { Stretch = Stretch.Uniform, Margin = new Thickness(4) };
    readonly TextBlock _sub, _badge;

    public GameRow(string name, AssetDownloaderWindow window)
    {
        ColumnDefinitions = new ColumnDefinitions("Auto,*");
        Margin = new Thickness(8, 6);
        var tile = AssetDownloaderWindow.LogoTile(64, 36, Logo);
        tile.Margin = new Thickness(0, 0, 12, 0);
        _sub = AssetDownloaderWindow.Muted(AssetDownloaderWindow.Label("", scale: 0.9));
        _badge = AssetDownloaderWindow.Label("", window.Warn, scale: 0.9);
        var column = AssetDownloaderWindow.Column(2, AssetDownloaderWindow.Label(name, elide: true), AssetDownloaderWindow.Row(8, _sub, _badge));
        column.VerticalAlignment = VerticalAlignment.Center;
        SetColumn(column, 1);
        Children.AddRange([tile, column]);
    }

    public void SetInfo(string sub, string badge = "")
    {
        _sub.Text = sub;
        _badge.Text = badge;
        _badge.IsVisible = badge != "";
    }
}

/// <summary>A pack of the selected game: pick it, its status, update it, open or remove it.</summary>
public sealed class PackRow : Border
{
    readonly AssetDownloaderWindow _window;
    readonly string _game, _pack;
    public CheckBox Check { get; } = new() { MinWidth = 0 };
    public Button UpdateButton { get; }
    public Button MoreButton { get; }
    public ProgressBar Progress { get; } = new() { Height = 5, MinHeight = 5, Minimum = 0, Maximum = 1000 };
    public TextBlock StatusLabel { get; } = new();
    readonly TextBlock _detail;
    bool _refreshing;

    public PackRow(AssetDownloaderWindow window, string game, string pack)
    {
        (_window, _game, _pack) = (window, game, pack);
        var info = window.Catalog[game]!["assets"]![pack]!;
        BorderThickness = new Thickness(0, 0, 0, 1);
        AssetDownloaderWindow.Themed(this, BorderBrushProperty, "HdRaised");
        Padding = new Thickness(16, 10);
        var name = AssetDownloaderWindow.PackName(window.Catalog, game, pack);
        AssetDownloaderWindow.AutomationName(Check, AssetDownloaderWindow.F(Tr.App("Select {0}"), name));
        Check.IsCheckedChanged += (_, _) =>
        {
            if (!_refreshing) window.SetSelected(game, pack, Check.IsChecked == true);
        };

        // Name, description and credits
        var nameRow = AssetDownloaderWindow.Row(8, AssetDownloaderWindow.Label(name, bold: true));
        if (pack == AssetCatalog.BaseFiles)
        {
            var required = AssetDownloaderWindow.Pill(Tr.App("Required"));
            ToolTip.SetTip(required, Tr.App("Every other pack of the game needs these"));
            nameRow.Children.Add(required);
        }
        var description = info["description"] is JsonValue d ? Json.PyText(d) : "";
        var credits = info["credits"] is JsonValue c ? Json.PyText(c).Trim() : "";
        if (pack == AssetCatalog.BaseFiles && description == "") description = Tr.App("Base config to use this game.");
        var text = AssetDownloaderWindow.Column(2, nameRow, AssetDownloaderWindow.Muted(AssetDownloaderWindow.Label(description.Replace('\n', ' '), elide: true)));
        if (credits != "")
            text.Children.Add(AssetDownloaderWindow.Muted(AssetDownloaderWindow.Label(
                AssetDownloaderWindow.F(Tr.App("Credits: {0}"), credits.Replace('\n', ' ')), scale: 0.9, elide: true)));
        ToolTip.SetTip(this, description + (credits != "" ? "\n\n" + Tr.App("Credits:") + "\n" + credits : ""));

        // What the pack includes
        var tags = AssetDownloaderWindow.Row(6);
        if (Py(info["has_stage_data"])) tags.Children.Add(AssetDownloaderWindow.Pill(Tr.App("Stage data")));
        if (Py(info["has_eyesight_data"])) tags.Children.Add(AssetDownloaderWindow.Pill(Tr.App("Eyesight data")));
        tags.VerticalAlignment = VerticalAlignment.Center;

        var size = AssetCatalog.PackSize(window.Catalog, game, pack);
        var sizeLabel = AssetDownloaderWindow.Label(size > 0 ? AssetCatalog.FormatSize(size) : "");
        sizeLabel.TextAlignment = TextAlignment.Right;
        sizeLabel.VerticalAlignment = VerticalAlignment.Center;

        // Status, and what can be done with the pack
        _detail = AssetDownloaderWindow.Muted(AssetDownloaderWindow.Label("", scale: 0.9));
        var status = AssetDownloaderWindow.Column(3, StatusLabel, _detail, Progress);
        status.VerticalAlignment = VerticalAlignment.Center;
        UpdateButton = new Button { Content = Tr.App("Update"), VerticalAlignment = VerticalAlignment.Center };
        UpdateButton.Click += (_, _) => window.Downloader.Enqueue([(game, pack)]);
        MoreButton = new Button { Content = "⋯", Classes = { "bar" }, VerticalAlignment = VerticalAlignment.Center };
        AssetDownloaderWindow.AutomationName(MoreButton, AssetDownloaderWindow.F(Tr.App("More actions for {0}"), name));
        var menu = new MenuFlyout();
        var open = new MenuItem { Header = Tr.App("Open folder") };
        open.Click += (_, _) => window.OpenFolder(game, pack);
        menu.Items.Add(open);
        if (pack != AssetCatalog.BaseFiles)
        {
            var remove = new MenuItem { Header = Tr.App("Remove…") };
            remove.Click += async (_, _) => await window.ConfirmRemove(game, pack);
            menu.Items.Add(remove);
        }
        MoreButton.Flyout = menu;
        var statusBox = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8, Margin = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(UpdateButton, 1);
        Grid.SetColumn(MoreButton, 2);
        statusBox.Children.AddRange([status, UpdateButton, MoreButton]);

        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*,210,84,280"), ColumnSpacing = 12 };
        Check.VerticalAlignment = VerticalAlignment.Center;
        Control[] cells = [Check, text, tags, sizeLabel, statusBox];
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], i);
            layout.Children.Add(cells[i]);
        }
        Child = layout;
        Refresh();
    }

    static bool Py(JsonNode? node) => node is JsonValue v && (v.TryGetValue<bool>(out var b) ? b : Json.PyText(v) is not ("" or "0" or "False"));

    public void Refresh()
    {
        var window = _window;
        var job = window.Downloader.ActiveJob(_game, _pack);
        var state = window.PackState(_game, _pack);
        var auto = window.IsAutoBase(_game, _pack);
        var latest = window.Catalog[_game]?["assets"]?[_pack]?["version"];

        _refreshing = true;
        Check.IsVisible = !window.Offline && (state != AssetCatalog.StateInstalled || auto) && job is null;
        Check.IsEnabled = !window.Offline && job is null && state != AssetCatalog.StateInstalled && !auto;
        Check.IsChecked = auto || window.Selection.GetValueOrDefault(_game)?.Contains(_pack) == true;
        _refreshing = false;

        UpdateButton.IsVisible = !window.Offline && job is null && state == AssetCatalog.StateUpdate;
        MoreButton.IsVisible = job is null && state != AssetCatalog.StateNew;
        Progress.IsVisible = job is not null && job.State != DownloadJobState.Queued;

        var installed = AssetCatalog.InstalledVersion(window.InstalledGames, _game, _pack);
        if (job is not null) RefreshJob(job);
        else if (auto) SetStatus(Tr.App("Added automatically"), window.Info, "");
        else if (window.Downloader.JustInstalled(_game, _pack)) SetStatus(Tr.App("Installed"), window.Ok, Tr.App("just now"));
        else if (state == AssetCatalog.StateInstalled) SetStatus(Tr.App("Installed"), window.Ok, AssetDownloaderWindow.FormatVersion(installed));
        else if (state == AssetCatalog.StateUpdate)
            SetStatus(Tr.App("Update available"), window.Warn, $"{AssetDownloaderWindow.FormatVersion(installed)} → {AssetDownloaderWindow.FormatVersion(latest)}");
        else SetStatus(Tr.App("Not installed"), window.MutedBrush, "");
    }

    public void RefreshJob(DownloadJob job)
    {
        Progress.IsIndeterminate = job.State == DownloadJobState.Unpacking;
        if (job.Active && job.State != DownloadJobState.Queued) Progress.IsVisible = true;
        if (job.Active && job.State == DownloadJobState.Downloading && job.Total > 0) Progress.Value = Math.Round(1000.0 * job.Done / job.Total);
        var percent = job.Total > 0 ? (int)Math.Round(100.0 * job.Done / job.Total) : 0;
        if (job.CancelRequested) SetStatus(Tr.App("Cancelling…"), _window.MutedBrush, "");
        else if (job.State == DownloadJobState.Queued) SetStatus(Tr.App("Waiting in queue"), _window.MutedBrush, "");
        else if (job.State == DownloadJobState.Unpacking) SetStatus(Tr.App("Unpacking…"), null, "");
        else if (job.State == DownloadJobState.Downloading) SetStatus(AssetDownloaderWindow.F(Tr.App("Downloading · {0}%"), percent), null, "");
    }

    void SetStatus(string text, IBrush? color, string detail)
    {
        StatusLabel.Text = text;
        if (color is null) StatusLabel.ClearValue(TextBlock.ForegroundProperty);
        else StatusLabel.Foreground = color;
        _detail.Text = detail;
        _detail.IsVisible = detail != "";
    }
}

/// <summary>A download: the pack, its progress, cancel or retry it.</summary>
public sealed class DownloadRow : Grid
{
    public DownloadJob Job { get; }
    readonly AssetDownloaderWindow _window;
    readonly TextBlock _detail;
    readonly ProgressBar _progress = new() { Width = 260, Height = 6, MinHeight = 6, Minimum = 0, Maximum = 1000, VerticalAlignment = VerticalAlignment.Center };
    public Button CancelButton { get; } = new() { Content = "✕", Classes = { "bar" }, VerticalAlignment = VerticalAlignment.Center };
    public Button RetryButton { get; }
    readonly TextBlock _done;

    public DownloadRow(AssetDownloaderWindow window, DownloadJob job)
    {
        (_window, Job) = (window, job);
        ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto,Auto");
        ColumnSpacing = 14;
        Margin = new Thickness(20, 6);
        var logo = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(3, 4), Source = window.GameLogo(job.Game) };
        var tile = AssetDownloaderWindow.LogoTile(48, 28, logo);
        var packName = job.PackName == AssetDownloader.BaseFilesName ? Tr.App("Base files") : job.PackName;
        _detail = AssetDownloaderWindow.Label("", scale: 0.9, elide: true);
        var column = AssetDownloaderWindow.Column(2, AssetDownloaderWindow.Label($"{packName} · {job.GameName}", elide: true), _detail);
        column.VerticalAlignment = VerticalAlignment.Center;
        AssetDownloaderWindow.AutomationName(CancelButton, AssetDownloaderWindow.F(Tr.App("Cancel {0}"), packName));
        ToolTip.SetTip(CancelButton, Tr.App("Cancel"));
        CancelButton.Click += (_, _) => window.Downloader.Cancel(job);
        RetryButton = new Button { Content = Tr.App("Retry"), VerticalAlignment = VerticalAlignment.Center };
        RetryButton.Click += (_, _) => window.Downloader.Retry(job);
        _done = AssetDownloaderWindow.Label("✓", window.Ok, bold: true);
        _done.VerticalAlignment = VerticalAlignment.Center;
        AssetDownloaderWindow.AutomationName(_done, Tr.App("Installed"));
        Control[] cells = [tile, column, _progress, CancelButton, RetryButton, _done];
        for (var i = 0; i < cells.Length; i++)
        {
            SetColumn(cells[i], i);
            Children.Add(cells[i]);
        }
        Refresh();
    }

    public string Detail => _detail.Text ?? "";

    public void Refresh()
    {
        var job = Job;
        var size = AssetCatalog.FormatSize(job.Total);
        IBrush? color = null;
        string detail;
        _progress.IsIndeterminate = false;
        if (job.CancelRequested && job.Active) detail = Tr.App("Cancelling…");
        else if (job.State == DownloadJobState.Queued)
        {
            detail = AssetDownloaderWindow.F(Tr.App("Waiting · {0}"), size);
            _progress.Value = 0;
        }
        else if (job.State == DownloadJobState.Downloading)
        {
            var parts = new List<string> { AssetDownloaderWindow.F(Tr.App("{0} of {1}"), AssetCatalog.FormatSize(job.Done), size) };
            if (job.Speed > 0)
            {
                parts.Add($"{AssetCatalog.FormatSize((long)job.Speed)}/s");
                parts.Add(AssetDownloaderWindow.FormatDuration(job.SecondsLeft()));
            }
            detail = string.Join(" · ", parts);
            _progress.Value = job.Total > 0 ? Math.Round(1000.0 * job.Done / job.Total) : 0;
        }
        else if (job.State == DownloadJobState.Unpacking)
        {
            detail = AssetDownloaderWindow.F(Tr.App("Unpacking {0}…"), size);
            _progress.IsIndeterminate = true;
        }
        else if (job.State == DownloadJobState.Done)
        {
            (detail, color) = (Tr.App("Installed"), _window.Ok);
            _progress.Value = 1000;
        }
        else if (job.State == DownloadJobState.Failed)
        {
            (detail, color) = (AssetDownloaderWindow.F(Tr.App("Failed: {0}"), job.Error), _window.Warn);
            _progress.Value = 0;
        }
        else
        {
            detail = Tr.App("Cancelled");
            _progress.Value = 0;
        }
        _detail.Text = detail;
        ToolTip.SetTip(_detail, job.State == DownloadJobState.Failed ? job.Error : null);
        if (color is null) AssetDownloaderWindow.Muted(_detail);
        else _detail.Foreground = color;
        CancelButton.IsVisible = job.Active && !job.CancelRequested;
        RetryButton.IsVisible = job.State is DownloadJobState.Failed or DownloadJobState.Cancelled;
        _done.IsVisible = job.State == DownloadJobState.Done;
    }
}

/// <summary>The downloads, at the bottom of the window while there are any.</summary>
public sealed class DownloadsPanel : Border
{
    // Rows shown before it scrolls
    const int RowsShown = 4;
    readonly AssetDownloaderWindow _window;
    public Dictionary<DownloadJob, DownloadRow> Rows { get; } = [];
    readonly StackPanel _list = new();
    readonly ScrollViewer _scroll;
    readonly TextBlock _summary, _hint;
    public Button ClearButton { get; }
    public Button CancelAllButton { get; }

    public DownloadsPanel(AssetDownloaderWindow window)
    {
        _window = window;
        AssetDownloaderWindow.Lined(this, new Thickness(0, 1, 0, 0));
        AssetDownloaderWindow.Themed(this, BackgroundProperty, "HdSurface");
        _summary = AssetDownloaderWindow.Muted(AssetDownloaderWindow.Label(""));
        _hint = AssetDownloaderWindow.Muted(AssetDownloaderWindow.Label(Tr.App("Downloads keep going if you close this window"), scale: 0.9));
        _hint.VerticalAlignment = VerticalAlignment.Center;
        ClearButton = new Button { Content = Tr.App("Clear finished") };
        ClearButton.Click += (_, _) => window.Downloader.ClearFinished();
        CancelAllButton = new Button { Content = Tr.App("Cancel all") };
        CancelAllButton.Click += (_, _) => window.Downloader.CancelAll();
        var collapse = new ToggleButton { Content = new Icon { Kind = "chevron_down" }, Classes = { "bar" } };
        AssetDownloaderWindow.AutomationName(collapse, Tr.App("Show or hide the downloads"));
        collapse.IsCheckedChanged += (_, _) =>
        {
            _scroll!.IsVisible = collapse.IsChecked != true;
            collapse.RenderTransform = collapse.IsChecked == true ? new RotateTransform(180) : null;
        };
        var header = new DockPanel { Margin = new Thickness(20, 10) };
        var right = AssetDownloaderWindow.Row(12, _hint, ClearButton, CancelAllButton, collapse);
        DockPanel.SetDock(right, DockSide.Right);
        var title = AssetDownloaderWindow.Row(12, AssetDownloaderWindow.Label(Tr.App("Downloads"), bold: true), _summary);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.AddRange([right, title]);
        _scroll = new ScrollViewer { Content = _list, MaxHeight = 44 * RowsShown };
        var layout = new DockPanel();
        DockPanel.SetDock(header, DockSide.Top);
        layout.Children.AddRange([header, _scroll]);
        Child = layout;
        Refresh();
    }

    public void Refresh()
    {
        var jobs = _window.Downloader.Jobs;
        foreach (var job in Rows.Keys.Except(jobs).ToList()) Rows.Remove(job);
        _list.Children.Clear();
        foreach (var job in jobs)
        {
            if (!Rows.TryGetValue(job, out var row)) Rows[job] = row = new DownloadRow(_window, job);
            _list.Children.Add(row);
            row.Refresh();
        }
        IsVisible = jobs.Count > 0;
        RefreshSummary();
    }

    public void UpdateJob(DownloadJob job)
    {
        if (Rows.TryGetValue(job, out var row)) row.Refresh();
        RefreshSummary();
    }

    void RefreshSummary()
    {
        var jobs = _window.Downloader.Jobs;
        var active = jobs.Where(j => j.Active).ToList();
        string text;
        if (active.Count > 0)
        {
            var left = active.Sum(j => Math.Max(0, j.Total - j.Done));
            text = AssetDownloaderWindow.F(Tr.App("{0} in progress · {1} left"), active.Count, AssetCatalog.FormatSize(left));
            if (_window.Downloader.RunningJob is { Speed: > 0 } running) text += " · " + AssetDownloaderWindow.FormatDuration(left / running.Speed);
        }
        else text = Tr.App("All done");
        _summary.Text = text;
        _hint.IsVisible = CancelAllButton.IsVisible = active.Count > 0;
        ClearButton.IsVisible = jobs.Count > active.Count;
    }
}

/// <summary>Lists the packs "update all" would download, to untick any before starting.</summary>
public sealed class UpdatesDialog : Window
{
    public List<(CheckBox Check, string Game, string Pack, long Size)> Checks { get; } = [];
    readonly TextBlock _total = AssetDownloaderWindow.Label("", bold: true);
    public Button OkButton { get; } = new() { IsDefault = true, Classes = { "accent" } };

    public UpdatesDialog(AssetDownloaderWindow window, List<(string Game, string Pack)> updates)
    {
        Title = Tr.App("Review updates");
        Width = 640;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("HdWindow").ToBinding();
        var catalog = window.Catalog;
        var list = new StackPanel { Spacing = 4 };
        string? lastGame = null;
        foreach (var (game, pack) in updates)
        {
            if (game != lastGame)
            {
                lastGame = game;
                var tile = AssetDownloaderWindow.LogoTile(52, 28, new Image { Stretch = Stretch.Uniform, Margin = new Thickness(3, 4), Source = window.GameLogo(game) });
                var name = AssetDownloaderWindow.Muted(AssetDownloaderWindow.Label(Json.PyText(catalog[game]?["name"] ?? game), bold: true));
                name.VerticalAlignment = VerticalAlignment.Center;
                var gameRow = AssetDownloaderWindow.Row(10, tile, name);
                gameRow.Margin = new Thickness(0, 8, 0, 0);
                list.Children.Add(gameRow);
            }
            var check = new CheckBox { Content = AssetDownloaderWindow.PackName(catalog, game, pack), IsChecked = true };
            check.IsCheckedChanged += (_, _) => RefreshTotal();
            var versions = AssetDownloaderWindow.Muted(AssetDownloaderWindow.Label(
                $"{AssetDownloaderWindow.FormatVersion(AssetCatalog.InstalledVersion(window.InstalledGames, game, pack))} → {AssetDownloaderWindow.FormatVersion(catalog[game]?["assets"]?[pack]?["version"])}"));
            var size = AssetCatalog.PackSize(catalog, game, pack);
            var sizeLabel = AssetDownloaderWindow.Label(AssetCatalog.FormatSize(size));
            sizeLabel.Width = 84;
            sizeLabel.TextAlignment = TextAlignment.Right;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8, Margin = new Thickness(8, 0, 0, 0) };
            versions.VerticalAlignment = sizeLabel.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(versions, 1);
            Grid.SetColumn(sizeLabel, 2);
            row.Children.AddRange([check, versions, sizeLabel]);
            list.Children.Add(row);
            Checks.Add((check, game, pack, size));
        }

        var cancel = new Button { Content = Tr.App("Cancel"), IsCancel = true };
        cancel.Click += (_, _) => Close(false);
        OkButton.Click += (_, _) => Close(true);
        var footer = new DockPanel();
        var buttons = AssetDownloaderWindow.Row(12, cancel, OkButton);
        DockPanel.SetDock(buttons, DockSide.Right);
        var free = AssetDownloaderWindow.Muted(AssetDownloaderWindow.Label(window.FreeSpaceText(), scale: 0.9));
        footer.Children.AddRange([buttons, AssetDownloaderWindow.Column(2, _total, free)]);

        var layout = new DockPanel { Margin = new Thickness(24, 20) };
        var title = AssetDownloaderWindow.Label(AssetDownloaderWindow.F(Tr.App("Review {0} updates"), updates.Count), scale: 1.4, bold: true);
        var intro = AssetDownloaderWindow.Muted(AssetDownloaderWindow.Label(
            Tr.App("Newer versions of packs you have installed. Untick any you want to keep as they are."), wrap: true));
        var head = AssetDownloaderWindow.Column(12, title, intro);
        head.Margin = new Thickness(0, 0, 0, 12);
        footer.Margin = new Thickness(0, 12, 0, 0);
        DockPanel.SetDock(head, DockSide.Top);
        DockPanel.SetDock(footer, DockSide.Bottom);
        layout.Children.AddRange([head, footer, new ScrollViewer { Content = list, MaxHeight = 420 }]);
        Content = layout;
        RefreshTotal();
    }

    public List<(string Game, string Pack)> Selected() => [.. Checks.Where(c => c.Check.IsChecked == true).Select(c => (c.Game, c.Pack))];

    void RefreshTotal()
    {
        var chosen = Checks.Where(c => c.Check.IsChecked == true).ToList();
        _total.Text = $"{AssetDownloaderWindow.PackCount(chosen.Count)} · {AssetCatalog.FormatSize(chosen.Sum(c => c.Size))}";
        OkButton.Content = AssetDownloaderWindow.F(Tr.App("Update {0}"), AssetDownloaderWindow.PackCount(chosen.Count));
        OkButton.IsEnabled = chosen.Count > 0;
    }
}

public static partial class AppWindows
{
    /// <summary>Opens the asset downloader, or brings it forward, and loads the catalog (again
    /// after an error, or when it's old).</summary>
    public static AssetDownloaderWindow OpenAssetDownloader(AppServices app, Window owner)
    {
        var state = State(app);
        if (state.DownloaderWindow is null)
        {
            var window = state.DownloaderWindow = new AssetDownloaderWindow(app, state.Assets);
            window.Closed += (_, _) => state.DownloaderWindow = null;
            // The main window's, as in Python (Avalonia shows no window for a hidden owner)
            if (owner.IsVisible) window.Show(owner);
            else window.Show();
        }
        if (state.DownloaderWindow.WindowState == WindowState.Minimized) state.DownloaderWindow.WindowState = WindowState.Normal;
        state.DownloaderWindow.Activate();
        _ = state.Assets.LoadCatalog(force: state.Assets.CatalogError is not null);
        return state.DownloaderWindow;
    }
}
