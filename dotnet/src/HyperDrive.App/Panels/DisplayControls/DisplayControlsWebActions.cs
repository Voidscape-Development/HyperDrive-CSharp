using System.Text.Json.Nodes;
using HyperDrive.App.Panels;
using HyperDrive.Server;

namespace HyperDrive.App.Web;

// Display Controls' web actions (WebServerActions.py): kind is "folder", "group" or "all", action
// "show", "hide", "toggle" or none to only answer whether it's shown
public sealed partial class WebActions
{
    DisplayControls? _displayControls;

    /// <summary>The display controls, made with the panel (or by the first action that needs
    /// them). Every change is broadcast to the clients as display_state.</summary>
    public DisplayControls DisplayControls
    {
        get
        {
            if (_displayControls is not null) return _displayControls;
            var controls = _displayControls = new DisplayControls(app.Settings, app.State, Path.Combine(app.Root, "layout"));
            controls.Changed += () => app.Server?.BroadcastDisplayState(controls.AllState());
            return controls;
        }
    }

    static string? DisplayText(JsonNode? node) => node is null ? null : Core.Json.PyText(node);

    public override object? Display(JsonNode? kind, JsonNode? name, JsonNode? action)
    {
        var controls = DisplayControls;
        var k = DisplayText(kind);
        JsonObject result;
        if (k == "all")
        {
            if (action is null) return controls.AllState();
            result = controls.SetAll(DisplayText(action));
        }
        else result = action is null ? controls.Get(k, DisplayText(name)) : controls.Set(k, DisplayText(name), DisplayText(action));
        if (result["error"] is { } error)
        {
            var code = DisplayText(error);
            return new Reply(code, code is "UNKNOWN_ACTION" or "UNKNOWN_KIND" ? 400 : 404);
        }
        return result;
    }

    public override object? DisplayState() => Display("all", null, null);
    public override object? DisplayAll(JsonNode? action) => Display("all", null, action);

    public override object? DisplayRegister(JsonNode? groups)
    {
        if (groups is JsonArray list) DisplayControls.AddGroups(list.Select(DisplayText));
        return null;
    }
}

public sealed partial class DashboardActions
{
    public override object? DisplayAddGroup(JsonNode? name)
    {
        app.WebActions.DisplayControls.AddGroups([name is null ? null : Core.Json.PyText(name)]);
        return "OK";
    }

    public override object? DisplayRemoveGroup(string name)
    {
        app.WebActions.DisplayControls.RemoveGroup(name);
        return "OK";
    }

    public override object? DisplayRefreshFolders()
    {
        app.WebActions.DisplayControls.RefreshFolders();
        return "OK";
    }
}
