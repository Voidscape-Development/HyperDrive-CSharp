using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Crew/Team Battle panel. Not ported yet: a placeholder.</summary>
public sealed class TeamBattlePanel(AppServices app) : AppPanel(app, "team_battle", "Crew/Team Battle")
{
    public override Control CreateView() => PanelRegistry.Placeholder(this);
}
