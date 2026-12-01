using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Threading;
using HyperDrive.App.Controls;
using HyperDrive.App.Services;
using HyperDrive.Core;
using HyperDrive.Core.Helpers;

namespace HyperDrive.App.Windows.PlayerDatabase;

/// <summary>
/// The people with media, and the media of the one picked (PlayerMediaTabs.py's PlayerMediaTab):
/// the players of the database and anyone with an avatar or a custom data folder.
/// </summary>
public partial class PlayerMediaTab : UserControl
{
    /// <summary>Someone in the list: sponsor, tag, their avatar and notes.</summary>
    public sealed record Person(string Team, string Name, string? Avatar, string Notes)
    {
        public override string ToString() => Team != "" ? $"{Team} {Name}" : Name;
    }

    readonly AppServices _app;

    static string Str(System.Text.Json.Nodes.JsonNode? node) => node is null ? "" : Json.PyText(node);
    List<Person> _people = [];
    bool _selecting;

    public PlayerMediaEditor Editor { get; }

    public PlayerMediaTab() : this(null!) { }

    public PlayerMediaTab(AppServices app)
    {
        _app = app;
        InitializeComponent();
        Editor = new PlayerMediaEditor(app);
        if (app is null) return;
        EditorHolder.Content = Editor;
        People.ItemTemplate = new FuncDataTemplate<Person>((person, _) => PersonView(person));
        Search.OnTextSet(() => Filter());
        OnlyWithFiles.IsCheckedChanged += (_, _) => RefreshList();
        People.SelectionChanged += (_, _) =>
        {
            if (!_selecting && People.SelectedItem is Person person) _ = Editor.SetPerson(person.Team, person.Name);
        };

        // A new avatar or custom data folder shows in the list
        void DbUpdated() => Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(this) is not null) RefreshList();
        });
        AttachedToVisualTree += (_, _) =>
        {
            app.Players.DbUpdated += DbUpdated;
            app.Media.Changed += DbUpdated;
            RefreshList();
            _ = Editor.LoadPerson();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            app.Players.DbUpdated -= DbUpdated;
            app.Media.Changed -= DbUpdated;
        };
    }

    Control PersonView(Person? person)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (person is null) return row;
        if (person.Notes != "") ToolTip.SetTip(row, person.Notes);
        if (person.Avatar is { } avatar && ImagePreview.Load(_app.Media.Full(avatar), 48) is { } image)
            row.Children.Add(new Image { Source = image, Width = 24, Height = 24 });
        else row.Children.Add(new Border { Width = 24, Height = 24 });
        row.Children.Add(new TextBlock { Text = person.ToString(), VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    /// <summary>The people shown (the search hides the others).</summary>
    public IReadOnlyList<Person> Shown => People.ItemsSource as List<Person> ?? [];

    /// <summary>Players in the database, and anyone with an avatar or a custom data folder.</summary>
    public void RefreshList()
    {
        var people = new Dictionary<(string, string), (string Team, string Name, bool InDb)>();
        void Add(string team, string name, bool inDb = false) => people.TryAdd((team.ToUpperInvariant(), name.ToUpperInvariant()), (team, name, inDb));

        foreach (var player in _app.Players.Snapshot().Values)
            if (Str(player["gamerTag"]) is { Length: > 0 } tag) Add(Str(player["prefix"]), tag, true);

        // Folders and avatars whose names are a known player's are theirs
        var known = new HashSet<string>();
        foreach (var (team, name, _) in people.Values)
        {
            known.Add(DynamicExport.FolderKey(name));
            known.Add(DynamicExport.FolderKey(team != "" ? $"{team} {name}" : name));
        }
        var customDir = _app.Media.Full(MediaHelper.CustomPlayerDir);
        if (Directory.Exists(customDir))
            foreach (var dir in new DirectoryInfo(customDir).EnumerateDirectories())
                if (!known.Contains(DynamicExport.FolderKey(dir.Name))) Add("", dir.Name);
        foreach (var stem in _app.Media.ListPngs(MediaHelper.AvatarDir))
            if (!known.Contains(DynamicExport.FolderKey(stem))) Add("", stem);

        _people = [];
        foreach (var (team, name, inDb) in people.Values)
        {
            var avatar = _app.Media.FindAvatar(team, name);
            var hasFolder = _app.Export.FindCustomFolder(name, team) is not null;
            if (OnlyWithFiles.IsChecked == true && avatar is null && !hasFolder) continue;
            List<string> notes = [];
            if (!inDb) notes.Add(Tr.App("Not in the player database"));
            if (hasFolder) notes.Add(Tr.App("Has custom data"));
            _people.Add(new Person(team, name, avatar, string.Join("\n", notes)));
        }
        _people.Sort((a, b) => string.Compare(a.ToString(), b.ToString(), StringComparison.CurrentCultureIgnoreCase));
        Filter();
    }

    void Filter()
    {
        var search = Search.Text ?? "";
        _selecting = true;
        People.ItemsSource = _people.Where(p => p.ToString().Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToList();
        _selecting = false;
    }
}
