using Avalonia.Controls;
using HyperDrive.App.Services;
using HyperDrive.App.Views;

namespace HyperDrive.App.Windows;

/// <summary>The player database window and the seed editor (PlayerDBWindow.py, SeedManager.py).
/// Not ported yet: the web editor stands in.</summary>
public static partial class AppWindows
{
    /// <summary>Opens the player database (tab 0) or the seed editor (tab 1).</summary>
    public static void OpenPlayerDatabase(AppServices app, Window owner, int tab = 0) => OpenUrl(owner, app.WebAddress + "/admin");
}
