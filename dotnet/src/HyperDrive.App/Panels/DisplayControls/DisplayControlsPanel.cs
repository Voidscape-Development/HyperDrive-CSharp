using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Display Controls panel: turning layouts on and off by folder, by group, or all.</summary>
public sealed class DisplayControlsPanel : AppPanel
{
    public DisplayControlsPanel(AppServices app) : base(app, "display_controls", "Display Controls")
    {
        // Made with the program, so the layouts get what's shown before the panel is
        _ = app.WebActions.DisplayControls;
    }

    public override Control CreateView() => new DisplayControlsView(App);
}
