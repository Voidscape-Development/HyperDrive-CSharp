using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using HyperDrive.Core;

namespace HyperDrive.App.Controls;

/// <summary>
/// Where a window was and how big, kept in the settings under a key as {"x", "y", "width", "height",
/// "maximized"} (Qt's saveGeometry, which was a blob only Qt reads: an old one is ignored). A
/// position that's on no screen any more (a screen unplugged) is left to the window's default.
/// </summary>
public static class WindowPlacement
{
    public static void Remember(Window window, SettingsManager settings, string key)
    {
        if (settings.Get(key) is JsonObject saved)
        {
            if (Json.Number(saved["width"]) is { } w && Json.Number(saved["height"]) is { } h && w >= window.MinWidth && h >= window.MinHeight)
                (window.Width, window.Height) = (w, h);
            window.Opened += (_, _) =>
            {
                if (Json.Number(saved["x"]) is { } x && Json.Number(saved["y"]) is { } y
                    && window.Screens.All.Any(s => s.WorkingArea.Contains(new PixelPoint((int)x + 40, (int)y + 20))))
                    window.Position = new PixelPoint((int)x, (int)y);
                if (saved["maximized"] is JsonValue m && m.TryGetValue(out bool max) && max) window.WindowState = WindowState.Maximized;
            };
        }
        window.Closing += (_, _) =>
        {
            var place = settings.Get(key) as JsonObject ?? [];
            // The size it has when it isn't maximized, for when it's restored
            if (window.WindowState == WindowState.Normal)
            {
                place["x"] = window.Position.X;
                place["y"] = window.Position.Y;
                place["width"] = window.Width is > 0 and var w ? w : window.Bounds.Width;
                place["height"] = window.Height is > 0 and var h ? h : window.Bounds.Height;
            }
            place["maximized"] = window.WindowState == WindowState.Maximized;
            settings.Set(key, place);
        };
    }
}
