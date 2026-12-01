using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Markdig.Extensions.Tables;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace HyperDrive.App.Windows;

/// <summary>
/// Markdown drawn with Avalonia's own controls, for the guide (WikiWindow.py's QTextBrowser):
/// headings, paragraphs, emphasis, code, links, images, lists, quotes and tables. Links aren't
/// followed here: LinkClicked says which was clicked. The colors follow the theme.
/// </summary>
public sealed class MarkdownView : StackPanel
{
    static readonly FontFamily Mono = new("Cascadia Mono, Consolas, DejaVu Sans Mono, Menlo, monospace");

    /// <summary>The folder images are relative to.</summary>
    public string? ImageFolder { get; set; }
    /// <summary>A link's href, when it's clicked.</summary>
    public event Action<string>? LinkClicked;
    /// <summary>The href of the link under the pointer, or null once it leaves.</summary>
    public event Action<string?>? LinkHovered;

    /// <summary>The headings by id, to scroll to.</summary>
    public Dictionary<string, Control> Anchors { get; } = [];
    /// <summary>The blocks of text and what they say, in order, to find a word in.</summary>
    public List<(SelectableTextBlock Block, string Text)> Texts { get; } = [];

    // Where each block's links are in its text
    readonly Dictionary<TextBlock, List<(int Start, int End, string Href)>> _links = [];
    string? _hovered;

    public MarkdownView()
    {
        Spacing = 10;
    }

    public void Show(MarkdownDocument document)
    {
        Children.Clear();
        Anchors.Clear();
        Texts.Clear();
        _links.Clear();
        foreach (var block in document) if (Block(block) is { } control) Children.Add(control);
    }

    /// <summary>The links of the page, in order: what LinkClicked can say.</summary>
    public IEnumerable<string> Links => _links.Values.SelectMany(l => l).Select(l => l.Href);

