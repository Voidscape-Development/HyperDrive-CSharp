using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Display Controls panel. Not ported yet: a placeholder.</summary>
public sealed class DisplayControlsPanel(AppServices app) : AppPanel(app, "display_controls", "Display Controls")
{
    public override Control CreateView() => PanelRegistry.Placeholder(this);
}
