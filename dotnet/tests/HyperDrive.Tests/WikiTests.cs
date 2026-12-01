using HyperDrive.Core.Help;
using System.Text.RegularExpressions;

namespace HyperDrive.Tests;

/// <summary>The in-app guide (docs/wiki, test_wiki.py): every page is listed and has a title, links
/// between pages and to their headings work, hyperdrive:// links name a part of the app that exists,
/// and search and translations work.</summary>
public class WikiTests
{
    readonly Wiki _wiki = new(Repo.Root);

    static string Read(string path) => File.ReadAllText(Path.Combine(Repo.Root, path));

    /// <summary>The hyperdrive://open/&lt;target&gt; targets the main window registers, and the
    /// settings pages settings/&lt;page&gt; can open.</summary>
    static (HashSet<string> Targets, HashSet<string> SettingsPages) AppTargets()
    {
        var source = Read("src/HyperDrive.py");
        var start = source.IndexOf("self.RegisterGuideLinks(", StringComparison.Ordinal);
        var docks = source[start..source.IndexOf(')', source.IndexOf('}', start))];
        var targets = Regex.Matches(docks, "\"([a-z-]+)\":").Select(m => m.Groups[1].Value).ToHashSet();
        targets.UnionWith(Regex.Matches(source, @"RegisterAppLink\(\s*""([a-z/-]+)""").Select(m => m.Groups[1].Value));
        // The keys passed to AddPage()
        var pages = Regex.Matches(Read("src/Settings/SettingsWindow.py"), @"\.AddPage\(\s*""([^""]+)""")
            .Select(m => m.Groups[1].Value).ToHashSet();
        return (targets, pages);
    }

    static HashSet<string> Anchors(WikiPage page) => [.. page.Headings.Select(h => Wiki.Slugify(h))];

    [Fact]
    public void PagesAreListed()
    {
        _wiki.Load();
        var listed = _wiki.SectionList.SelectMany(s => s.Pages).ToList();
        Assert.Equal(listed.Count, listed.Distinct().Count()); // A page is listed twice in contents.json
        var files = Directory.GetFiles(Path.Combine(Repo.Root, "docs", "wiki"), "*.md")
            .Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet();
        Assert.True(files.SetEquals(listed), $"Not listed: {string.Join(", ", files.Except(listed))}, " +
            $"listed without a file: {string.Join(", ", listed.Except(files))}");
        Assert.Contains(Wiki.HomePage, files);
        foreach (var name in files)
        {
            Assert.Matches(Wiki.PageName(), name); // Page names are lowercase words with dashes
            Assert.NotEqual("search", name); // /wiki/search is the search page
        }
    }

    [Fact]
    public void PagesHaveTitles()
    {
        foreach (var page in _wiki.Pages.Values)
            Assert.True(Regex.IsMatch(page.Source, @"^#\s+\S"), $"{page.Name} doesn't start with a # title");
    }

    [Fact]
    public void Links()
    {
        var (targets, settingsPages) = AppTargets();
        Assert.Contains("settings", targets);
        Assert.Contains("scoreboard", targets);
        Assert.Contains("api-keys", settingsPages);
        Assert.Contains("general", settingsPages);
        foreach (var page in _wiki.Pages.Values)
            foreach (var href in Regex.Matches(page.Source, @"\]\(([^)\s]+)\)").Select(m => m.Groups[1].Value))
            {
                if (Wiki.AppLinkTarget(href) is { } target)
                {
                    var parts = target.Split('/', 2);
                    Assert.True(targets.Contains(parts[0]), $"{page.Name}: no app link target {parts[0]}");
                    if (parts[0] == "settings" && parts.Length > 1 && parts[1] != "")
                        Assert.True(settingsPages.Contains(parts[1]), $"{page.Name}: no settings page {parts[1]}");
                    continue;
                }
                if (href.StartsWith("http://") || href.StartsWith("https://") || href.StartsWith("mailto:")) continue;
                if (href.StartsWith('#'))
                {
                    Assert.True(Anchors(page).Contains(href[1..]), $"{page.Name}: no heading {href}");
                    continue;
                }
                var link = Wiki.PageLink(href);
                Assert.True(link is not null, $"{page.Name}: {href} isn't a page of the guide");
                var (name, anchor) = link.Value;
                Assert.True(href.Split('#')[0] == $"{name}.md", $"{page.Name}: link pages by file name");
                Assert.True(_wiki.Pages.ContainsKey(name), $"{page.Name}: no page {name}");
                if (anchor != "") Assert.True(Anchors(_wiki.Pages[name]).Contains(anchor), $"{page.Name}: no heading {href}");
            }
    }

