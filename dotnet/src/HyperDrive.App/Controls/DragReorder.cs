using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace HyperDrive.App.Controls;

/// <summary>
/// Dragging an item by a handle onto another item to move it there: the stream queue's sets and
/// streams, the commentators (Qt's InternalMove lists, movable tabs and PlayerDrag.py). The handle
/// takes the pointer while it's pressed; letting go over another item's area calls dropped with it.
/// </summary>
public static class DragReorder
{
    /// <param name="handle">What's pressed to drag (the item itself, or its grip).</param>
    /// <param name="targets">The items it can be dropped on, with the area of each.</param>
    /// <param name="dropped">Called with the item it was let go over.</param>
    public static void Attach<T>(Control handle, Func<IEnumerable<(Control Area, T Item)>> targets, Action<T> dropped)
    {
        Point? pressed = null;
        handle.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            pressed = e.GetPosition(handle);
            e.Pointer.Capture(handle);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        handle.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (pressed is null) return;
            pressed = null;
            e.Pointer.Capture(null);
            if (TopLevel.GetTopLevel(handle) is not { } top) return;
            var point = e.GetPosition(top);
            foreach (var (area, item) in targets())
                if (area.IsEffectivelyVisible && area.TranslatePoint(new Point(), top) is { } at && new Rect(at, area.Bounds.Size).Contains(point))
                {
                    dropped(item);
                    return;
                }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        handle.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => pressed = null, RoutingStrategies.Direct, handledEventsToo: true);
    }
}
