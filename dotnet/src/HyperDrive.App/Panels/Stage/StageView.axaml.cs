using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using Microsoft.Extensions.Logging;

namespace HyperDrive.App.Panels.Stage;

/// <summary>The Stage panel's view: shows <see cref="StageStrikes"/>' form and sends it the
/// changes. Below <see cref="NarrowWidth"/>, the rules column goes under the stages.</summary>
public partial class StageView : UserControl
{
    public const double NarrowWidth = 1000;

    readonly AppServices _app;
    readonly StageStrikes _model;
    readonly Dictionary<string, Bitmap?> _images = [];
    readonly List<StageTile> _tiles = [];
    readonly StrikePips _pips = new();
    bool _updating;
    (string StageStrike, string Characters) _urls;

    public Segmented StageFilter { get; } = new(("all", Tr.App("All stages")), ("in", Tr.App("In ruleset")));
    public Segmented Clause { get; } = new(("none", Tr.App("No DSR")), ("dsr", Tr.App("DSR")), ("mdsr", Tr.App("MDSR")));
    public Segmented BanMode { get; } = new(("fixed", Tr.App("Same every set")), ("bestOf", Tr.App("Depends on best-of")));
    public IReadOnlyList<StageTile> Tiles => _tiles;
    public string WebappUrl => _urls.StageStrike;

    public StageView() : this(null!) { }

    public StageView(AppServices app)
    {
        _app = app;
        _model = app?.WebActions.Stage!;
        InitializeComponent();
        if (app is null) return;

        StageFilterHost.Content = StageFilter;
        ClauseHost.Content = Clause;
        BanModeHost.Content = BanMode;
        PipsHost.Content = _pips;
        DirtyLabel.Text = "● " + Tr.App("Unsaved changes");
        ToolTip.SetTip(RulesetSelect, Tr.App("Load one of your saved rulesets or one of start.gg's for the game"));
        RulesetSelect.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<StageStrikes.Choice>((choice, _) => new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, MinHeight = 18,
            Children =
            {
                new Icon { Kind = choice?.StartGG == true ? "startgg" : "db", IsVisible = choice?.Name is not (null or "") },
                new TextBlock { Text = choice?.Name, VerticalAlignment = VerticalAlignment.Center },
            },
        });
        BansNote.Text = Tr.App("by the game's winner");

