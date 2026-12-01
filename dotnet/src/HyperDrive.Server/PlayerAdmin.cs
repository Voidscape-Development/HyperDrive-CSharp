using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperDrive.Core;
using HyperDrive.Core.Players;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using static System.Net.WebUtility;

namespace HyperDrive.Server;

/// <summary>
/// The player database editor at /admin (sqladmin's PlayerAdmin in WebServer.py), as plain
/// server-rendered pages: the players 50 a page, searched by tag, name or twitter, sorted by tag,
/// name or country; a form to add or edit one (the tag is made from prefix and gamerTag); delete.
/// </summary>
static class PlayerAdmin
{
    const int PageSize = 50;
    static readonly string[] Columns = ["tag", "name", "twitter", "socials", "country_code", "state_code", "pronoun"];
    static readonly string[] Sortable = ["tag", "name", "country_code"];
    static readonly string[] Searchable = ["tag", "name", "twitter"];
    static readonly HashSet<string> JsonFields = ["socials", "mains"];

    public static void Map(WebApplication app, PlayerDb db)
    {
        app.MapGet("/admin", (HttpContext c) => List(db, c)).ExcludeFromDescription();
        app.MapMethods("/admin/{**path}", ["GET", "POST"], async (HttpContext c, string? path) =>
        {
            var post = HttpMethods.IsPost(c.Request.Method);
            // Another site's page can't post here (sqladmin has no such forms to forge)
            if (post && c.Request.Headers.Origin.FirstOrDefault() is { } origin
                && (!Uri.TryCreate(origin, UriKind.Absolute, out var o) || o.Authority != c.Request.Host.Value))
                return Html("Not allowed", 403);
            var tag = c.Request.Query["tag"].LastOrDefault();
            return (path ?? "", post) switch
            {
                ("", false) => List(db, c),
                ("edit", false) => tag is null ? Form(null, []) : db.GetPlayer(tag) is { } player ? Form(tag, player) : Html("Player not found", 404),
                ("edit", true) => Save(db, tag, await c.Request.ReadFormAsync()),
                ("delete", true) => Delete(db, tag),
                _ => Html("Not found", 404),
            };
        }).ExcludeFromDescription();
    }

    static IResult List(PlayerDb db, HttpContext c)
    {
        string? Q(string key) => c.Request.Query[key].LastOrDefault();
        var search = Q("search")?.Trim() ?? "";
        var sort = Sortable.Contains(Q("sort")) ? Q("sort")! : "tag";
        var desc = Q("desc") == "1";
        var players = db.Snapshot().Select(p => (Tag: p.Key, Player: p.Value))
            .Where(p => search == "" || Searchable.Any(f => Cell(p.Tag, p.Player, f).Contains(search, StringComparison.OrdinalIgnoreCase)));
        players = desc ? players.OrderByDescending(p => Cell(p.Tag, p.Player, sort), StringComparer.OrdinalIgnoreCase)
            : players.OrderBy(p => Cell(p.Tag, p.Player, sort), StringComparer.OrdinalIgnoreCase);
        var all = players.ToList();
        var pages = Math.Max(1, (all.Count + PageSize - 1) / PageSize);
        var page = Math.Clamp(int.TryParse(Q("page"), out var n) ? n : 1, 1, pages);

        string Link(int toPage, string? toSort = null, bool? toDesc = null) =>
            $"/admin/?search={Uri.EscapeDataString(search)}&sort={toSort ?? sort}&desc={((toDesc ?? desc) ? 1 : 0)}&page={toPage}";

        var b = new StringBuilder();
        b.Append($"""
            <form class="bar" method="get" action="/admin/"><input name="search" value="{HtmlEncode(search)}" placeholder="Search tag, name or twitter">
            <input type="hidden" name="sort" value="{sort}"><input type="hidden" name="desc" value="{(desc ? 1 : 0)}">
            <button>Search</button><span>{all.Count} players</span><a class="button" href="/admin/edit">New player</a></form>
            <table><tr>
            """);
        foreach (var column in Columns)
            b.Append(Sortable.Contains(column)
                ? $"<th><a href=\"{HtmlEncode(Link(1, column, column == sort && !desc))}\">{column}{(column == sort ? desc ? " ▼" : " ▲" : "")}</a></th>"
                : $"<th>{column}</th>");
        b.Append("<th></th></tr>");
        foreach (var (tag, player) in all.Skip((page - 1) * PageSize).Take(PageSize))
        {
            b.Append("<tr>");
            foreach (var column in Columns)
                b.Append(column == "tag"
                    ? $"<td><a href=\"/admin/edit?tag={Uri.EscapeDataString(tag)}\">{HtmlEncode(tag)}</a></td>"
                    : $"<td>{HtmlEncode(Cell(tag, player, column))}</td>");
            b.Append($"<td>{DeleteButton(tag)}</td></tr>");
        }
        b.Append("</table><p class=\"bar\">");
        if (page > 1) b.Append($"<a href=\"{HtmlEncode(Link(page - 1))}\">‹ Previous</a>");
        b.Append($"<span>Page {page} of {pages}</span>");
        if (page < pages) b.Append($"<a href=\"{HtmlEncode(Link(page + 1))}\">Next ›</a>");
        b.Append("</p>");
        return Page("Players", b.ToString());
    }

