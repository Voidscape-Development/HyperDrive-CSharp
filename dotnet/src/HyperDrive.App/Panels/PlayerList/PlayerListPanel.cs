using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Player List panel. Not ported yet: a placeholder.</summary>
public sealed class PlayerListPanel(AppServices app) : AppPanel(app, "player_list", "Player List")
{
    public override Control CreateView() => PanelRegistry.Placeholder(this);
}
