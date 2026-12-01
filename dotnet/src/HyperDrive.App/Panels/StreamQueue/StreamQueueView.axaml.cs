using Avalonia.Controls;
using Avalonia.Threading;
using HyperDrive.App.Controls;
using HyperDrive.App.Services;
using HyperDrive.Core.Tournament;

namespace HyperDrive.App.Panels;

/// <summary>The Stream Queue panel (StreamQueueWidget.py): the options on top, then a tab per
/// stream with its queue.</summary>
public partial class StreamQueueView : UserControl
{
    readonly AppServices _app;
    readonly StreamQueueController _queue;
    readonly Dictionary<string, (TabItem Item, StreamQueueTab Tab, TextBlock Header)> _tabs = new(StringComparer.Ordinal);
    bool _updating;

    static readonly (string Value, string Label)[] AfterSetModes =
    [
        (StreamQueueModel.AfterSetNothing, "Do nothing"),
        (StreamQueueModel.AfterSetAsk, "Ask to load the next set"),
        (StreamQueueModel.AfterSetLoadNext, "Load the next set"),
    ];

    public StreamQueueView(AppServices app)
    {
        InitializeComponent();
        _app = app;
        _queue = app.StreamQueue;
        _queue.Confirm = (title, text) => StreamQueueDialogs.Confirm(this, title, text);
        Empty.Text = Tr.App("No streams yet. Streams in start.gg's stream queue show up here, or add one with +.");
        AfterSet.ItemsSource = AfterSetModes.Select(m => Tr.App(m.Label)).ToList();
        AfterSet.SetValue(ToolTip.TipProperty, Tr.App("What happens when the set on a stream's scoreboard is over (reported, or finished on start.gg)"));

        RefreshButton.Click += (_, _) => _queue.Refresh();
        AutoRefresh.IsCheckedChanged += (_, _) =>
        {
            if (!_updating) _queue.SetAutoRefresh(AutoRefresh.IsChecked == true);
        };
        Interval.ValueChanged += (_, _) =>
        {
            if (!_updating && Interval.Value is { } v) _queue.SetInterval((int)v);
        };
        AfterSet.SelectionChanged += (_, _) =>
        {
            if (!_updating && AfterSet.SelectedIndex >= 0) _queue.SetAfterSet(AfterSetModes[AfterSet.SelectedIndex].Value);
        };
        OptionsButton.Click += (_, _) => OptionsMenu().ShowAt(OptionsButton);
        AddStreamButton.Click += async (_, _) => await AddStream();

        void Changed() => Dispatcher.UIThread.Post(UpdateTabs);
        void Status() => Dispatcher.UIThread.Post(UpdateStatus);
        void Options() => Dispatcher.UIThread.Post(UpdateOptions);
        AttachedToVisualTree += (_, _) =>
        {
            _queue.Changed += Changed;
            _queue.StatusChanged += Status;
            _queue.OptionsChanged += Options;
            UpdateOptions();
            UpdateTabs();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _queue.Changed -= Changed;
            _queue.StatusChanged -= Status;
            _queue.OptionsChanged -= Options;
        };
        UpdateOptions();
        UpdateTabs();
    }

    public StreamQueueController Queue => _queue;

    /// <summary>The tab of each stream, in their order.</summary>
    public IEnumerable<StreamQueueTab> StreamTabs => Tabs.Items.OfType<TabItem>().Select(i => (StreamQueueTab)i.Content!);

    void UpdateOptions()
    {
        _updating = true;
        try
        {
            AutoRefresh.IsChecked = _queue.AutoRefresh;
            Interval.Value = _queue.Interval;
            AfterSet.SelectedIndex = Math.Max(0, Array.FindIndex(AfterSetModes, m => m.Value == _queue.Model.AfterSet));
        }
        finally { _updating = false; }
    }

    void UpdateStatus()
    {
        var (text, error) = _queue.Status();
        Status.Text = text;
        Status.SetValue(ToolTip.TipProperty, error);
    }

