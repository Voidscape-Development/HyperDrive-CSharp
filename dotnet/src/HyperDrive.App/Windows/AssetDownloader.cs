using Avalonia.Controls;
using HyperDrive.App.Services;
using HyperDrive.App.Views;

namespace HyperDrive.App.Windows;

/// <summary>The game asset downloader (AssetDownloaderWindow.py). Not ported yet.</summary>
public static partial class AppWindows
{
    public static void OpenAssetDownloader(AppServices app, Window owner) =>
        _ = InputDialog.Show(owner, Tr.App("Download assets"), Tr.App("Coming soon"));
}
