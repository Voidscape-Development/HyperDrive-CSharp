using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Mvvm;
using Dock.Model.Mvvm.Controls;
using HyperDrive.App.Services;
using HyperDrive.Core;

namespace HyperDrive.App.Docking;

/// <summary>A panel of the main window (one of HyperDrive.py's dock widgets): it can be moved,
/// tabbed, split, floated and closed, and shown again from the command bar. Panels are Dock
/// documents, whose tabs are on top like the Qt window's.</summary>
public abstract class AppPanel : Document
{
    protected AppPanel(AppServices app, string id, string title)
    {
        App = app;
        Id = id;
        Title = Tr.App(title);
        CanClose = true;
        CanFloat = true;
    }

    public AppServices App { get; }

    /// <summary>The panel's view, made once when it's first shown.</summary>
    public abstract Control CreateView();
}

/// <summary>Shows each panel with the view it makes.</summary>
public sealed class PanelTemplate : IDataTemplate
{
    readonly Dictionary<AppPanel, Control> _views = [];

    public bool Match(object? data) => data is AppPanel;

    // Kept, so a panel moved to another dock or window keeps its view and what's typed in it
    public Control? Build(object? data) => data is AppPanel p
        ? _views.TryGetValue(p, out var view) && view.Parent is null ? view : _views[p] = p.CreateView()
        : null;
}

/// <summary>A dock layout, as saved in workspaces: docks split horizontally or vertically, tabs of
/// panels by id (the active one too), with their proportions. Hidden has the panels that
/// were closed; a panel it doesn't name either (one added since) is shown.</summary>
public sealed record DockNode(string Kind, string? Orientation = null, double Proportion = double.NaN,
    List<string>? Panels = null, string? Active = null, List<DockNode>? Children = null, List<string>? Hidden = null);

/// <summary>Builds the main window's dock layout from the panels, and workspaces from it.</summary>
public sealed class DockFactory(IReadOnlyList<AppPanel> panels) : Factory
{
    public IReadOnlyList<AppPanel> Panels { get; } = panels;

    /// <summary>Every panel in one set of tabs, the first one shown (HyperDrive.py's tabified docks).</summary>
    public static DockNode DefaultLayout(IEnumerable<AppPanel> panels) =>
        new("split", "Horizontal", Children: [new("tabs", Panels: [.. panels.Select(p => p.Id)])]);

    public override IRootDock CreateLayout() => Build(DefaultLayout(Panels));

    /// <summary>The layout a node describes. Panels it doesn't name are closed.</summary>
    public IRootDock Build(DockNode node)
    {
        var byId = Panels.ToDictionary(p => p.Id);
        IDockable? Make(DockNode n)
        {
            switch (n.Kind)
            {
                case "tabs":
                    var tabs = (n.Panels ?? []).Where(byId.ContainsKey).Select(id => (IDockable)byId[id]).ToList();
                    return tabs.Count == 0 ? null : Tabs(tabs, n.Proportion, n.Active);
                case "splitter":
                    return new ProportionalDockSplitter();
                default:
                    var children = (n.Children ?? []).Select(Make).OfType<IDockable>().ToList();
                    // No two splitters side by side, nor one at an end, once docks were dropped
                    for (var i = children.Count - 1; i >= 0; i--)
                        if (children[i] is IProportionalDockSplitter && (i == 0 || i == children.Count - 1 || children[i - 1] is IProportionalDockSplitter))
                            children.RemoveAt(i);
                    return new ProportionalDock
                    {
                        Orientation = n.Orientation == "Vertical" ? Orientation.Vertical : Orientation.Horizontal,
                        Proportion = n.Proportion, VisibleDockables = CreateList([.. children]),
                        ActiveDockable = children.FirstOrDefault(c => c is not IProportionalDockSplitter),
                    };
            }
        }
        var main = Make(node) ?? new ProportionalDock { VisibleDockables = CreateList<IDockable>() };
        main.Id = "Main";
        var root = CreateRootDock();
        root.Id = "Root";
        root.IsCollapsable = false;
        root.VisibleDockables = CreateList(main);
        root.ActiveDockable = root.DefaultDockable = main;
        return root;
    }

