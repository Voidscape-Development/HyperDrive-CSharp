using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Controls;
using HyperDrive.App.Services;
using HyperDrive.Core;

namespace HyperDrive.App.Windows.PlayerDatabase;

/// <summary>An item of the window's dropdowns: its text, its data (the Qt models' UserRole data)
/// and an image, as a path from the program's folder.</summary>
public sealed record Item(string Text, JsonObject Data, string? Icon = null)
{
    public override string ToString() => Text;

    /// <summary>Python's str() of a value, "" for none.</summary>
    public static string Str(JsonNode? node) => node is null ? "" : Json.PyText(node);

    /// <summary>The countries, the blank one first.</summary>
    public static List<Item> Countries(AppServices app) =>
        [new("", []), .. app.Countries.All.Select(p => new Item(
            $"{Str(p.Value["display_name"])} / {Str(p.Value["en_name"])} ({p.Key})", app.Countries.GetBasicCountryInfo(p.Key)))];

    /// <summary>A country's states, the blank one first.</summary>
    public static List<Item> States(AppServices app, string? countryCode) =>
        [new("", []), .. (string.IsNullOrEmpty(countryCode) ? null : app.Countries.GetStates(countryCode) ?? [])?
            .Where(p => p.Value is JsonObject).Select(p => new Item($"{Str(p.Value!["name"])} ({p.Key})", p.Value!.AsObject())) ?? []];

    /// <summary>The loaded game's characters, with their first stock icon, the blank one first.</summary>
    public static List<Item> Characters(AppServices app) =>
        [new("", []), .. app.Games.CharacterItems.Select(i => new Item(i.Text, i.Data, StockIcon(app, Str(i.Data["en_name"]), null)))];

    /// <summary>A character's skins, with their stock icons.</summary>
    public static List<Item> Skins(AppServices app, string enName)
    {
        var numbers = app.Games.Skins.GetValueOrDefault(enName)?.ToList() ?? [];
        return [.. (app.Games.SkinItems.GetValueOrDefault(enName) ?? []).Select((s, n) =>
            new Item(s.Text, s.Data, StockIcon(app, enName, n < numbers.Count ? numbers[n] : -1)))];
    }

    /// <summary>A character's stock icon for a skin (its first when skin is null).</summary>
    public static string? StockIcon(AppServices app, string enName, int? skin)
    {
        var icons = app.Games.StockIcons.GetValueOrDefault(enName);
        var path = skin is { } s ? icons?.GetValueOrDefault(s) : icons?.Values.FirstOrDefault();
        return string.IsNullOrEmpty(path) ? null : path;
    }

    /// <summary>Shows an Item with its image.</summary>
    public static IDataTemplate Template(AppServices app, double size) => new FuncDataTemplate<Item>((item, _) =>
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (item?.Icon is { } icon && !icon.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
            && ImagePreview.Load(app.Media.Full(icon), (int)size * 2) is { } image)
            row.Children.Add(new Image { Source = image, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = item?.Text ?? "", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        return row;
    });
}
