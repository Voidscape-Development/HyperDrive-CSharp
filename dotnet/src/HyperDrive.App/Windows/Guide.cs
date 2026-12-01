using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using HyperDrive.App.Views;
using HyperDrive.Core.Help;
using Microsoft.Extensions.Logging;

using DockSide = Avalonia.Controls.Dock;

namespace HyperDrive.App.Windows;

/// <summary>
/// The guide (WikiWindow.py): the pages of docs/wiki with a contents sidebar, search, and back and
/// forward. Links to other pages open here, links to websites in the browser, and
/// hyperdrive://open/&lt;target&gt; links open the part of the app they name (AppLinks).
/// </summary>
public sealed class GuideWindow : Window
{
    static string T(string text) => Tr.T("wiki", text);

    readonly AppServices _app;
    readonly Wiki _wiki;
    // [(page, anchor)] and the position in it
    readonly List<(string Page, string? Anchor)> _history = [];
    int _historyIndex = -1;
    bool _selecting;

    /// <summary>target: what opens it, given the argument of target/argument links.</summary>
    public Dictionary<string, Action<string?>> AppLinks { get; } = [];
    public string? Page { get; private set; }
    public Button BackButton { get; }
    public Button ForwardButton { get; }
    public TextBox Search { get; }
    public ListBox Contents { get; } = new();
    public ListBox Results { get; } = new();
    public MarkdownView View { get; } = new() { Margin = new Thickness(28, 20, 28, 40), MaxWidth = 920, HorizontalAlignment = HorizontalAlignment.Left };
    public ScrollViewer Scroll { get; }
    public TextBlock Status { get; } = new() { Classes = { "muted" }, Margin = new Thickness(10, 4), TextTrimming = TextTrimming.CharacterEllipsis };
    /// <summary>The pages the search found, best first.</summary>
    public List<string> ResultPages { get; } = [];

