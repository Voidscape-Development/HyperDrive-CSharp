using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using HyperDrive.App.Views;

namespace HyperDrive.App;

public partial class App : Application
{
    /// <summary>The program's folder; the current directory unless given (Program.Main).</summary>
    public static string Root { get; set; } = Directory.GetCurrentDirectory();

    public AppServices? Services { get; private set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var services = Services = new AppServices(Root);
            services.Load();
            Theme.Apply(this, services.Settings);
            // Follow the system's light or dark mode when the theme does
            if (PlatformSettings is { } platform)
                platform.ColorValuesChanged += (_, _) => Theme.Apply(this, services.Settings);
            var window = new MainWindow(services);
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                Windows.AppWindows.UiMounted(services, window);
                // The layout theme in use goes to the layouts at startup, as in Python
                Windows.AppWindows.LayoutThemes(services);
                await services.StartAsync();
            };
            // Off the UI thread: disposing awaits, and its continuations would wait for the blocked UI thread
            desktop.ShutdownRequested += (_, _) => Task.Run(() => services.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
