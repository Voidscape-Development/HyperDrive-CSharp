using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;
using HyperDrive.Core.Tournament;

namespace HyperDrive.App.Panels;

/// <summary>The Tournament Info panel (TournamentInfoWidget.py): what the layouts show about the
/// event itself, filled in from the loaded tournament and editable.</summary>
public sealed class TournamentInfoPanel : AppPanel
{
    /// <summary>The program's tournament info (tournamentInfo.*): AppServices.TournamentInfo.</summary>
    internal static TournamentInfo Create(AppServices a) =>
        new(a.Root, a.State, a.Settings, a.Locale, a.Tournament, a.Http, a.Log);

    public TournamentInfoPanel(AppServices app) : base(app, "tournament_info", "Tournament Info") => Info = app.TournamentInfo;

    public TournamentInfo Info { get; }

    public override Control CreateView() => new TournamentInfoView(App, Info);
}
