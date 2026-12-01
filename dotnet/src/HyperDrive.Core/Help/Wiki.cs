using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Renderers.Html.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Help;

/// <summary>The in-app guide's pages as web pages, for the web server's /wiki.</summary>
public interface IWiki
{
    /// <summary>A page by name ("home" for the first one), or null when there's none.</summary>
    string? Page(string name);
    string SearchPage(string query);
}

/// <summary>A section of the guide's sidebar: its title and the names of its pages, in order.</summary>
public sealed record WikiSection(string Title, IReadOnlyList<string> Pages);

/// <summary>A page of the guide: docs/wiki/&lt;name&gt;.md. Its title is its first "# " heading.</summary>
public sealed partial class WikiPage
{
    public string Name { get; }
    public string Path { get; }
    public string Source { get; }
    public string Title { get; }
    public IReadOnlyList<string> Headings { get; }
    /// <summary>The Markdown without its syntax, for search snippets.</summary>
    public string Text { get; }
    readonly string _title, _headings, _text;

    public WikiPage(string name, string path, string source)
    {
        Name = name;
        Path = path;
        Source = source;
        var match = TitleRegex().Match(source);
        Title = match.Success ? match.Groups[1].Value : Wiki.Capitalize(name.Replace('-', ' '));
        Headings = [.. HeadingRegex().Matches(source).Select(m => m.Groups[1].Value)];
        Text = Wiki.PlainText(source);
        _title = Wiki.Normalize(Title);
        _headings = Wiki.Normalize(string.Join(' ', Headings));
        _text = Wiki.Normalize(Text);
    }

    /// <summary>How well the page matches the search's words, 0 if it lacks one.</summary>
    public int Score(IReadOnlyList<string> words)
    {
        var score = 0;
        foreach (var word in words)
        {
            var count = Count(_text, word);
            var inTitle = _title.Contains(word, StringComparison.Ordinal);
            if (count == 0 && !inTitle) return 0;
            score += count + (inTitle ? 20 : 0) + 5 * Count(_headings, word);
        }
        return score;
    }

    /// <summary>The text around the first match of the search.</summary>
    public string Snippet(IReadOnlyList<string> words, int width = 160)
    {
        var positions = words.Select(w => _text.IndexOf(w, StringComparison.Ordinal)).Where(p => p >= 0).ToList();
        if (positions.Count == 0) return Slice(Text, 0, width) + (Text.Length > width ? "…" : "");
        var start = Math.Max(0, positions.Min() - width / 3);
        // Start on a word
        if (start > 0)
        {
            var space = start < Text.Length ? Text.IndexOf(' ', start) : -1;
            start = space >= 0 && space < start + 20 ? space + 1 : start;
        }
        var end = Math.Min(Text.Length, start + width);
        return (start > 0 ? "…" : "") + Slice(Text, start, end) + (end < Text.Length ? "…" : "");
    }

    // Python's text[start:end]: the normalized text can be longer than the text ("…" is "...")
    static string Slice(string text, int start, int end)
    {
        end = Math.Min(end, text.Length);
        return start < end ? text[start..end] : "";
    }

    // Python's str.count: non-overlapping occurrences
    static int Count(string text, string word)
    {
        int count = 0, i = 0;
        while ((i = text.IndexOf(word, i, StringComparison.Ordinal)) >= 0)
        {
            count++;
            i += word.Length;
        }
        return count;
    }

