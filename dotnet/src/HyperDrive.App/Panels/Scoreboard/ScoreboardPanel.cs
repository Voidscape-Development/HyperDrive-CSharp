using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HyperDrive.App.Docking;
using HyperDrive.App.Panels.Scoreboard;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;

namespace HyperDrive.App.Panels;

/// <summary>
/// The Scoreboard Manager panel (ScoreboardManager.py): a tab per scoreboard, 1 to 10, added and
/// removed from the tabs' bar and renamed by double-clicking or right-clicking a tab. The
/// scoreboards themselves are made through app.Scoreboards, which may be before the panel is shown.
/// </summary>
public sealed class ScoreboardPanel : AppPanel
{
    readonly List<ScoreboardView> _views = [];
    TabControl? _tabs;
    Button? _add, _remove;

    public ScoreboardLists Lists { get; }

    public ScoreboardPanel(AppServices app) : base(app, "scoreboard", "Scoreboard Manager")
    {
        Lists = ScoreboardLists.Shared(app);
        // The dashboard adds and removes scoreboards from the web server's threads
        app.Scoreboards.Create = number => OnUi(() =>
        {
            var view = new ScoreboardView(app, Lists, number);
            _views.Add(view);
            return view;
        });
        app.Scoreboards.Added += number => OnUi(() =>
        {
            if (app.Scoreboards.Get(number) is ScoreboardView view && _views.Contains(view)) AddTab(view);
            return true;
        });
        app.Scoreboards.Removed += number => OnUi(() =>
        {
            if (number > _views.Count) return false;
            var view = _views[number - 1];
            view.Remove();
            _views.Remove(view);
            if (_tabs is not null && _tabs.Items.Count >= number) _tabs.Items.RemoveAt(number - 1);
            UpdateButtons();
            return true;
        });
        app.Scoreboards.NamesChanged += () => OnUi(() =>
        {
            if (_tabs is null) return false;
            foreach (var (item, i) in _tabs.Items.OfType<TabItem>().Select((t, i) => (t, i))) item.Header = Header(i + 1);
            return true;
        });
    }

    static T OnUi<T>(Func<T> action) => Dispatcher.UIThread.CheckAccess() ? action() : Dispatcher.UIThread.Invoke(action);

    public IReadOnlyList<ScoreboardView> Boards => _views;

    public override Control CreateView()
    {
        _tabs = new TabControl { Padding = new Avalonia.Thickness(0) };
        foreach (var view in _views) AddTab(view);
        _add = BarButton("plus", Tr.App("Add a scoreboard"), () => App.Scoreboards.SetAmount(App.Scoreboards.Count + 1));
        _remove = BarButton("cancel", Tr.App("Remove the last scoreboard"), () => App.Scoreboards.SetAmount(App.Scoreboards.Count - 1));
        UpdateButtons();
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Avalonia.Thickness(4), Children = { _add, _remove },
        };
        return new Panel { Children = { _tabs, buttons } };
    }

    static Button BarButton(string icon, string tip, Action click)
    {
        var button = new Button { Classes = { "bar" }, Content = new Icon { Kind = icon } };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    void UpdateButtons()
    {
        if (_add is null || _remove is null) return;
        _add.IsEnabled = App.Scoreboards.Count < Services.Scoreboards.Max;
        _remove.IsEnabled = App.Scoreboards.Count > 1;
    }

    Control Header(int number)
    {
        var text = new TextBlock { Text = App.Scoreboards.Name(number), VerticalAlignment = VerticalAlignment.Center };
        var header = new Border { Background = Brushes.Transparent, Child = text };
        header.DoubleTapped += async (_, _) => await Rename(number);
        var menu = new ContextMenu();
        var rename = new MenuItem { Header = Tr.App("Rename...") };
        rename.Click += async (_, _) => await Rename(number);
        menu.Items.Add(rename);
        header.ContextMenu = menu;
        return header;
    }

    void AddTab(ScoreboardView view)
    {
        if (_tabs is null) return;
        if (view.Parent is ContentControl parent) parent.Content = null;
        _tabs.Items.Add(new TabItem { Header = Header(view.Number), Content = view, FontSize = 14, Padding = new Avalonia.Thickness(10, 4), MinHeight = 32 });
        UpdateButtons();
    }

    async Task Rename(int number)
    {
        if (_tabs is null || TopLevel.GetTopLevel(_tabs) is not Window owner) return;
        var name = await Views.InputDialog.Ask(owner, Tr.App("Rename"), Tr.App("The scoreboard's name (empty for its number):"),
            App.Scoreboards.Name(number));
        if (name is not null) App.Scoreboards.SetName(number, name);
    }
}