    public GuideWindow(AppServices app)
    {
        _app = app;
        _wiki = app.Wiki;
        Title = T("HyperDrive Guide");
        Width = 1000;
        Height = 700;
        this[!BackgroundProperty] = this.GetResourceObservable("HdWindow").ToBinding();
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://HyperDrive.App/Assets/icon.ico")));
        View.ImageFolder = Path.Combine(app.Root, Wiki.WikiDir);
        View.LinkClicked += LinkClicked;
        View.LinkHovered += LinkHovered;

        BackButton = ToolButton("arrow_left", T("Back"), () => Navigate(-1));
        ForwardButton = ToolButton("arrow_right", T("Forward"), () => Navigate(1));
        var home = ToolButton("home", T("Home"), () => ShowPage(Wiki.HomePage));
        Search = new TextBox { PlaceholderText = T("Search the guide"), Margin = new Thickness(6, 0, 0, 0) };
        Search.TextChanged += (_, _) => UpdateSearch();
        Search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) OpenFirstResult();
            else if (e.Key == Key.Escape) Search.Text = "";
        };
        var toolbar = new DockPanel { Margin = new Thickness(8, 8, 8, 6) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        buttons.Children.AddRange([BackButton, ForwardButton, home]);
        DockPanel.SetDock(buttons, DockSide.Left);
        toolbar.Children.AddRange([buttons, Search]);

        Contents.SelectionChanged += (_, _) =>
        {
            if (!_selecting && Contents.SelectedItem is ListBoxItem { Tag: string page }) ShowPage(page);
        };
        Results.SelectionChanged += (_, _) =>
        {
            if (!_selecting && Results.SelectedItem is ListBoxItem { Tag: string page }) ShowPage(page, highlight: Search.Text);
        };
        Results.IsVisible = false;
        AssetDownloaderWindow.SoftSelection(Contents);
        AssetDownloaderWindow.SoftSelection(Results);
        var sidebar = new Panel { Children = { Contents, Results } };
        Scroll = new ScrollViewer { Content = View };
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("260,Auto,*") };
        var splitter = new GridSplitter { Width = 4, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitter, 1);
        var page = new Border { BorderThickness = new Thickness(1, 1, 0, 0), Child = Scroll };
        page[!Border.BorderBrushProperty] = page.GetResourceObservable("HdBorder").ToBinding();
        page[!Border.BackgroundProperty] = page.GetResourceObservable("HdSurface").ToBinding();
        Grid.SetColumn(page, 2);
        body.Children.AddRange([sidebar, splitter, page]);

        var layout = new DockPanel();
        DockPanel.SetDock(toolbar, DockSide.Top);
        DockPanel.SetDock(Status, DockSide.Bottom);
        layout.Children.AddRange([toolbar, Status, body]);
        Content = layout;

        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.F, KeyModifiers.Control), Command = new Command(() => { Search.Focus(); Search.SelectAll(); }) });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.Left, KeyModifiers.Alt), Command = new Command(() => Navigate(-1)) });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.Right, KeyModifiers.Alt), Command = new Command(() => Navigate(1)) });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.Home, KeyModifiers.Alt), Command = new Command(() => ShowPage(Wiki.HomePage)) });

        FillContents();
        UpdateButtons();
    }

    static Button ToolButton(string icon, string tip, Action click)
    {
        var button = new Button { Content = new Icon { Kind = icon }, Classes = { "bar" } };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    void FillContents()
    {
        var items = new List<ListBoxItem>();
        foreach (var (title, pages) in _wiki.Sections())
        {
            items.Add(new ListBoxItem
            {
                Content = new TextBlock { Text = title, FontWeight = FontWeight.Bold, Classes = { "muted" } },
                IsHitTestVisible = false, Focusable = false, Margin = new Thickness(0, items.Count == 0 ? 0 : 8, 0, 0),
            });
            items.AddRange(pages.Select(p => new ListBoxItem { Content = p.Title, Tag = p.Name, Padding = new Thickness(18, 4, 8, 4) }));
        }
        Contents.ItemsSource = items;
    }

    // =====================================================
    // APP LINKS
    // =====================================================
    /// <summary>Opens what a hyperdrive://open/target link names: "settings/api-keys" is the
    /// "settings" link, given "api-keys".</summary>
    public void OpenInApp(string target)
    {
        var slash = target.IndexOf('/');
        var (name, argument) = slash < 0 ? (target, null) : (target[..slash], target[(slash + 1)..]);
        if (!AppLinks.TryGetValue(name, out var open))
        {
            _app.Log.LogWarning("The guide links to {Target}, which isn't a part of the app", target);
            Status.Text = T("This version of HyperDrive can't open {0}.").Replace("{0}", target);
            return;
        }
        try { open(string.IsNullOrEmpty(argument) ? null : argument); }
        catch (Exception e) { _app.Log.LogError(e, "Could not open {Target} from the guide", target); }
    }

    // =====================================================
    // NAVIGATION
    // =====================================================
    /// <summary>Shows the window, on the page if given.</summary>
    public void Open(string? page = null, string? anchor = null)
    {
        if (page is not null) ShowPage(page, anchor);
        else if (Page is null) ShowPage(Wiki.HomePage);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void ShowPage(string page, string? anchor = null, bool addToHistory = true, string? highlight = null)
    {
        if (_wiki.Document(page) is not { } document)
        {
            _app.Log.LogWarning("The guide has no page named {Page}", page);
            Status.Text = T("The page {0} doesn't exist.").Replace("{0}", page);
            return;
        }
        if (page != Page || !addToHistory) View.Show(document);
        Page = page;

        if (addToHistory)
        {
            _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
            if (_history.Count == 0 || _history[^1] != (page, anchor)) _history.Add((page, anchor));
            _historyIndex = _history.Count - 1;
        }

        Control? target = anchor is not null ? View.Anchors.GetValueOrDefault(anchor) : null;
        // Selects the first match, which also shows where it is
        if (!string.IsNullOrWhiteSpace(highlight)) target = View.Find(highlight.Split(' ', StringSplitOptions.RemoveEmptyEntries)) ?? target;
        View.ScrollTo(Scroll, target);

        _selecting = true;
        Contents.SelectedItem = Contents.ItemsSource?.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag as string == page);
        _selecting = false;
        Title = $"{_wiki.Get(page)!.Title} - " + T("HyperDrive Guide");
        Status.Text = "";
        UpdateButtons();
    }

    public void Navigate(int step)
    {
        var index = _historyIndex + step;
        if (index < 0 || index >= _history.Count) return;
        _historyIndex = index;
        var (page, anchor) = _history[index];
        ShowPage(page, anchor, addToHistory: false);
    }

    void UpdateButtons()
    {
        BackButton.IsEnabled = _historyIndex > 0;
        ForwardButton.IsEnabled = _historyIndex < _history.Count - 1;
    }

    public void LinkClicked(string href)
    {
        if (Wiki.AppLinkTarget(href) is { } target)
        {
            OpenInApp(target);
            return;
        }
        if (href.StartsWith('#'))
        {
            ShowPage(Page ?? Wiki.HomePage, href[1..]);
            return;
        }
        if (Wiki.PageLink(href) is var (page, anchor))
        {
            ShowPage(page, anchor == "" ? null : anchor);
            return;
        }
        AppWindows.OpenUrl(this, href);
    }

    void LinkHovered(string? href) => Status.Text = href switch
    {
        null => "",
        _ when Wiki.AppLinkTarget(href) is not null => T("Opens it in HyperDrive"),
        _ when Wiki.PageLink(href) is null && !href.StartsWith('#') => href,
        _ => "",
    };

    // =====================================================
    // SEARCH
    // =====================================================
    void UpdateSearch()
    {
        var query = Search.Text ?? "";
        Contents.IsVisible = query.Trim() == "";
        Results.IsVisible = !Contents.IsVisible;
        if (Contents.IsVisible) return;
        var results = _wiki.Search(query, snippetWidth: 120);
        ResultPages.Clear();
        ResultPages.AddRange(results.Select(r => r.Page.Name));
        _selecting = true;
        Results.ItemsSource = results.Count == 0
            ? [new ListBoxItem { Content = new TextBlock { Text = T("No pages match your search."), TextWrapping = TextWrapping.Wrap }, IsHitTestVisible = false }]
            : results.Select(r =>
            {
                var snippet = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "muted" }, FontSize = 12 };
                snippet.Inlines!.AddRange(Highlight(r.Snippet, query));
                var item = new StackPanel { Spacing = 2, Children = { new TextBlock { Text = r.Page.Title, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap }, snippet } };
                return new ListBoxItem { Content = item, Tag = r.Page.Name, Padding = new Thickness(8, 6) };
            }).ToList();
        _selecting = false;
    }

    /// <summary>The text with the words of the search in bold.</summary>
    public static List<Run> Highlight(string text, string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var runs = new List<Run>();
        var start = 0;
        while (start < text.Length)
        {
            var (index, length) = words.Select(w => (Index: text.IndexOf(w, start, StringComparison.OrdinalIgnoreCase), w.Length))
                .Where(m => m.Index >= 0).OrderBy(m => m.Index).FirstOrDefault((text.Length, 0));
            if (index > start) runs.Add(new Run(text[start..index]));
            if (length > 0) runs.Add(new Run(text.Substring(index, length)) { FontWeight = FontWeight.Bold });
            start = index + length;
        }
        return runs;
    }

    public void OpenFirstResult()
    {
        if (Results.IsVisible && ResultPages.Count > 0) ShowPage(ResultPages[0], highlight: Search.Text);
    }

    sealed class Command(Action action) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
    }
}

