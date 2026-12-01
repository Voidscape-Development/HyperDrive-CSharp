using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Stream Queue panel: the streams' queues of upcoming sets.</summary>
public sealed class StreamQueuePanel : AppPanel
{
    public StreamQueuePanel(AppServices app) : base(app, "stream_queue", "Stream Queue")
    {
        // Made with the program: the queues are updated and exported before the panel is shown
        _ = app.WebActions.StreamQueueController;
    }

    public override Control CreateView() => new StreamQueueView(App);
}
