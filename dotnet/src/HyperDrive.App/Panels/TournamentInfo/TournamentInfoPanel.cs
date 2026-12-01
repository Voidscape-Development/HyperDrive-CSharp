using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Tournament Info panel. Not ported yet: a placeholder.</summary>
public sealed class TournamentInfoPanel(AppServices app) : AppPanel(app, "tournament_info", "Tournament Info")
{
    public override Control CreateView() => PanelRegistry.Placeholder(this);
}
