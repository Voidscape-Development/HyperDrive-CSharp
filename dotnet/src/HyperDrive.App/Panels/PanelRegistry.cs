using Avalonia.Controls;
using Avalonia.Layout;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The main window's panels, in the order they're tabbed (HyperDrive.py).</summary>
public static class PanelRegistry
{
    public static List<AppPanel> Create(AppServices app) =>
    [
        new ScoreboardPanel(app),
        new StagePanel(app),
        new CommentaryPanel(app),
        new TournamentInfoPanel(app),
        new TeamBattlePanel(app),
        new PlayerListPanel(app),
        new BracketPanel(app),
        new StreamQueuePanel(app),
        new DisplayControlsPanel(app),
    ];

    /// <summary>What a panel that isn't ported yet shows.</summary>
    public static Control Placeholder(AppPanel panel) => new TextBlock
    {
        Text = Tr.App("Coming soon") + ": " + panel.Title,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Classes = { "muted" },
    };
}
