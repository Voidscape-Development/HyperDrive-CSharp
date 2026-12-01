using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using HyperDrive.App.Theming;
using HyperDrive.Core;
using HyperDrive.Core.Players;

namespace HyperDrive.App.Controls;

/// <summary>A social platform's label: its icon (assets/icons/socials), with its name as tooltip,
/// or its name when it has none (SocialsWidget.py's SetPlatformIcon).</summary>
public static class PlatformIcon
{
    public static bool Has(string platform) => File.Exists(Path.Combine(Icon.Folder, "socials", platform + ".svg"));

    public static Control Label(string platform)
    {
        var name = Socials.Label(platform);
        Control label = Has(platform)
            ? new Icon { Kind = "socials/" + platform, VerticalAlignment = VerticalAlignment.Center }
            : new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(label, name);
        return label;
    }
}

/// <summary>Edits a player's socials, one field per platform (SocialsWidget.py's SocialsDialog).</summary>
public sealed class SocialsDialog : Window
{
    bool _accepted;

    /// <summary>The field of each platform: the known platforms, then any other the player has.</summary>
    public Dictionary<string, TextBox> Edits { get; } = [];

    public SocialsDialog(JsonObject socials)
    {
        Title = Tr.App("Socials");
        MinWidth = 340;
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("HdWindow").ToBinding();

        socials = Core.Players.Socials.Clean(socials);
        var known = Core.Players.Socials.Platforms.Select(p => p.Key).ToList();
        var form = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 10, RowSpacing = 6 };
        var row = 0;
        foreach (var platform in known.Concat(socials.Select(p => p.Key).Where(p => !known.Contains(p))))
        {
            var name = Core.Players.Socials.Label(platform);
            var edit = new TextBox { Name = $"social_{platform}", Text = socials[platform] is { } handle ? Json.PyText(handle) : "", PlaceholderText = name, MinWidth = 260 };
            ToolTip.SetTip(edit, name);
            var label = PlatformIcon.Label(platform);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            form.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Grid.SetRow(label, row);
            Grid.SetRow(edit, row++);
            Grid.SetColumn(edit, 1);
            form.Children.AddRange([label, edit]);
            Edits[platform] = edit;
        }

        var ok = new Button { Content = Tr.App("OK"), IsDefault = true, Classes = { "accent" } };
        ok.Click += (_, _) => { _accepted = true; Close(); };
        var cancel = new Button { Content = Tr.App("Cancel"), IsCancel = true };
        cancel.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 14,
            Children = { form, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } } },
        };
    }

    public JsonObject Socials() => Core.Players.Socials.Clean(new JsonObject(Edits.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)(p.Value.Text ?? "")))));

    /// <summary>The socials edited, or null when cancelled.</summary>
    public async Task<JsonObject?> Edit(Window owner)
    {
        await ShowDialog(owner);
        return _accepted ? Socials() : null;
    }
}

/// <summary>
/// The button next to a player's Twitter field that edits their other socials (SocialsWidget.py's
/// SocialsButton). Twitter stays in its own field; this keeps the others. Changed is raised when
/// they're edited from here, Twitter included.
/// </summary>
public sealed class SocialsButton : Button
{
    JsonObject _others = [];

    /// <summary>The player's Twitter field.</summary>
    public TextBox? TwitterBox { get; set; }

    public event Action? Changed;

    protected override Type StyleKeyOverride => typeof(Button);

    public SocialsButton()
    {
        Name = "socials";
        MinWidth = 32;
        Padding = new Thickness(6, 4);
        VerticalAlignment = VerticalAlignment.Stretch;
        Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window owner && await new SocialsDialog(Socials()).Edit(owner) is { } socials)
                ApplyEdit(socials);
        };
        UpdateText();
    }

    string Twitter => TwitterBox?.Text ?? "";

    /// <summary>Every social, Twitter first.</summary>
    public JsonObject Socials()
    {
        var socials = new JsonObject { ["twitter"] = Twitter };
        foreach (var (platform, handle) in _others) socials[platform] = handle?.DeepClone();
        return Core.Players.Socials.Clean(socials);
    }

    public JsonObject Others => _others.DeepClone().AsObject();

    /// <summary>Replaces the socials other than Twitter; notify raises Changed when they're different.</summary>
    public void SetOthers(JsonNode? others, bool notify = true)
    {
        var cleaned = Core.Players.Socials.Clean(others);
        cleaned.Remove("twitter");
        var same = Json.SameValue(cleaned, _others);
        _others = cleaned;
        UpdateText();
        if (!same && notify) Changed?.Invoke();
    }

    /// <summary>Adds socials' platforms other than Twitter, keeping the ones only this player has.</summary>
    public void MergeOthers(JsonNode? socials) => SetOthers(Core.Players.Socials.Merge(_others, socials));

    public void Clear() => SetOthers(null);

    /// <summary>What the dialog does once OK'd: Twitter goes to its field, the others here.</summary>
    public void ApplyEdit(JsonObject socials)
    {
        socials = Core.Players.Socials.Clean(socials);
        var twitter = socials["twitter"] is { } handle ? Json.PyText(handle) : "";
        socials.Remove("twitter");
        _others = socials;
        if (TwitterBox is not null && twitter != Twitter) TwitterBox.Text = twitter;
        UpdateText();
        Changed?.Invoke();
    }

    /// <summary>"+" and the number of other socials, with them all in the tooltip.</summary>
    public void UpdateText()
    {
        Content = _others.Count > 0 ? $"+{_others.Count}" : "+";
        var lines = Socials().Select(p => $"{Core.Players.Socials.Label(p.Key)}: {Json.PyText(p.Value)}");
        ToolTip.SetTip(this, string.Join("\n", [Tr.App("Other socials (Twitch, YouTube, Instagram...)"), .. lines]));
    }

    public string Text => Content as string ?? "";
}
