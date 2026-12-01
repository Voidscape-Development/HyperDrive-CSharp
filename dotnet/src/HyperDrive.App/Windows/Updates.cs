using Avalonia.Controls;
using HyperDrive.App.Services;
using HyperDrive.App.Views;

namespace HyperDrive.App.Windows;

/// <summary>Checking for a newer version (VersionHelper.py, HyperDrive.py's CheckForUpdates).
/// Not ported yet.</summary>
public static partial class AppWindows
{
    public static void CheckForUpdates(AppServices app, Window owner) =>
        OpenUrl(owner, ProjectUrl + "/releases");
}
