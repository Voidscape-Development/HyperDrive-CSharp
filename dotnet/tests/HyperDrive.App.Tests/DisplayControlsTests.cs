using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dock.Model.Core;
using HyperDrive.App.Panels;
using HyperDrive.App.Views;
using HyperDrive.Server;

namespace HyperDrive.App.Tests;

// test_display_controls.py: the manager, the web actions, and the panel
public class DisplayControlsTests
{
    static void MakeLayouts(string root)
    {
        foreach (var path in new[]
                 {
                     "scoreboard/ssbultimate.html", "scoreboard - MTF/fgc.html", "commentators/tag.html", "include/globals.js",
                     "include/page.html", "deprecated/README.txt", "deprecated/player_list/index.html", "empty/index.css",
                 })
        {
            var full = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "");
        }
    }

    static bool? Shown(JsonObject result) => (bool?)result["shown"];

    [AvaloniaFact]
    public void Manager()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var layouts = Path.Combine(root.Path, "layouts");
        MakeLayouts(layouts);
        var changes = 0;
        var controls = new DisplayControls(app.Settings, app.State, layouts);
        controls.Changed += () => changes++;
        var state = (JsonObject)app.State.Get("display")!;
        Assert.Equal(["commentators", "player_list", "scoreboard", "scoreboard - MTF"], ((JsonObject)state["folders"]!).Select(p => p.Key));
        Assert.All(((JsonObject)state["folders"]!).Select(p => p.Value), v => Assert.True((bool)v!));
        Assert.Empty((JsonObject)state["groups"]!);

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"kind":"folder","name":"scoreboard","shown":false}"""),
            controls.Set("folder", "SCOREBOARD", "hide")));
        Assert.False((bool)app.State.Get("display.folders.scoreboard")!);
        Assert.Equal("""{"scoreboard":false}""", app.Settings.Get("display_controls.folders")!.ToJsonString());
        Assert.True(Shown(controls.Set("folder", "scoreboard", "toggle")));
        Assert.Equal("{}", app.Settings.Get("display_controls.folders")!.ToJsonString());
        Assert.Equal("NO_FOLDER", (string?)controls.Set("folder", "nope", "hide")["error"]);
        Assert.Equal("UNKNOWN_ACTION", (string?)controls.Set("folder", "scoreboard", "explode")["error"]);
        Assert.Equal("UNKNOWN_KIND", (string?)controls.Set("thing", "scoreboard", "hide")["error"]);

        // Groups are added the first time they're used
        Assert.Equal("NO_GROUP", (string?)controls.Get("group", "Main")["error"]);
        Assert.False(Shown(controls.Set("group", "Main", "hide")));
        Assert.False(Shown(controls.Get("group", "main")));
        controls.AddGroups(["main", "Top 8", "", null]);
        Assert.Equal("""{"main":false,"top 8":true}""", app.State.Get("display.groups")!.ToJsonString());

        Assert.False(controls.AllShown());
        Assert.True(Shown(controls.SetAll("toggle")));
        Assert.True(controls.AllShown());
        Assert.False(Shown(controls.SetAll("toggle")));
        state = (JsonObject)app.State.Get("display")!;
        Assert.All(((JsonObject)state["folders"]!).Concat((JsonObject)state["groups"]!), p => Assert.False((bool)p.Value!));
        controls.SetAll("show");

        controls.Set("folder", "commentators", "hide");
        controls.Set("group", "top 8", "hide");
        controls.RemoveGroup("MAIN");
        Assert.False(((JsonObject)app.State.Get("display.groups")!).ContainsKey("main"));

        // Saved: a new one (after a restart) starts where this one was
        var again = new DisplayControls(app.Settings, app.State, layouts);
        Assert.True(JsonNode.DeepEquals(controls.State(), again.State()));
        Assert.False(Shown(again.Get("folder", "commentators")));
        Assert.False(Shown(again.Get("group", "top 8")));

        // A new layout folder starts out shown
        Directory.CreateDirectory(Path.Combine(layouts, "bracket"));
        File.WriteAllText(Path.Combine(layouts, "bracket", "index.html"), "");
        again.RefreshFolders();
        Assert.True((bool)again.State()["folders"]!["bracket"]!);
        Assert.True(changes > 0);
    }

    [AvaloniaFact]
    public void WebActions()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var actions = app.WebActions;

        Assert.False(Shown((JsonObject)actions.Display("folder", "scoreboard", "hide")!));
        Assert.False(Shown((JsonObject)actions.Display("folder", "scoreboard", null)!));
        Assert.Equal(new Reply("NO_FOLDER", 404), actions.Display("folder", "nope", "hide"));
        Assert.Equal(new Reply("UNKNOWN_ACTION", 400), actions.Display("folder", "scoreboard", "nope"));
        Assert.Equal(new Reply("UNKNOWN_KIND", 400), actions.Display("other", "scoreboard", null));
        Assert.Equal(new Reply("NO_GROUP", 404), actions.Display("group", "nope", null));
        var state = (JsonObject)actions.DisplayState()!;
        Assert.Equal("all", (string?)state["kind"]);
        Assert.False(Shown(state));
        Assert.False((bool)state["folders"]!["scoreboard"]!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"kind":"all","shown":true}"""), (JsonObject)actions.DisplayAll("show")!));
        actions.DisplayRegister(new JsonArray("Main"));
        actions.DisplayRegister("not a list");
        Assert.True(Shown((JsonObject)actions.Display("group", "main", null)!));

        // The dashboard's
        Assert.Equal("OK", app.DashboardActions.DisplayAddGroup("Top 8"));
        Assert.True((bool)app.State.Get("display.groups.top 8")!);
        Assert.Equal("OK", app.DashboardActions.DisplayRemoveGroup("TOP 8"));
        Assert.Null(app.State.Get("display.groups.top 8"));
        Assert.Equal("OK", app.DashboardActions.DisplayRefreshFolders());
    }

    [AvaloniaFact]
    public void Panel()
    {
        using var root = new TestRoot();
        var app = root.Services();
        var controls = app.WebActions.DisplayControls;
        controls.AddGroups(["main stage", "top 8"]);
        controls.Set("group", "top 8", "hide");
        controls.Set("folder", "bracket", "hide");
        Theming.Icon.Folder = Path.Combine(TestRoot.Repo, "assets", "icons");
        var window = new MainWindow(app) { Width = 900, Height = 700 };
        window.Show();
        var panel = ((IDock)((IDock)window.Layout.VisibleDockables![0]).VisibleDockables![0]).VisibleDockables!.Single(d => d.Id == "display_controls");
        panel.Factory!.SetActiveDockable(panel);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var view = window.GetVisualDescendants().OfType<DisplayControlsView>().Single();

        var boxes = view.Boxes.ToDictionary(DisplayControlsView.NameOf);
        Assert.Equal(["main stage", "top 8"], boxes.Keys.Take(2));
        Assert.False(boxes["top 8"].IsChecked);
        Assert.False(boxes["bracket"].IsChecked);
        Assert.True(boxes["scoreboard"].IsChecked);
        Assert.Contains("bracket_focus", boxes.Keys);

        // Checking and unchecking shows and hides
        boxes["scoreboard"].IsChecked = false;
        Assert.False((bool)app.State.Get("display.folders.scoreboard")!);
        boxes["top 8"].IsChecked = true;
        Assert.True((bool)app.State.Get("display.groups.top 8")!);

        // Changes from the web server show
        app.WebActions.Display("folder", "commentators", "hide");
        Dispatcher.UIThread.RunJobs();
        Assert.False(view.Boxes.Single(b => DisplayControlsView.NameOf(b) == "commentators").IsChecked);

        view.FindControl<TextBox>("Filter")!.Text = "score";
        Dispatcher.UIThread.RunJobs();
        Assert.All(view.Boxes.Where(b => b.IsVisible), b => Assert.Contains("score", DisplayControlsView.NameOf(b)));
        Assert.Contains(view.Boxes, b => b.IsVisible);
        view.FindControl<TextBox>("Filter")!.Text = "";
        Assert.Equal("http://127.0.0.1:5500/display/group/top%208/hide", view.DisplayUrl("/display/group/top 8/hide"));
        Assert.True(File.Exists(ShellTests.Screenshot(window, "display-controls")));
        window.Close();
    }
}
