using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Services;
using HyperDrive.Core;

namespace HyperDrive.App.Panels;

/// <summary>The stream queue's dialogs: a question, a scoreboard to pick, a set typed in by hand,
/// and a set of the event (StreamQueueWidget.py's QMessageBox, QInputDialog and AddStartggSetDialog).</summary>
public static class StreamQueueDialogs
{
    /// <summary>A dialog with content above OK (and Cancel); true when OK was clicked.</summary>
    static async Task<bool> Run(Control from, string title, Control content, string ok = "OK", bool cancel = true, double width = 0, ListBox? list = null)
    {
        if (TopLevel.GetTopLevel(from) is not Window owner) return false;
        var result = false;
        var window = new Window
        {
            Title = title, CanResize = width > 0, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = width > 0 ? SizeToContent.Manual : SizeToContent.WidthAndHeight, MaxWidth = width > 0 ? double.PositiveInfinity : 560,
        };
        if (width > 0)
        {
            window.Width = width;
            window.Height = width * 0.7;
        }
        var okButton = new Button { Content = Tr.App(ok), IsDefault = true, Classes = { "accent" } };
        okButton.Click += (_, _) => { result = true; window.Close(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        if (cancel)
        {
            var cancelButton = new Button { Content = Tr.App(ok == "Yes" ? "No" : "Cancel"), IsCancel = true };
            cancelButton.Click += (_, _) => window.Close();
            buttons.Children.Add(cancelButton);
        }
        buttons.Children.Add(okButton);
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Bottom);
        buttons.Margin = new Thickness(0, 12, 0, 0);
        window.Content = new DockPanel { Margin = new Thickness(16), Children = { buttons, content } };
        if (list is not null) list.DoubleTapped += (_, _) => { result = true; window.Close(); };
        await window.ShowDialog(owner);
        return result;
    }

    public static Task<bool> Confirm(Control from, string title, string text) =>
        Run(from, title, new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, "Yes");

    /// <summary>One of the items (its index), or null when cancelled.</summary>
    public static async Task<int?> Choose(Control from, string title, string label, IReadOnlyList<string> items)
    {
        var box = new ComboBox { ItemsSource = items, SelectedIndex = 0, MinWidth = 260 };
        var ok = await Run(from, title, new StackPanel { Spacing = 8, Children = { new TextBlock { Text = label }, box } });
        return ok && box.SelectedIndex >= 0 ? box.SelectedIndex : null;
    }

    /// <summary>A set that isn't on start.gg (e.g. an exhibition): (team 1, team 2, match), or null.</summary>
    public static async Task<(string Team1, string Team2, string Match)?> CustomSet(Control from)
    {
        TextBox Box() => new() { MinWidth = 280 };
        var (team1, team2, match) = (Box(), Box(), Box());
        var form = new Grid { ColumnDefinitions = new("Auto,*"), RowDefinitions = new("Auto,Auto,Auto"), RowSpacing = 8, ColumnSpacing = 12 };
        var labels = new[] { "Player/Team 1", "Player/Team 2", "Match" };
        var boxes = new[] { team1, team2, match };
        for (var i = 0; i < 3; i++)
        {
            var label = new TextBlock { Text = Tr.App(labels[i]), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(label, i);
            Grid.SetRow(boxes[i], i);
            Grid.SetColumn(boxes[i], 1);
            form.Children.Add(label);
            form.Children.Add(boxes[i]);
        }
        if (!await Run(from, Tr.App("Add custom set"), form)) return null;
        var (t1, t2) = ((team1.Text ?? "").Trim(), (team2.Text ?? "").Trim());
        return t1 == "" && t2 == "" ? null : (t1, t2, (match.Text ?? "").Trim());
    }

    /// <summary>Picks a set of the event to add to a queue: its id, or null.</summary>
    public static async Task<JsonNode?> StartggSet(Control from, AppServices app)
    {
        var filter = new TextBox { PlaceholderText = Tr.App("Filter") };
        var list = new ListBox();
        var status = new TextBlock { Text = Tr.App("Loading sets..."), Classes = { "muted" } };
        List<(JsonNode Id, string Text)> sets = [];
        void Show()
        {
            var text = (filter.Text ?? "").Trim();
            list.ItemsSource = sets.Where(s => text == "" || s.Text.Contains(text, StringComparison.OrdinalIgnoreCase))
                .Select(s => new ListBoxItem { Content = s.Text, Tag = s.Id }).ToList();
        }
        filter.TextChanged += (_, _) => Show();
        var provider = app.Tournament.Provider;
        if (provider is null) status.Text = Tr.App("No tournament loaded");
        else
            _ = app.Tournament.Run((progress, cancel) => provider.GetMatches(false, progress, cancel), result =>
            {
                foreach (var s in result.OfType<JsonObject>())
                {
                    if (s["id"] is not { } id) continue;
                    var players = string.Format(Tr.App("{0} vs {1}"), Name(s["p1_name"]), Name(s["p2_name"]));
                    var parts = new[] { Json.PyText(s["tournament_phase"] ?? ""), Json.PyText(s["round_name"] ?? ""), players, Json.PyText(s["stream"] ?? "") };
                    sets.Add((id.DeepClone(), string.Join("  ·  ", parts.Where(p => p != ""))));
                }
                status.Text = string.Format(Tr.App("{0} sets"), sets.Count);
                Show();
            }, error =>
            {
                status.Text = Tr.App("Couldn't load the sets");
                status.SetValue(ToolTip.TipProperty, error.Message);
            });
        DockPanel.SetDock(filter, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(status, Avalonia.Controls.Dock.Bottom);
        filter.Margin = new Thickness(0, 0, 0, 8);
        status.Margin = new Thickness(0, 8, 0, 0);
        var content = new DockPanel { Children = { filter, status, list } };
        var ok = await Run(from, Tr.App("Add a set"), content, width: 700, list: list);
        return ok && list.SelectedItem is ListBoxItem { Tag: JsonNode setId } ? setId : null;
    }

    static string Name(JsonNode? name) => name is not null && Json.PyText(name) is { Length: > 0 } text ? text : Tr.App("TBD");
}
