using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Scoreboard Manager panel. Not ported yet: a placeholder.</summary>
public sealed class ScoreboardPanel(AppServices app) : AppPanel(app, "scoreboard", "Scoreboard Manager")
{
    public override Control CreateView() => PanelRegistry.Placeholder(this);
}
