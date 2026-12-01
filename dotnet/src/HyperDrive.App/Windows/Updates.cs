using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Services;
using HyperDrive.Core;
using Microsoft.Extensions.Logging;

using DockSide = Avalonia.Controls.Dock;

namespace HyperDrive.App.Windows;

/// <summary>
/// The program's version (Helpers/VersionHelper.py), the newest release on GitHub
/// (HyperDrive.py's FetchLatestRelease) and the alerts feed (AlertNotification.py).
/// </summary>
public sealed partial class UpdateChecker(string root, HttpClient http, string? repository, ILogger? log = null)
{
    /// <summary>The GitHub repository ("owner/name") HyperDrive is published from. Unset until the
    /// project moves to its new repository, which leaves the updater and the alerts as stubs.</summary>
    public const string? Repository = null;

    public string? RepositoryName => repository;

    /// <summary>assets/versions.json, or {} if it can't be read.</summary>
    public JsonObject Versions()
    {
        try { return JsonNode.Parse(File.ReadAllText(Path.Combine(root, "assets", "versions.json")))?.AsObject() ?? []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log?.LogError("Local version file not found");
            return [];
        }
    }

    public string ProgramVersion(string fallback = "?") => Versions()["program"] is JsonValue v ? Json.PyText(v) : fallback;

