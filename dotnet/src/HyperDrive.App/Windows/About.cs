using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using HyperDrive.App.Services;

namespace HyperDrive.App.Windows;

/// <summary>The about window (AboutWidget.py, About.ui): the icon, the version and the project's links.</summary>
public sealed class AboutWindow : Window
{
    public TextBlock VersionTitle { get; }

    public AboutWindow(AppServices app)
    {
        Title = Tr.T("About", "About");
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("HdWindow").ToBinding();
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://HyperDrive.App/Assets/icon.ico")));

        VersionTitle = new TextBlock { Text = $"HyperDrive v{AppWindows.State(app).Updates.ProgramVersion()}", FontSize = 22, FontWeight = FontWeight.SemiBold };
        var links = new WrapPanel { Orientation = Orientation.Horizontal };
        var urls = new[]
        {
            (Tr.T("About", "Source code"), AppWindows.ProjectUrl),
            (Tr.T("About", "Releases"), AppWindows.ProjectUrl + "/releases"),
            (Tr.T("About", "Report an issue"), AppWindows.ProjectUrl + "/issues"),
        };
        foreach (var (text, url) in urls)
        {
            if (links.Children.Count > 0) links.Children.Add(new TextBlock { Text = "·", Margin = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center });
            var link = new HyperlinkButton { Content = text, Padding = new Thickness(0) };
            ToolTip.SetTip(link, url);
            link.Click += (_, _) => AppWindows.OpenUrl(this, url);
            links.Children.Add(link);
        }
        var column = new StackPanel { Spacing = 8, Width = 300 };
        column.Children.Add(VersionTitle);
        column.Children.Add(new TextBlock { Text = Tr.T("About", "A stream helper for fighting game tournaments."), TextWrapping = TextWrapping.Wrap });
        column.Children.Add(links);
        column.Children.Add(new TextBlock { Text = Tr.T("About", "Released under the MIT License."), Classes = { "muted" } });

        var layout = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24, Margin = new Thickness(24) };
        using (var icon = AssetLoader.Open(new Uri("avares://HyperDrive.App/Assets/icon.png")))
            layout.Children.Add(new Image { Source = new Bitmap(icon), Width = 128, Height = 128, VerticalAlignment = VerticalAlignment.Top });
        layout.Children.Add(column);
        Content = layout;
    }
}

public static partial class AppWindows
{
    /// <summary>Opens the about window, or brings it forward.</summary>
    public static AboutWindow OpenAbout(AppServices app, Window owner)
    {
        var state = State(app);
        if (state.About is { } open)
        {
            open.Activate();
            return open;
        }
        var window = state.About = new AboutWindow(app);
        window.Closed += (_, _) => state.About = null;
        window.Show(owner);
        return window;
    }
}
