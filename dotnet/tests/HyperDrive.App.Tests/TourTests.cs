using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using HyperDrive.App.Theming;
using HyperDrive.App.Views;
using HyperDrive.App.Windows;

namespace HyperDrive.App.Tests;

/// <summary>Every panel and window at a usual size, in the dark and the light theme, saved as
/// screenshots/tour-*.png to look over the whole program at once.</summary>
public class TourTests
{
    static void Save(TopLevel window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        var path = Path.Combine(AppContext.BaseDirectory, "screenshots", $"tour-{name}.png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
#pragma warning disable CS0618
        window.CaptureRenderedFrame()?.Save(path);
#pragma warning restore CS0618
    }

    [AvaloniaTheory]
    [InlineData("dark")]
    [InlineData("light")]
    public void EveryPanelAndWindow(string theme)
    {
        using var root = new TestRoot();
        var app = root.Services(s => s.Set("appearance.theme", theme));
        Theme.Apply(Application.Current!, app.Settings);
        Icon.Folder = Path.Combine(TestRoot.Repo, "assets", "icons");
        var main = new MainWindow(app) { Width = 1280, Height = 800 };
        main.Show();
        foreach (var panel in new[] { "scoreboard", "stage", "commentary", "tournament_info", "team_battle", "player_list", "bracket", "stream_queue", "display_controls" })
        {
            main.ShowPanel(panel);
            Save(main, $"{theme}-panel-{panel}");
        }

        Window? Newest() => main.OwnedWindows.LastOrDefault();
        void Shot(string name, Window? window)
        {
            if (window is null) return;
            window.Width = Math.Max(window.Width is double.NaN ? 0 : window.Width, 900);
            window.Height = Math.Max(window.Height is double.NaN ? 0 : window.Height, 640);
            Save(window, $"{theme}-window-{name}");
            window.Close();
        }
        Shot("settings", AppWindows.OpenSettings(app, main));
        AppWindows.OpenPlayerDatabase(app, main);
        Shot("player-database", Newest());
        AppWindows.OpenPlayerDatabase(app, main, 1);
        Shot("seed-editor", Newest());
        Shot("guide", AppWindows.OpenGuide(app, main));
        AppWindows.OpenLayoutThemes(app, main);
        Shot("layout-themes", Newest());
        Shot("about", AppWindows.OpenAbout(app, main));
        main.Close();
    }
}
