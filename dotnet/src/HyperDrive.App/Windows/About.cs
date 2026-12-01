using Avalonia.Controls;
using HyperDrive.App.Services;
using HyperDrive.App.Views;

namespace HyperDrive.App.Windows;

/// <summary>The about window (AboutWidget.py, About.ui). Not ported yet.</summary>
public static partial class AppWindows
{
    public static void OpenAbout(AppServices app, Window owner) => _ = InputDialog.Show(owner, Tr.T("About", "About"), "HyperDrive");
}
