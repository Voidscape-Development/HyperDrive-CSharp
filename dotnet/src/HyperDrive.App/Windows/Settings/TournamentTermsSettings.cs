using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HyperDrive.Core.Locale;

namespace HyperDrive.App.Windows.Settings;

/// <summary>Edits the match or phase names: a table to rename the built-in ones and a list of
/// extra names to add to the dropdowns.</summary>
public sealed class TermsEditor : DockPanel
{
    readonly string _kind;
    readonly LocaleService _locale;
    readonly Grid _table = new() { ColumnDefinitions = new("*,*"), ColumnSpacing = 8, RowSpacing = 4 };
    // key -> its custom name's field
    readonly List<(string Key, TextBox Custom)> _rows = [];
    bool _updating;

    public ListBox ExtraList { get; } = new() { MaxHeight = 140, MinHeight = 60 };
    public event Action? Changed;

    static string T(string text) => Tr.T("settings.tournament_terms", text);

    public TermsEditor(string kind, LocaleService locale)
    {
        _kind = kind;
        _locale = locale;
        LastChildFill = true;

        var add = new Button { Content = T("Add") };
        add.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window owner && await Views.InputDialog.Ask(owner, T("Add"), T("Extra names to list in the dropdowns")) is { } name)
                AddExtra(name);
        };
        var remove = new Button { Content = T("Remove") };
        remove.Click += (_, _) => RemoveExtra();
        var bottom = new StackPanel { Spacing = 6, Margin = new Thickness(0, 8, 0, 0) };
        bottom.Children.Add(new TextBlock { Text = T("Extra names to list in the dropdowns") });
        bottom.Children.Add(ExtraList);
        bottom.Children.Add(S.Row(add, remove));
        SetDock(bottom, Avalonia.Controls.Dock.Bottom);
        Children.Add(bottom);

        var header = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 8, Margin = new Thickness(0, 0, 14, 4) };
        header.Children.Add(new TextBlock { Text = T("Default"), FontWeight = FontWeight.SemiBold });
        var custom = new TextBlock { Text = T("Custom"), FontWeight = FontWeight.SemiBold };
        Grid.SetColumn(custom, 1);
        header.Children.Add(custom);
        SetDock(header, Avalonia.Controls.Dock.Top);
        Children.Add(header);
        Children.Add(new ScrollViewer { Content = new Border { Child = _table, Padding = new Thickness(0, 0, 14, 0) } });
    }

    // =====================================================
    // FILLING
    // =====================================================
    public void Fill(TournamentTerms terms)
    {
        _updating = true;
        try
        {
            var defaults = _locale.DefaultNames.GetValueOrDefault(_kind) ?? [];
            var overrides = _kind == "match" ? terms.Match : terms.Phase;
            // Names the user gave to keys HyperDrive doesn't have are kept too
            var keys = defaults.Keys.Concat(overrides.Keys.Where(k => !defaults.ContainsKey(k))).ToList();
            _table.Children.Clear();
            _table.RowDefinitions.Clear();
            _rows.Clear();
            for (var row = 0; row < keys.Count; row++)
            {
                var key = keys[row];
                _table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var name = new TextBlock { Text = defaults.GetValueOrDefault(key, ""), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
                ToolTip.SetTip(name, key);
                Grid.SetRow(name, row);
                var field = new TextBox { Text = overrides.GetValueOrDefault(key, ""), PlaceholderText = defaults.GetValueOrDefault(key, "") };
                ToolTip.SetTip(field, key);
                field.PropertyChanged += (_, e) =>
                {
                    if (e.Property == TextBox.TextProperty) ItemChanged();
                };
                Grid.SetRow(field, row);
                Grid.SetColumn(field, 1);
                _table.Children.Add(name);
                _table.Children.Add(field);
                _rows.Add((key, field));
            }
            ExtraList.Items.Clear();
            foreach (var name in _kind == "match" ? terms.CustomMatch : terms.CustomPhase) ExtraList.Items.Add(name);
        }
        finally { _updating = false; }
    }

    public JsonObject Overrides() => new(_rows
        .Where(r => (r.Custom.Text ?? "").Trim() != "")
        .Select(r => KeyValuePair.Create(r.Key, (JsonNode?)r.Custom.Text!.Trim())));

    public JsonArray Extras() => [.. ExtraList.Items.OfType<string>().Select(s => (JsonNode?)s)];

    /// <summary>The custom name field of a key, for tests.</summary>
    public TextBox? CustomField(string key) => _rows.FirstOrDefault(r => r.Key == key).Custom;

    // =====================================================
    // EDITING
    // =====================================================
    void ItemChanged()
    {
        if (!_updating) Changed?.Invoke();
    }

    public void AddExtra(string name)
    {
        // Names left empty aren't added
        if (name.Trim() == "") return;
        ExtraList.Items.Add(name.Trim());
        ExtraList.SelectedIndex = ExtraList.Items.Count - 1;
        Changed?.Invoke();
    }

    public void RemoveExtra()
    {
        if (ExtraList.SelectedIndex < 0) return;
        ExtraList.Items.RemoveAt(ExtraList.SelectedIndex);
        Changed?.Invoke();
    }
}