    // =====================================================
    // BLOCKS
    // =====================================================
    Control? Block(Block block)
    {
        switch (block)
        {
            case HeadingBlock heading:
            {
                var text = Text(heading.Inline);
                text.FontSize = heading.Level switch { 1 => 26, 2 => 20, 3 => 17, _ => 15 };
                text.FontWeight = heading.Level <= 2 ? FontWeight.Bold : FontWeight.SemiBold;
                text.Margin = new Thickness(0, heading.Level == 1 ? 0 : 10, 0, 0);
                if (heading.TryGetAttributes()?.Id is { } id) Anchors[id] = text;
                return text;
            }
            case ParagraphBlock paragraph:
                return Text(paragraph.Inline);
            case ListBlock list:
            {
                var items = new StackPanel { Spacing = 4 };
                var number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                foreach (var item in list.OfType<ListItemBlock>())
                {
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("22,*") };
                    var marker = new TextBlock { Text = list.IsOrdered ? $"{number++}." : "•", HorizontalAlignment = HorizontalAlignment.Left };
                    var content = Blocks(item);
                    Grid.SetColumn(content, 1);
                    row.Children.Add(marker);
                    row.Children.Add(content);
                    items.Children.Add(row);
                }
                return items;
            }
            case QuoteBlock quote:
            {
                var content = Blocks(quote);
                content.Bind(TextElement.ForegroundProperty, content.GetResourceObservable("HdMuted"));
                return Themed(new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(12, 2, 0, 2), Child = content },
                    Border.BorderBrushProperty, "HdBorder");
            }
            case CodeBlock code:
            {
                var text = new SelectableTextBlock { Text = code.Lines.ToString().TrimEnd('\n'), FontFamily = Mono, FontSize = 13 };
                Texts.Add((text, text.Text));
                return Themed(new Border
                {
                    CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10),
                    Child = new ScrollViewer { Content = text, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled },
                }, Border.BackgroundProperty, "HdRaised");
            }
            case Table table:
                return Table(table);
            case ThematicBreakBlock:
                return Themed(new Border { Height = 1, Margin = new Thickness(0, 6) }, Border.BackgroundProperty, "HdBorder");
            case HtmlBlock html:
                return Muted(new SelectableTextBlock { Text = html.Lines.ToString().Trim(), TextWrapping = TextWrapping.Wrap, FontFamily = Mono });
            case LinkReferenceDefinitionGroup:
                return null;
            case ContainerBlock container:
                return Blocks(container);
            default:
                return null;
        }
    }

    StackPanel Blocks(ContainerBlock container)
    {
        var panel = new StackPanel { Spacing = 6 };
        foreach (var block in container) if (Block(block) is { } control) panel.Children.Add(control);
        return panel;
    }

    Grid Table(Table table)
    {
        var rows = table.OfType<TableRow>().ToList();
        var columns = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        // Columns share the width by how much they say, so short ones stay narrow
        var weights = Enumerable.Range(0, columns).Select(c =>
            Math.Clamp(rows.Max(r => c < r.Count ? Plain(r[c]).Length : 0), 4, 40)).ToList();
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 1100 };
        foreach (var weight in weights) grid.ColumnDefinitions.Add(new ColumnDefinition(weight, GridUnitType.Star));
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < columns; c++)
            {
                var cell = c < rows[r].Count ? rows[r][c] as TableCell : null;
                var content = cell is null ? new StackPanel() : Blocks(cell);
                if (rows[r].IsHeader) foreach (var text in content.Children.OfType<TextBlock>()) text.FontWeight = FontWeight.SemiBold;
                // Each cell draws its right and bottom lines, the table its top and left ones
                var border = Themed(new Border
                {
                    BorderThickness = new Thickness(c == 0 ? 1 : 0, r == 0 ? 1 : 0, 1, 1), Padding = new Thickness(8, 5), Child = content,
                }, Border.BorderBrushProperty, "HdBorder");
                if (rows[r].IsHeader) Themed(border, Border.BackgroundProperty, "HdRaised");
                Grid.SetRow(border, r);
                Grid.SetColumn(border, c);
                grid.Children.Add(border);
            }
        }
        return grid;
    }

    static string Plain(Block block) => block switch
    {
        LeafBlock leaf => leaf.Inline is { } inline ? PlainText(inline) : leaf.Lines.ToString(),
        ContainerBlock container => string.Join(" ", container.Select(Plain)),
        _ => "",
    };

    static string PlainText(ContainerInline inline) => string.Concat(inline.Descendants().Select(i => i switch
    {
        LiteralInline l => l.Content.ToString(),
        CodeInline c => c.Content,
        _ => "",
    }));

    // =====================================================
    // TEXT
    // =====================================================
    /// <summary>Inline Markdown as a block of text: its runs, and where its links are.</summary>
    SelectableTextBlock Text(ContainerInline? inline)
    {
        var block = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = double.NaN };
        var text = new StringBuilder();
        var links = new List<(int, int, string)>();
        if (inline is not null) Inlines(block, inline, new RunStyle(), text, links);
        block.Inlines!.AddRange(_runs);
        _runs.Clear();
        Texts.Add((block, text.ToString()));
        if (links.Count > 0)
        {
            _links[block] = links;
            block.AddHandler(PointerReleasedEvent, (_, e) => OnRelease(block, e), handledEventsToo: true);
            block.AddHandler(PointerMovedEvent, (_, e) => OnMove(block, e), handledEventsToo: true);
            block.PointerExited += (_, _) => Hover(block, null);
        }
        return block;
    }

    readonly record struct RunStyle(bool Bold = false, bool Italic = false, bool Code = false, bool Strike = false, string? Link = null, bool AppLink = false);

    readonly List<Avalonia.Controls.Documents.Inline> _runs = [];

    void Inlines(SelectableTextBlock host, ContainerInline container, RunStyle style, StringBuilder text, List<(int, int, string)> links)
    {
        foreach (var inline in container)
            switch (inline)
            {
                case LiteralInline literal:
                    Add(literal.Content.ToString(), style, text);
                    break;
                case CodeInline code:
                    Add(code.Content, style with { Code = true }, text);
                    break;
                case EmphasisInline emphasis:
                    Inlines(host, emphasis, emphasis.DelimiterChar == '~' ? style with { Strike = true }
                        : emphasis.DelimiterCount >= 2 ? style with { Bold = true } : style with { Italic = true }, text, links);
                    break;
                case LinkInline { IsImage: true } image:
                    if (Image(image.Url) is { } picture)
                    {
                        _runs.Add(new InlineUIContainer { Child = picture });
                        // A control takes one place in the text
                        text.Append('￼');
                    }
                    else Inlines(host, image, style, text, links);
                    break;
                case LinkInline link:
                {
                    var href = link.GetDynamicUrl?.Invoke() ?? link.Url ?? "";
                    var start = text.Length;
                    Inlines(host, link, style with { Link = href, AppLink = Core.Help.Wiki.AppLinkTarget(href) is not null }, text, links);
                    links.Add((start, text.Length, href));
                    break;
                }
                case AutolinkInline autolink:
                {
                    var start = text.Length;
                    var href = autolink.IsEmail ? "mailto:" + autolink.Url : autolink.Url;
                    Add(autolink.Url, style with { Link = href }, text);
                    links.Add((start, text.Length, href));
                    break;
                }
                case LineBreakInline lineBreak:
                    Add(lineBreak.IsHard ? "\n" : " ", style, text);
                    break;
                case HtmlEntityInline entity:
                    Add(entity.Transcoded.ToString(), style, text);
                    break;
                case HtmlInline html:
                    if (html.Tag.StartsWith("<br", StringComparison.OrdinalIgnoreCase)) Add("\n", style, text);
                    break;
                case ContainerInline other:
                    Inlines(host, other, style, text, links);
                    break;
            }
    }

    void Add(string content, RunStyle style, StringBuilder text)
    {
        if (content == "") return;
        text.Append(content);
        var run = new Run(content);
        if (style.Bold || style.AppLink) run.FontWeight = FontWeight.Bold;
        if (style.Italic) run.FontStyle = FontStyle.Italic;
        if (style.Code)
        {
            run.FontFamily = Mono;
            run.FontSize = 13;
            Themed(run, TextElement.BackgroundProperty, "HdRaised");
        }
        if (style.Link is not null)
        {
            Themed(run, TextElement.ForegroundProperty, "HdAccentText");
            if (!style.AppLink) run.TextDecorations = TextDecorations.Underline;
        }
        else if (style.Strike) run.TextDecorations = TextDecorations.Strikethrough;
        _runs.Add(run);
    }

    Control? Image(string? url)
    {
        if (string.IsNullOrEmpty(url) || url.Contains("://") || ImageFolder is null) return null;
        try
        {
            var bitmap = new Bitmap(Path.Combine(ImageFolder, url));
            return new Image { Source = bitmap, MaxWidth = Math.Min(bitmap.Size.Width, 760), Stretch = Stretch.Uniform };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    // =====================================================
    // LINKS
    // =====================================================
    string? LinkAt(TextBlock block, PointerEventArgs e)
    {
        if (!_links.TryGetValue(block, out var links)) return null;
        var point = e.GetPosition(block) - new Point(block.Padding.Left, block.Padding.Top);
        var hit = block.TextLayout.HitTestPoint(point);
        if (!hit.IsInside) return null;
        var index = hit.TextPosition;
        return links.FirstOrDefault(l => index >= l.Start && index < l.End).Href;
    }

    void OnMove(SelectableTextBlock block, PointerEventArgs e) => Hover(block, LinkAt(block, e));

    void Hover(TextBlock block, string? href)
    {
        block.Cursor = href is null ? null : new Cursor(StandardCursorType.Hand);
        if (href == _hovered) return;
        _hovered = href;
        LinkHovered?.Invoke(href);
    }

    void OnRelease(SelectableTextBlock block, PointerReleasedEventArgs e)
    {
        // Selecting text isn't clicking
        if (e.InitialPressMouseButton != MouseButton.Left || !string.IsNullOrEmpty(block.SelectedText)) return;
        if (LinkAt(block, e) is { } href) LinkClicked?.Invoke(href);
    }

    // =====================================================
    // FINDING
    // =====================================================
    /// <summary>Scrolls the viewer to a control of this view.</summary>
    public void ScrollTo(ScrollViewer viewer, Control? control)
    {
        viewer.UpdateLayout();
        var y = control?.TranslatePoint(default, this)?.Y ?? 0;
        viewer.Offset = new Vector(0, Math.Max(0, y - 8));
    }

    /// <summary>Selects the first of the words found in the text, which shows where the search matched.</summary>
    public SelectableTextBlock? Find(IEnumerable<string> words)
    {
        foreach (var word in words.Where(w => w != ""))
            foreach (var (block, text) in Texts)
            {
                var index = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
                if (index < 0) continue;
                block.SelectionStart = index;
                block.SelectionEnd = index + word.Length;
                return block;
            }
        return null;
    }

    static T Themed<T>(T element, AvaloniaProperty property, string key) where T : StyledElement
    {
        element.Bind(property, element.GetResourceObservable(key));
        return element;
    }

    static T Muted<T>(T element) where T : StyledElement => Themed(element, TextElement.ForegroundProperty, "HdMuted");
}
