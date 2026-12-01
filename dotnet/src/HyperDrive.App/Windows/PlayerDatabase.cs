using Avalonia.Controls;
using HyperDrive.App.Services;
using HyperDrive.App.Windows.PlayerDatabase;

namespace HyperDrive.App.Windows;

/// <summary>The player database window and the seed editor (PlayerDBWindow.py, SeedManager.py),
/// in Windows/PlayerDatabase. One is open at a time, brought to the front when opened again.</summary>
public static partial class AppWindows
{
    static PlayerDatabaseWindow? _playerDatabase;
    static AppServices? _playerDatabaseApp;

    /// <summary>The window, made when it isn't open.</summary>
    public static PlayerDatabaseWindow ShowPlayerDatabase(AppServices app, Window? owner)
    {
        if (_playerDatabase is { } open && _playerDatabaseApp == app && open.IsVisible) return open;
        var window = new PlayerDatabaseWindow(app);
        window.Closed += (_, _) =>
        {
            if (_playerDatabase == window) _playerDatabase = null;
        };
        (_playerDatabase, _playerDatabaseApp) = (window, app);
        if (owner is not null) window.Show(owner);
        else window.Show();
        return window;
    }

    /// <summary>Opens the player database (tab 0) or the seed editor (tab 1).</summary>
    public static void OpenPlayerDatabase(AppServices app, Window owner, int tab = 0)
    {
        var window = ShowPlayerDatabase(app, owner);
        window.Open(tab);
        window.Activate();
    }

    /// <summary>Opens the Player media tab on a person (a player card's Media... button).</summary>
    public static void OpenPlayerMedia(AppServices app, Window? owner, string team, string name)
    {
        var window = ShowPlayerDatabase(app, owner);
        _ = window.OpenMedia(team, name);
        window.Activate();
    }
}
