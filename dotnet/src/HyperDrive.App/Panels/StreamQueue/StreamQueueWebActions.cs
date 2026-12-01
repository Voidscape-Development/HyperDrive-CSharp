using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperDrive.App.Panels;
using HyperDrive.Core.Tournament;
using HyperDrive.Server;

namespace HyperDrive.App.Web;

// The stream queue's web actions (WebServerActions.py)
public sealed partial class WebActions
{
    StreamQueueController? _streamQueue;

    /// <summary>The stream queue, made with the panel (or by the first action that needs it).</summary>
    public StreamQueueController StreamQueueController => _streamQueue ??= new StreamQueueController(app);

    /// <summary>Python's int() of a value, or fallback when it isn't one (WebDashboard.Number).</summary>
    internal static int? QueueNumber(JsonNode? value, int? fallback = null)
    {
        if (value is not JsonValue v) return fallback;
        return v.GetValueKind() switch
        {
            JsonValueKind.Number => (int)Math.Truncate(Core.Json.Number(v)!.Value),
            JsonValueKind.True => 1,
            JsonValueKind.False => 0,
            JsonValueKind.String when int.TryParse(v.GetValue<string>().Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) => n,
            _ => fallback,
        };
    }

    public override object? StreamQueue() => app.State.Get("stream_queue") ?? new JsonObject();

    public override object? StreamQueueRefresh()
    {
        StreamQueueController.Refresh();
        return "OK";
    }

    /// <summary>Loads the next set of a stream's queue into its scoreboard, by stream name or by
    /// scoreboard number.</summary>
    public override object? StreamQueueLoadNext(JsonNode? stream, JsonNode? scoreboard)
    {
        var queue = StreamQueueController;
        var name = stream is null ? "" : Core.Json.PyText(stream);
        var config = name != "" ? queue.Model.GetStream(name)
            : queue.Model.StreamOfScoreboard(scoreboard is null || Core.Json.PyText(scoreboard) == "" ? 1 : scoreboard);
        if (config is null) return new Reply("NO_STREAM", 404);
        if (config.Scoreboard is null) return new Reply("NO_SCOREBOARD", 409);
        _ = queue.LoadNext(config.Name);
        return "OK";
    }
}

// The dashboard's stream queue actions (WebDashboard.py), through the panel's controller, which
// saves and applies them
public sealed partial class DashboardActions
{
    StreamQueueController StreamQueueController => app.WebActions.StreamQueueController;

    public override object? StreamQueueOptions() => new JsonObject
    {
        ["afterSet"] = StreamQueueController.Model.AfterSet,
        ["autoAdd"] = StreamQueueController.Model.AutoAddStreams,
        ["autoRefresh"] = StreamQueueController.AutoRefresh,
        ["interval"] = StreamQueueController.Interval,
        ["lastUpdated"] = StreamQueueController.Model.LastUpdated,
    };

    public override object? StreamQueueSetOptions(JsonObject body)
    {
        var queue = StreamQueueController;
        // Only what changes, as the panel's controls do
        if (body["afterSet"] is JsonValue v && v.TryGetValue(out string? afterSet) && afterSet != queue.Model.AfterSet) queue.SetAfterSet(afterSet);
        if (body.ContainsKey("autoAdd") && QueueTruthy(body["autoAdd"]) != queue.Model.AutoAddStreams) queue.SetAutoAdd(QueueTruthy(body["autoAdd"]));
        if (body.ContainsKey("autoRefresh") && QueueTruthy(body["autoRefresh"]) != queue.AutoRefresh) queue.SetAutoRefresh(QueueTruthy(body["autoRefresh"]));
        if (WebActions.QueueNumber(body["interval"]) is { } interval && interval != queue.Interval) queue.SetInterval(interval);
        return "OK";
    }

    static bool QueueTruthy(JsonNode? node) => node is JsonValue v && v.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => Core.Json.Number(v) != 0,
        JsonValueKind.String => v.GetValue<string>() != "",
        _ => false,
    } || node is JsonObject { Count: > 0 } or JsonArray { Count: > 0 };

    public override object? StreamQueueRefresh()
    {
        StreamQueueController.Refresh();
        return "OK";
    }

    public override object? StreamQueueAddStream(JsonNode? name)
    {
        var text = name is null ? "" : Core.Json.PyText(name).Trim();
        if (text == "") return new Reply("NO_NAME", 400);
        StreamQueueController.AddStream(text);
        return "OK";
    }

    public override object? StreamQueueRemoveStream(string name) => StreamQueueController.RemoveStream(name) ? "OK" : new Reply("NO_STREAM", 404);

    public override object? StreamQueueSetScoreboard(string name, JsonNode? scoreboard) =>
        StreamQueueController.SetScoreboard(name, WebActions.QueueNumber(scoreboard)) ? "OK" : new Reply("NO_STREAM", 404);

    /// <summary>Changes one stream's queue: move, move_to, remove, reset, add_set, add_custom,
    /// load or load_next.</summary>
    public override object? StreamQueueEdit(string name, string action, JsonObject body)
    {
        var queue = StreamQueueController;
        if (queue.Model.GetStream(name) is not { } config) return new Reply("NO_STREAM", 404);
        var model = queue.Model;
        var key = body["key"] is { } k ? Core.Json.PyText(k) : "";
        switch (action)
        {
            case "move":
                model.Move(name, key, WebActions.QueueNumber(body["offset"], 1) >= 0 ? 1 : -1);
                break;
            case "move_to":
                model.MoveTo(name, key, Math.Max(0, WebActions.QueueNumber(body["index"], 0)!.Value));
                break;
            case "remove":
                model.Remove(name, key);
                break;
            case "reset":
                model.ResetOrder(name);
                break;
            case "add_set":
                if (body["setId"] is not { } setId) return new Reply("NO_SET", 400);
                model.AddStartggSet(name, setId);
                queue.Update();
                // Get its players and round
                queue.Refresh();
                return "OK";
            case "add_custom":
                string Field(string f) => body[f] is { } n ? Core.Json.PyText(n).Trim() : "";
                if (Field("team1") == "" && Field("team2") == "") return new Reply("NO_PLAYERS", 400);
                model.AddCustomSet(name, Field("team1"), Field("team2"), match: Field("match"));
                break;
            case "load":
                if (model.Queue(name).FirstOrDefault(e => e.Key == key) is not { } entry) return new Reply("NO_SET", 404);
                if (WebActions.QueueNumber(body["scoreboard"], StreamQueueController.ScoreboardOf(config)) is not { } number)
                    return new Reply("NO_SCOREBOARD", 409);
                queue.LoadEntry(entry, number);
                return "OK";
            case "load_next":
                if (config.Scoreboard is null) return new Reply("NO_SCOREBOARD", 409);
                _ = queue.LoadNext(name);
                return "OK";
            default:
                return new Reply("UNKNOWN_ACTION", 400);
        }
        queue.Update();
        return "OK";
    }
}
