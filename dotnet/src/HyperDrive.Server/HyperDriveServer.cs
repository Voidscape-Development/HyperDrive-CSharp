using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperDrive.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;

namespace HyperDrive.Server;

/// <summary>The in-app guide's pages (Wiki.py), as HTML.</summary>
public interface IWiki
{
    /// <summary>A page by name ("home" for the first one), or null when there's none.</summary>
    string? Page(string name);
    string SearchPage(string query);
}

/// <summary>What the web server serves and runs: the program's folder (with layout/, assets/,
/// stage_strike_app/build/, user_data/ and out/), its state and settings, and the program's actions.</summary>
public sealed record ServerServices(string Root, StateManager State, SettingsManager Settings, IWebActions Actions,
    IDashboardActions Dashboard, IReporting Reporting, IWiki Wiki, IUiDispatcher Ui);

/// <summary>
/// HyperDrive's web server (WebServer.py), on Kestrel: the program state over socket.io, the
/// actions over HTTP and socket.io, the web pages, the guide and the program's files.
/// </summary>
public sealed class HyperDriveServer : IAsyncDisposable
{
    readonly ServerServices _s;
    readonly ILogger _log;
    readonly StateHub _hub;

    public WebApplication App { get; }
    public SocketIoServer Socket { get; }

    /// <param name="url">Where to listen; general.webserver_port on every address without one.</param>
    public HyperDriveServer(ServerServices services, string? url = null)
    {
        _s = services;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = services.Root });
        builder.WebHost.UseUrls(url ?? $"http://0.0.0.0:{services.Settings.Get("general.webserver_port", 5500)}");
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Services.Configure<RouteOptions>(o => o.SetParameterPolicy<SegmentConstraint>("seg"));
        builder.Services.AddCors();
        builder.Services.AddOpenApi(o => o.AddDocumentTransformer((doc, _, _) =>
        {
            doc.Info.Title = "HyperDrive";
            return Task.CompletedTask;
        }));
        App = builder.Build();
        _log = App.Services.GetRequiredService<ILoggerFactory>().CreateLogger("HyperDrive.WebServer");
        Socket = new SocketIoServer(_log);
        _hub = new StateHub(Socket, services.State);

        App.UseWebSockets();
        App.UseCors(p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
        App.Use(LogAndHandleErrors);
        App.Map("/socket.io/", c => Socket.Handle(c, App.Lifetime.ApplicationStopping)).ExcludeFromDescription();
        MapActions();
        MapProgram();
        var guard = DashboardRoutes.Guard(services.Settings);
        DashboardRoutes.Map(App, services, guard, _log);
        ReportingRoutes.Map(App, services, guard, _log);
        MapPages();
        // Last: matches every path
        App.MapMethods("/{**filename}", ["GET", "POST"], (string? filename) => ServeFile(filename)).ExcludeFromDescription();
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        await App.StartAsync(ct);
        _log.LogInformation("Starting HyperDrive Web Server at {Address}", string.Join(", ", Addresses));
    }

    public Task StopAsync() => App.StopAsync();
    public async ValueTask DisposeAsync() => await App.DisposeAsync();

    /// <summary>Where the server listens, once started; this computer's address for 0.0.0.0.</summary>
    public IEnumerable<string> Addresses => App.Services.GetRequiredService<IServer>().Features
        .Get<IServerAddressesFeature>()!.Addresses.Select(a => a.Replace("0.0.0.0", LocalIp()));

    /// <summary>Every route as "METHOD path".</summary>
    public IEnumerable<string> Routes => App.Services.GetServices<EndpointDataSource>()
        .SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
        .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"])
            .Select(m => $"{m} {e.RoutePattern.RawText}"));

    // =====================================================
    // FOR THE PROGRAM
    // =====================================================
    /// <summary>Sends the whole state to every client.</summary>
    public void SendProgramState() => _hub.BroadcastState();

    /// <summary>Runs an action and sends its answer to every client, to tell them about a change
    /// (e.g. "get_characters" once the game changed, "get_playerdb", "ruleset").</summary>
    public void BroadcastAction(string name, JsonNode? message = null)
    {
        var action = ActionRegistry.ByName[name];
        try
        {
            var args = HttpHelpers.Args(ActionRegistry.Run(_s.Actions, _s.Ui, action, Source.Socket(message)));
            foreach (var reply in action.ReplyEvents) Socket.Broadcast(reply, args);
        }
        catch (Exception e) { _log.LogError(e, "Broadcasting {Action} failed", name); }
    }

    /// <summary>display_state to every client when something is shown or hidden:
    /// {"kind": "all", "shown", ...the display controls' state}.</summary>
    public void BroadcastDisplayState(JsonObject state) => Socket.Broadcast("display_state", state);

    // =====================================================
    // ROUTES
    // =====================================================
    async Task LogAndHandleErrors(HttpContext c, RequestDelegate next)
    {
        var logged = !c.Request.Path.StartsWithSegments("/socket.io");
        if (logged) _log.LogInformation("[HTTP] → {Method} {Path} from {Client}", c.Request.Method, c.Request.Path, c.Connection.RemoteIpAddress);
        try { await next(c); }
        // A parameter that isn't valid (400), a scoreboard that doesn't exist (404), the UI thread busy (503)
        catch (ActionError e) when (!c.Response.HasStarted)
        {
            c.Response.StatusCode = e.Status;
            c.Response.ContentType = "text/html; charset=utf-8";
            await c.Response.WriteAsync(e.Message);
        }
        if (logged) _log.LogInformation("[HTTP] ← {Method} {Path} [{Status}]", c.Request.Method, c.Request.Path, c.Response.StatusCode);
    }

    object? Run(WebAction action, Source source) => ActionRegistry.Run(_s.Actions, _s.Ui, action, source);

    /// <summary>Every action's HTTP routes and socket.io event.</summary>
    void MapActions()
    {
        foreach (var action in ActionRegistry.Actions)
        {
            foreach (var route in action.Http ?? [])
                foreach (var method in route.Methods)
                    App.MapMethods(route.Path, [method], (Func<HttpContext, Task<IResult>>)(async c =>
                    {
                        var body = method == "POST" ? await HttpHelpers.Body(c) : [];
                        return HttpHelpers.Respond(Run(action, new Source(HttpHelpers.RouteValues(c), HttpHelpers.Query(c), body)));
                    })).WithSummary(action.Name).WithDescription(action.Doc).WithTags("Actions")
                    .AddOpenApiOperationTransformer((op, _, _) => Document(op, action, route, method));

            if (action.Socket is not { } @event) continue;
            // Answered with the action's reply events, and through the acknowledgement if asked for
            Socket.On(@event, (c, message) =>
            {
                object? result;
                try { result = Run(action, Source.Socket(message)); }
                catch (ActionError e)
                {
                    _log.LogWarning("[Socket] {Event}: {Error}", @event, e.Message);
                    result = new JsonObject { ["error"] = e.Message, ["status"] = e.Status };
                }
                catch (Exception e)
                {
                    _log.LogError(e, "[Socket] {Event} failed", @event);
                    return null;
                }
                var args = HttpHelpers.Args(result);
                foreach (var reply in action.ReplyEvents) c.Emit(reply, args);
                return args;
            });
        }

        // Display Controls over socket.io: {"folder" | "group" | "all": <name>, "action": show, hide,
        // toggle or none (whether it's shown)}
        Socket.On("display", (c, message) =>
        {
            var info = Json.ParseObject(message);
            var kind = new[] { "folder", "group", "all" }.FirstOrDefault(info.ContainsKey);
            var path = new Dictionary<string, string?>
            {
                ["kind"] = kind, ["name"] = kind is null ? null : Text(info[kind]), ["action"] = Text(info["action"]),
            };
            object? result;
            try { result = Run(ActionRegistry.ByName["display"], new Source(path, new Dictionary<string, string?>(), [])); }
            catch (ActionError e) { result = new JsonObject { ["error"] = e.Message }; }
            if (result is Reply r) result = new JsonObject { ["error"] = Json.ToNode(r.Body) };
            c.Emit("display", Json.ToNode(result));
            return null;
        });
    }

    static string? Text(JsonNode? node) => node is null ? null : Json.PyText(node);

    /// <summary>The action's parameters for /api/docs, which can't tell them from the endpoint.</summary>
    static Task Document(OpenApiOperation op, WebAction action, Route route, string method)
    {
        var inPath = System.Text.RegularExpressions.Regex.Matches(route.Path, @"{(\w+)").Select(m => m.Groups[1].Value).ToList();
        op.Parameters = [.. inPath.Select(n => new OpenApiParameter
            { Name = n, In = ParameterLocation.Path, Required = true, Schema = new OpenApiSchema { Type = JsonSchemaType.String } })];
        var fields = new Dictionary<string, IOpenApiSchema>();
        foreach (var p in action.Params.Where(p => p.PathKey is null || !inPath.Contains(p.PathKey)))
        {
            if (p.QueryKeys is [var query, ..])
                op.Parameters.Add(new OpenApiParameter { Name = query, In = ParameterLocation.Query, Schema = new OpenApiSchema { Type = JsonSchemaType.String } });
            if (p.BodyKeys is [var key, ..]) fields[key] = new OpenApiSchema();
        }
        if (method == "POST" && (fields.Count > 0 || action.Params.Any(p => p.Whole)))
            op.RequestBody = new OpenApiRequestBody
            {
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new() { Schema = new OpenApiSchema { Type = JsonSchemaType.Object, Properties = fields } },
                },
            };
        return Task.CompletedTask;
    }

    /// <summary>The state, the layouts, the bracket focus links and the API docs.</summary>
    void MapProgram()
    {
        App.MapGet("/program-state", () => Results.Content(_s.State.Read((s, i) => StateHub.Message(s, i, null)), "application/json"));
        // The layout pages and their previews, e.g. for the OBS plugin's layout source
        App.MapGet("/layouts", () => HttpHelpers.Respond(Layouts.List(_s.Root)));

        // Bracket focus requests as links, e.g. for a Stream Deck, each with &channel=<name>
        App.MapGet("/bracket-focus/{action}", (HttpContext c, string action) =>
        {
            string? Q(string key) => c.Request.Query[key].LastOrDefault();
            JsonObject? body = action switch
            {
                "all" => new() { ["mode"] = "all" },
                "next-round" => new() { ["move"] = 1 },
                "previous-round" => new() { ["move"] = -1 },
                "winners" => new() { ["mode"] = "side", ["side"] = "winners" },
                "losers" => new() { ["mode"] = "side", ["side"] = "losers" },
                "follow" => new() { ["mode"] = "follow", ["scoreboard"] = Q("scoreboard") ?? "1" },
                "tour" => new() { ["mode"] = "tour", ["interval"] = Q("interval") },
                "player" => new() { ["mode"] = "player", ["player"] = Q("id") },
                "phase" => new() { ["phase"] = Q("phase") ?? "" },
                "projected" => new() { ["projected"] = Q("on") ?? "toggle" },
                _ => null,
            };
            if (body is null) return Results.Content("Unknown action", "text/html", statusCode: 404);
            return HttpHelpers.Respond(Run(ActionRegistry.ByName["bracket_focus_set"],
                new Source(new Dictionary<string, string?>(), HttpHelpers.Query(c), body)));
        });

        App.MapOpenApi("/openapi.json").WithMetadata(new HttpMethodMetadata(["GET", "HEAD"]));
        App.MapMethods("/api/docs", ["GET", "HEAD"], () => Results.Content(SwaggerPage, "text/html")).ExcludeFromDescription();
        App.MapMethods("/docs/oauth2-redirect", ["GET", "HEAD"], () =>
            Results.Redirect("https://cdn.jsdelivr.net/npm/swagger-ui-dist@5/oauth2-redirect.html")).ExcludeFromDescription();
    }

    const string SwaggerPage = """
        <!DOCTYPE html><html><head><title>HyperDrive - Swagger UI</title>
        <link rel="stylesheet" href="https://cdn.jsdelivr.net/npm/swagger-ui-dist@5/swagger-ui.css">
        <link rel="shortcut icon" href="/favicon.ico"></head><body><div id="swagger-ui"></div>
        <script src="https://cdn.jsdelivr.net/npm/swagger-ui-dist@5/swagger-ui-bundle.js"></script>
        <script>SwaggerUIBundle({url: "/openapi.json", dom_id: "#swagger-ui",
          oauth2RedirectUrl: location.origin + "/docs/oauth2-redirect"})</script></body></html>
        """;

    /// <summary>The web app's pages, the guide, the favicon and the player database editor.</summary>
    void MapPages()
    {
        string[] pages = ["/", "/scoreboard", "/stage-strike-app", "/character-select", "/bracket-focus-app",
            "/commentary-dashboard", "/dashboard", "/dashboard/{**path}", "/report", "/report-admin", "/report-approval"];
        foreach (var page in pages)
            App.MapGet(page, () => File("stage_strike_app/build/index.html", "text/html", "no-cache")).ExcludeFromDescription();
        // Browsers would keep showing another program's icon from the same address otherwise
        App.MapGet("/favicon.ico", () => File("assets/icons/icon.ico", "image/x-icon", "no-cache")).ExcludeFromDescription();

        App.MapGet("/wiki", () => _s.Wiki.Page("home") is { } page ? Html(page) : Html("The guide wasn't found", 404));
        App.MapGet("/wiki/search", (string? q) => Html(_s.Wiki.SearchPage(q ?? "")));
        App.MapGet("/wiki/{page}", (string page) =>
            _s.Wiki.Page(page) is { } content ? Html(content) : Html(_s.Wiki.SearchPage(page.Replace('-', ' ')), 404));

        // The player database editor (sqladmin in Python) isn't migrated yet
        IResult Admin() => Html("The player database editor isn't available in the C# server yet", 501);
        App.MapGet("/admin", Admin).ExcludeFromDescription();
        App.MapMethods("/admin/{**path}", ["GET", "POST"], Admin).ExcludeFromDescription();
    }

    static IResult Html(string html, int status = 200) => Results.Content(html, "text/html; charset=utf-8", statusCode: status);

    IResult File(string path, string type, string cache)
    {
        var full = Path.Combine(_s.Root, path);
        if (!System.IO.File.Exists(full)) return Html("File not found", 404);
        return new WithCache(Results.File(full, type), cache);
    }

    static readonly FileExtensionContentTypeProvider ContentTypes = new();

    /// <summary>A file of the program's folder (the layouts load theirs this way). Never the
    /// settings, which hold API keys and passwords, nor web reporting's file of addresses.</summary>
    IResult ServeFile(string? filename)
    {
        filename = string.IsNullOrEmpty(filename) ? "stage_strike_app/build/index.html" : filename;
        var root = Path.GetFullPath(_s.Root);
        var full = Path.GetFullPath(Path.Combine(root, filename));
        var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
        var name = Path.GetFileName(full);
        if (relative.StartsWith("user_data/", StringComparison.OrdinalIgnoreCase)
            && (name.StartsWith("settings.json", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("web_reporting.json", StringComparison.OrdinalIgnoreCase)))
            return Html("Not allowed", 403);
        if (relative.StartsWith("..") || Path.IsPathRooted(relative) || !System.IO.File.Exists(full))
        {
            _log.LogError("File not found: {File}", filename);
            return Html("File not found", 404);
        }

        var lower = filename.ToLowerInvariant();
        var type = lower.EndsWith(".js") ? "text/javascript"
            : lower.EndsWith(".png") ? "image/apng"
            : lower.EndsWith(".svg") ? "image/svg+xml"
            : ContentTypes.TryGetContentType(lower.EndsWith(".gz") ? lower[..^3] : lower, out var t) ? t
            : "application/octet-stream";
        var cache = Path.GetExtension(lower) is ".html" or ".js" or ".css" or ".json" ? "no-cache, max-age=0" : "public, max-age=86400";
        return new WithCache(Results.File(full, type, lower.EndsWith(".gz") ? name : null), cache);
    }

    sealed class WithCache(IResult inner, string cache) : IResult
    {
        public Task ExecuteAsync(HttpContext c)
        {
            c.Response.Headers.CacheControl = cache;
            return inner.ExecuteAsync(c);
        }
    }

    /// <summary>This computer's address on the network, as shown to the user.</summary>
    static string LocalIp()
    {
        try
        {
            using var s = new System.Net.Sockets.Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect("10.255.255.255", 1); // Doesn't even have to be reachable
            return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch (SocketException) { return "127.0.0.1"; }
    }
}

/// <summary>
/// The program state over socket.io (docs/state-protocol.md): program_state to a client when it
/// connects or asks, program_state_update to every client after each save. A client that connects
/// with auth {"state_keys": [...]} gets only those top-level keys.
/// </summary>
sealed class StateHub
{
    readonly SocketIoServer _io;
    readonly StateManager _state;

    public StateHub(SocketIoServer io, StateManager state)
    {
        (_io, _state) = (io, state);
        // Under the state's lock, so the client gets every update after its whole state
        io.Connected += (c, auth) => state.Read((_, _) =>
        {
            c.StateKeys = Keys(auth);
            c.Send(StatePacket(c.StateKeys));
            return c.Subscribed = true;
        });
        io.On("program_state", Resend);
        io.On("program-state-update", Resend);
        state.StateUpdated += BroadcastUpdate;
        state.StateBigChange += BroadcastState;
    }

    JsonNode?[]? Resend(SocketClient c, JsonNode? _)
    {
        c.Send(StatePacket(c.StateKeys));
        return null;
    }

    /// <summary>The top-level keys a client subscribes to, or null for all.</summary>
    static string[]? Keys(JsonNode? auth) =>
        (auth as JsonObject)?["state_keys"] is JsonArray { Count: > 0 and <= 64 } keys
            ? [.. keys.Select(k => k is null ? "None" : Json.PyText(k)).Distinct().Order(StringComparer.Ordinal)]
            : null;

    public void BroadcastState() => Broadcast(StatePacket);

    void BroadcastUpdate(JsonObject message) =>
        Broadcast(keys => $"42[\"program_state_update\",{UpdateMessage(message, keys)}]");

    /// <summary>Encodes each message once per set of keys subscribed to.</summary>
    void Broadcast(Func<string[]?, string> packet)
    {
        foreach (var group in _io.Clients.Where(c => c.Subscribed).GroupBy(c => c.StateKeys is null ? null : string.Join(",", c.StateKeys)))
        {
            var encoded = packet(group.First().StateKeys);
            foreach (var client in group) client.Send(encoded);
        }
    }

    string StatePacket(string[]? keys) => _state.Read((s, i) => $"42[\"program_state\",{Message(s, i, keys)}]");

    /// <summary>{"state", "delta_index"}, with only the keys.</summary>
    public static string Message(JsonObject state, long index, string[]? keys)
    {
        var encoded = keys is null ? Json.Serialize(state) : "{" + string.Join(",", keys.Where(state.ContainsKey)
            .Select(k => JsonSerializer.Serialize(k) + ":" + Json.Serialize(state[k]))) + "}";
        return $"{{\"state\":{encoded},\"delta_index\":{index}}}";
    }

    /// <summary>The update with the deltas under the keys. Sent even when none are, so the
    /// numbers a client sees stay one by one.</summary>
    static string UpdateMessage(JsonObject message, string[]? keys)
    {
        if (keys is null) return Json.Serialize(message);
        var deltas = message["delta"]!.AsArray().Where(d => keys.Contains(Json.PyText(d!["path"]![0])));
        return $"{{\"delta_index\":{Json.Serialize(message["delta_index"])},\"delta\":[{string.Join(",", deltas.Select(Json.Serialize))}]}}";
    }
}

/// <summary>Route parameter constraint "seg": part of a path segment without "-", so that
/// /scoreboard1-load-set can't match /scoreboard{n}-set with n = "1-load".</summary>
sealed class SegmentConstraint : IRouteConstraint
{
    public bool Match(HttpContext? c, IRouter? r, string key, RouteValueDictionary values, RouteDirection d) =>
        values.TryGetValue(key, out var v) && v?.ToString() is { Length: > 0 } s && !s.Contains('-') && !s.Contains('/');
}

static class HttpHelpers
{
    /// <summary>A JSON body as an object ({} when it isn't one).</summary>
    public static async Task<JsonObject> Body(HttpContext c)
    {
        using var reader = new StreamReader(c.Request.Body);
        return Json.ParseObject(await reader.ReadToEndAsync());
    }

    public static Dictionary<string, string?> RouteValues(HttpContext c) =>
        c.Request.RouteValues.ToDictionary(p => p.Key, p => p.Value?.ToString());

    public static Dictionary<string, string?> Query(HttpContext c) =>
        c.Request.Query.ToDictionary(p => p.Key, p => p.Value.LastOrDefault());

    /// <summary>An action's result as a response: text is HTML, anything else JSON, a Reply sets the status.</summary>
    public static IResult Respond(object? result)
    {
        var status = 200;
        if (result is Reply reply) (result, status) = (reply.Body, reply.Status);
        return result switch
        {
            IResult r => r,
            null => Results.StatusCode(status),
            string html => Results.Content(html, "text/html; charset=utf-8", statusCode: status),
            _ => Results.Content(Json.Serialize(Json.ToNode(result)), "application/json", statusCode: status),
        };
    }

    /// <summary>An action's result as socket.io arguments: none for null, two for a Reply.</summary>
    public static JsonNode?[] Args(object? result) => result switch
    {
        null => [],
        Reply r => [Json.ToNode(r.Body), r.Status],
        _ => [Json.ToNode(result)],
    };
}

/// <summary>The layout pages in layout/, for GET /layouts (LayoutList.py).</summary>
static class Layouts
{
    // Folders of shared files rather than a layout, and old layouts that aren't kept working
    static readonly HashSet<string> Skipped = ["include", "fonts", "icons", "game_screenshots", "deprecated"];

    /// <summary>{"layouts": [{"folder", "pages": [{"name", "path", "preview"}]}]}, sorted by name.
    /// "preview" is the page's &lt;page&gt;_preview.png, or null.</summary>
    public static JsonObject List(string root)
    {
        var layouts = new JsonArray();
        var dir = Path.Combine(root, "layout");
        var folders = Directory.Exists(dir) ? Directory.GetDirectories(dir).Select(Path.GetFileName) : [];
        foreach (var folder in folders.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (folder is null || Skipped.Contains(folder) || folder.StartsWith('.')) continue;
            var files = Directory.GetFiles(Path.Combine(dir, folder)).Select(f => Path.GetFileName(f)).ToHashSet();
            var pages = files.Where(f => Path.GetExtension(f).Equals(".html", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.OrdinalIgnoreCase)
                .Select(f => (JsonNode)new JsonObject
                {
                    ["name"] = Path.GetFileNameWithoutExtension(f),
                    ["path"] = $"layout/{folder}/{f}",
                    ["preview"] = files.Contains(Path.GetFileNameWithoutExtension(f) + "_preview.png")
                        ? $"layout/{folder}/{Path.GetFileNameWithoutExtension(f)}_preview.png" : null,
                }).ToArray();
            if (pages.Length > 0) layouts.Add(new JsonObject { ["folder"] = folder, ["pages"] = new JsonArray(pages) });
        }
        return new JsonObject { ["layouts"] = layouts };
    }
}
