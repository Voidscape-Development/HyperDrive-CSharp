using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Stream Queue panel. Not ported yet: a placeholder.</summary>
public sealed class StreamQueuePanel(AppServices app) : AppPanel(app, "stream_queue", "Stream Queue")
{
    public override Control CreateView() => PanelRegistry.Placeholder(this);
}
