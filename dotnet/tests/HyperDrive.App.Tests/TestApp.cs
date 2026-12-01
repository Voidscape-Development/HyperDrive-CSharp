using Avalonia;
using Avalonia.Headless;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;

[assembly: AvaloniaTestApplication(typeof(HyperDrive.App.Tests.TestApp))]

namespace HyperDrive.App.Tests;

/// <summary>The app, headless, drawn with Skia so windows can be captured.</summary>
public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>A program folder for a test: the repository's assets, layouts, translations and guide
/// (linked), with user_data and out of its own.</summary>
public sealed class TestRoot : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("hyperdrive-app-").FullName;

    public static readonly string Repo = FindRepo(AppContext.BaseDirectory);

    static string FindRepo(string dir) => Directory.Exists(System.IO.Path.Combine(dir, "assets")) && Directory.Exists(System.IO.Path.Combine(dir, "src", "i18n"))
        ? dir : FindRepo(System.IO.Path.GetDirectoryName(dir) ?? throw new DirectoryNotFoundException("Repository root"));

    public TestRoot()
    {
        foreach (var dir in new[] { "assets", "layout", "docs", "stage_strike_app" })
            Directory.CreateSymbolicLink(System.IO.Path.Combine(Path, dir), System.IO.Path.Combine(Repo, dir));
        Directory.CreateDirectory(System.IO.Path.Combine(Path, "src"));
        foreach (var dir in new[] { "i18n", "TournamentDataProvider" })
            Directory.CreateSymbolicLink(System.IO.Path.Combine(Path, "src", dir), System.IO.Path.Combine(Repo, "src", dir));
        Directory.CreateDirectory(System.IO.Path.Combine(Path, "user_data"));
    }

    /// <summary>The program's services, loaded, with the theme applied.</summary>
    public AppServices Services(Action<Core.SettingsManager>? settings = null)
    {
        var services = new AppServices(Path);
        services.Load();
        settings?.Invoke(services.Settings);
        Theme.Apply(Application.Current!, services.Settings);
        return services;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { }
    }
}
