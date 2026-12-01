using Avalonia;

namespace HyperDrive.App;

static class Program
{
    /// <summary>HyperDrive [folder]: the program's folder (assets/, layout/, user_data/...), the
    /// current directory by default.</summary>
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.FirstOrDefault() is { } root) App.Root = Path.GetFullPath(root);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the XAML previewer
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
