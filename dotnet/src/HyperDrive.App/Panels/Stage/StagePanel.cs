using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Stage panel. Not ported yet: a placeholder.</summary>
public sealed class StagePanel(AppServices app) : AppPanel(app, "stage", "Stage")
{
    public override Control CreateView() => PanelRegistry.Placeholder(this);
}
