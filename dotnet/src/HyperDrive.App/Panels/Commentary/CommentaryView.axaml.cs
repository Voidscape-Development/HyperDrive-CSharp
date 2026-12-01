using Avalonia.Controls;
using Avalonia.Input;
using HyperDrive.App.Panels.Stage;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels.Commentary;

/// <summary>The Commentary panel's view: the options of <see cref="Commentators"/> and a card per
/// commentator.</summary>
public partial class CommentaryView : UserControl
{
    public const double CardWidth = 460;

    readonly AppServices _app;
    readonly Commentators _model;
    bool _updating;

    public string DashboardUrl { get; } = "";
    public IEnumerable<CommentatorCard> CardViews => Cards.Children.OfType<CommentatorCard>();

    public CommentaryView() : this(null!) { }

    public CommentaryView(AppServices app)
    {
        _app = app;
        _model = app?.WebActions.Commentary!;
        InitializeComponent();
        if (app is null) return;

        CommentatorCount.ValueChanged += (_, e) =>
        {
            if (!_updating && e.NewValue is { } v) _model.SetCount((int)v);
        };
        CharacterCount.ValueChanged += (_, e) =>
        {
            if (!_updating && e.NewValue is { } v) _model.SetCharacters((int)v);
        };

        // Which fields the cards show, and compact cards
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuItem { Header = Tr.App("Players"), IsEnabled = false });
        foreach (var (label, _, setting) in Commentators.Elements)
        {
            var item = new MenuItem { Header = Tr.App(label), ToggleType = MenuItemToggleType.CheckBox, IsChecked = _model.Shown[setting], Tag = setting };
            item.Click += (_, _) => _model.SetShown(setting, item.IsChecked);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var compact = new MenuItem { Header = Tr.App("Compact player cards"), ToggleType = MenuItemToggleType.CheckBox, IsChecked = _model.Compact };
        compact.Click += (_, _) => _model.SetCompact(compact.IsChecked);
        menu.Items.Add(compact);
        DisplayButton.Flyout = menu;

        DashboardUrl = $"http://{StageView.LocalIp()}:{app.Settings.Get("general.webserver_port", 5500)}/commentary-dashboard";
        var text = Tr.App("Open {0} in a browser for the commentary dashboard: the players' info and stats, and what's up next.");
        var at = text.IndexOf("{0}", StringComparison.Ordinal);
        (DashboardBefore.Text, DashboardLink.Text, DashboardAfter.Text) = at < 0
            ? (text + " ", DashboardUrl, "") : (text[..at], DashboardUrl, text[(at + 3)..]);
        var dashboard = (TextBlock)DashboardLink.Parent!;
        dashboard.Cursor = new Cursor(StandardCursorType.Hand);
        dashboard.PointerReleased += (_, _) => TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(new Uri(DashboardUrl));

        _model.Changed += Refresh;
        Refresh();
    }

    /// <summary>A card per commentator, made again only for those added.</summary>
    void Refresh()
    {
        _updating = true;
        try
        {
            CommentatorCount.Value = _model.Count;
            CharacterCount.Value = _model.CharactersPerPlayer;
            var cards = CardViews.ToList();
            for (var i = 0; i < cards.Count; i++)
                if (i >= _model.Count || cards[i].Commentator != _model.All[i]) Cards.Children.Remove(cards[i]);
            for (var i = Cards.Children.Count; i < _model.Count; i++)
                Cards.Children.Add(new CommentatorCard(_app, _model, _model.All[i]) { Width = CardWidth });
            foreach (var card in CardViews) card.Refresh();
        }
        finally { _updating = false; }
    }
}
