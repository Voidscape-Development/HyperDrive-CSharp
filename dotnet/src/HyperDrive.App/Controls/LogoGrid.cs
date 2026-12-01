using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using HyperDrive.Core.Helpers;

namespace HyperDrive.App.Controls;

/// <summary>The images in a logo folder (sponsor logos, team logos): add, rename and delete them
/// (PlayerMediaTabs.py's LogoGridTab).</summary>
public sealed class LogoGrid : DockPanel
{
    /// <summary>A logo: its name (as typed in HyperDrive) and path from the program's folder.</summary>
    public sealed record Logo(string Name, string Path)
    {
        public override string ToString() => Name;
    }

    readonly AppServices _app;
    readonly string _folder;
    readonly Func<string, string> _pathFor;
    readonly TextBox _search = new() { PlaceholderText = Tr.App("Search...") };
    readonly ListBox _grid = new() { SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent };
    readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center };
    readonly Button _rename = new() { Content = Tr.App("Rename...") };
    readonly Button _delete = new() { Content = IconText("cancel", Tr.App("Delete")) };
    List<Logo> _all = [];

    /// <param name="folder">The folder, from the program's folder (MediaHelper.SponsorLogoDir...).</param>
    /// <param name="pathFor">Where the logo of a name goes (MediaHelper.SponsorLogoPath...).</param>
    public LogoGrid(AppServices app, string folder, Func<string, string> pathFor, string hint)
    {
        (_app, _folder, _pathFor) = (app, folder, pathFor);
        Margin = new Thickness(12);
        _grid.ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel());
        _grid.ItemTemplate = new FuncDataTemplate<Logo>((logo, _) => Tile(logo));
        _grid.SelectionChanged += (_, _) => UpdateButtons();
        _grid.DoubleTapped += (_, _) => _ = Rename();
        _search.OnTextSet(() => Filter());
        Ask.OnFilesDropped(_grid, paths => _ = AddImages(paths), imagesOnly: true);

        var add = new Button { Content = Tr.App("Add...") };
        add.Click += async (_, _) =>
        {
            var paths = await Ask.OpenFiles(this, Tr.App("Add logos"), true, Ask.Images);
            if (paths.Count > 0) await AddImages(paths);
        };
        _rename.Click += (_, _) => _ = Rename();
        _delete.Click += (_, _) => _ = Delete();
        var open = new Button { Content = Tr.App("Open folder") };
        open.Click += (_, _) => Ask.OpenFolder(this, _app.Media.Full(_folder));

        var top = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 8), Children = { _search, new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, Classes = { "muted" } } } };
        var buttons = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { add, _rename, _delete, open } };
        SetDock(right, Avalonia.Controls.Dock.Right);
        buttons.Children.AddRange([right, _count]);
        SetDock(top, Avalonia.Controls.Dock.Top);
        SetDock(buttons, Avalonia.Controls.Dock.Bottom);
        var frame = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = _grid };
        frame[!Border.BorderBrushProperty] = frame.GetResourceObservable("HdBorder").ToBinding();
        Children.AddRange([top, buttons, frame]);
        AttachedToVisualTree += (_, _) => Refresh();
        UpdateButtons();
    }

    static StackPanel IconText(string icon, string text) => new()
    {
        Orientation = Orientation.Horizontal, Spacing = 6, Children = { new Icon { Kind = icon }, new TextBlock { Text = text } },
    };

    Control Tile(Logo? logo)
    {
        var tile = new StackPanel { Width = 120, Spacing = 4, Margin = new Thickness(2) };
        if (logo is null) return tile;
        ToolTip.SetTip(tile, logo.Name + ".png");
        tile.Children.Add(new Image { Source = ImagePreview.Load(_app.Media.Full(logo.Path), 192), Width = 96, Height = 96 });
        tile.Children.Add(new TextBlock { Text = logo.Name, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap });
        return tile;
    }

    // =====================================================
    // LOGO LIST
    // =====================================================
    /// <summary>The logos shown (the search hides the others).</summary>
    public IReadOnlyList<Logo> Logos => _grid.ItemsSource as List<Logo> ?? [];
    public List<string> Selected => [.. _grid.SelectedItems?.OfType<Logo>().Select(l => l.Name) ?? []];
    public string CountText => _count.Text ?? "";

    public void Refresh(IEnumerable<string>? select = null)
    {
        var selected = (select ?? Selected).ToHashSet();
        _all = [.. _app.Media.ListPngs(_folder).Select(name => new Logo(name, $"{_folder}/{name}.png"))];
        _count.Text = string.Format(Tr.App("{0} logos"), _all.Count);
        Filter(selected);
    }

    void Filter(HashSet<string>? selected = null)
    {
        selected ??= [.. Selected];
        var text = _search.Text ?? "";
        var shown = _all.Where(l => l.Name.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        _grid.ItemsSource = shown;
        foreach (var logo in shown.Where(l => selected.Contains(l.Name))) _grid.SelectedItems?.Add(logo);
        UpdateButtons();
    }

    public void Select(params string[] names)
    {
        _grid.SelectedItems?.Clear();
        foreach (var logo in Logos.Where(l => names.Contains(l.Name))) _grid.SelectedItems?.Add(logo);
    }

    void UpdateButtons()
    {
        var count = _grid.SelectedItems?.Count ?? 0;
        _rename.IsEnabled = count == 1;
        _delete.IsEnabled = count > 0;
    }

    // =====================================================
    // EDITING LOGOS
    // =====================================================
    async Task<string?> AskName(string title, string @default)
    {
        var name = (await Ask.Text(this, title, Tr.App("Name, as typed in HyperDrive:"), @default))?.Trim();
        return string.IsNullOrEmpty(name) ? null : name;
    }

    public async Task AddImages(IEnumerable<string> paths)
    {
        var added = new List<string>();
        foreach (var source in paths)
        {
            var name = await AskName(Tr.App("Add logo"), Path.GetFileNameWithoutExtension(source));
            if (name is null) continue;
            var destination = _pathFor(name);
            if (!await Ask.Overwrite(this, _app.Media, destination)) continue;
            try { _app.Media.SaveImageAsPng(source, destination); }
            catch (IOException e)
            {
                await Ask.Error(this, e.Message);
                continue;
            }
            added.Add(Path.GetFileNameWithoutExtension(destination));
        }
        if (added.Count == 0) return;
        _app.Media.NotifyChanged();
        Refresh(added);
    }

    public async Task Rename()
    {
        if (_grid.SelectedItems?.OfType<Logo>().ToList() is not [var logo]) return;
        var name = await AskName(Tr.App("Rename logo"), logo.Name);
        if (name is null) return;
        var destination = _pathFor(name);
        if (destination == logo.Path) return;
        // Only the case changed: the same file on Windows and macOS
        var sameFile = Path.GetFileName(destination).Equals(Path.GetFileName(logo.Path), StringComparison.OrdinalIgnoreCase);
        if (!sameFile && !await Ask.Overwrite(this, _app.Media, destination)) return;
        try { File.Move(_app.Media.Full(logo.Path), _app.Media.Full(destination), true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Ask.Error(this, e.Message);
            return;
        }
        _app.Media.NotifyChanged();
        Refresh([Path.GetFileNameWithoutExtension(destination)]);
    }

    public async Task Delete()
    {
        var selected = _grid.SelectedItems?.OfType<Logo>().ToList() ?? [];
        if (selected.Count == 0) return;
        var text = selected.Count > 1 ? string.Format(Tr.App("Delete {0} logos?"), selected.Count) : string.Format(Tr.App("Delete {0}?"), selected[0].Name);
        if (!await Ask.YesNo(this, Tr.App("Delete"), text)) return;
        foreach (var logo in selected) _app.Media.Remove(logo.Path);
        _app.Media.NotifyChanged();
        Refresh([]);
    }

    public static LogoGrid SponsorLogos(AppServices app) => new(app, MediaHelper.SponsorLogoDir, MediaHelper.SponsorLogoPath,
        Tr.App("A player gets the logo of the sponsor typed for them, e.g. HD. With more than one sponsor (HD | GG), the logo of all of them if there is one, otherwise each one's. Drop images here to add them."));

    public static LogoGrid TeamLogos(AppServices app) => new(app, MediaHelper.TeamLogoDir, MediaHelper.TeamLogoPath,
        Tr.App("A team on the scoreboard gets the logo named after its team name. Drop images here to add them."));
}
