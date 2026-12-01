using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Commentary panel. Not ported yet: a placeholder.</summary>
public sealed class CommentaryPanel(AppServices app) : AppPanel(app, "commentary", "Commentary")
{
    public override Control CreateView() => PanelRegistry.Placeholder(this);
}