    /// <summary>What the list shows of a field: socials as "platform: handle, ...".</summary>
    static string Cell(string tag, JsonObject player, string field) => field switch
    {
        "tag" => tag,
        "socials" => string.Join(", ", Socials.Get(player).Select(p => $"{p.Key}: {p.Value}")),
        _ => player[field] is { } v ? Json.PyText(v) : "",
    };

    static string DeleteButton(string tag) =>
        $"""<form method="post" action="/admin/delete?tag={HtmlEncode(Uri.EscapeDataString(tag))}" onsubmit="return confirm('Delete this player?')"><button class="danger">Delete</button></form>""";

    static IResult Form(string? tag, JsonObject player, string? error = null, int status = 200)
    {
        var b = new StringBuilder();
        if (error is not null) b.Append($"<p class=\"error\">{HtmlEncode(error)}</p>");
        var action = tag is null ? "/admin/edit" : $"/admin/edit?tag={Uri.EscapeDataString(tag)}";
        b.Append($"<form class=\"edit\" method=\"post\" action=\"{HtmlEncode(action)}\">");
        foreach (var field in PlayerDb.Fields)
        {
            var value = player[field] switch
            {
                null => "",
                var v when JsonFields.Contains(field) && v is not JsonValue => v.ToJsonString(Json.Options),
                var v => Json.PyText(v),
            };
            b.Append($"<label>{field}");
            b.Append(JsonFields.Contains(field)
                ? $"<textarea name=\"{field}\" rows=\"3\" placeholder=\"JSON\">{HtmlEncode(value)}</textarea>"
                : $"<input name=\"{field}\" value=\"{HtmlEncode(value)}\">");
            b.Append("</label>");
        }
        b.Append("<p class=\"bar\"><button>Save</button><a href=\"/admin/\">Cancel</a></p></form>");
        if (tag is not null) b.Append(DeleteButton(tag));
        return Page(tag ?? "New player", b.ToString(), status);
    }

    static IResult Save(PlayerDb db, string? tag, IFormCollection form)
    {
        var player = new JsonObject();
        foreach (var field in PlayerDb.Fields)
        {
            var text = form[field].LastOrDefault()?.Trim() ?? "";
            if (!JsonFields.Contains(field)) player[field] = text == "" ? null : text;
            else if (text != "")
                try { player[field] = JsonNode.Parse(text) as JsonObject ?? throw new JsonException("not an object"); }
                catch (JsonException e)
                {
                    player[field] = text;
                    return Form(tag, player, $"{field} must be a JSON object: {e.Message}", 400);
                }
            else player[field] = null;
        }
        var newTag = PlayerDb.GetTag(player);
        if (db.UpdatePlayer(tag, player) is null)
            return Form(tag, player, newTag == "" ? "A player needs a gamerTag" : $"{newTag} is already in the database", 400);
        // The program keeps the players in memory: load them again after a change
        db.ReloadDB();
        return Results.Redirect("/admin/", preserveMethod: false);
    }

    static IResult Delete(PlayerDb db, string? tag)
    {
        if (tag is not null) db.DeletePlayer(tag);
        db.ReloadDB();
        return Results.Redirect("/admin/");
    }

    static IResult Html(string html, int status = 200) => Results.Content(html, "text/html; charset=utf-8", statusCode: status);

    static IResult Page(string title, string body, int status = 200) => Html($$"""
        <!DOCTYPE html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{{HtmlEncode(title)}} - HyperDrive Player DB</title><link rel="icon" href="/favicon.ico"><style>
        body{font:14px system-ui,sans-serif;margin:0;color:#222;background:#f6f6f8}
        header{display:flex;gap:10px;align-items:center;padding:10px 16px;background:#1d1f2b;color:#fff}
        header a{color:#fff;text-decoration:none;font-weight:600}main{padding:16px;max-width:1200px}
        .bar{display:flex;gap:10px;align-items:center;margin:0 0 12px}table{border-collapse:collapse;width:100%;background:#fff}
        th,td{border-bottom:1px solid #ddd;padding:6px 8px;text-align:left;vertical-align:middle}th a{color:inherit}
        input,textarea{font:inherit;padding:5px;border:1px solid #bbb;border-radius:4px}td form{margin:0}
        button,.button{font:inherit;padding:5px 12px;border:0;border-radius:4px;background:#3b5bdb;color:#fff;cursor:pointer;text-decoration:none}
        .danger{background:#c92a2a}.error{color:#c92a2a;font-weight:600}
        .edit{display:grid;gap:8px;max-width:600px}.edit label{display:grid;gap:3px;font-weight:600}
        </style></head><body><header><img src="/assets/icons/icon.png" width="32" height="32" alt="">
        <a href="/admin/">HyperDrive Player DB</a></header><main><h2>{{HtmlEncode(title)}}</h2>{{body}}</main></body></html>
        """, status);
}
