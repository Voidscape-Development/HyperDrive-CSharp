using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using HyperDrive.App.Services;
using static HyperDrive.Core.Helpers.DisplayControlsHelper;

namespace HyperDrive.App.Panels;

/// <summary>The Display Controls panel (DisplayControls.py's widget): a checkbox for each group and
/// layout folder, checked while it's shown, with links to copy for a Stream Deck.</summary>
public partial class DisplayControlsView : UserControl
{
    readonly AppServices _app;
    readonly DisplayControls _controls;
    bool _updating;

    public DisplayControlsView(AppServices app)
    {
        InitializeComponent();
        _app = app;
        _controls = app.WebActions.DisplayControls;
        GroupsHeader.SetValue(ToolTip.TipProperty, Tr.App("Layouts with ?display=<group> in their URL are also hidden with their group"));
        ShowAll.Click += (_, _) => _controls.SetAll(ActionShow);
        HideAll.Click += (_, _) => _controls.SetAll(ActionHide);
        RefreshFolders.Click += (_, _) => _controls.RefreshFolders();
        Filter.TextChanged += (_, _) => ApplyFilter();
        AddGroup.Click += (_, _) => AddGroupClicked();
        GroupName.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) AddGroupClicked();
        };
        GroupsHeader.ContextMenu = Menu(null, null);
        FoldersHeader.ContextMenu = Menu(null, null);
        // Changes can come from the web server's threads
        void Changed() => Avalonia.Threading.Dispatcher.UIThread.Post(Update);
        AttachedToVisualTree += (_, _) => { _controls.Changed += Changed; Update(); };
        DetachedFromVisualTree += (_, _) => _controls.Changed -= Changed;
        Update();
    }

    /// <summary>The checkboxes of the groups and folders, as their state is now.</summary>
    public IEnumerable<CheckBox> Boxes => Groups.Children.Concat(Folders.Children).OfType<CheckBox>();

    /// <summary>A checkbox's folder or group (a TextBlock shows it: as a label, _ would be an access key).</summary>
    public sealed record Entry(string Kind, string Name);

    public static string NameOf(CheckBox box) => ((Entry)box.Tag!).Name;

    void Update()
    {
        var state = _controls.State();
        _updating = true;
        try
        {
            Fill(Groups, KindGroup, (JsonObject)state["groups"]!);
            Fill(Folders, KindFolder, (JsonObject)state["folders"]!);
        }
        finally { _updating = false; }
        ApplyFilter();
    }

    void Fill(StackPanel panel, string kind, JsonObject values)
    {
        var items = panel.Children.OfType<CheckBox>().ToDictionary(NameOf);
        foreach (var (name, box) in items)
            if (!values.ContainsKey(name)) panel.Children.Remove(box);
        var index = 0;
        foreach (var (name, shown) in values.OrderBy(p => p.Key.ToLowerInvariant(), StringComparer.Ordinal))
        {
            if (!items.TryGetValue(name, out var box))
            {
                box = new CheckBox { Content = new TextBlock { Text = name }, Tag = new Entry(kind, name), ContextMenu = Menu(kind, name) };
                box.IsCheckedChanged += (_, _) => Checked(box);
                panel.Children.Insert(index, box);
            }
            box.IsChecked = shown is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.False;
            index++;
        }
    }

    void Checked(CheckBox box)
    {
        if (_updating) return;
        var entry = (Entry)box.Tag!;
        _controls.Set(entry.Kind, entry.Name, box.IsChecked == true ? ActionShow : ActionHide);
    }

    void ApplyFilter()
    {
        var text = (Filter.Text ?? "").Trim().ToLowerInvariant();
        foreach (var box in Boxes) box.IsVisible = text == "" || NameOf(box).ToLowerInvariant().Contains(text);
    }

    void AddGroupClicked()
    {
        if (NormalizeGroupName(GroupName.Text) is { Length: > 0 } name) _controls.AddGroups([name]);
        GroupName.Text = "";
    }

    // =====================================================
    // LINKS
    // =====================================================
    /// <summary>A link of the web server, for a Stream Deck.</summary>
    public string DisplayUrl(string path) =>
        $"http://127.0.0.1:{_app.Settings.Get("general.webserver_port", 5500)}{string.Join("/", path.Split('/').Select(Uri.EscapeDataString))}";

    ContextMenu Menu(string? kind, string? name)
    {
        var menu = new ContextMenu();
        var named = kind is not null;
        var basePath = named ? $"/display/{kind}/{name}" : "/display/all";
        foreach (var (action, label) in new[] { (ActionToggle, "Copy toggle link"), (ActionShow, "Copy show link"), (ActionHide, "Copy hide link") })
            menu.Items.Add(Item(Tr.App(label), () => Copy(DisplayUrl($"{basePath}/{action}"))));
        if (named) menu.Items.Add(Item(Tr.App("Copy state link"), () => Copy(DisplayUrl(basePath))));
        if (kind == KindGroup)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Item(Tr.App("Copy layout URL parameter"), () => Copy($"?display={name}")));
            menu.Items.Add(Item(Tr.App("Remove group"), () => _controls.RemoveGroup(name)));
        }
        return menu;
    }

    static MenuItem Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    void Copy(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) _ = clipboard.SetTextAsync(text);
    }
}
