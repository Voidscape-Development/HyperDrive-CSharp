using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using HyperDrive.Core.Brackets;
using static HyperDrive.Core.Brackets.Bracket;

namespace HyperDrive.App.Panels;

/// <summary>A set's result and players (BracketView.py's MatchEditDialog): who plays each slot
/// (the bracket's player, a bye or one put there by hand), the scores, who won and whether it's
/// finished.</summary>
public sealed class MatchEditor
{
    readonly BracketView _view;
    readonly BracketMatch _match;

    public ComboBox[] Players { get; } = new ComboBox[2];
    public NumericUpDown[] Scores { get; } = new NumericUpDown[2];
    public ComboBox Winner { get; }
    public CheckBox Finished { get; }
    public Grid Content { get; }

    sealed record Choice(string Label, int? Value)
    {
        public override string ToString() => Label;
    }

    public MatchEditor(BracketView view, BracketMatch match)
    {
        _view = view;
        _match = match;
        var bracket = view.Bracket!;
        Content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto"),
            ColumnSpacing = 8, RowSpacing = 8,
        };
        Add(new TextBlock { Text = Tr.App("Player"), Classes = { "muted" } }, 0, 0);
        Add(new TextBlock { Text = Tr.App("Score"), Classes = { "muted" } }, 0, 1);
        for (var slot = 0; slot < 2; slot++)
        {
            var current = match.Players[slot];
            var auto = match.Override[slot] is not null ? Tr.App("From the bracket")
                : string.Format(Tr.App("From the bracket ({0})"), current > 0 ? view.PlayerName(current)
                    : current == Bye ? Tr.App("Bye") : BracketView.SourceText(bracket, match.Sources[slot]));
            List<Choice> choices = [new(auto, null), new(Tr.App("Bye"), Bye),
                .. view.RosterIds().Select(p => new Choice($"{(bracket.SeedOf(p) is var s and not 9999 ? s.ToString(CultureInfo.InvariantCulture) : "-")}. {view.PlayerName(p)}", p))];
            var select = new ComboBox { ItemsSource = choices, MinWidth = 260, HorizontalAlignment = HorizontalAlignment.Stretch };
            select.SelectedIndex = Math.Max(0, choices.FindIndex(c => c.Value == match.Override[slot]));
            if (bracket.FromProvider) ToolTip.SetTip(select, Tr.App("Changes made here aren't sent to start.gg"));
            Players[slot] = select;
            Add(select, slot + 1, 0);
            // -1 is a DQ
            Scores[slot] = new NumericUpDown { Minimum = -1, Maximum = 999, Increment = 1, Value = match.Score[slot], FormatString = "0", MinWidth = 110 };
            Add(Scores[slot], slot + 1, 1);
        }
        List<Choice> winners = [new(Tr.App("By score"), null), new(Tr.App("Top player"), 0), new(Tr.App("Bottom player"), 1)];
        Winner = new ComboBox { ItemsSource = winners, SelectedIndex = Math.Max(0, winners.FindIndex(c => c.Value == match.WinnerOverride)), HorizontalAlignment = HorizontalAlignment.Stretch };
        Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new TextBlock { Text = Tr.App("Winner"), VerticalAlignment = VerticalAlignment.Center }, Winner } }, 3, 0);
        Finished = new CheckBox { Content = Tr.App("Finished"), IsChecked = match.Finished };
        Add(Finished, 3, 1);
    }

    void Add(Control control, int row, int column)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        Content.Children.Add(control);
    }

    public void ClearResult()
    {
        foreach (var score in Scores) score.Value = 0;
        Winner.SelectedIndex = 0;
        Finished.IsChecked = false;
    }

    public void Apply()
    {
        for (var slot = 0; slot < 2; slot++)
        {
            _match.Override[slot] = (Players[slot].SelectedItem as Choice)?.Value;
            _match.Score[slot] = (int)(Scores[slot].Value ?? 0);
        }
        _match.WinnerOverride = (Winner.SelectedItem as Choice)?.Value;
        _match.Finished = Finished.IsChecked == true;
        _view.Bracket!.Resolve();
    }

    /// <summary>Shows it as a dialog: true when OK was clicked.</summary>
    public async Task<bool> ShowDialog(Window owner)
    {
        var ok = false;
        var window = new Window
        {
            Title = string.Format(Tr.App("Set {0}"), _match.Identifier), SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var okButton = new Button { Content = Tr.App("OK"), IsDefault = true, Classes = { "accent" } };
        okButton.Click += (_, _) => { ok = true; window.Close(); };
        var cancel = new Button { Content = Tr.App("Cancel"), IsCancel = true };
        cancel.Click += (_, _) => window.Close();
        var clear = new Button { Content = Tr.App("Clear result") };
        clear.Click += (_, _) => ClearResult();
        var buttons = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(clear, Avalonia.Controls.Dock.Left);
        buttons.Children.Add(clear);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, okButton } };
        DockPanel.SetDock(right, Avalonia.Controls.Dock.Right);
        buttons.Children.Add(right);
        window.Content = new StackPanel { Margin = new Thickness(16), Spacing = 16, Children = { Content, buttons } };
        await window.ShowDialog(owner);
        return ok;
    }
}
