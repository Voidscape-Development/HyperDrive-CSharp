using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>An item of a dropdown: the text shown, the data it stands for (the Qt models'
/// UserRole data) and an image, as a path from the program's folder.</summary>
public sealed record Option(string Text, JsonObject? Data, string? Icon = null)
{
    public override string ToString() => Text;
}

/// <summary>
/// The lists every player card and scoreboard picks from, made once and shared: countries, the
/// game's characters, skins and variants, the player database's tags, pronouns, phase and match
/// names. Each list has its blank item first, as the Qt models had. Changed says which list was
/// made again, on the UI thread.
/// </summary>
public sealed class ScoreboardLists
{
    readonly AppServices _app;
    readonly Dictionary<string, Bitmap?> _images = [];

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppServices, ScoreboardLists> Lists = [];

    /// <summary>The program's lists, shared by the panels' player cards (made the first time).</summary>
    public static ScoreboardLists Shared(AppServices app) => Lists.GetValue(app, a => new ScoreboardLists(a));

    public ScoreboardLists(AppServices app)
    {
        _app = app;
        Build();
        app.Games.GameLoaded += () => Post(() => { BuildCharacters(); Changed?.Invoke(nameof(Characters)); });
        app.Countries.Updated += () => Post(() => { BuildCountries(); Changed?.Invoke(nameof(Countries)); });
        app.Players.DbUpdated += () => Post(() => { BuildTags(); Changed?.Invoke(nameof(Tags)); });
        app.Pronouns.Changed += () => Post(() => { Pronouns = [.. app.Pronouns.List]; Changed?.Invoke(nameof(Pronouns)); });
        app.Locale.TermsChanged += () => Post(() => { BuildNames(); Changed?.Invoke(nameof(PhaseNames)); });
    }

    static void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    public event Action<string>? Changed;

    public List<Option> Countries { get; private set; } = [];
    public List<Option> Characters { get; private set; } = [];
    public List<Option> Variants { get; private set; } = [];
    public Dictionary<string, List<Option>> Skins { get; private set; } = [];
    public List<string> Tags { get; private set; } = [];
    public List<string> Pronouns { get; private set; } = [];
    public List<string> PhaseNames { get; private set; } = [];
    public List<string> MatchNames { get; private set; } = [];

    void Build()
    {
        BuildCountries();
        BuildCharacters();
        BuildTags();
        BuildNames();
        Pronouns = [.. _app.Pronouns.List];
    }

    void BuildCountries()
    {
        var countries = new List<Option> { new("", []) };
        foreach (var (code, country) in _app.Countries.All)
        {
            var info = _app.Countries.GetBasicCountryInfo(code);
            countries.Add(new($"{Py.Str(country["display_name"])} / {Py.Str(country["en_name"])} ({code})", info, Py.Text(info?["asset"])));
        }
        foreach (var flag in _app.Countries.CustomFlags())
            countries.Add(new(Py.Str(flag["display_name"]), flag, Py.Str(flag["asset"])));
        Countries = countries;
    }

    /// <summary>A country's states, the blank one first.</summary>
    public List<Option> States(JsonObject? country)
    {
        var code = Py.Str(country?["code"]);
        var states = new List<Option> { new("", []) };
        // Looked up by the country's key, which is its code but for countries named by initials
        var key = _app.Countries.All.FirstOrDefault(p => Py.Str(p.Value["code"]) == code).Key;
        foreach (var (stateCode, node) in key is null ? [] : _app.Countries.GetStates(key) ?? [])
        {
            if (node is not JsonObject state) continue;
            var data = state.DeepClone().AsObject();
            // Windows has trouble with files named CON.png: _CON.png
            var path = $"./assets/state_flag/{key}/{(stateCode == "CON" ? "_CON" : stateCode)}.png";
            data["asset"] = File.Exists(Path.Combine(_app.Root, path)) ? path : null;
            states.Add(new($"{Py.Str(state["name"])} ({stateCode})", data, Py.Text(data["asset"])));
        }
        return states;
    }

    void BuildCharacters()
    {
        var games = _app.Games;
        Characters = [new("", null), .. games.CharacterItems.Select(i =>
            new Option(i.Text, i.Data, Icon(games.StockIcons.GetValueOrDefault(Py.Str(i.Data["en_name"]))?.GetValueOrDefault(0))))];
        Variants = [new("", null), .. games.VariantItems.Select(i => new Option(i.Text, i.Data, Py.Text(i.Data["icon_path"]) is { Length: > 0 } p ? p : null))];
        Skins = games.SkinItems.ToDictionary(p => p.Key, p =>
        {
            // The items are the character's skin numbers, in order
            var numbers = games.Skins.GetValueOrDefault(p.Key)?.ToList() ?? [];
            var icons = games.StockIcons.GetValueOrDefault(p.Key);
            return p.Value.Select((s, n) => new Option(s.Text, s.Data,
                Icon(n < numbers.Count ? icons?.GetValueOrDefault(numbers[n]) : null) ?? SkinIcon(s.Data))).ToList();
        });
    }

    static string? Icon(string? path) => string.IsNullOrEmpty(path) ? null : path;

    static string? SkinIcon(JsonObject skin) =>
        (skin["assets"] as JsonObject ?? []).Select(p => Py.Text(p.Value?["asset"])).FirstOrDefault(a => a != "");

    public bool HasVariants => Variants.Count > 1;

    void BuildTags() => Tags = [.. _app.Players.Snapshot().Keys.Order(StringComparer.OrdinalIgnoreCase)];

    void BuildNames()
    {
        PhaseNames = ["", .. _app.Locale.PhaseNameOptions()];
        MatchNames = ["", .. _app.Locale.MatchNameOptions()];
    }

    // =====================================================
    // IMAGES
    // =====================================================
    /// <summary>An image of the program's folder, or null when it can't be read (SVG flags aren't).</summary>
    public Bitmap? Image(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) return null;
        if (_images.TryGetValue(path, out var image)) return image;
        try
        {
            var full = Path.Combine(_app.Root, path);
            image = File.Exists(full) && new FileInfo(full).Length > 0 ? new Bitmap(full) : null;
        }
        catch (Exception) { image = null; }
        return _images[path] = image;
    }

    /// <summary>Shows an Option with its image.</summary>
    public IDataTemplate Template(double size) => new FuncDataTemplate<Option>((option, _) =>
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (option?.Icon is { } icon && Image(icon) is { } bitmap)
            row.Children.Add(new Image { Source = bitmap, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center });
        // SVG flags are drawn in their colors, as wide as they are
        else if (option?.Icon is { } svg && svg.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            row.Children.Add(new Theming.Icon { Source = Path.Combine(_app.Root, svg), Width = size * 1.5, Height = size, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = option?.Text ?? "", VerticalAlignment = VerticalAlignment.Center, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis });
        return row;
    });
}
