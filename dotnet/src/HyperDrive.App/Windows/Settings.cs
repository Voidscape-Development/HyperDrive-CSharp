using System.Runtime.CompilerServices;
using Avalonia.Controls;
using HyperDrive.App.Services;
using HyperDrive.App.Windows.Settings;

namespace HyperDrive.App.Windows;

/// <summary>The settings window (Settings/SettingsWindow.py), in Windows/Settings/.</summary>
public static partial class AppWindows
{
    // The program's settings window: made once, hidden when closed
    static readonly ConditionalWeakTable<AppServices, SettingsWindow> SettingsWindows = [];

    /// <summary>Opens the settings, at a page ("general", "appearance"...) when given.</summary>
    public static SettingsWindow OpenSettings(AppServices app, Window owner, string? page = null)
    {
        if (!SettingsWindows.TryGetValue(app, out var window) || window.IsClosed)
            SettingsWindows.AddOrUpdate(app, window = new SettingsWindow(app));
        window.Open(page);
        if (!window.IsVisible) window.Show(owner);
        window.Activate();
        return window;
    }
}