/// <summary>Renames the match and phase names (Settings/TournamentTermsSettings.py), saved to
/// user_data/tournament_terms.json through LocaleService.</summary>
public sealed class TournamentTermsSettings : DockPanel
{
    // Edits are saved after this long without another change, so typing a name doesn't rewrite
    // the file and refill the dropdowns on every key
    const int SaveDelayMs = 400;

    readonly LocaleService _locale;
    readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(SaveDelayMs) };

    public Dictionary<string, TermsEditor> Editors { get; } = [];
    /// <summary>Asks before resetting; replaced by tests.</summary>
    public Func<string, string, Task<bool>> Confirm { get; set; }

    static string T(string text) => Tr.T("settings.tournament_terms", text);

    public TournamentTermsSettings(LocaleService locale)
    {
        _locale = locale;
        Confirm = (title, text) => S.Confirm(this, title, text);
        _saveTimer.Tick += (_, _) => Save();

        var hint = new TextBlock
        {
            Text = T("Rename the match and phase names HyperDrive uses in the scoreboard dropdowns and for sets loaded from start.gg. Leave a custom name empty to use the default. {0} is replaced with a number or letter, like the round number."),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
        };
        SetDock(hint, Avalonia.Controls.Dock.Top);
        Children.Add(hint);

        var reset = new Button { Content = T("Reset all to default"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        reset.Click += async (_, _) => await ResetAll();
        SetDock(reset, Avalonia.Controls.Dock.Bottom);
        Children.Add(reset);

        var tabs = new TabControl();
        var names = new Dictionary<string, string> { ["match"] = T("Match names"), ["phase"] = T("Phase names") };
        foreach (var kind in new[] { "match", "phase" })
        {
            var editor = new TermsEditor(kind, locale) { Margin = new Thickness(0, 8, 0, 0) };
            editor.Changed += () => { _saveTimer.Stop(); _saveTimer.Start(); };
            Editors[kind] = editor;
            tabs.Items.Add(new TabItem { Header = names[kind], Content = editor });
        }
        Children.Add(tabs);
        Fill(locale.CustomTerms);
    }

    // =====================================================
    // TERMS
    // =====================================================
    void Fill(TournamentTerms terms)
    {
        foreach (var editor in Editors.Values) editor.Fill(terms);
    }

    public JsonObject Terms()
    {
        var terms = new JsonObject();
        foreach (var (kind, editor) in Editors)
        {
            terms[kind] = editor.Overrides();
            terms[$"custom_{kind}"] = editor.Extras();
        }
        return terms;
    }

    public void Save()
    {
        _saveTimer.Stop();
        if (!_locale.SaveCustomTerms(Terms()))
            _ = S.Warn(this, Tr.App("Error"), T("The match and phase names couldn't be saved."));
    }

    /// <summary>Saves edits still waiting on the timer (when the window closes).</summary>
    public void Flush()
    {
        if (_saveTimer.IsEnabled) Save();
    }

    public async Task ResetAll()
    {
        if (!await Confirm(T("Reset all to default"), T("Remove all of your custom match and phase names?"))) return;
        Fill(TournamentTerms.Normalize(null));
        Save();
    }
}