    // =====================================================
    // TABS
    // =====================================================
    void UpdateTabs()
    {
        var names = _queue.Model.Streams.Select(s => s.Name).ToList();
        // Tabs of streams that are gone
        foreach (var name in _tabs.Keys.Where(n => !names.Contains(n)).ToList())
        {
            Tabs.Items.Remove(_tabs[name].Item);
            _tabs.Remove(name);
        }
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            if (!_tabs.TryGetValue(name, out var tab))
            {
                var header = new TextBlock { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
                var close = new Button { Content = "×", Classes = { "bar" }, Padding = new Avalonia.Thickness(4, 0), Margin = new Avalonia.Thickness(6, 0, 0, 0) };
                close.SetValue(ToolTip.TipProperty, Tr.App("Remove stream"));
                close.Click += async (_, _) => await CloseTab(name);
                var content = new StreamQueueTab(_app, _queue, name);
                var item = new TabItem
                {
                    Header = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { header, close } },
                    Content = content,
                };
                // Dragged onto another tab, the stream takes its place
                DragReorder.Attach(item, () => _tabs.Values.Select(t => ((Control)t.Item, t.Tab.StreamName)), target => MoveStream(name, target));
                _tabs[name] = tab = (item, content, header);
                Tabs.Items.Insert(Math.Min(i, Tabs.Items.Count), item);
            }
            else if (Tabs.Items.IndexOf(tab.Item) != i)
            {
                var selected = Tabs.SelectedItem;
                Tabs.Items.Remove(tab.Item);
                Tabs.Items.Insert(i, tab.Item);
                Tabs.SelectedItem = selected;
            }
            var config = _queue.Model.GetStream(name)!;
            tab.Header.Text = StreamQueueController.ScoreboardOf(config) is { } n ? $"{name} → {_app.Scoreboards.Name(n)}" : name;
            tab.Tab.Refresh();
        }
        if (Tabs.SelectedIndex < 0 && Tabs.Items.Count > 0) Tabs.SelectedIndex = 0;
        Tabs.IsVisible = names.Count > 0;
        Empty.IsVisible = names.Count == 0;
        UpdateStatus();
    }

    /// <summary>A stream's tab dragged onto another's: it takes its place.</summary>
    public void MoveStream(string name, string target)
    {
        var names = _queue.Model.Streams.Select(s => s.Name).ToList();
        if (name == target || names.IndexOf(target) < 0 || names.IndexOf(name) < 0) return;
        _queue.Model.MoveStream(name, names.IndexOf(target) - names.IndexOf(name));
        _queue.Update();
        if (_tabs.TryGetValue(name, out var tab)) Tabs.SelectedItem = tab.Item;
    }

    async Task CloseTab(string name)
    {
        if (await StreamQueueDialogs.Confirm(this, Tr.App("Remove stream"),
                string.Format(Tr.App("Remove {0}? start.gg's streams can be added back with +."), name)))
            _queue.RemoveStream(name);
    }

    async Task AddStream()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var name = await Views.InputDialog.Ask(owner, Tr.App("Add stream"),
            Tr.App("Stream name (e.g. the Twitch channel). A stream in start.gg's stream queue gets its queue."));
        if (string.IsNullOrWhiteSpace(name)) return;
        _queue.AddStream(name.Trim());
        if (_queue.Model.GetStream(name.Trim()) is { } config && _tabs.TryGetValue(config.Name, out var tab)) Tabs.SelectedItem = tab.Item;
    }

    MenuFlyout OptionsMenu()
    {
        var menu = new MenuFlyout();
        var autoAdd = new MenuItem
        {
            Header = Tr.App("Add start.gg's streams automatically"), ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = _queue.Model.AutoAddStreams,
        };
        autoAdd.Click += (_, _) => _queue.SetAutoAdd(!_queue.Model.AutoAddStreams);
        menu.Items.Add(autoAdd);
        var add = new MenuItem { Header = Tr.App("Add stream...") };
        add.Click += async (_, _) => await AddStream();
        menu.Items.Add(add);
        return menu;
    }
}
