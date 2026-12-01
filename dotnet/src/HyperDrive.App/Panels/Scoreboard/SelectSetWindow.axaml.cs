using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Services;
using HyperDrive.Core;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>
/// The tournament's sets, to load one on a scoreboard (SelectSetWindow.py): grouped by status (in
/// progress, called, upcoming, completed), searched and filtered by stream, station and phase, with
/// the set picked shown on the side. The completed sets are only fetched once they're asked for.
/// </summary>
public partial class SelectSetWindow : Window
{
    readonly AppServices _app;
    readonly ScoreboardView _scoreboard;
    readonly List<ToggleButton> _showButtons = [];
    List<JsonObject> _sets = [];
    bool _loading, _fetchedFinished;

    public string Showing { get; private set; } = SetInfo.ShowNotFinished;

    /// <summary>Fetches the sets, with the finished ones or not; the tournament's by default.</summary>
    public Action<bool> Fetch { get; set; }

    // For the designer
    public SelectSetWindow() : this(null!, null!) { }

    public SelectSetWindow(AppServices app, ScoreboardView scoreboard)
    {
        InitializeComponent();
        (_app, _scoreboard) = (app, scoreboard);
        Fetch = finished => _ = _app.Tournament.LoadSets(finished);
        if (app is null) return;

        foreach (var (show, name) in new[] { (SetInfo.ShowNotFinished, "Not finished"), (SetInfo.ShowInProgress, "In progress"),
                     (SetInfo.ShowCompleted, "Completed"), (SetInfo.ShowAll, "All") })
        {
            var button = new ToggleButton { Content = Tr.App(name), IsChecked = show == Showing };
            button.Click += (_, _) => SetShowing(show);
            _showButtons.Add(button);
            ShowButtons.Children.Add(button);
        }
        FillFilter(StreamFilter, Tr.App("Stream"), []);
        FillFilter(StationFilter, Tr.App("Station"), []);
        FillFilter(PhaseFilter, Tr.App("Phase"), []);
        foreach (var filter in new[] { StreamFilter, StationFilter, PhaseFilter }) filter.SelectionChanged += (_, _) => Rebuild();
        HideEmptySlots.IsCheckedChanged += (_, _) => Rebuild();
        SearchBar.TextChanged += (_, _) => Rebuild();
        SearchBar.KeyDown += (_, e) => Key(e);
        SetList.AddHandler(KeyDownEvent, (_, e) => Key(e), RoutingStrategies.Tunnel);
        SetList.SelectionChanged += (_, _) => ShowSelected();
        SetList.DoubleTapped += (_, _) => LoadSelectedSet();
        RefreshButton.Click += (_, _) => LoadSets();
        LoadButton.Click += (_, _) => LoadSelectedSet();
        CancelButton.Click += (_, _) => Close();
        app.Tournament.SetsDataUpdated += SetsDataUpdated;
        Closed += (_, _) =>
        {
            app.Tournament.SetsDataUpdated -= SetsDataUpdated;
            // The sets being loaded are dropped
            app.Tournament.CancelLoadSets();
        };
        Opened += (_, _) =>
        {
            SearchBar.Focus();
            SearchBar.SelectAll();
        };
        // As the setting says, each time the window opens; changed for one set only
        KeepUpdated.IsChecked = !app.Settings.Get("general.disable_autoupdate", false);
        Rebuild();
    }

