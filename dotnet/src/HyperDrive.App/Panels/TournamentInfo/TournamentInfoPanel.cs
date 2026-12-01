using System.Runtime.CompilerServices;
using Avalonia.Controls;
using HyperDrive.App.Docking;
using HyperDrive.App.Services;
using HyperDrive.Core.Tournament;

namespace HyperDrive.App.Panels;

/// <summary>The Tournament Info panel (TournamentInfoWidget.py): what the layouts show about the
/// event itself, filled in from the loaded tournament and editable.</summary>
public sealed class TournamentInfoPanel : AppPanel
{
    static readonly ConditionalWeakTable<AppServices, TournamentInfo> Infos = [];

    /// <summary>The program's tournament info (tournamentInfo.*), made by its panel or its dashboard actions.</summary>
    public static TournamentInfo For(AppServices app) => Infos.GetValue(app, a =>
        new TournamentInfo(a.Root, a.State, a.Settings, a.Locale, a.Tournament, a.Http, a.Log));

    public TournamentInfoPanel(AppServices app) : base(app, "tournament_info", "Tournament Info") => Info = For(app);

    public TournamentInfo Info { get; }

    public override Control CreateView() => new TournamentInfoView(App, Info);
}
