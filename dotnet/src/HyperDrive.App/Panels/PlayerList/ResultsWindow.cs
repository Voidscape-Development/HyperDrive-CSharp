using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Services;
using HyperDrive.Core.Helpers;
using HyperDrive.Core;

namespace HyperDrive.App.Panels;

/// <summary>
/// The descriptive text for the results (PlayerListWidget.py's AltTextWindow): Simple picks what
/// is shown, Template writes the text with {placeholders}. The options are saved when it closes.
/// </summary>
public sealed class ResultsWindow : Window
{
    static readonly (string Key, string Text)[] Checkboxes =
    [
        ("show_date", "Date"), ("show_game", "Game"), ("show_bracket_link", "Bracket link"), ("show_seed", "Seed"),
        ("show_country", "Country"), ("show_characters", "Characters"), ("show_variants", "Character variants"),
        ("show_twitter", "Twitter"), ("show_pronoun", "Pronouns"), ("show_commentators", "Commentators"),
    ];

    static readonly (string Part, string Text)[] TemplateParts =
        [("header", "Header"), ("entry", "Each placement"), ("player", "Each player"), ("footer", "Footer")];

    readonly AltText _altText;
    readonly JsonObject _options;
    readonly JsonObject _data;
    readonly string _bracketLink;
    readonly TabControl _tabs = new();

    public ResultsWindow(AppServices app)
    {
        Title = Tr.App("Descriptive Text for Results");
        Width = 1000;
        Height = 650;
        this[!BackgroundProperty] = this.GetResourceObservable("HdWindow").ToBinding();
        _altText = new AltText(app.Settings, app.State, app.Translations);
        _options = _altText.LoadOptions();
        try { _data = _altText.LoadProgramState(); }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { _data = []; }
        _bracketLink = (string?)(app.Settings.Get("TOURNAMENT_URL") as JsonValue) ?? "";

        Text = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Cascadia Mono, Consolas, DejaVu Sans Mono, monospace") };
        var copy = new Button { Content = Tr.App("Copy text"), HorizontalAlignment = HorizontalAlignment.Right };
        copy.Click += async (_, _) =>
        {
            if (Clipboard is { } clipboard) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, Text.Text ?? "");
        };

        // Simple: pick what is shown
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        for (var i = 0; i < Checkboxes.Length; i++)
        {
            var (key, text) = Checkboxes[i];
            var box = new CheckBox { Content = Tr.App(text), IsChecked = Json.Truthy(_options[key]) };
            box.IsCheckedChanged += (_, _) => Set(key, box.IsChecked == true);
            if (grid.RowDefinitions.Count <= i / 2) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Grid.SetRow(box, i / 2);
            Grid.SetColumn(box, i % 2);
            grid.Children.Add(box);
        }
        var simple = new StackPanel
        {
            Spacing = 6, Margin = new Thickness(8),
            Children =
            {
                grid,
                new TextBlock { Text = Tr.App("Text at the top") }, Edit("header_text", 60),
                new TextBlock { Text = Tr.App("Text at the bottom") }, Edit("footer_text", 60),
            },
        };

        // Template: write the text, with {placeholders}
        var template = new StackPanel
        {
            Spacing = 6, Margin = new Thickness(8),
            Children =
            {
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = Tr.App("{name} is replaced by the value. A part in [[ ]] is only shown when every value in it is filled in, for example [[ ({twitter})]]."),
                },
            },
        };
        var edits = new Dictionary<string, TextBox>();
        foreach (var (part, text) in TemplateParts)
        {
            template.Children.Add(new TextBlock { Text = Tr.App(text), FontWeight = FontWeight.Bold });
            template.Children.Add(new SelectableTextBlock
            {
                TextWrapping = TextWrapping.Wrap, Classes = { "muted" },
                Text = string.Join(" ", (AltText.TemplatePlaceholders.GetValueOrDefault(part) ?? []).Select(p => "{" + p + "}")),
            });
            template.Children.Add(edits[part] = Edit($"template_{part}", part is "entry" or "player" ? 50 : 90));
        }
        var reset = new Button { Content = Tr.App("Reset templates") };
        reset.Click += (_, _) =>
        {
            foreach (var (part, text) in _altText.DefaultTemplates()) edits[part].Text = text;
        };
        template.Children.Add(reset);

        _tabs.Items.Add(new TabItem { Header = Tr.App("Simple"), Content = new ScrollViewer { Content = simple } });
        _tabs.Items.Add(new TabItem { Header = Tr.App("Template"), Content = new ScrollViewer { Content = template } });
        _tabs.SelectedIndex = (string?)(_options["mode"] as JsonValue) == "template" ? 1 : 0;
        _tabs.SelectionChanged += (_, _) => Update();

        var right = new DockPanel { Margin = new Thickness(8) };
        DockPanel.SetDock(copy, Avalonia.Controls.Dock.Bottom);
        copy.Margin = new Thickness(0, 8, 0, 0);
        right.Children.Add(copy);
        right.Children.Add(Text);
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,3*"), Children = { _tabs, right } };
        Grid.SetColumn(right, 1);
        Content = layout;
        Closed += (_, _) => _altText.SaveOptions(_options);
        Update();
    }

    /// <summary>The text, as it is with the options.</summary>
    public TextBox Text { get; }

    TextBox Edit(string key, double height)
    {
        var edit = new TextBox { Text = (string?)(_options[key] as JsonValue) ?? "", AcceptsReturn = true, Height = height, TextWrapping = TextWrapping.Wrap };
        edit.TextChanged += (_, _) => Set(key, edit.Text ?? "");
        return edit;
    }

    void Set(string key, JsonNode value)
    {
        _options[key] = value;
        Update();
    }

    void Update()
    {
        _options["mode"] = _tabs.SelectedIndex == 1 ? "template" : "simple";
        Text.Text = _altText.Generate(_data, _options, _bracketLink);
    }
}
