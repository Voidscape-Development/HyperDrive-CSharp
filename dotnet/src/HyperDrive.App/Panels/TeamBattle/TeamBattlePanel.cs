using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Crew/Team Battle panel (TeamBattleWidget.py).</summary>
public sealed class TeamBattlePanel : AppPanel
{
    public TeamBattlePanel(AppServices app) : base(app, "team_battle", "Crew/Team Battle") => Battle = TeamBattle.For(app);

    public TeamBattle Battle { get; }

    public override Control CreateView() => new TeamBattleView(App, Battle);
}
