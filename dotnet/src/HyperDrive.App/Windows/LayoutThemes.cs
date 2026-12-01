using Avalonia.Controls;
using HyperDrive.App.Services;
using HyperDrive.App.Views;

namespace HyperDrive.App.Windows;

/// <summary>The layout themes window (LayoutOptions/). Not ported yet.</summary>
public static partial class AppWindows
{
    public static void OpenLayoutThemes(AppServices app, Window owner) =>
        _ = InputDialog.Show(owner, Tr.T("layout_themes", "Layout themes"), Tr.App("Coming soon"));
}
