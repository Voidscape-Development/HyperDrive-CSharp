using Avalonia.Controls;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The player fields that can be shown or hidden (DisplayOptions.py): text and setting key.</summary>
public static class PlayerDisplay
{
    public static readonly (string Text, string Key)[] Elements =
    [
        ("Real Name", "show_name"), ("Socials", "show_social"), ("Seed", "show_seed"),
        ("Location", "show_location"), ("Characters", "show_characters"), ("Pronouns", "show_pronouns"),
    ];

    /// <summary>Whether a field is shown: the choice under settingsKey, else display_options'.</summary>
    public static bool IsShown(AppServices app, string? settingsKey, string key) =>
        app.Settings.Get(settingsKey is null ? $"display_options.{key}" : $"{settingsKey}.{key}",
            app.Settings.Get($"display_options.{key}", true));

    /// <summary>The eye button's menu: the fields to show, kept under settingsKey (display_options
    /// itself when null).</summary>
    public static MenuFlyout Menu(AppServices app, string? settingsKey, IEnumerable<string> keys, Action changed)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuItem { Header = Tr.App("Players"), IsEnabled = false });
        foreach (var (text, key) in Elements.Where(e => keys.Contains(e.Key)))
        {
            var item = new MenuItem { Header = Tr.App(text), ToggleType = MenuItemToggleType.CheckBox, IsChecked = IsShown(app, settingsKey, key) };
            item.Click += (_, _) =>
            {
                app.Settings.Set(settingsKey is null ? $"display_options.{key}" : $"{settingsKey}.{key}", item.IsChecked);
                changed();
            };
            menu.Items.Add(item);
        }
        return menu;
    }
}
