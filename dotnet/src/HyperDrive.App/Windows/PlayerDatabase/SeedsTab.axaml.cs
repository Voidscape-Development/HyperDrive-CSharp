using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HyperDrive.App.Controls;
using HyperDrive.App.Services;

namespace HyperDrive.App.Windows.PlayerDatabase;

/// <summary>
/// The seed editor (PlayerDBWindow.py's SeedsTab): every player's imported seed and the seed set
/// by hand (SeedManager), edited in the list, and players not in the database seeded by tag.
/// </summary>
public partial class SeedsTab : UserControl
{
    /// <summary>A row: the player's tag, the imported seed and the one shown (0 for none).</summary>
    public sealed record Row(string Tag, int? Imported, int Seed, bool SetByHand, bool InDb);

    readonly AppServices _app;
    List<Row> _rows = [];
    bool _refreshing, _needsRefresh = true, _refreshPosted;

    public SeedsTab() : this(null!) { }

    public SeedsTab(AppServices app)
    {
        _app = app;
        InitializeComponent();
        if (app is null) return;
        ToolTip.SetTip(AddSeed, Tr.App("Seed"));
        Table.ItemTemplate = new FuncDataTemplate<Row>((row, _) => RowView(row));
        AddButton.Click += (_, _) => Add();
        AddTag.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Return) Add();
        }, RoutingStrategies.Tunnel);
        Search.OnTextSet(() => Filter());
        OnlySeeded.IsCheckedChanged += (_, _) => RefreshList();
        ResetButton.Click += (_, _) => ResetSelected();
        ClearButton.Click += (_, _) => _ = ClearAll();

        // Changes come from other threads; refreshed once, after them
        void Changed() => Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(this) is null)
            {
                _needsRefresh = true;
                return;
            }
            if (_refreshPosted) return;
            _refreshPosted = true;
            Dispatcher.UIThread.Post(() =>
            {
                _refreshPosted = false;
                RefreshList();
            }, DispatcherPriority.Background);
        });
        void SeedChanged(string _) => Changed();
        AttachedToVisualTree += (_, _) =>
        {
            app.Players.DbUpdated += Changed;
            app.Seeds.SeedChanged += SeedChanged;
            if (_needsRefresh) RefreshList();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            app.Players.DbUpdated -= Changed;
            app.Seeds.SeedChanged -= SeedChanged;
        };
    }

    Control RowView(Row? row)
    {
        var grid = new Grid { ColumnDefinitions = new("280,140,*") };
        if (row is null) return grid;
        var player = new TextBlock { Text = row.Tag, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        if (!row.InDb)
        {
            ToolTip.SetTip(player, Tr.App("Not in the player database"));
            player.Foreground = new SolidColorBrush(Color.Parse("#9e9e9e"));
        }
        var imported = new TextBlock { Text = row.Imported is > 0 ? row.Imported.ToString() : "", VerticalAlignment = VerticalAlignment.Center };
        var seed = new NumericUpDown
        {
            Value = row.Seed, Minimum = 0, Maximum = 100000, Increment = 1, FormatString = "0", Width = 130,
            HorizontalAlignment = HorizontalAlignment.Left, FontWeight = row.SetByHand ? FontWeight.Bold : FontWeight.Normal,
        };
        if (row.SetByHand) ToolTip.SetTip(seed, Tr.App("Set by hand"));
        seed.ValueChanged += (_, e) => SeedEdited(row.Tag, (int)(e.NewValue ?? 0));
        Grid.SetColumn(imported, 1);
        Grid.SetColumn(seed, 2);
        grid.Children.AddRange([player, imported, seed]);
        return grid;
    }

    // =====================================================
    // SEED LIST
    // =====================================================
    public IReadOnlyList<Row> Rows => Table.ItemsSource as List<Row> ?? [];
    public string CountText => CountLabel.Text ?? "";

    public void RefreshList()
    {
        _needsRefresh = false;
        _refreshing = true;
        try
        {
            var known = _app.Players.Snapshot().Keys.ToList();
            var overrides = _app.Seeds.Overrides;
            var knownSet = known.ToHashSet();
            var seededCount = 0;
            _rows = [];
            foreach (var tag in known.Concat(overrides.Keys.Where(t => !knownSet.Contains(t))))
            {
                var imported = _app.Seeds.GetImportedSeed(tag);
                int? setByHand = overrides.TryGetValue(tag, out var o) ? o : null;
                var seed = setByHand ?? imported;
                if (seed is > 0) seededCount++;
                else if (OnlySeeded.IsChecked == true) continue;
                _rows.Add(new Row(tag, imported, seed ?? 0, setByHand is not null, knownSet.Contains(tag)));
            }
            // Unseeded players last
            _rows = [.. _rows.OrderBy(r => r.Seed > 0 ? r.Seed : int.MaxValue).ThenBy(r => r.Tag, StringComparer.CurrentCultureIgnoreCase)];
            Filter();
            CountLabel.Text = string.Format(Tr.App("{0} seeded players, {1} set by hand"), seededCount, overrides.Count);
            AddTag.ItemsSource = known.Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        finally { _refreshing = false; }
    }

    void Filter()
    {
        var selected = SelectedTags();
        var search = Search.Text ?? "";
        var wasRefreshing = _refreshing;
        _refreshing = true;
        Table.ItemsSource = _rows.Where(r => r.Tag.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToList();
        foreach (var row in Rows.Where(r => selected.Contains(r.Tag))) Table.SelectedItems?.Add(row);
        _refreshing = wasRefreshing;
    }

    public List<string> SelectedTags() => [.. Table.SelectedItems?.OfType<Row>().Select(r => r.Tag) ?? []];

    public void Select(params string[] tags)
    {
        Table.SelectedItems?.Clear();
        foreach (var row in Rows.Where(r => tags.Contains(r.Tag))) Table.SelectedItems?.Add(row);
    }

    // =====================================================
    // EDITING SEEDS
    // =====================================================
    /// <summary>A seed typed in the list.</summary>
    public void SeedEdited(string tag, int seed)
    {
        if (_refreshing || seed == (_app.Seeds.GetSeed(tag) ?? 0)) return;
        _app.Seeds.SetSeed(tag, seed);
    }

    /// <summary>Seeds the player typed above the list.</summary>
    public void Add()
    {
        var tag = (AddTag.Text ?? "").Trim();
        if (tag == "") return;
        var seed = (int)(AddSeed.Value ?? 1);
        _app.Seeds.SetSeed(tag, seed);
        AddTag.Text = "";
        AddSeed.Value = seed + 1;
        AddTag.Focus();
    }

    public void SetAdd(string tag, int seed)
    {
        AddTag.Text = tag;
        AddSeed.Value = seed;
    }

    public void ResetSelected()
    {
        foreach (var tag in SelectedTags()) _app.Seeds.ResetSeed(tag);
    }

    public async Task ClearAll()
    {
        var count = _app.Seeds.Overrides.Count;
        if (count == 0) return;
        if (await Ask.YesNo(this, Tr.App("Clear seeds"), string.Format(Tr.App("Drop all {0} seeds set by hand?"), count)))
            _app.Seeds.ClearAll();
    }
}