    /// <summary>GitHub's latest release.</summary>
    public async Task<JsonObject> LatestReleaseAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases/latest");
        // GitHub's API turns down requests without one
        request.Headers.UserAgent.ParseAdd("HyperDrive");
        using var response = await http.SendAsync(request, timeout.Token);
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token))?.AsObject() ?? [];
    }

    /// <summary>Whether latest is newer than current, compared as versions (1.10.0 is newer than
    /// 1.9.0, 1.0.0 newer than 1.0.0rc1). False when either isn't a version.</summary>
    public static bool IsNewer(string current, string latest) =>
        ParseVersion(current) is { } a && ParseVersion(latest) is { } b && Compare(a, b) < 0;

    static int Compare((Version Number, string Pre) a, (Version Number, string Pre) b)
    {
        var numbers = a.Number.CompareTo(b.Number);
        if (numbers != 0) return numbers;
        // A pre-release comes before its release
        if (a.Pre == "" || b.Pre == "") return (a.Pre == "" ? 1 : 0) - (b.Pre == "" ? 1 : 0);
        return string.CompareOrdinal(a.Pre, b.Pre);
    }

    static (Version, string)? ParseVersion(string text)
    {
        var match = VersionRegex().Match(text.Trim());
        if (!match.Success) return null;
        var parts = match.Groups[1].Value.Split('.').Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToList();
        while (parts.Count < 2) parts.Add(0);
        var version = parts.Count switch
        {
            2 => new Version(parts[0], parts[1]),
            3 => new Version(parts[0], parts[1], parts[2]),
            _ => new Version(parts[0], parts[1], parts[2], parts[3]),
        };
        return (version, match.Groups[2].Value.TrimStart('-', '.', '_').ToLowerInvariant());
    }

    [GeneratedRegex(@"^[vV]?(\d+(?:\.\d+){0,3})((?:[-._]?(?:a|b|c|rc|alpha|beta|pre|preview|dev|post)\.?\d*)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionRegex();

    // =====================================================
    // ALERTS
    // =====================================================
    string ReadPath => Path.Combine(root, "user_data", "alerts_read.json");

    /// <summary>The alerts of the feed not read yet, shown from their dateStart until their dateEnd.</summary>
    public async Task<List<(string Id, string Text)>> AlertsAsync()
    {
        // Older versions named it alerts_red.json
        var old = Path.Combine(root, "user_data", "alerts_red.json");
        if (File.Exists(old)) File.Move(old, ReadPath, overwrite: true);
        if (!File.Exists(ReadPath)) await File.WriteAllTextAsync(ReadPath, "[]");
        if (repository is null) return [];

        var alerts = JsonNode.Parse(await http.GetStringAsync($"https://raw.githubusercontent.com/{repository}/main/assets/alerts.json"))?.AsObject() ?? [];
        var read = ReadIds();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        return [.. alerts.Where(a => !read.Contains(a.Key)
                && !(Json.Number(a.Value?["dateStart"]) is { } start && start != 0 && now < start)
                && !(Json.Number(a.Value?["dateEnd"]) is { } end && end != 0 && now > end))
            .Select(a => (a.Key, a.Value?["alert"] is JsonValue text ? Json.PyText(text) : ""))];
    }

    HashSet<string> ReadIds()
    {
        try { return [.. (JsonNode.Parse(File.ReadAllText(ReadPath)) as JsonArray ?? []).Select(n => n is null ? "" : Json.PyText(n))]; }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { return []; }
    }

    /// <summary>An alert won't be shown again.</summary>
    public void MarkRead(string id)
    {
        var read = new JsonArray([.. ReadIds().Append(id).Distinct().Select(i => (JsonNode)i)]);
        File.WriteAllText(ReadPath, read.ToJsonString());
    }
}

/// <summary>Checking for a newer version (HyperDrive.py's CheckForUpdates) and the alerts.</summary>
public static partial class AppWindows
{
    /// <summary>The menu's "Check for updates": says whether there's a newer version, and offers it.</summary>
    public static async Task CheckForUpdates(AppServices app, Window owner)
    {
        var updates = State(app).Updates;
        if (updates.RepositoryName is null)
        {
            await Dialogs.Message(owner, Tr.App("Info"), Tr.App("Updates aren't available for HyperDrive yet."));
            return;
        }
        JsonObject? release = null;
        try { release = await updates.LatestReleaseAsync(); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            await Dialogs.Message(owner, Tr.App("Warning"), Tr.App("Failed to fetch version from github:") + "\n" + e.Message);
            return;
        }
        var current = updates.ProgramVersion("0.0");
        var latest = release["tag_name"] is JsonValue tag ? Json.PyText(tag) : "0.0";
        if (!UpdateChecker.IsNewer(current, latest))
        {
            await Dialogs.Message(owner, Tr.App("Info"), Tr.App("You're already using the latest version"));
            return;
        }
        var notes = new MarkdownView();
        notes.Show(Core.Help.Wiki.Parse(release["body"] is JsonValue body ? Json.PyText(body) : ""));
        notes.LinkClicked += href => OpenUrl(owner, href);
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock { Text = Tr.App("New version available:") + $" {current} → {latest}", FontWeight = FontWeight.SemiBold });
        content.Children.Add(new ScrollViewer { Content = notes, MaxHeight = 360 });
        content.Children.Add(new TextBlock
        {
            Text = Tr.App("Update to latest version?") + "\n\n" + Tr.App("NOTE: This will open a new tab in your browser and close HyperDrive."),
            TextWrapping = TextWrapping.Wrap,
        });
        if (!await Dialogs.Ask(owner, Tr.App("Updater"), content, Tr.App("Update"))) return;
        // The releases page in the browser, and HyperDrive closes so it can be replaced
        OpenUrl(owner, $"https://github.com/{updates.RepositoryName}/releases/latest");
        (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    /// <summary>The check at startup: off the UI thread, and only the menu says when there's a newer version.</summary>
    internal static async Task CheckForUpdatesQuietly(WindowsState state)
    {
        if (state.Updates.RepositoryName is null) return;
        try
        {
            var release = await Task.Run(state.Updates.LatestReleaseAsync);
            var latest = release["tag_name"] is JsonValue tag ? Json.PyText(tag) : "0.0";
            if (!UpdateChecker.IsNewer(state.Updates.ProgramVersion("0.0"), latest)) return;
            state.NewVersion = latest;
            state.RaiseChanged();
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            state.App.Log.LogWarning("Couldn't check for updates: {Error}", e.Message);
        }
    }

    /// <summary>The alerts not read yet, one after the other (AlertNotification.py).</summary>
    internal static async Task ShowAlerts(WindowsState state, Window owner)
    {
        List<(string Id, string Text)> alerts;
        try { alerts = await Task.Run(state.Updates.AlertsAsync); }
        catch (Exception e)
        {
            state.App.Log.LogError(e, "Couldn't load the alerts");
            return;
        }
        for (var i = 0; i < alerts.Count; i++)
        {
            var text = new TextBlock { Text = alerts[i].Text, TextWrapping = TextWrapping.Wrap, MinWidth = 460, MinHeight = 120 };
            var ok = await Dialogs.Ask(owner, Tr.App("Notifications ({0}/{1})").Replace("{0}", $"{i + 1}").Replace("{1}", $"{alerts.Count}"),
                text, Tr.App("OK"), Tr.App("Remind later"));
            if (ok) state.Updates.MarkRead(alerts[i].Id);
        }
    }
}

/// <summary>Small dialogs: a message, or a question with two answers.</summary>
public static class Dialogs
{
    public static Task Message(Window owner, string title, string text) => Views.InputDialog.Show(owner, title, text);

    /// <summary>True when the first button is pressed.</summary>
    public static async Task<bool> Ask(Window owner, string title, object content, string yes, string? no = null)
    {
        var window = new Window
        {
            Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, MaxWidth = 640,
        };
        var result = false;
        var yesButton = new Button { Content = yes, IsDefault = true, Classes = { "accent" } };
        yesButton.Click += (_, _) => { result = true; window.Close(); };
        var noButton = new Button { Content = no ?? Tr.App("Cancel"), IsCancel = true };
        noButton.Click += (_, _) => window.Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(yesButton);
        buttons.Children.Add(noButton);
        var panel = new DockPanel { Margin = new Avalonia.Thickness(16) };
        DockPanel.SetDock(buttons, DockSide.Bottom);
        buttons.Margin = new Avalonia.Thickness(0, 12, 0, 0);
        panel.Children.Add(buttons);
        panel.Children.Add(content as Control ?? new TextBlock { Text = content.ToString(), TextWrapping = TextWrapping.Wrap });
        window.Content = panel;
        await window.ShowDialog(owner);
        return result;
    }
}
