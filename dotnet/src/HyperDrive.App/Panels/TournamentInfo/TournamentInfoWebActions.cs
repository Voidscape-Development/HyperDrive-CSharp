using System.Text.Json.Nodes;
using HyperDrive.App.Panels;
using HyperDrive.Server;

namespace HyperDrive.App.Web;

/// <summary>The Tournament Info tab's dashboard actions (WebDashboard.py), on the UI thread.</summary>
public sealed partial class DashboardActions
{
    /// <summary>Fields by their key: numbers, dates as yyyy-MM-dd, the location type, texts.</summary>
    public override object? TournamentInfoSet(JsonObject body) => Py.Gui(app, () =>
    {
        TournamentInfoPanel.For(app).SetFromDashboard(body);
        return "OK";
    });

    public override object? TournamentInfoAction(string action) => Py.Gui(app, () =>
    {
        var info = TournamentInfoPanel.For(app);
        switch (action)
        {
            case "load" or "download_icon" when app.Tournament.Provider is null:
                return new Reply("NO_TOURNAMENT", 409);
            case "load":
                _ = app.Tournament.GetTournamentData();
                break;
            case "clear":
                info.ClearAll();
                break;
            case "download_icon":
                _ = info.DownloadIconAsync();
                break;
            case "default_icon":
                info.SetDefaultIcon();
                break;
            default:
                return new Reply("UNKNOWN_ACTION", 400);
        }
        return "OK";
    });
}
