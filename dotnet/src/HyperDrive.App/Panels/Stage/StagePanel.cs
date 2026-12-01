using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using HyperDrive.App.Docking;
using HyperDrive.App.Panels.Stage;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels;

/// <summary>The Stage panel (ScoreboardStageWidget.py): the rulesets and each scoreboard's stage
/// strike. The strikes run whether the panel is shown or not: they're the web actions'
/// (<c>app.WebActions.Stage</c>).</summary>
public sealed class StagePanel : AppPanel
{
    public StagePanel(AppServices app) : base(app, "stage", "Stage")
    {
        var model = app.WebActions.Stage;
        // start.gg's rulesets are downloaded by the program, not by the tests
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime)
            _ = model.DownloadStartGGRulesetsAsync();
    }

    public override Control CreateView() => new StageView(App);
}
