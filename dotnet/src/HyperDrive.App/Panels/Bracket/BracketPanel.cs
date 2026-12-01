using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Bracket panel. Not ported yet: a placeholder.</summary>
public sealed class BracketPanel(AppServices app) : AppPanel(app, "bracket", "Bracket")
{
    public override Control CreateView() => PanelRegistry.Placeholder(this);
}