    void SetsDataUpdated(JsonObject data) => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetsUpdated(data));

    void Key(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Avalonia.Input.Key.Enter or Avalonia.Input.Key.Return:
                LoadSelectedSet();
                e.Handled = true;
                break;
            // Up and down pick a set from the search bar too
            case Avalonia.Input.Key.Up or Avalonia.Input.Key.Down:
                MoveSelection(e.Key == Avalonia.Input.Key.Up ? -1 : 1);
                e.Handled = true;
                break;
        }
    }

    // =====================================================
    // FILTERS
    // =====================================================
    static void FillFilter(ComboBox combo, string name, List<string> values)
    {
        // What was picked stays, while the sets still have it
        var current = FilterValue(combo);
        combo.Tag = name;
        combo.ItemsSource = new List<string> { Py.Format(Tr.App("{0}: Any"), name) }.Concat(values).ToList();
        var index = current is null ? 0 : values.IndexOf(current) + 1;
        combo.SelectedIndex = Math.Max(0, index);
    }

    static string? FilterValue(ComboBox combo) => combo.SelectedIndex > 0 ? combo.SelectedItem as string : null;

    public void SetFilter(string filter, string? value)
    {
        var combo = filter switch { "stream" => StreamFilter, "station" => StationFilter, _ => PhaseFilter };
        combo.SelectedIndex = value is null ? 0 : Math.Max(0, (combo.ItemsSource as List<string> ?? []).IndexOf(value));
    }

    public string? Filter(string filter) => FilterValue(filter switch { "stream" => StreamFilter, "station" => StationFilter, _ => PhaseFilter });

    public string SearchText
    {
        get => SearchBar.Text ?? "";
        set => SearchBar.Text = value;
    }

    public bool HideEmpty
    {
        get => HideEmptySlots.IsChecked == true;
        set => HideEmptySlots.IsChecked = value;
    }

    public bool KeepScoresUpdated
    {
        get => KeepUpdated.IsChecked == true;
        set => KeepUpdated.IsChecked = value;
    }

    // =====================================================
    // FETCHING
    // =====================================================
    public void LoadSets()
    {
        _fetchedFinished = SetInfo.ShownStatuses[Showing].Contains(SetInfo.Completed);
        _sets = [];
        SetLoading(true);
        Rebuild();
        Fetch(_fetchedFinished);
    }

    void SetLoading(bool loading, int progress = 0, int total = 0)
    {
        _loading = loading;
        Loading.IsVisible = loading;
        // No total yet: a busy bar
        Progress.IsIndeterminate = total <= 0;
        Progress.Maximum = Math.Max(total, 1);
        Progress.Value = progress;
        StatusLabel.Text = !loading ? "" : total > 0 ? Py.App("Fetching sets...({0}/{1})", progress, total) : Tr.App("Fetching sets...");
        RefreshButton.IsEnabled = !loading;
    }

    public bool IsLoading => _loading;
    public (double Value, double Maximum) ProgressValue => (Progress.Value, Progress.Maximum);

    /// <summary>The sets came (TournamentDataManager.SetsDataUpdated): pages one at a time, then the sets.</summary>
    public void SetsUpdated(JsonObject data)
    {
        var (progress, total) = (Py.Int(data["progress"]) ?? 0, Py.Int(data["totalPages"]) ?? 0);
        if (progress < total)
        {
            SetLoading(true, progress, total);
            return;
        }
        SetLoading(false);
        _sets = [.. (data["sets"] as JsonArray ?? []).OfType<JsonObject>()];
        if (data["error"] is { } error)
        {
            // The sets couldn't be loaded, which isn't an event without sets
            UpdatedLabel.Text = Tr.App("Couldn't load the sets");
            ToolTip.SetTip(UpdatedLabel, Py.Str(error));
        }
        else
        {
            ToolTip.SetTip(UpdatedLabel, null);
            UpdatedLabel.Text = Py.App("Updated at {0}", DateTime.Now.ToShortTimeString());
        }
        var (streams, stations, phases) = SetInfo.FilterOptions(_sets);
        FillFilter(StreamFilter, Tr.App("Stream"), streams);
        FillFilter(StationFilter, Tr.App("Station"), stations);
        FillFilter(PhaseFilter, Tr.App("Phase"), phases);
        Rebuild();
    }

    public void SetShowing(string showing)
    {
        Showing = showing;
        foreach (var (button, show) in _showButtons.Zip(new[] { SetInfo.ShowNotFinished, SetInfo.ShowInProgress, SetInfo.ShowCompleted, SetInfo.ShowAll }))
            button.IsChecked = show == showing;
        // The completed sets are only fetched once they're asked for
        if (SetInfo.ShownStatuses[showing].Contains(SetInfo.Completed) && !_fetchedFinished) LoadSets();
        else Rebuild();
    }

    // =====================================================
    // THE LIST
    // =====================================================
    /// <summary>The list's rows: a group's (status, count) or a set's id.</summary>
    public List<object?> Rows => [.. SetList.Items.OfType<ListBoxItem>().Select(i => i.Tag is JsonObject s ? s["id"] is { } id ? Py.Int(id) ?? (object)Py.Str(id) : null : i.Tag)];

    public void Rebuild()
    {
        if (_app is null) return;
        var selectedId = SelectedSet?["id"];
        var groups = SetInfo.GroupSets(_sets, Showing, SearchText, HideEmpty, FilterValue(StreamFilter), FilterValue(StationFilter), FilterValue(PhaseFilter));
        var items = new List<ListBoxItem>();
        ListBoxItem? first = null, selected = null;
        foreach (var (status, sets) in groups)
        {
            items.Add(new ListBoxItem
            {
                IsEnabled = false, Focusable = false, Tag = (status, sets.Count), Padding = new Thickness(8, 10, 8, 2),
                Content = new TextBlock { Text = $"{SetInfo.StatusName(status).ToUpperInvariant()}  ·  {sets.Count}", FontWeight = FontWeight.SemiBold, FontSize = 11, Classes = { "muted" } },
            });
            foreach (var s in sets)
            {
                var item = new ListBoxItem { Tag = s, Content = SetRow(s) };
                ToolTip.SetTip(item, $"{Py.Str(s["p1_name"])} {Tr.App("vs")} {Py.Str(s["p2_name"])}");
                items.Add(item);
                first ??= item;
                if (selectedId is not null && Py.Same(s["id"], selectedId)) selected = item;
            }
        }
        var shown = items.Count(i => i.Tag is JsonObject);
        SetList.ItemsSource = items;
        CountLabel.Text = _sets.Count > 0 ? Py.App("Showing {0} of {1} sets", shown, _sets.Count) : "";
        // A set stays selected, so Load and Enter load what's on screen
        SetList.SelectedItem = selected ?? first;
        if (SetList.SelectedItem is not null) SetList.ScrollIntoView(SetList.SelectedItem);
        ShowSelected();

        var empty = shown == 0;
        SetList.IsVisible = !empty;
        EmptyLabel.IsVisible = empty;
        EmptyLabel.Text = Tr.App(_loading ? "Fetching sets..." : _sets.Count == 0 ? "There are no sets to show." : "No sets match the search and filters.");
    }

    static Control SetRow(JsonObject s)
    {
        string Name(int i)
        {
            var name = Py.Str(s[$"p{i}_name"]);
            var seed = SetInfo.SeedText(s[$"p{i}_seed"]);
            return (name == "" ? Tr.App("TBD") : name) + (seed != "" ? $" ({seed})" : "");
        }
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("3*,2*,2*,Auto"), ColumnSpacing = 12 };
        var members = SetInfo.TeamMembers(s);
        var matchup = new StackPanel
        {
            Children = { new TextBlock { Text = $"{Name(1)}  {Tr.App("vs")}  {Name(2)}", FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis } },
        };
        if (members[0] != "" || members[1] != "")
            matchup.Children.Add(new TextBlock { Text = $"{members[0]}  ·  {members[1]}", FontSize = 11, Classes = { "muted" }, TextTrimming = TextTrimming.CharacterEllipsis });
        var round = new TextBlock
        {
            Text = string.Join(" · ", new[] { Py.Str(s["round_name"]), Py.Str(s["tournament_phase"]) }.Where(t => t != "")),
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var stream = SetInfo.SetStreamName(s);
        var station = SetInfo.StationText(s);
        var where = new TextBlock
        {
            Text = string.Join(" · ", new[] { stream, station != "" ? Py.App("Station {0}", station) : "" }.Where(t => t != "")),
            VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" }, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var status = new TextBlock
        {
            Text = string.Join("  ", new[] { SetInfo.ScoreText(s), SetInfo.StatusName(SetInfo.SetStatus(s)) }.Where(t => t != "")),
            VerticalAlignment = VerticalAlignment.Center, MinWidth = 110, TextAlignment = TextAlignment.Right,
        };
        Grid.SetColumn(round, 1);
        Grid.SetColumn(where, 2);
        Grid.SetColumn(status, 3);
        grid.Children.AddRange([matchup, round, where, status]);
        return grid;
    }

    public JsonObject? SelectedSet => (SetList.SelectedItem as ListBoxItem)?.Tag as JsonObject;

    public void Select(JsonNode? id) =>
        SetList.SelectedItem = SetList.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag is JsonObject s && Py.Same(s["id"], id));

    /// <summary>To the next set up or down, past the group headers.</summary>
    public void MoveSelection(int step)
    {
        var items = SetList.Items.OfType<ListBoxItem>().ToList();
        var row = SetList.SelectedItem is ListBoxItem current ? items.IndexOf(current) + step : 0;
        for (; row >= 0 && row < items.Count; row += step)
            if (items[row].Tag is JsonObject)
            {
                SetList.SelectedItem = items[row];
                SetList.ScrollIntoView(items[row]);
                return;
            }
    }

    // The set picked, on the side
    public string DetailsName(int side) => (side == 0 ? Name1 : Name2).Text ?? "";
    public string DetailsMembers(int side) => (side == 0 ? Members1 : Members2).Text ?? "";
    public string DetailsScore(int side) => (side == 0 ? Score1 : Score2).Text ?? "";
    public bool DetailsShown => DetailsPanel.IsVisible;
    public bool CanLoad => LoadButton.IsEnabled;
    public Dictionary<string, (string Text, string? Tip)> FactValues { get; } = [];

    void ShowSelected()
    {
        var s = SelectedSet;
        DetailsEmpty.IsVisible = s is null;
        DetailsPanel.IsVisible = s is not null;
        LoadButton.IsEnabled = s is not null;
        FactValues.Clear();
        Facts.Children.Clear();
        Facts.RowDefinitions.Clear();
        if (s is null) return;
        var members = SetInfo.TeamMembers(s);
        Name1.Text = Json.Truthy(s["p1_name"]) ? Py.Str(s["p1_name"]) : Tr.App("TBD");
        Name2.Text = Json.Truthy(s["p2_name"]) ? Py.Str(s["p2_name"]) : Tr.App("TBD");
        (Members1.Text, Members2.Text) = (members[0], members[1]);
        Members1.IsVisible = members[0] != "";
        Members2.IsVisible = members[1] != "";
        var showsScore = SetInfo.ShowsScore(s);
        Score1.Text = showsScore ? (Py.Int(s["team1score"]) ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        Score2.Text = showsScore ? (Py.Int(s["team2score"]) ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        var stream = SetInfo.SetStreamName(s);
        foreach (var (key, name, value, tip) in new (string, string, string, string?)[]
        {
            ("round", "Round", Py.Str(s["round_name"]), null),
            ("phase", "Phase", Py.Str(s["tournament_phase"]), null),
            ("stream", "Stream", stream, Json.Truthy(s["stream"]) ? Py.Str(s["stream"]) : null),
            ("station", "Station", SetInfo.StationText(s), null),
            ("status", "Status", SetInfo.StatusName(SetInfo.SetStatus(s)), null),
        })
        {
            if (value == "") continue;
            FactValues[key] = (value, tip);
            var row = Facts.RowDefinitions.Count;
            Facts.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = new TextBlock { Text = Tr.App(name), Classes = { "muted" } };
            var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap };
            if (tip is not null) ToolTip.SetTip(text, tip);
            Grid.SetRow(label, row);
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 1);
            Facts.Children.AddRange([label, text]);
        }
    }

    // =====================================================
    // LOADING THE SET
    // =====================================================
    public void LoadSelectedSet()
    {
        if (SelectedSet is not { } s) return;
        var data = s.DeepClone().AsObject();
        data["auto_update"] = SetInfo.ModeSet;
        data["keep_updated"] = KeepScoresUpdated;
        Close();
        _scoreboard.NewSetSelected(data);
    }
}