    [GeneratedRegex(@"^#\s+(.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex TitleRegex();
    [GeneratedRegex(@"^#{2,6}\s+(.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex HeadingRegex();
}

/// <summary>
/// The in-app guide (Wiki.py): Markdown pages in docs/wiki, shown by the Guide window and served at
/// /wiki by the web server. contents.json lists the sidebar's sections and their pages, in order.
/// Translations go in docs/wiki/&lt;language&gt;/&lt;page&gt;.md, and pages that aren't translated
/// fall back to English. Links between pages are relative links to their .md files, so they also
/// work on GitHub, and hyperdrive://open/&lt;target&gt; links open a part of the app; on the web
/// page they're shown as plain text.
/// </summary>
public sealed partial class Wiki(string root, ILogger? logger = null) : IWiki
{
    public const string WikiDir = "docs/wiki";
    public const string HomePage = "home";
    public const string GettingStartedPage = "getting-started";
    public const string AppScheme = "hyperdrive://";
    public const string AppLinkPrefix = AppScheme + "open/";

    readonly ILogger _log = logger ?? NullLogger.Instance;

    // Read into a new one, then swapped in at once: the web server reads the guide from other threads
    sealed record Contents(string? Language, IReadOnlyList<WikiSection> Sections, IReadOnlyDictionary<string, WikiPage> Pages);
    volatile Contents _contents = new(null, [], new Dictionary<string, WikiPage>());

    public string? Language => _contents.Language;
    /// <summary>contents.json's sections, and "More" with the pages it doesn't list.</summary>
    public IReadOnlyList<WikiSection> SectionList => _contents.Sections;
    public IReadOnlyDictionary<string, WikiPage> Pages => EnsureLoaded().Pages;

    /// <summary>A page name: lowercase words separated by dashes.</summary>
    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    public static partial Regex PageName();

    // =====================================================
    // LOADING
    // =====================================================
    /// <summary>Reads the pages, in language (e.g. "fr" or "pt-BR") where they're translated.</summary>
    public void Load(string? language = null)
    {
        var dir = Path.Combine(root, WikiDir);
        var sections = new List<WikiSection>();
        try
        {
            var json = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "contents.json")));
            foreach (var s in json?["sections"] as JsonArray ?? [])
                sections.Add(new((string?)s?["title"] ?? "",
                    [.. (s?["pages"] as JsonArray ?? []).Select(p => (string?)p).OfType<string>()]));
        }
        catch (Exception e) { _log.LogError(e, "Could not read the guide's contents.json"); }

        var pages = new Dictionary<string, WikiPage>();
        IEnumerable<string> names = Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.md").Select(f => Path.GetFileName(f)[..^3]).Order(StringComparer.Ordinal)
            : [];
        foreach (var name in names)
        {
            var path = PagePath(dir, name, language);
            try
            {
                pages[name] = new WikiPage(name, path, File.ReadAllText(path, Encoding.UTF8).ReplaceLineEndings("\n"));
            }
            catch (Exception e) { _log.LogError(e, "Could not read the guide's page {Path}", path); }
        }

        // Pages contents.json doesn't list go at the end, so none is hidden
        var listed = sections.SelectMany(s => s.Pages).ToHashSet();
        var unlisted = pages.Keys.Where(n => !listed.Contains(n)).ToList();
        if (unlisted.Count > 0) sections.Add(new("More", unlisted));

        _contents = new(language, sections, pages);
    }

    static string PagePath(string dir, string name, string? language) =>
        Languages(language).Select(l => Path.Combine(dir, l, name + ".md")).FirstOrDefault(File.Exists)
        ?? Path.Combine(dir, name + ".md");

    /// <summary>The folders to look in for a translation: "pt-BR" then "pt".</summary>
    static string[] Languages(string? language)
    {
        if (string.IsNullOrEmpty(language) || language.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return [];
        language = language.Replace('_', '-');
        return language.Contains('-') ? [language, language.Split('-')[0]] : [language];
    }

    Contents EnsureLoaded()
    {
        if (_contents.Pages.Count == 0) Load(_contents.Language);
        return _contents;
    }

    // =====================================================
    // PAGES
    // =====================================================
    public WikiPage? Get(string name) => EnsureLoaded().Pages.GetValueOrDefault(name);

    /// <summary>The sidebar: each section's title and its pages that exist.</summary>
    public List<(string Title, List<WikiPage> Pages)> Sections()
    {
        var contents = EnsureLoaded();
        return [.. contents.Sections.Select(s =>
            (s.Title, s.Pages.Where(contents.Pages.ContainsKey).Select(p => contents.Pages[p]).ToList()))];
    }

    // Tables, fenced code (CommonMark's) and, as Python's toc extension, ids on the headings
    static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().Build();

    /// <summary>A page as HTML: for the Guide window, or for the browser (web).</summary>
    public string Html(string name, bool web = false)
    {
        if (Document(name) is not { } document) return "";
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        renderer.ObjectRenderers.Replace<LinkInlineRenderer>(new LinkRenderer(web));
        renderer.Render(document);
        return writer.ToString().TrimEnd('\n');
    }

    /// <summary>A page's Markdown, parsed, with ids on its headings: what the Guide window draws.</summary>
    public MarkdownDocument? Document(string name) => Get(name) is { } page ? Parse(page.Source) : null;

    /// <summary>Markdown parsed as the guide's pages are (the release notes are shown this way too).</summary>
    public static MarkdownDocument Parse(string markdown)
    {
        var document = Markdown.Parse(markdown, Pipeline);
        AddHeadingIds(document);
        return document;
    }

    /// <summary>Ids on the headings, for links to a part of a page, made like Python-Markdown's toc
    /// extension: the heading's text slugified, with _1, _2... when it's taken.</summary>
    static void AddHeadingIds(MarkdownDocument document)
    {
        var used = new HashSet<string>();
        foreach (var heading in document.Descendants<HeadingBlock>())
        {
            var text = new StringBuilder();
            foreach (var inline in heading.Inline?.Descendants() ?? [])
                text.Append(inline switch
                {
                    LiteralInline l => l.Content.ToString(),
                    CodeInline c => c.Content,
                    HtmlEntityInline e => e.Transcoded.ToString(),
                    LineBreakInline => " ",
                    _ => "",
                });
            var id = Slugify(string.Join(' ', text.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
            while (id == "" || used.Contains(id))
                id = IdCount().Match(id) is { Success: true } m
                    ? $"{m.Groups[1].Value}_{int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) + 1}"
                    : $"{id}_1";
            used.Add(id);
            heading.GetAttributes().Id = id;
        }
    }

    [GeneratedRegex("^(.*)_([0-9]+)$")]
    private static partial Regex IdCount();

    /// <summary>
    /// Points links between pages at where the page is shown, and turns links into the app into
    /// plain text on the web, where they can't work. Attributes in Python-Markdown's order.
    /// </summary>
    sealed class LinkRenderer(bool web) : LinkInlineRenderer
    {
        protected override void Write(HtmlRenderer renderer, LinkInline link)
        {
            var href = link.GetDynamicUrl?.Invoke() ?? link.Url ?? "";
            var appLink = AppLinkTarget(href) is not null;
            if (link.IsImage || !appLink && PageLink(href) is null)
            {
                base.Write(renderer, link);
                return;
            }
            if (appLink && web)
            {
                renderer.Write("<span class=\"app-link\" title=\"Opens this in HyperDrive's desktop window\">");
                renderer.WriteChildren(link);
                renderer.Write("</span>");
                return;
            }
            if (PageLink(href) is var (page, anchor))
                href = (web ? $"/wiki/{page}" : $"{page}.md") + (anchor != "" ? "#" + anchor : "");
            renderer.Write(appLink ? "<a class=\"app-link\" href=\"" : "<a href=\"").WriteEscapeUrl(href).Write('"');
            if (!string.IsNullOrEmpty(link.Title)) renderer.Write(" title=\"").WriteEscape(link.Title).Write('"');
            renderer.Write('>');
            renderer.WriteChildren(link);
            renderer.Write("</a>");
        }
    }

    // =====================================================
    // SEARCH
    // =====================================================
    /// <summary>The pages with every word of the query, best match first, with the text around the match.</summary>
    public List<(WikiPage Page, string Snippet)> Search(string query, int limit = 50, int snippetWidth = 160)
    {
        var words = Normalize(query).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return [];
        return [.. EnsureLoaded().Pages.Values
            .Select(p => (Score: p.Score(words), Page: p)).Where(sp => sp.Score > 0)
            .OrderByDescending(sp => sp.Score).ThenBy(sp => sp.Page.Title, StringComparer.Ordinal)
            .Take(limit).Select(sp => (sp.Page, sp.Page.Snippet(words, snippetWidth)))];
    }

    // =====================================================
    // TEXT HELPERS
    // =====================================================
    /// <summary>Lowercase and without accents, for searching.</summary>
    public static string Normalize(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormKD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark))
                builder.Append(c);
        return builder.ToString().ToLowerInvariant();
    }

    /// <summary>(page, anchor) for a link to another page of the guide ("scoreboard.md",
    /// "scoreboard.md#teams"), otherwise null.</summary>
    public static (string Page, string Anchor)? PageLink(string href)
    {
        if (href.Contains("://") || href.StartsWith('/') || href.StartsWith("mailto:", StringComparison.Ordinal)) return null;
        var hash = href.IndexOf('#');
        var (path, anchor) = hash < 0 ? (href, "") : (href[..hash], href[(hash + 1)..]);
        if (path == "") return null;
        var name = path[(path.LastIndexOf('/') + 1)..];
        return name.EndsWith(".md", StringComparison.Ordinal) ? (name[..^3], anchor) : null;
    }

    /// <summary>The target of a hyperdrive://open/&lt;target&gt; link, otherwise null.</summary>
    public static string? AppLinkTarget(string href) =>
        href.StartsWith(AppLinkPrefix, StringComparison.Ordinal) ? href[AppLinkPrefix.Length..].Trim('/') : null;

    /// <summary>A page's Markdown without its syntax, for search snippets.</summary>
    public static string PlainText(string source)
    {
        var text = Regex.Replace(source, "```.*?\n", "");
        text = Regex.Replace(text, @"!\[([^\]]*)\]\([^)]*\)", "$1");
        text = Regex.Replace(text, @"\[([^\]]*)\]\([^)]*\)", "$1");
        text = Regex.Replace(text, @"^\s*#+\s*", "", RegexOptions.Multiline);
        text = Regex.Replace(text, @"^\s*\|?[-:| ]+\|?\s*$", "", RegexOptions.Multiline);
        // List markers and quotes
        text = Regex.Replace(text, @"^\s*(?:[-*>]|\d+\.)\s+", "", RegexOptions.Multiline);
        // Emphasis, but not the underscores of names like stream_queue
        text = Regex.Replace(text, @"\*+|(?<!\w)_+|_+(?!\w)", "");
        text = Regex.Replace(text, "[`|]", " ");
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    /// <summary>Python-Markdown's toc slugify: ASCII, lowercase, words joined by dashes.</summary>
    public static string Slugify(string value, string separator = "-")
    {
        var ascii = new string([.. value.Normalize(NormalizationForm.FormKD).Where(char.IsAscii)]);
        ascii = Regex.Replace(ascii, @"[^\w\s-]", "").Trim().ToLowerInvariant();
        return Regex.Replace(ascii, $@"[{Regex.Escape(separator)}\s]+", separator);
    }

    internal static string Capitalize(string text) =>
        text == "" ? text : char.ToUpperInvariant(text[0]) + text[1..].ToLowerInvariant();

    // Python's html.escape
    static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("\"", "&quot;").Replace("'", "&#x27;");

    // =====================================================
    // WEB PAGES
    // =====================================================
    /// <summary>A page of the guide for the browser, null if there's no such page.</summary>
    public string? WebPage(string name) =>
        Get(name) is { } page ? WebDocument(page.Title, WebNav(name), Html(name, web: true)) : null;

    public string WebSearchPage(string query)
    {
        var results = Search(query);
        var body = results.Count > 0
            ? string.Concat(results.Select(r => $"<div class=\"result\"><a href=\"/wiki/{r.Page.Name}\">{Escape(r.Page.Title)}</a>"
                + $"<p>{Escape(r.Snippet)}</p></div>"))
            : "<p>No pages match your search.</p>";
        var heading = query.Trim() != "" ? $"<h1>Search: {Escape(query)}</h1>" : "<h1>Search</h1>";
        return WebDocument("Search", WebNav(query: query), heading + body);
    }

    string? IWiki.Page(string name) => WebPage(name);
    string IWiki.SearchPage(string query) => WebSearchPage(query);

    string WebNav(string? current = null, string query = "")
    {
        var sections = Sections().Select(s =>
            $"<h2>{Escape(s.Title)}</h2><ul>" + string.Concat(s.Pages.Select(p => $"<li><a href=\"/wiki/{p.Name}\""
                + (p.Name == current ? " class=\"current\" aria-current=\"page\"" : "") + $">{Escape(p.Title)}</a></li>")) + "</ul>");
        return "<nav><a class=\"brand\" href=\"/wiki\">HyperDrive Guide</a>"
            + "<form action=\"/wiki/search\" role=\"search\">"
            + $"<input type=\"search\" name=\"q\" value=\"{Escape(query)}\" "
            + "placeholder=\"Search the guide\" aria-label=\"Search the guide\"></form>"
            + "<details class=\"contents\" open><summary>Contents</summary>"
            + string.Concat(sections)
            + "</details></nav>"
            // On a phone the contents start folded, so the page comes first
            + "<script>if (matchMedia('(max-width: 760px)').matches)"
            + " document.querySelector('details.contents').open = false;</script>";
    }

    static string WebDocument(string title, string nav, string body) =>
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">"
        + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
        + "<link rel=\"icon\" href=\"/favicon.ico\">"
        + $"<title>{Escape(title)} - HyperDrive Guide</title>"
        + $"<style>{WebStyle}</style></head><body>"
        + $"<div class=\"layout\">{nav}<main>{body}</main></div></body></html>";

    const string WebStyle = "\n" + """
        :root { color-scheme: light dark; --bg: #f2f3f7; --surface: #ffffff; --raised: #e7e9f0;
          --border: #c9cdd9; --text: #1b1d27; --muted: #5c6275; --accent: #8f6200; --on-accent: #ffffff; }
        @media (prefers-color-scheme: dark) {
          :root { --bg: #14151b; --surface: #1c1e26; --raised: #262935; --border: #353a4a;
            --text: #e9eaf0; --muted: #9298ab; --accent: #ffb800; --on-accent: #111214; }
        }
        * { box-sizing: border-box; }
        body { margin: 0; background: var(--bg); color: var(--text);
          font: 16px/1.55 system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; }
        a { color: var(--accent); }
        .layout { display: flex; min-height: 100vh; }
        nav { width: 270px; flex-shrink: 0; padding: 16px; border-right: 1px solid var(--border);
          background: var(--surface); }
        nav .brand { display: block; font-weight: 700; font-size: 18px; color: var(--text);
          text-decoration: none; margin-bottom: 12px; }
        nav form input { width: 100%; padding: 8px 10px; border: 1px solid var(--border);
          border-radius: 6px; background: var(--bg); color: var(--text); font: inherit; }
        nav h2 { font-size: 12px; text-transform: uppercase; letter-spacing: .06em;
          color: var(--muted); margin: 18px 0 4px; }
        nav ul { list-style: none; margin: 0; padding: 0; }
        nav li a { display: block; padding: 3px 8px; border-radius: 6px; color: var(--text);
          text-decoration: none; }
        nav li a:hover { background: var(--raised); }
        nav li a.current { background: var(--accent); color: var(--on-accent); }
        main { flex: 1; min-width: 0; padding: 24px 40px 64px; max-width: 900px;
          overflow-wrap: break-word; }
        main h1 { margin-top: 0; }
        code { background: var(--raised); padding: 1px 5px; border-radius: 4px; font-size: .92em;
          overflow-wrap: anywhere; }
        pre { background: var(--raised); padding: 12px; border-radius: 6px; overflow-x: auto; }
        pre code { padding: 0; background: none; }
        table { border-collapse: collapse; display: block; overflow-x: auto; margin: 8px 0 16px; }
        th, td { border: 1px solid var(--border); padding: 6px 10px; text-align: left;
          vertical-align: top; }
        th { background: var(--raised); }
        blockquote { margin: 0; padding-left: 12px; border-left: 3px solid var(--border);
          color: var(--muted); }
        .app-link { font-weight: 600; border-bottom: 1px dotted var(--muted); cursor: help; }
        .result { margin-bottom: 18px; }
        .result p { margin: 2px 0 0; color: var(--muted); }
        details.contents > summary { display: none; }
        @media (max-width: 760px) {
          .layout { display: block; }
          nav { width: auto; border-right: none; border-bottom: 1px solid var(--border); }
          details.contents > summary { display: block; cursor: pointer; margin-top: 12px;
            color: var(--muted); }
          main { padding: 16px; }
        }
        """ + "\n";
}
