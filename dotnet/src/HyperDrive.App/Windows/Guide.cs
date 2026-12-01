using Avalonia.Controls;
using HyperDrive.App.Services;
using HyperDrive.App.Views;

namespace HyperDrive.App.Windows;

/// <summary>The in-app guide (WikiWindow.py). Not ported yet: the web guide stands in.</summary>
public static partial class AppWindows
{
    /// <summary>Opens the guide, at a page when given.</summary>
    public static void OpenGuide(AppServices app, Window owner, string? page = null) =>
        OpenUrl(owner, app.WebAddress + "/wiki" + (page is null ? "" : "/" + page));
}
