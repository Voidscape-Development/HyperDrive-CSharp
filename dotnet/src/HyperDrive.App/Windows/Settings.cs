using Avalonia.Controls;
using HyperDrive.App.Services;
using HyperDrive.App.Views;

namespace HyperDrive.App.Windows;

/// <summary>The settings window (Settings/SettingsWindow.py). Not ported yet.</summary>
public static partial class AppWindows
{
    /// <summary>Opens the settings, at a page ("general", "appearance"...) when given.</summary>
    public static void OpenSettings(AppServices app, Window owner, string? page = null) =>
        _ = InputDialog.Show(owner, Tr.T("Settings", "Settings"), Tr.App("Coming soon"));
}
