using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Bracket panel (BracketWidget.py): the bracket of a channel's phase, its focus on
/// stream, and loading start.gg's phase groups. Its bracket lives on when the panel is closed.</summary>
public sealed class BracketPanel : AppPanel
{
    public BracketPanel(AppServices app) : base(app, "bracket", "Bracket")
    {
        Manager = BracketManager.For(app);
    }

    public BracketManager Manager { get; }

    public override Control CreateView() => new BracketPanelView(App, Manager);
}
