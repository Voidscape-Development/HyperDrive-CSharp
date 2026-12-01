using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.Core;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>The tournament's streams and stations, to have a scoreboard follow one's sets
/// (SelectStationWindow.py, a first version: a list instead of its cards).</summary>
public partial class SelectStationWindow : Window
{
    readonly AppServices _app;
    readonly ScoreboardView _scoreboard;
    List<JsonObject> _entries = [];
    bool _loading;

    /// <summary>Fetches the streams and stations; the tournament's by default.</summary>
    public Action Fetch { get; set; }

    // For the designer
    public SelectStationWindow() : this(null!, null!) { }

    public SelectStationWindow(AppServices app, ScoreboardView scoreboard)
    {
        InitializeComponent();
        (_app, _scoreboard) = (app, scoreboard);
        Fetch = () => _ = _app.Tournament.LoadStations();
        if (app is null) return;
        SearchBar.TextChanged += (_, _) => Rebuild();
        StationList.SelectionChanged += (_, _) => TrackButton.IsEnabled = SelectedEntry is not null;
        StationList.DoubleTapped += (_, _) => StartTracking();
        TrackButton.Click += (_, _) => StartTracking();
        CancelButton.Click += (_, _) => Close();
        app.Tournament.GetStationsFinished += StationsFinished;
        Closed += (_, _) => app.Tournament.GetStationsFinished -= StationsFinished;
    }

    void StationsFinished(JsonArray stations) => Dispatcher.UIThread.Post(() => SetStations(stations));

    public void LoadStations()
    {
        _loading = true;
        _entries = [];
        Rebuild();
        Fetch();
    }

    public void SetStations(JsonArray stations)
    {
        _loading = false;
        // Streams first, then stations by number
        _entries = [.. stations.OfType<JsonObject>().OrderBy(e => Py.Str(e["type"]) != SetInfo.ModeStream)
            .ThenBy(e => Py.Int(e["identifier"]) ?? int.MaxValue).ThenBy(e => Py.Str(e["identifier"]), StringComparer.OrdinalIgnoreCase)];
        Rebuild();
    }

    static string EntryText(JsonObject e) => Py.Str(e["type"]) == SetInfo.ModeStream
        ? Py.App("Stream {0}", Py.Str(e["identifier"]))
        : Py.App("Station {0}", Py.Str(e["identifier"])) + (Json.Truthy(e["stream"]) ? $"  ·  {Py.Str(e["stream"])}" : "");

    void Rebuild()
    {
        var words = (SearchBar.Text ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var items = _entries.Where(e => words.All(EntryText(e).ToLowerInvariant().Contains))
            .Select(e => new ListBoxItem { Tag = e, Content = EntryText(e) }).ToList();
        StationList.ItemsSource = items;
        StationList.SelectedItem = items.FirstOrDefault();
        EmptyLabel.IsVisible = items.Count == 0;
        EmptyLabel.Text = Tr.App(_loading ? "Fetching streams and stations..." : "There are no streams or stations to show.");
    }

    public IEnumerable<string> Entries => StationList.Items.OfType<ListBoxItem>().Select(i => (string)i.Content!);
    public JsonObject? SelectedEntry => (StationList.SelectedItem as ListBoxItem)?.Tag as JsonObject;

    public bool StartFromNext
    {
        get => WaitForNext.IsChecked == true;
        set => WaitForNext.IsChecked = value;
    }

    public void StartTracking()
    {
        if (SelectedEntry is not { } entry) return;
        var station = entry.DeepClone().AsObject();
        // Read before the window closes
        station["wait_for_next"] = StartFromNext;
        Close();
        _scoreboard.LoadStationSets(station);
    }
}