        ScoreboardSelect.SelectionChanged += (_, _) =>
        {
            if (!_updating && ScoreboardSelect.SelectedItem is ComboBoxItem { Tag: int n }) _model.SetEditTarget(n);
        };
        OwnRuleset.IsCheckedChanged += (_, _) =>
        {
            if (!_updating) _model.SetOwnRuleset(OwnRuleset.IsChecked == true);
        };
        ResetStrikeButton.Click += (_, _) => _model.ResetStrike();
        RulesetSelect.SelectionChanged += (_, _) =>
        {
            if (!_updating && RulesetSelect.SelectedItem is StageStrikes.Choice choice) _model.Select(choice.Name);
        };
        // TextChanged comes later: the text is the model's as soon as it's set
        RulesetName.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !_updating) _model.SetName(RulesetName.Text ?? "");
        };
        RevertButton.Click += (_, _) => _model.LoadRuleset();
        DeleteButton.Click += (_, _) => _model.DeleteRuleset();
        SaveButton.Click += (_, _) => _model.SaveRuleset();
        StageSearch.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) FilterTiles();
        };
        StageFilter.Changed += _ => FilterTiles();
        Clause.Changed += _model.SetClause;
        BanMode.Changed += _model.SetBanMode;
        AddStepButton.Click += (_, _) => _model.SetStrikeOrder([.. _model.StrikeOrder, 1]);
        AddBestOfButton.Click += (_, _) => _model.AddBestOf();
        CopyStageStrike.Click += (_, _) => Copy(_urls.StageStrike);
        CopyCharacters.Click += (_, _) => Copy(_urls.Characters);
        StageStrikeLink.PointerReleased += (_, _) => Open(_urls.StageStrike);
        CharactersLink.PointerReleased += (_, _) => Open(_urls.Characters);
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);

        _model.Changed += Refresh;
        _app.Scoreboards.Added += _ => Refresh();
        _app.Scoreboards.Removed += _ => Refresh();
        Refresh();
    }

    void Copy(string text) => TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(text);

    void Open(string url) => TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(new Uri(url));

    /// <summary>Narrow, the rules column goes under the stages and the page scrolls.</summary>
    void Arrange(double width)
    {
        var narrow = width < NarrowWidth;
        Body.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(370);
        Body.ColumnSpacing = narrow ? 0 : 14;
        Grid.SetColumn(Rail, narrow ? 0 : 1);
        Grid.SetRow(Rail, narrow ? 1 : 0);
        // The right side of the bars and the stages' header goes under their left side
        foreach (var right in new Control[] { ScopeRight, RulesetRight, StagesRight })
        {
            Grid.SetColumn(right, narrow ? 0 : 1);
            Grid.SetRow(right, narrow ? 1 : 0);
            right.Margin = narrow ? new Thickness(0, 8, 0, 0) : new Thickness(10, 0, 0, 0);
        }
    }

    public bool IsNarrow => Grid.GetRow(Rail) == 1;

    /// <summary>The machine's address on the network, for links to open on a phone (GetIP).</summary>
    public static string LocalIp()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            // Doesn't even have to be reachable
            socket.Connect(new IPEndPoint(IPAddress.Parse("10.255.255.255"), 1));
            return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "127.0.0.1";
        }
        catch (SocketException) { return "127.0.0.1"; }
    }

    // =====================================================
    // SHOWING THE MODEL
    // =====================================================
    void Refresh()
    {
        _updating = true;
        try
        {
            UpdateScoreboards();
            UpdateRulesets();
            UpdateStages();
            UpdateRules();
            UpdateValidation();
            _urls = _model.WebappUrls(LocalIp());
            StageStrikeLink.Text = _urls.StageStrike;
            CharactersLink.Text = _urls.Characters;
            ToolTip.SetTip(StageStrikeLink, _urls.StageStrike);
            ToolTip.SetTip(CharactersLink, _urls.Characters);
        }
        finally { _updating = false; }
    }

    void UpdateScoreboards()
    {
        var items = new List<ComboBoxItem> { new() { Content = Tr.App("All scoreboards"), Tag = 0 } };
        foreach (var n in _app.Scoreboards.Numbers)
            items.Add(new()
            {
                Content = _app.Scoreboards.Name(n) + (_model.Custom.ContainsKey(n) ? " (" + Tr.App("own ruleset") + ")" : ""),
                Tag = n,
            });
        ScoreboardSelect.ItemsSource = items;
        ScoreboardSelect.SelectedItem = items.FirstOrDefault(i => (int)i.Tag! == _model.EditTarget) ?? items[0];

        var target = _model.EditTarget;
        OwnRuleset.IsEnabled = target != 0;
        OwnRuleset.IsChecked = _model.Custom.ContainsKey(target);
        ResetStrikeButton.IsEnabled = target != 0 || _app.Scoreboards.Count > 0;
        EditingLabel.Text = target == 0 ? Tr.App("Editing the ruleset shared by all scoreboards.")
            : _model.Custom.ContainsKey(target) ? string.Format(Tr.App("Editing {0}'s own ruleset."), _app.Scoreboards.Name(target))
            : string.Format(Tr.App("{0} uses the shared ruleset; changes apply to every scoreboard using it."), _app.Scoreboards.Name(target));
        ToolTip.SetTip(EditingLabel, EditingLabel.Text);
    }

    void UpdateRulesets()
    {
        List<StageStrikes.Choice> items = [new("", false, new()), .. _model.Choices];
        RulesetSelect.ItemsSource = items;
        RulesetSelect.SelectedItem = items.FirstOrDefault(i => i.Name == _model.Selected) ?? items[0];
        if (RulesetName.Text != _model.Name) RulesetName.Text = _model.Name;
        DirtyLabel.IsVisible = _model.Dirty;
        RevertButton.IsEnabled = _model.Dirty;
        SaveText.Text = _model.IsSaved ? Tr.App("Update") : Tr.App("Save new");
        DeleteButton.IsEnabled = _model.IsSaved;
        SaveButton.IsEnabled = _model.CanSave;
    }

    void UpdateStages()
    {
        var stages = _model.Stages;
        if (!_tiles.Select(t => t.Codename).SequenceEqual(stages.Select(s => Rulesets.Codename(s.Data) ?? "")))
        {
            StageGrid.Children.Clear();
            _tiles.Clear();
            foreach (var stage in stages)
            {
                var codename = Rulesets.Codename(stage.Data) ?? "";
                var tile = new StageTile(codename, stage.Text, Image(stage.Data["path"]?.ToString()),
                    state => _model.SetStageState(codename, state), () => _model.Cycle(codename));
                _tiles.Add(tile);
                StageGrid.Children.Add(tile);
            }
        }
        foreach (var tile in _tiles) tile.Update(_model.StateOf(tile.Codename));
        NoStages.IsVisible = stages.Count == 0;
        NeutralCount.Text = string.Format(Tr.App("{0} neutral"), _model.Neutral.Count);
        CounterpickCount.Text = string.Format(Tr.App("{0} counterpick"), _model.Counterpick.Count);
        UnusedCount.Text = string.Format(Tr.App("{0} not used"), _model.UnusedCount);
        FilterTiles();
    }

    /// <summary>The stages whose name has the search text, and only those in the ruleset when asked to.</summary>
    void FilterTiles()
    {
        var text = (StageSearch.Text ?? "").Trim();
        var inRuleset = StageFilter.Value == "in";
        foreach (var tile in _tiles)
            tile.IsVisible = (text == "" || tile.Title.Contains(text, StringComparison.CurrentCultureIgnoreCase))
                             && (!inRuleset || tile.State != Rulesets.Off);
    }

    /// <summary>The stage's image, decoded at the tile's size.</summary>
    Bitmap? Image(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_images.TryGetValue(path, out var cached)) return cached;
        Bitmap? image = null;
        try
        {
            var full = Path.Combine(_app.Root, path);
            if (File.Exists(full))
            {
                using var stream = File.OpenRead(full);
                image = Bitmap.DecodeToWidth(stream, 280);
            }
        }
        catch (Exception e) { _app.Log.LogWarning("Couldn't read the stage image {Path}: {Error}", path, e.Message); }
        return _images[path] = image;
    }

    void UpdateRules()
    {
        // Game 1's strike order: how many stages each player strikes in turn, starting with the
        // winner of rock-paper-scissors
        _pips.Pips = Rulesets.StrikePips(_model.StrikeOrder, _model.Neutral.Count);
        var issue = _model.StrikeIssue;
        (StrikeMessage.Text, var messageColor) = _model.Neutral.Count == 0
            ? (Tr.App("Add neutral stages to strike from."), "HdMuted")
            : issue is not null ? (issue, "StageError")
            : (string.Format(Tr.App("{0} strikes from {1} neutral stages leave 1 stage to play."), _model.StrikeOrder.Sum(), _model.Neutral.Count), "StageOk");
        ThemeBrush.Set(StrikeMessage, TextBlock.ForegroundProperty, messageColor);

        // Rows are only made again when there are more or fewer, not while their buttons are clicked
        var order = _model.StrikeOrder;
        if (_strikeSteppers.Count == order.Count)
            for (var i = 0; i < order.Count; i++) _strikeSteppers[i].Value = order[i];
        else StrikeRowsFor(order);
        UpdateBans();

        Clause.Value = _model.Clause;
        ClauseHelp.Text = _model.Clause switch
        {
            "dsr" => Tr.App("DSR: a stage already played in the set can't be picked again."),
            "mdsr" => Tr.App("MDSR: the player picking can't pick a stage they already won on."),
            _ => Tr.App("Any stage can be picked again during the set."),
        };
    }

    readonly List<Stepper> _strikeSteppers = [];
    readonly List<(NumericUpDown Games, Stepper Bans)> _banBoxes = [];
    Stepper? _banCount;
    string _banRowsKey = "";

    void StrikeRowsFor(List<int> order)
    {
        StrikeRows.Children.Clear();
        _strikeSteppers.Clear();
        for (var i = 0; i < order.Count; i++)
        {
            var index = i;
            var striker = i % 2 == 0 ? "A" : "B";
            var label = string.Format(Tr.App("Player {0} strikes"), striker);
            var stepper = new Stepper(1, 20, order[i], label);
            stepper.ValueChanged += v => _model.SetStrikeOrder(_model.StrikeOrder.Select((n, j) => j == index ? v : n));
            _strikeSteppers.Add(stepper);
            var remove = RemoveButton(Tr.App("Remove this step"), order.Count > 1,
                () => _model.SetStrikeOrder(_model.StrikeOrder.Where((_, j) => j != index)));
            var chipText = new TextBlock { Text = striker, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var chip = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(striker == "A" ? 0 : 1), Child = chipText };
            ThemeBrush.Set(chip, Border.BackgroundProperty, striker == "A" ? "HdText" : "HdRaised");
            ThemeBrush.Set(chip, Border.BorderBrushProperty, "HdMuted");
            ThemeBrush.Set(chipText, TextBlock.ForegroundProperty, striker == "A" ? "HdWindow" : "HdText");
            StrikeRows.Children.Add(new Border { Classes = { "strikeRow" }, Child = Row(chip, new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }, stepper, remove) });
        }
    }

    /// <summary>The bans after each game: the same every set, or by the set's best-of.</summary>
    void UpdateBans()
    {
        BanMode.Value = _model.BanMode;
        AddBestOfButton.IsVisible = _model.BanMode == "bestOf";
        var key = _model.BanMode == "fixed" ? "fixed" : $"bestOf{_model.BestOfBans.Count}";
        if (key == _banRowsKey)
        {
            if (_banCount is not null) _banCount.Value = _model.BanCount;
            for (var i = 0; i < _banBoxes.Count; i++)
            {
                if (_banBoxes[i].Games.Value != _model.BestOfBans[i].Games) _banBoxes[i].Games.Value = _model.BestOfBans[i].Games;
                _banBoxes[i].Bans.Value = _model.BestOfBans[i].Bans;
            }
            return;
        }
        _banRowsKey = key;
        BanRows.Children.Clear();
        _banBoxes.Clear();
        _banCount = null;
        if (_model.BanMode == "fixed")
        {
            _banCount = new Stepper(0, 20, _model.BanCount, Tr.App("Banned stages"));
            _banCount.ValueChanged += _model.SetBanCount;
            BanRows.Children.Add(Row(null, new TextBlock { Text = Tr.App("Winner bans"), VerticalAlignment = VerticalAlignment.Center }, _banCount, Unit()));
        }
        else
            for (var i = 0; i < _model.BestOfBans.Count; i++)
            {
                var index = i;
                var (games, bans) = _model.BestOfBans[i];
                var gamesBox = new NumericUpDown { Minimum = 1, Maximum = 99, Value = games, Increment = 1, FormatString = "0", Width = 110 };
                Avalonia.Automation.AutomationProperties.SetName(gamesBox, Tr.App("Best of"));
                gamesBox.ValueChanged += (_, e) =>
                {
                    if (!_updating && e.NewValue is { } v) _model.SetBestOfBans(_model.BestOfBans.Select((r, j) => j == index ? ((int)v, r.Bans) : r));
                };
                var bansBox = new Stepper(0, 20, bans, Tr.App("Banned stages"));
                _banBoxes.Add((gamesBox, bansBox));
                bansBox.ValueChanged += v => _model.SetBestOfBans(_model.BestOfBans.Select((r, j) => j == index ? (r.Games, v) : r));
                var remove = RemoveButton(Tr.App("Remove this best-of"), true,
                    () => _model.SetBestOfBans(_model.BestOfBans.Where((_, j) => j != index)));
                var left = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { new TextBlock { Text = Tr.App("Best of"), VerticalAlignment = VerticalAlignment.Center }, gamesBox },
                };
                BanRows.Children.Add(Row(null, left, bansBox, Unit(), remove));
            }
    }

    void UpdateValidation()
    {
        var status = _model.Status;
        ValidationText.Text = "● " + _model.StatusText;
        var color = status switch { "ok" => "StageOk", "bad" => "StageError", _ => "HdMuted" };
        ThemeBrush.Set(ValidationText, TextBlock.ForegroundProperty, color);
        ThemeBrush.Set(ValidationPill, Border.BorderBrushProperty, status == "" ? "HdBorder" : color);
        ToolTip.SetTip(ValidationPill, _model.Issues.Count > 0 ? string.Join("\n", _model.Issues) : null);
    }

    static TextBlock Unit() => new() { Text = Tr.App("stages"), Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center };

    static Button RemoveButton(string tip, bool enabled, Action remove)
    {
        var button = new Button { Classes = { "flat" }, IsEnabled = enabled, Content = new Icon { Kind = "cancel", Width = 12, Height = 12 } };
        ToolTip.SetTip(button, tip);
        Avalonia.Automation.AutomationProperties.SetName(button, tip);
        // Not rebuilt while its own click is handled
        button.Click += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(remove);
        return button;
    }

    /// <summary>A row: an optional chip, a label taking the room left, then the controls.</summary>
    static DockPanel Row(Control? chip, Control label, params Control[] right)
    {
        var row = new DockPanel { LastChildFill = true };
        if (chip is not null)
        {
            DockPanel.SetDock(chip, Avalonia.Controls.Dock.Left);
            chip.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(chip);
        }
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        controls.Children.AddRange(right);
        DockPanel.SetDock(controls, Avalonia.Controls.Dock.Right);
        row.Children.Add(controls);
        row.Children.Add(label);
        return row;
    }
}
