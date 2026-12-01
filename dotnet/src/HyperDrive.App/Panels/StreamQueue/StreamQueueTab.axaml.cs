using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using HyperDrive.App.Controls;
using HyperDrive.App.Services;
using HyperDrive.Core;
using HyperDrive.Core.Tournament;

namespace HyperDrive.App.Panels;

/// <summary>A stream's tab of the Stream Queue panel (StreamQueueWidget.py's StreamQueueTab): its
/// scoreboard, and its queue with when each set should start, to edit and load.</summary>
public partial class StreamQueueTab : UserControl
{
    readonly AppServices _app;
    readonly StreamQueueController _queue;
    bool _updating;

    public string StreamName { get; }

    static readonly string[] Columns = ["#", "Match", "Players", "Station", "Status", "Starts"];

    public StreamQueueTab(AppServices app, StreamQueueController queue, string name)
    {
        InitializeComponent();
        _app = app;
        _queue = queue;
        StreamName = name;

        ScoreboardSelect.SetValue(ToolTip.TipProperty, Tr.App("The scoreboard showing this stream's sets. It gets the next set of the queue once its set is over, depending on the \"after a set\" option."));
        RemoveButton.SetValue(ToolTip.TipProperty, Tr.App("Takes the set out of this queue. start.gg's queue isn't changed."));
        AddCustomButton.SetValue(ToolTip.TipProperty, Tr.App("A set that isn't on start.gg, e.g. an exhibition"));
        ResetButton.SetValue(ToolTip.TipProperty, Tr.App("Back to start.gg's queue, undoing the changes made here"));
        var header = Row(Columns.Select((c, i) => i == 0 ? c : Tr.App(c)).ToArray());
        foreach (var cell in header.Children.OfType<TextBlock>()) cell.Classes.Add("muted");
        header.Children[5].SetValue(ToolTip.TipProperty, Tr.App("When the set should start, with sets taking as long as the event's last sets did"));
        Header.ColumnDefinitions = header.ColumnDefinitions;
        header.ColumnDefinitions = [];
        foreach (var cell in header.Children.ToList())
        {
            header.Children.Remove(cell);
            Header.Children.Add(cell);
        }

        ScoreboardSelect.SelectionChanged += (_, _) => ScoreboardChanged();
        LoadNextButton.Click += (_, _) => _ = _queue.LoadNext(StreamName);
        LoadButton.Click += async (_, _) => await LoadSelected();
        UpButton.Click += (_, _) => MoveSelected(-1);
        DownButton.Click += (_, _) => MoveSelected(1);
        RemoveButton.Click += (_, _) => RemoveSelected();
        AddButton.Click += async (_, _) => await AddStartggSet();
        AddCustomButton.Click += async (_, _) => await AddCustomSet();
        ResetButton.Click += async (_, _) => await Reset();
        Sets.DoubleTapped += async (_, _) => await LoadSelected();
        Sets.ContextRequested += RowMenu;
    }

    StreamConfig? Config => _queue.Model.GetStream(StreamName);

    /// <summary>The queue's key of the selected set ("set:&lt;id&gt;", "custom:..."), or null.</summary>
    public string? SelectedKey
    {
        get => (Sets.SelectedItem as ListBoxItem)?.Tag as string;
        set => Sets.SelectedItem = Sets.Items.OfType<ListBoxItem>().FirstOrDefault(i => (string?)i.Tag == value);
    }

    QueueEntry? SelectedEntry => _queue.Model.Queue(StreamName).FirstOrDefault(e => e.Key == SelectedKey);

    /// <summary>start.gg id of the selected set, or null for a set typed in by hand.</summary>
    string? SelectedSetId => SelectedEntry is { } entry && entry.Source != StreamQueueModel.SourceCustom && entry.Set["id"] is { } id
        ? Json.PyText(id) : null;

    /// <summary>Each row's cells' text, as shown.</summary>
    public List<string[]> Rows => [.. Sets.Items.OfType<ListBoxItem>().Select(i => ((Grid)i.Content!).Children.OfType<TextBlock>().Select(t => t.Text ?? "").ToArray())];

