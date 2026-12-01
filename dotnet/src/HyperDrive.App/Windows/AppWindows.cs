using System.Diagnostics;
using Avalonia.Controls;
using HyperDrive.App.Views;

namespace HyperDrive.App.Windows;

/// <summary>
/// The program's windows, each opened from here (the command bar's menu, the panels). Each window's
/// part of this class is in its own file (Settings.cs, PlayerDatabase.cs...), with the window.
/// </summary>
public static partial class AppWindows
{
    public const string ProjectUrl = "https://github.com/Voidscape-Development/HyperDrive";

    /// <summary>Opens a link in the default browser.</summary>
    public static void OpenUrl(Window owner, string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) { _ = InputDialog.Show(owner, Tr.App("Couldn't open the page"), e.Message); }
    }
}
