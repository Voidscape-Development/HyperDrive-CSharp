using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using HyperDrive.Core.Helpers;

namespace HyperDrive.App.Windows.Settings;

/// <summary>Edits the pronouns the player fields suggest (Settings/PronounSettings.py). The list
/// follows the shared one, so pronouns added from the scoreboard show up here too.</summary>
public sealed class PronounSettings : DockPanel
{
    readonly Pronouns _pronouns;

    public ListBox List { get; } = new();
    /// <summary>Asks for a pronoun (title, current text); replaced by tests.</summary>
    public Func<string, string, Task<string?>> Ask { get; set; }

    static string T(string text) => Tr.T("settings.pronouns", text);

    public PronounSettings(Pronouns pronouns)
    {
        _pronouns = pronouns;
        Ask = async (title, text) => TopLevel.GetTopLevel(this) is Window owner ? await Views.InputDialog.Ask(owner, title, title, text) : null;

        var hint = new TextBlock
        {
            Text = T("The pronouns listed in a player's pronouns field. Pronouns of players you save are added here automatically. Double-click a pronoun to edit it."),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
        };
        SetDock(hint, Avalonia.Controls.Dock.Top);
        Children.Add(hint);

        Button Button(string text, Func<Task> click)
        {
            var button = new Button { Content = T(text) };
            button.Click += async (_, _) => await click();
            return button;
        }
        var defaults = Button("Add default pronouns", () => { AddDefaults(); return Task.CompletedTask; });
        ToolTip.SetTip(defaults, string.Join(", ", Pronouns.Defaults));
        var buttons = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        SetDock(defaults, Avalonia.Controls.Dock.Right);
        buttons.Children.Add(defaults);
        buttons.Children.Add(S.Row(Button("Add", Add), Button("Edit", Edit),
            Button("Remove", () => { Remove(); return Task.CompletedTask; }), Button("Sort A-Z", () => { Sort(); return Task.CompletedTask; })));
        SetDock(buttons, Avalonia.Controls.Dock.Bottom);
        Children.Add(buttons);

        List.DoubleTapped += async (_, _) => await Edit();
        Children.Add(List);

        Refresh();
        // The window lives as long as the program
        pronouns.Changed += () => Dispatcher.UIThread.Post(Refresh);
    }

    void Refresh()
    {
        var selected = List.SelectedItem as string;
        List.Items.Clear();
        foreach (var pronoun in _pronouns.List) List.Items.Add(pronoun);
        if (selected is not null) List.SelectedItem = selected;
    }

    List<string> Current() => [.. List.Items.OfType<string>()];

    // =====================================================
    // EDITING THE LIST
    // =====================================================
    public async Task Add()
    {
        if (await Ask(T("Add"), "") is { } pronoun) Save([.. Current(), pronoun]);
    }

    public async Task Edit()
    {
        var index = List.SelectedIndex;
        if (index < 0 || await Ask(T("Edit"), (string)List.Items[index]!) is not { } pronoun) return;
        var list = Current();
        list[index] = pronoun;
        Save(list);
    }

    public void Remove()
    {
        var index = List.SelectedIndex;
        if (index < 0) return;
        var list = Current();
        list.RemoveAt(index);
        Save(list);
    }

    public void AddDefaults() => Save([.. Current(), .. Pronouns.Defaults]);

    public void Sort() => Save(Current().Order(StringComparer.Ordinal));

    // Also drops empty rows and duplicates left by an edit
    void Save(IEnumerable<string> list)
    {
        _pronouns.Save(list);
        Refresh();
    }
}