    // =====================================================
    // REFRESHING
    // =====================================================
    static Grid Row(string[] cells)
    {
        var grid = new Grid { Classes = { "row" } };
        for (var i = 0; i < cells.Length; i++)
        {
            grid.ColumnDefinitions.Add(i == 2 ? new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 120 }
                : new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "c" + i });
            var cell = new TextBlock { Text = cells[i] };
            Grid.SetColumn(cell, i);
            grid.Children.Add(cell);
        }
        return grid;
    }

    public void Refresh()
    {
        if (Config is not { } config) return;
        _updating = true;
        try
        {
            // Scoreboards
            var numbers = _app.Scoreboards.Numbers;
            ScoreboardSelect.ItemsSource = new[] { Tr.App("None") }.Concat(numbers.Select(_app.Scoreboards.Name)).ToList();
            var scoreboard = StreamQueueController.ScoreboardOf(config);
            ScoreboardSelect.SelectedIndex = scoreboard is { } n && numbers.Contains(n) ? numbers.ToList().IndexOf(n) + 1 : 0;
            LoadNextButton.IsEnabled = scoreboard is not null;

            var selected = SelectedKey;
            var onStream = _queue.OnStream().GetValueOrDefault(StreamName);
            var queue = _queue.Model.Queue(StreamName);
            var etas = _queue.Model.Estimates(StreamName, onStream, _queue.Updater.Durations);
            List<ListBoxItem> items = [];
            for (var i = 0; i < queue.Count; i++)
            {
                var entry = queue[i];
                var data = entry.Set;
                var station = data["station"];
                var cells = new[]
                {
                    (i + 1).ToString(),
                    string.Join(" - ", new[] { data["phase"], data["match"] }.Where(x => x is not null && Json.PyText(x) != "").Select(Json.PyText)),
                    StreamQueueController.SetTitle(data),
                    station is null || Json.PyText(station) is "" or "-1" ? "" : Json.PyText(station),
                    StreamQueueController.StateText(data),
                    StreamQueueController.EtaText(etas[i].Eta, etas[i].Minutes),
                };
                var isOnStream = onStream is not null && entry.Key == StreamQueueModel.SetKey(onStream);
                if (isOnStream) cells[4] = Tr.App("On stream");
                var row = Row(cells);
                if (entry.Source != StreamQueueModel.SourceStartgg)
                {
                    var players = (TextBlock)row.Children[2];
                    players.FontStyle = FontStyle.Italic;
                    players.SetValue(ToolTip.TipProperty, Tr.App("Added here, not in start.gg's queue"));
                }
                if (isOnStream)
                    foreach (var cell in row.Children.OfType<TextBlock>()) cell.FontWeight = FontWeight.Bold;
                var item = new ListBoxItem { Content = row, Tag = entry.Key };
                DragReorder.Attach(item, () => Sets.Items.OfType<ListBoxItem>().Select(i => ((Control)i, (string)i.Tag!)), target => DropOn(entry.Key, target));
                items.Add(item);
            }
            Sets.ItemsSource = items;
            SelectedKey = selected;
        }
        finally { _updating = false; }
    }

    void ScoreboardChanged()
    {
        if (_updating || ScoreboardSelect.SelectedIndex < 0) return;
        var index = ScoreboardSelect.SelectedIndex;
        _queue.SetScoreboard(StreamName, index == 0 ? null : _app.Scoreboards.Numbers[index - 1]);
    }

    // =====================================================
    // EDITING THE QUEUE
    // =====================================================
    void MoveSelected(int offset)
    {
        if (SelectedKey is not { } key) return;
        _queue.Model.Move(StreamName, key, offset);
        _queue.Update();
    }

    /// <summary>A set dragged onto another: it takes its place.</summary>
    public void DropOn(string key, string target)
    {
        var keys = _queue.Model.Queue(StreamName).Select(e => e.Key).ToList();
        var index = keys.IndexOf(target);
        if (key == target || index < 0) return;
        _queue.Model.MoveTo(StreamName, key, index);
        _queue.Update();
        SelectedKey = key;
    }

    void RemoveSelected()
    {
        if (SelectedKey is not { } key) return;
        _queue.Model.Remove(StreamName, key);
        _queue.Update();
    }

    async Task Reset()
    {
        if (!await StreamQueueDialogs.Confirm(this, Tr.App("Reset queue"), string.Format(Tr.App("Undo the changes made to {0}'s queue?"), StreamName))) return;
        _queue.Model.ResetOrder(StreamName);
        _queue.Update();
    }

    async Task AddStartggSet()
    {
        if (await StreamQueueDialogs.StartggSet(this, _app) is not { } setId) return;
        _queue.Model.AddStartggSet(StreamName, setId);
        _queue.Update();
        // Get its players and round
        _queue.Refresh();
    }

    async Task AddCustomSet()
    {
        if (await StreamQueueDialogs.CustomSet(this) is not { } set) return;
        _queue.Model.AddCustomSet(StreamName, set.Team1, set.Team2, match: set.Match);
        _queue.Update();
    }

    // =====================================================
    // LOADING SETS
    // =====================================================
    async Task LoadSelected()
    {
        if (SelectedEntry is not { } entry) return;
        var number = Config is { } config ? StreamQueueController.ScoreboardOf(config) : null;
        if (number is null)
        {
            var numbers = _app.Scoreboards.Numbers;
            if (numbers.Count == 1) number = numbers[0];
            else if (numbers.Count > 1 && await StreamQueueDialogs.Choose(this, Tr.App("Load into scoreboard"), Tr.App("Scoreboard"),
                         [.. numbers.Select(_app.Scoreboards.Name)]) is { } index)
                number = numbers[index];
            else return;
        }
        _queue.LoadEntry(entry, number.Value);
    }

    // =====================================================
    // CONTEXT MENU
    // =====================================================
    void RowMenu(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { } item) return;
        Sets.SelectedItem = item;
        e.Handled = true;
        var menu = new MenuFlyout();
        foreach (var entry in ContextMenuItems()) menu.Items.Add(entry);
        menu.ShowAt(item, showAtPointer: true);
    }

    static MenuItem Item(string header, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>The selected set's menu: loading it, moving it, and start.gg's actions.</summary>
    public List<Control> ContextMenuItems()
    {
        var key = SelectedKey;
        List<Control> items =
        [
            Item(Tr.App("Load into scoreboard"), () => _ = LoadSelected()),
            Item(Tr.App("Move to the top"), () =>
            {
                if (key is null) return;
                _queue.Model.MoveTo(StreamName, key, 0);
                _queue.Update();
            }),
            Item(Tr.App("Remove"), RemoveSelected),
        ];
        AddStartggActions(items);
        return items;
    }

    /// <summary>Calling the set, or assigning it to this stream or a station, on start.gg (with
    /// the API token of Settings > API Keys).</summary>
    void AddStartggActions(List<Control> items)
    {
        if (SelectedSetId is not { } setId || !_queue.SupportsSetActions) return;
        items.Add(new Separator());
        var startgg = new MenuItem { Header = Tr.App("On start.gg") };
        items.Add(startgg);
        if (!StartGGReporter.IsReportableSetId(setId))
        {
            startgg.IsEnabled = false;
            startgg.SetValue(ToolTip.TipProperty, Tr.App("Its bracket hasn't started on start.gg yet"));
            return;
        }
        startgg.Items.Add(Item(Tr.App("Call the set"), () => Run(StartGGReporter.KindCall, setId)));
        var stream = _queue.StartggStream(StreamName);
        var assign = Item(string.Format(Tr.App("Assign to {0}"), StreamName),
            () => Run(StartGGReporter.KindAssignStream, setId, new JsonObject { ["streamId"] = Json.PyText(stream?["id"]) }), stream is not null);
        if (stream is null) assign.SetValue(ToolTip.TipProperty, string.Format(Tr.App("start.gg has no stream named {0}"), StreamName));
        startgg.Items.Add(assign);
        var stations = new MenuItem { Header = Tr.App("Assign to station") };
        foreach (var station in _queue.StartggStations)
        {
            var label = string.Format(Tr.App("Station {0}"), Json.PyText(station["number"]));
            if (station["stream"] is { } s && Json.PyText(s) != "") label += $" ({Json.PyText(s)})";
            stations.Items.Add(Item(label, () => Run(StartGGReporter.KindAssignStation, setId, new JsonObject { ["stationId"] = Json.PyText(station["id"]) })));
        }
        stations.IsEnabled = stations.Items.Count > 0;
        startgg.Items.Add(stations);
        startgg.Items.Add(new Separator());
        startgg.Items.Add(Item(Tr.App("Update the streams and stations"), _queue.LoadStreamsStations));
    }

    async void Run(string kind, string setId, JsonObject? variables = null)
    {
        if (await _queue.RunStartggAction(kind, setId, variables) is { } error && TopLevel.GetTopLevel(this) is Window owner)
            await Views.InputDialog.Show(owner, Tr.App("start.gg"), error);
    }
}
