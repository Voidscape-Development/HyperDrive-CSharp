using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Panels.Commentary;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Commentary panel (CommentaryWidget.py): the commentators, in commentary.&lt;n&gt;.
/// They're there whether the panel is shown or not: they're the web actions'
/// (<c>app.Commentary</c>).</summary>
public sealed class CommentaryPanel : AppPanel
{
    public CommentaryPanel(AppServices app) : base(app, "commentary", "Commentary") => _ = app.Commentary;

    public override Control CreateView() => new CommentaryView(App);
}