    /// <summary>A layout's description, without its floating windows (their panels go back in).</summary>
    public DockNode Describe(IRootDock root)
    {
        static DockNode? Node(IDockable d) => d switch
        {
            IDocumentDock t => new("tabs", Proportion: t.Proportion,
                Panels: [.. (t.VisibleDockables ?? []).Select(p => p.Id)], Active: t.ActiveDockable?.Id),
            IProportionalDockSplitter => new("splitter"),
            IProportionalDock p => new("split", p.Orientation.ToString(), p.Proportion,
                Children: [.. (p.VisibleDockables ?? []).Select(Node).OfType<DockNode>()]),
            _ => null,
        };
        var main = root.VisibleDockables?.FirstOrDefault() is { } m ? Node(m) : null;
        var node = main ?? new DockNode("split", "Horizontal", Children: []);
        // Floating panels are docked in a tool dock of their own, at the end
        var floating = (root.Windows ?? []).SelectMany(w => PanelIds(w.Layout)).ToList();
        if (floating.Count > 0) node = node with { Children = [.. node.Children ?? [], new("splitter"), new("tabs", Panels: floating)] };
        var shown = ShownPanels(root);
        return node with { Hidden = [.. Panels.Select(p => p.Id).Where(id => !shown.Contains(id))] };
    }

    static IEnumerable<string> PanelIds(IDockable? dockable) => dockable switch
    {
        AppPanel p => [p.Id],
        IDock d => (d.VisibleDockables ?? []).SelectMany(PanelIds),
        _ => [],
    };

    /// <summary>The panels shown somewhere in the layout, floating ones included.</summary>
    public static HashSet<string> ShownPanels(IRootDock root) =>
        [.. PanelIds(root).Concat((root.Windows ?? []).SelectMany(w => PanelIds(w.Layout)))];

    DocumentDock Tabs(List<IDockable> panels, double proportion = double.NaN, string? active = null) => new()
    {
        VisibleDockables = CreateList([.. panels]), Proportion = proportion, CanCreateDocument = false,
        ActiveDockable = panels.FirstOrDefault(t => t.Id == active) ?? panels[0],
    };

    /// <summary>Shows a closed panel again, in the first set of tabs (or a new one).</summary>
    public void Show(IRootDock root, AppPanel panel)
    {
        if (ShownPanels(root).Contains(panel.Id)) return;
        if (FindDockable(root, d => d is IDocumentDock) is IDocumentDock dock)
        {
            AddDockable(dock, panel);
            SetActiveDockable(panel);
        }
        else if (root.VisibleDockables?.FirstOrDefault() is IDock main)
        {
            AddDockable(main, Tabs([panel]));
            InitLayout(root);
        }
    }

    public override void InitLayout(IDockable layout)
    {
        HostWindowLocator = new() { [nameof(IDockWindow)] = () => new HostWindow() };
        base.InitLayout(layout);
    }
}

/// <summary>
/// Named arrangements of the panels (CommandBar.py's Workspaces), saved in the settings under
/// "workspaces" (Qt kept them in its own registry settings, in a format only Qt reads). The
/// arrangement in use when the program closes is restored when it starts.
/// </summary>
public sealed class Workspaces(SettingsManager settings)
{
    static readonly JsonSerializerOptions Options = new(Json.Options)
        { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public event Action? Changed;

    public Dictionary<string, DockNode> Saved() => (settings.Get("workspaces.saved") as JsonObject ?? [])
        .Select(p => (p.Key, Node: Read(p.Value))).Where(p => p.Node is not null).ToDictionary(p => p.Key, p => p.Node!);

    /// <summary>The workspace last loaded or saved ("" for none, or one that was deleted).</summary>
    public string Current => settings.Get<string?>("workspaces.current", null) is { } c && Saved().ContainsKey(c) ? c : "";

    static DockNode? Read(JsonNode? node)
    {
        try { return node.Deserialize<DockNode>(Options); }
        catch (Exception e) when (e is JsonException or NotSupportedException) { return null; }
    }

    static JsonNode? Write(DockNode node) => JsonSerializer.SerializeToNode(node, Options);

    public DockNode? Load(string name)
    {
        if (!Saved().TryGetValue(name, out var node)) return null;
        SetCurrent(name);
        return node;
    }

    public void Save(string name, DockNode layout)
    {
        var saved = settings.Get("workspaces.saved") as JsonObject ?? [];
        saved[name] = Write(layout);
        settings.Set("workspaces.saved", saved);
        SetCurrent(name);
    }

    public void Delete(string name)
    {
        var saved = settings.Get("workspaces.saved") as JsonObject ?? [];
        saved.Remove(name);
        settings.Set("workspaces.saved", saved);
        Changed?.Invoke();
    }

    public void Reset() => SetCurrent("");

    /// <summary>The arrangement the program closed with, restored when it starts.</summary>
    public DockNode? Last => Read(settings.Get("workspaces.last"));
    public void SaveLast(DockNode layout) => settings.Set("workspaces.last", Write(layout));

    void SetCurrent(string name)
    {
        settings.Set("workspaces.current", name);
        Changed?.Invoke();
    }
}
