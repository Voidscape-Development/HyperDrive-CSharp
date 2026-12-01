using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Player List panel (PlayerListWidget.py): slots of players, filled in from the
/// event's standings or by hand.</summary>
public sealed class PlayerListPanel : AppPanel
{
    public PlayerListPanel(AppServices app) : base(app, "player_list", "Player List") => List = PlayerList.For(app);

    public PlayerList List { get; }

    public override Control CreateView() => new PlayerListView(App, List);
}