    [Fact]
    public void Rendering()
    {
        foreach (var name in _wiki.Pages.Keys)
        {
            var desktop = _wiki.Html(name);
            var web = _wiki.Html(name, web: true);
            Assert.Contains("<h1", desktop);
            Assert.Contains("<h1", web);
            // The web page can't open the app
            Assert.DoesNotContain("href=\"hyperdrive://", web);
            // Pages link to /wiki/<page> on the web, to <page>.md in the window
            foreach (var href in Regex.Matches(web, "href=\"([^\"]+)\"").Select(m => m.Groups[1].Value))
                if (!href.Contains("://"))
                    Assert.False(href.EndsWith(".md") || href.Contains(".md#"), $"{name}: {href}");
            Assert.StartsWith("<!doctype html>", _wiki.WebPage(name));
        }

        var html = _wiki.Html("home", web: true);
        Assert.Contains("href=\"/wiki/getting-started\"", html);
        Assert.Contains("class=\"app-link\"", html);
        Assert.Contains("href=\"getting-started.md\"", _wiki.Html("home"));
        Assert.Contains("href=\"hyperdrive://open/settings\"", _wiki.Html("home"));
        Assert.Null(_wiki.WebPage("no-such-page"));
        // Tables and headings with ids, for #anchors
        html = _wiki.Html("scoreboard");
        Assert.Contains("<table>", html);
        Assert.Contains("id=\"several-scoreboards\"", html);
    }

    [Fact]
    public void HeadingIdsLikePythonMarkdown()
    {
        Assert.Equal("invalid-json-file-at-startup", Wiki.Slugify("\"Invalid JSON file\" at startup"));
        Assert.Equal("zluty-kun-start_gg", Wiki.Slugify(" Žlutý  kůň: start_gg "));
        using var dir = new TempDir();
        Directory.CreateDirectory(Path.Combine(dir.Path, "docs", "wiki"));
        File.WriteAllText(Path.Combine(dir.Path, "docs", "wiki", "home.md"),
            "# Home\n\n## A `code` heading\n\n## Home\n\n## Home\n\n[x](hyperdrive://open/about)\n\n```sh\nrun <this>\n```\n");
        var wiki = new Wiki(dir.Path);
        Assert.Equal("""
            <h1 id="home">Home</h1>
            <h2 id="a-code-heading">A <code>code</code> heading</h2>
            <h2 id="home_1">Home</h2>
            <h2 id="home_2">Home</h2>
            <p><a class="app-link" href="hyperdrive://open/about">x</a></p>
            <pre><code class="language-sh">run &lt;this&gt;
            </code></pre>
            """, wiki.Html("home"));
        Assert.Contains("<p><span class=\"app-link\" title=\"Opens this in HyperDrive's desktop window\">x</span></p>",
            wiki.Html("home", web: true));
    }

    [Fact]
    public void Search()
    {
        var results = _wiki.Search("stream deck");
        Assert.Equal("stream-deck", results[0].Page.Name);
        // Every word has to be there, accents and case don't matter
        Assert.Equal("team-battle", _wiki.Search("CRÉW BATTLE")[0].Page.Name);
        Assert.Empty(_wiki.Search("stream xyzzyunknownword"));
        Assert.Empty(_wiki.Search("   "));
        var (page, snippet) = _wiki.Search("profanity")[0];
        Assert.Equal("settings", page.Name);
        Assert.Contains("profanity", snippet.ToLowerInvariant());
        Assert.Contains("Stream Deck", _wiki.WebSearchPage("stream deck"));
        Assert.Contains("No pages match", _wiki.WebSearchPage("xyzzyunknownword"));
        // The query is escaped on the page
        var web = _wiki.WebSearchPage("<script>alert(1)</script>");
        Assert.DoesNotContain("<script>alert", web);
        Assert.Contains("&lt;script&gt;alert", web);
        // As the web server's guide
        IWiki server = _wiki;
        Assert.Contains("Welcome to HyperDrive", server.Page(Wiki.HomePage));
        Assert.Null(server.Page("no-such-page"));
    }

    [Fact]
    public void Translations()
    {
        using var dir = new TempDir();
        var folder = Path.Combine(dir.Path, "docs", "wiki");
        Directory.CreateDirectory(Path.Combine(folder, "pt"));
        File.WriteAllText(Path.Combine(folder, "contents.json"), """{"sections": [{"title": "Start", "pages": ["home", "other"]}]}""");
        foreach (var (name, text) in new[] { ("home", "# Home"), ("other", "# Other"), ("extra", "# Extra") })
            File.WriteAllText(Path.Combine(folder, $"{name}.md"), text);
        File.WriteAllText(Path.Combine(folder, "pt", "home.md"), "# Início");

        var wiki = new Wiki(dir.Path);
        wiki.Load("pt-BR");
        Assert.Equal("Início", wiki.Get("home")!.Title);
        // Not translated: English
        Assert.Equal("Other", wiki.Get("other")!.Title);
        wiki.Load("en-US");
        Assert.Equal("Home", wiki.Get("home")!.Title);
        // A page contents.json doesn't list still gets a place in the sidebar
        Assert.Equal(["extra"], wiki.Sections()[^1].Pages.Select(p => p.Name));
    }
}