public static partial class AppWindows
{
    /// <summary>Opens the guide, at a page when given, or brings it forward.</summary>
    public static GuideWindow OpenGuide(AppServices app, Window owner, string? page = null)
    {
        var state = State(app);
        if (state.Guide is null)
        {
            var guide = state.Guide = new GuideWindow(app);
            foreach (var (target, open) in GuideLinks(app, owner)) guide.AppLinks[target] = open;
            guide.Closed += (_, _) => state.Guide = null;
            guide.Show();
        }
        state.Guide.Open(page);
        return state.Guide;
    }

    /// <summary>The main window's panels the guide's links name (HyperDrive.py's RegisterGuideLinks).</summary>
    public static readonly Dictionary<string, string> GuidePanels = new()
    {
        ["scoreboard"] = "scoreboard", ["stage-strike"] = "stage", ["commentary"] = "commentary",
        ["tournament-info"] = "tournament_info", ["team-battle"] = "team_battle", ["player-list"] = "player_list",
        ["bracket"] = "bracket", ["stream-queue"] = "stream_queue", ["display-controls"] = "display_controls",
    };

    /// <summary>What the guide's hyperdrive://open/&lt;target&gt; links open.</summary>
    public static Dictionary<string, Action<string?>> GuideLinks(AppServices app, Window main)
    {
        var links = GuidePanels.ToDictionary(p => p.Key, p => (Action<string?>)(_ => (main as MainWindow)?.ShowPanel(p.Value)));
        // settings/<page> opens a page of the settings, e.g. settings/api-keys
        links["settings"] = page => OpenSettings(app, main, page);
        links["player-database"] = _ => OpenPlayerDatabase(app, main);
        links["seed-editor"] = _ => OpenPlayerDatabase(app, main, 1);
        links["layout-themes"] = _ => OpenLayoutThemes(app, main);
        links["download-assets"] = _ => OpenAssetDownloader(app, main);
        links["set-tournament"] = async _ =>
        {
            var url = await InputDialog.Ask(main, Tr.App("Set tournament"), Tr.App("The event's link (start.gg):"),
                app.Settings.Get<string?>("TOURNAMENT_URL", null) ?? "");
            if (url is not null) app.WebActions.LoadTournament(url);
        };
        links["about"] = _ => OpenAbout(app, main);
        return links;
    }
}
