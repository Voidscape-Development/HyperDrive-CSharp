using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Threading;
using HyperDrive.App.Services;
using HyperDrive.Core.Assets;
using HyperDrive.Core.Help;

namespace HyperDrive.App.Windows;

/// <summary>
/// What the guide, the asset downloader, the about window and the update check keep while the
/// program runs: the asset downloader (its downloads go on when its window closes), the open
/// windows, and whether a newer version or newer asset packs were found, for the main menu.
/// </summary>
public sealed class WindowsState
{
    public AppServices App { get; }
    public HttpClient Http { get; }
    public AssetDownloader Assets { get; }
    public UpdateChecker Updates { get; }
    /// <summary>A newer release than this one (its tag), found by the check at startup.</summary>
    public string? NewVersion { get; internal set; }
    /// <summary>Installed packs with a newer version (HyperDrive.py's OnAssetUpdates).</summary>
    public bool AssetUpdatesAvailable { get; private set; }
    /// <summary>NewVersion or AssetUpdatesAvailable changed. On the UI thread.</summary>
    public event Action? Changed;

    /// <summary>The windows open now (one of each).</summary>
    public AssetDownloaderWindow? DownloaderWindow { get; internal set; }
    public GuideWindow? Guide { get; internal set; }
    public AboutWindow? About { get; internal set; }

    public WindowsState(AppServices app, HttpClient http, string? repository)
    {
        (App, Http) = (app, http);
        Assets = new AssetDownloader(app.Root, app.Games, http, app.Log);
        Updates = new UpdateChecker(app.Root, http, repository, app.Log);
        Assets.AssetUpdates += updates => Dispatcher.UIThread.Post(() =>
        {
            if (AssetUpdatesAvailable == updates.Count > 0) return;
            AssetUpdatesAvailable = updates.Count > 0;
            Changed?.Invoke();
        });
    }

    internal void RaiseChanged() => Changed?.Invoke();
}

public static partial class AppWindows
{
    static readonly ConditionalWeakTable<AppServices, WindowsState> States = new();

    /// <summary>The program's window state, made the first time it's asked for. A test can make it
    /// first with its own HttpClient and the repository releases are checked on.</summary>
    public static WindowsState State(AppServices app, HttpClient? http = null, string? repository = UpdateChecker.Repository) =>
        States.GetValue(app, a => new WindowsState(a, http ?? a.Http, repository));

    /// <summary>Once the main window is up (HyperDrive.py): asset updates are checked whenever a
    /// game loads, the program's own at once (quietly), the alerts are shown, and the first launch
    /// opens the guide on Getting Started.</summary>
    public static void UiMounted(AppServices app, Window main)
    {
        var state = State(app);
        app.Games.GameLoaded += () => _ = state.Assets.CheckAssetUpdates();
        // A download would otherwise hold up quitting until it finished
        main.Closed += (_, _) => state.Assets.CancelAll();
        _ = CheckForUpdatesQuietly(state);
        _ = ShowAlerts(state, main);
        if (app.Settings.FirstLaunch) OpenGuide(app, main, Wiki.GettingStartedPage);
    }

    /// <summary>The main menu's "Check for updates", saying when one was found at startup.</summary>
    public static string UpdatesMenuText(AppServices app) =>
        Tr.App("Check for updates") + (State(app).NewVersion is null ? ""
            : " " + Tr.T("punctuation", "[") + Tr.App("Update available!") + Tr.T("punctuation", "]"));

    /// <summary>The main menu's "Download assets", saying when installed packs have updates.</summary>
    public static string AssetsMenuText(AppServices app) =>
        Tr.App("Download assets") + (State(app).AssetUpdatesAvailable
            ? " " + Tr.T("punctuation", "[") + Tr.App("Update available!") + Tr.T("punctuation", "]") : "");
}
