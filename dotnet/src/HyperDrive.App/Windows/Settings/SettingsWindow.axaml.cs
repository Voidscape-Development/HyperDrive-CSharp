using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HyperDrive.App.Panels;
using HyperDrive.App.Services;
using HyperDrive.App.Theming;
using AppTheme = HyperDrive.App.Theming.Theme;
using HyperDrive.Core.Helpers;
using HyperDrive.Core.Tournament;

namespace HyperDrive.App.Windows.Settings;

/// <summary>
/// The settings (Settings/SettingsWindow.py): a sidebar listing the pages under headings, with a
/// search over every page and row, and the page shown beside it. Settings that take effect on
/// restart show a banner offering to restart. The window is made once and hidden when closed, so
/// it knows what changed since HyperDrive started.
/// </summary>
public partial class SettingsWindow : Window
{
    // Pages that were merged into others, so old links still open the right one
    static readonly Dictionary<string, string> PageAliases = new() { ["state-manager"] = "data" };
    // The most results the search lists
    const int MaxResults = 60;

    readonly AppServices _app;
    readonly Banner _restartBanner;
    // key -> the page's item in the sidebar
    readonly Dictionary<string, ListBoxItem> _pageKeys = [];
    readonly List<Setting> _restartSettings = [];

    /// <summary>(key, title, page) in the order they're listed.</summary>
    public List<(string Key, string Title, SettingsPage Page)> Pages { get; } = [];
    public AppearanceSettings Appearance { get; private set; } = null!;
    public TournamentTermsSettings Terms { get; private set; } = null!;
    public PronounSettings Pronouns { get; private set; } = null!;
    /// <summary>Every setting row's setting by key.</summary>
    public Dictionary<string, Setting> Settings { get; } = [];
    public Banner RestartBanner => _restartBanner;

    static string T(string text) => Tr.T("settings", text);

    public SettingsWindow(AppServices app)
    {
        _app = app;
        InitializeComponent();
        var scale = AppTheme.UiScale(app.Settings);
        Scaled.LayoutTransform = new ScaleTransform(scale, scale);

        SearchBox.TextChanged += (_, _) => Search(SearchBox.Text ?? "");
        SearchBox.KeyDown += SearchKeyDown;
        Nav.SelectionChanged += (_, _) => PageSelected();
        Results.Tapped += (_, _) => OpenResult(Results.SelectedItem as ListBoxItem);
        Results.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) OpenResult(Results.SelectedItem as ListBoxItem);
        };
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.F, KeyModifiers.Control), Command = new CommunityToolkit.Mvvm.Input.RelayCommand(FocusSearch) });

        _restartBanner = new Banner("", icon: "restart");
        _restartBanner.AddButton(T("Later")).Click += (_, _) => BannerBox.IsVisible = false;
        _restartBanner.AddButton(T("Restart now"), primary: true).Click += (_, _) => Restart();
        BannerBox.Child = _restartBanner;

        BuildPages();
        foreach (var setting in _restartSettings) setting.Changed += UpdateRestartBanner;
        Nav.SelectedIndex = 1;
    }

    /// <summary>Closed for good, with its owner or the program.</summary>
    public bool IsClosed { get; private set; }

    /// <summary>Hides instead of closing, so it can be shown again; closes with its owner.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        Terms.Flush();
        Appearance.SaveEdits();
        if (e.CloseReason == WindowCloseReason.WindowClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        IsClosed = true;
        base.OnClosed(e);
    }

    // =====================================================
    // BUILDING
    // =====================================================
    void Heading(string text) => Nav.Items.Add(new ListBoxItem { Content = text.ToUpperInvariant(), IsEnabled = false, Classes = { "heading" } });

    T AddPage<T>(string key, string title, string icon, T page) where T : SettingsPage
    {
        var item = new ListBoxItem
        {
            Tag = page,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { new Icon { Kind = icon }, new TextBlock { Text = title } } },
        };
        Nav.Items.Add(item);
        _pageKeys[key] = item;
        Pages.Add((key, title, page));
        return page;
    }

    void Track(IEnumerable<Setting> settings)
    {
        foreach (var setting in settings)
        {
            Settings[setting.Key] = setting;
            if (setting.Restart) _restartSettings.Add(setting);
        }
    }

    /// <summary>Adds the settings' rows to the group.</summary>
    void Rows(SettingsGroup group, params Setting[] settings)
    {
        Track(settings);
        foreach (var setting in settings) group.AddRow(setting.Row);
    }

    Setting New(string key, SettingType type, System.Text.Json.Nodes.JsonNode? @default, string title, string? description = null,
        Action? callback = null, int minimum = 1, int maximum = 99999, string? suffix = null, bool invert = false, bool restart = false,
        bool indent = false, string? placeholder = null, bool status = false) =>
        new(_app.Settings, key, type, @default, title, description, callback, minimum, maximum, suffix, invert, restart, indent, null, status, placeholder);

    static string Tg(string context, string text) => Tr.T(context, text);

    /// <summary>A scheduler job's interval from a setting in seconds, if the job is running.</summary>
    Action Interval(string job, string key, int @default, bool group = false) => () =>
    {
        var ms = _app.Settings.Get(key, @default) * 1000;
        if (group) _app.Scheduler.SetGroupInterval(job, ms);
        else if (_app.Scheduler.HasJob(job)) _app.Scheduler.SetInterval(job, ms);
    };

    void BuildPages()
    {
        const SettingType Toggle = SettingType.Toggle, Number = SettingType.Number, Password = SettingType.Password;

        // ---------------- HyperDrive ----------------
        Heading(T("HyperDrive"));

        var page = new SettingsPage(T("General"), T("Tournament data and how often HyperDrive gets it."));
        Rows(page.AddGroup(T("Tournament data")),
            New("general.profanity_filter", Toggle, true, Tg("settings.general", "Profanity filter"),
                Tg("settings.general", "Masks offensive words in the tags, sponsors, names and handles of players loaded from a tournament")),
            New("general.completed_sets_pull_interval", Number, Scheduler.CompletedSetsDefaultIntervalSecs,
                Tg("settings.completed_sets_pull_interval", "Pull completed sets every"), Tg("settings.completed_sets_pull_interval", "While Auto pull is on"),
                Interval(TournamentDataManager.CompletedSetsJob, "general.completed_sets_pull_interval", Scheduler.CompletedSetsDefaultIntervalSecs),
                minimum: Scheduler.CompletedSetsMinIntervalSecs, suffix: "s"),
            New("general.bracket_auto_update_interval", Number, Scheduler.BracketAutoUpdateDefaultIntervalSecs,
                Tg("settings.bracket_auto_update_interval", "Update the bracket every"),
                Tg("settings.bracket_auto_update_interval", "While the bracket's Auto update is on"),
                Interval(BracketManager.Job, "general.bracket_auto_update_interval", Scheduler.BracketAutoUpdateDefaultIntervalSecs),
                minimum: Scheduler.BracketAutoUpdateMinIntervalSecs, suffix: "s"));
        AddPage("general", T("General"), "settings", page);

        Appearance = new AppearanceSettings(_app);
        Track(Appearance.Settings);
        AddPage("appearance", T("Appearance"), "palette", Appearance);

        page = new SettingsPage(T("Web pages & PIN"),
            T("HyperDrive's web pages, for your phone or a second screen: the remote scoreboard, the dashboard and the players' pages."));
        Rows(page.AddGroup(),
            New("general.webserver_port", Number, 5500, Tg("settings.general", "Web server port"),
                Tg("settings.general", "The pages are at http://<this computer>:<port>"), minimum: 1, maximum: 65535, restart: true),
            New("general.dashboard_pin", Password, "", Tg("settings.general", "Web dashboard PIN"),
                Tg("settings.general", "Each browser asks for it once. Empty: no PIN. The players' pages never ask."),
                placeholder: Tg("settings.general", "No PIN")));
        AddPage("web-pages", T("Web pages & PIN"), "globe", page);

        // ---------------- On stream ----------------
        Heading(T("On stream"));

        // Scoreboard settings are stored under general, where they were before they got their own page
        page = new SettingsPage(T("Scoreboard"), T("How sets load onto the scoreboards and stay up to date while they're played."));
        var autoUpdate = New("general.disable_autoupdate", Toggle, false, Tg("settings.disable_autoupdate", "Update the loaded set automatically"),
            Tg("settings.disable_autoupdate", "Games, characters and stages from start.gg or parry.gg while the set is played"), invert: true);
        var interval = New("general.scoreboard_auto_update_interval", Number, Scheduler.ScoreboardAutoUpdateDefaultIntervalSecs,
            Tg("settings.scoreboard_auto_update_interval", "Check every"),
            callback: Interval(Scheduler.ScoreboardAutoUpdateGroup, "general.scoreboard_auto_update_interval", Scheduler.ScoreboardAutoUpdateDefaultIntervalSecs, group: true),
            minimum: Scheduler.ScoreboardAutoUpdateMinIntervalSecs, suffix: "s", indent: true).EnabledBy(autoUpdate);
        Rows(page.AddGroup(T("Set updates")), autoUpdate, interval,
            New("general.disable_scoreupdate", Toggle, false, Tg("settings.disable_scoreupdate", "Update the score automatically"),
                Tg("settings.disable_scoreupdate", "Off: the score only changes when you or the stage striking app change it"), invert: true),
            // Until start.gg gives offline events a best-of too
            New("general.startgg_default_best_of", Number, 0, Tg("settings.startgg_default_best_of", "Default best-of for start.gg sets"),
                Tg("settings.startgg_default_best_of", "For sets start.gg doesn't give one, like offline events' sets, so their games can be reported. 0: leave it as it is"),
                minimum: 0, maximum: 99),
            New("general.force_no_mains_on_new_set_loads", Toggle, false, Tg("settings.force_no_mains_on_new_set_loads", "Fill in characters when a set loads"),
                Tg("settings.force_no_mains_on_new_set_loads", "From the players' mains and the set's games. Off: the characters picked stay"), invert: true),
            New("general.tracking_next_set_delay", Number, Scheduler.TrackingNextSetDefaultDelaySecs,
                Tg("settings.tracking_next_set_delay", "Wait before loading a tracked stream's next set"),
                Tg("settings.tracking_next_set_delay", "Holds it while the current set isn't over. 0 loads it at once."), minimum: 0, suffix: "s"));
        Rows(page.AddGroup(T("Stage striking app")),
            New("general.control_score_from_stage_strike", Toggle, true, Tg("settings.control_score_from_stage_strike", "Players can change the score")),
            // Sent to the stage strike page with its data (WebServerActions.ruleset)
            New("general.stage_strike_ask_characters", Toggle, true, Tg("settings.stage_strike_ask_characters", "Ask for the next game's characters after each game")));
        Rows(page.AddGroup(T("Player info")),
            New("general.local_player_data", Toggle, false, Tg("settings.local_player_data", "Use the local player database for socials, pronouns and location"),
                Tg("settings.local_player_data", "Sets, the stream queue and station sets load without them. Players not in the database yet are looked up once and saved to it.")),
            New("general.disable_overwrite", Toggle, false, Tg("settings.disable_overwrite", "Keep values already in the player database"),
                Tg("settings.disable_overwrite", "Off: loading a set updates saved players with the newest info"), restart: true));
        AddPage("scoreboard", T("Scoreboard"), "scoreboard", page);

        page = new SettingsPage(T("Player cards"), T("What new player and commentator cards show. Each card can change it."));
        (string Key, string Title)[] shown =
        [
            ("show_name", Tg("settings.show_name", "Real name")), ("show_social", Tg("settings.show_social", "Social media")),
            ("show_seed", Tg("settings.show_seed", "Seed")), ("show_birthday", Tg("settings.show_birthday", "Birthday")),
            ("show_location", Tg("settings.show_location", "Location")), ("show_characters", Tg("settings.show_characters", "Characters")),
            ("show_pronouns", Tg("settings.show_pronouns", "Pronouns")), ("show_additional", Tg("settings.show_additional", "Additional info")),
        ];
        Rows(page.AddGroup(T("Show on new cards")), [.. shown.Select(s => New("display_options." + s.Key, Toggle, true, s.Title))]);
        Rows(page.AddGroup(T("Compact cards")),
            New("display_options.compact_players", Toggle, false, Tg("settings.compact_players", "Compact player cards")),
            New("display_options.compact_commentators", Toggle, false, Tg("settings.compact_commentators", "Compact commentator cards")));
        AddPage("display-options", T("Player cards"), "person", page);

        page = new SettingsPage(T("Character select"), T("The rows above every character in the character grid."));
        Rows(page.AddGroup(),
            New("character_picker.show_mains", Toggle, true, Tg("settings.character_picker", "Show the player's mains")),
            New("character_picker.show_recent", Toggle, true, Tg("settings.character_picker", "Show recently picked characters")));
        AddPage("character-select", T("Character select"), "grid", page);

        page = new SettingsPage(T("Crew battles"), T("What a new crew or team battle starts with."));
        Rows(page.AddGroup(),
            New("general.team_battle_default_stocks", Number, 3, Tg("settings.team_battle_default_stocks", "Starting stocks per player"),
                Tg("settings.team_battle_default_stocks", "Stock Pool battles")),
            New("general.team_battle_default_first_to", Number, 2, Tg("settings.team_battle_default_first_to", "Games to win a matchup"),
                Tg("settings.team_battle_default_first_to", "First To battles")));
        AddPage("crew-battles", T("Crew battles"), "people", page);

        page = new SettingsPage(T("Match & phase names"),
            T("Rename the match and phase names of the scoreboard's dropdowns and of sets loaded from start.gg, and add your own."));
        page.Fill(Terms = new TournamentTermsSettings(_app.Locale));
        AddPage("match-names", T("Match & phase names"), "list", page);

        page = new SettingsPage(T("Pronouns"));
        page.Fill(Pronouns = new PronounSettings(_app.Pronouns));
        AddPage("pronouns", T("Pronouns"), "chat", page);

        // ---------------- Connections ----------------
        Heading(T("Connections"));

        // parry.gg isn't ported, so only start.gg's key
        page = new SettingsPage(T("API keys"), Tg("settings.api_keys", "Keys are saved as plain text in user_data/settings.json."));
        Rows(page.AddGroup(),
            New("api_keys.startgg", Password, "", Tg("settings.api_keys", "start.gg token"),
                Tg("settings.api_keys", "For reporting sets, calling them and assigning streams. Create one at start.gg > Developer Settings, with an account that's an admin of the tournament."),
                status: true));
        AddPage("api-keys", T("API keys"), "key", page);

        page = new SettingsPage(T("start.gg reporting"),
            T("Reporting sets to start.gg from the scoreboard's Games window. Needs the start.gg token of API keys."));
        Rows(page.AddGroup(),
            New("startgg_reporting.live_updates", Toggle, true, Tg("settings.startgg_reporting", "Send each game to start.gg as it's played"),
                Tg("settings.startgg_reporting", "Lets viewers follow the set on start.gg. Off: games are sent when the set is reported. Uses one request per change.")),
            New("startgg_reporting.mark_in_progress", Toggle, true, Tg("settings.startgg_reporting", "Mark sets as in progress when they're loaded on a scoreboard")),
            New("startgg_reporting.confirm_report", Toggle, true, Tg("settings.startgg_reporting", "Ask before reporting a set")));
        AddPage("startgg-reporting", T("start.gg reporting"), "startgg", page);

        // Reporting sets from the web pages (WebReporting.py)
        page = new SettingsPage(T("Web reporting"), T("Players report their sets' results from /report, for an admin to approve."));
        var stations = New("web_reporting.stations_enabled", Toggle, true, Tg("settings.web_reporting", "Accept results from player reporting stations"),
            Tg("settings.web_reporting", "Players' results wait on the Approval page until an admin approves them."));
        Rows(page.AddGroup(), stations,
            New("web_reporting.station_pin", Password, "", Tg("settings.web_reporting", "Reporting station PIN"),
                Tg("settings.web_reporting", "Asked once by each reporting station. Empty: no PIN. The admin pages use the web dashboard PIN."),
                indent: true, placeholder: Tg("settings.web_reporting", "No PIN")).EnabledBy(stations),
            New("web_reporting.refresh_interval", Number, 30, Tg("settings.web_reporting", "Get the sets from start.gg every"),
                Tg("settings.web_reporting", "While a reporting page is open"), minimum: 10, suffix: "s"));
        AddPage("web-reporting", T("Web reporting"), "station", page);

        // ---------------- Advanced ----------------
        Heading(T("Advanced"));

        page = new SettingsPage(T("Data & file export"), T("The data HyperDrive sends to the layouts and writes to files."));
        Rows(page.AddGroup(),
            New("general.custom_player_export", Toggle, true, Tg("settings.custom_player_export", "Send custom player data to the layouts"),
                Tg("settings.custom_player_export", "The files in user_data/custom_player_export, in a folder named after a player's tag (or sponsor and tag). Changes show up on stream within a second."),
                _app.Export.SettingChanged),
            New("general.disable_export", Toggle, false, Tg("settings.disable_export", "Write the layouts' data to the out folder"),
                Tg("settings.disable_export", "For other software that reads HyperDrive's files. The layouts don't need it."), invert: true),
            New("general.statemanager_logging", Toggle, false, Tg("settings.general", "Log every change of the layouts' data"),
                Tg("settings.general", "For troubleshooting. Makes the log much longer.")));
        AddPage("data", T("Data & file export"), "db", page);
    }

    // =====================================================
    // PAGES
    // =====================================================
    /// <summary>Shows the page with that key if given (e.g. "api-keys", used by the guide's links).</summary>
    public void Open(string? key = null)
    {
        if (key is not null && _pageKeys.GetValueOrDefault(PageAliases.GetValueOrDefault(key, key)) is { } item)
        {
            SearchBox.Text = "";
            Nav.SelectedItem = item;
        }
    }

    void PageSelected()
    {
        if ((Nav.SelectedItem as ListBoxItem)?.Tag is SettingsPage page) PageHost.Content = page;
    }

    public SettingsPage? CurrentPage => PageHost.Content as SettingsPage;

    // =====================================================
    // SEARCH
    // =====================================================
    void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    void SearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SearchBox.Text is { Length: > 0 })
        {
            SearchBox.Text = "";
            e.Handled = true;
        }
        else if (e.Key == Key.Down && Results.IsVisible && Results.ItemCount > 0)
        {
            Results.SelectedIndex = 0;
            (Results.ContainerFromIndex(0) as Control ?? Results).Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            OpenFirstResult();
            e.Handled = true;
        }
    }

    public void Search(string text)
    {
        if (SearchBox.Text != text) SearchBox.Text = text;
        var words = text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Nav.IsVisible = words.Length == 0;
        Results.IsVisible = words.Length > 0;
        if (words.Length == 0) return;
        Results.Items.Clear();
        foreach (var (_, title, page) in Pages)
        {
            var pageText = $"{title} {page.DescriptionText}".ToLowerInvariant();
            if (words.All(pageText.Contains)) AddResult(title, T("Page"), page, null);
            foreach (var row in page.Rows())
                if (words.All(row.SearchText().Contains)) AddResult(row.Title, title, page, row);
            if (Results.ItemCount >= MaxResults) break;
        }
        if (Results.ItemCount == 0) Results.Items.Add(new ListBoxItem { Content = T("No settings match"), IsEnabled = false });
    }

    void AddResult(string title, string where, SettingsPage page, SettingRow? row)
    {
        var item = new ListBoxItem
        {
            Tag = (page, row),
            Content = new StackPanel
            {
                Spacing = 1,
                Children = { new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap }, new TextBlock { Text = where, FontSize = 12, Classes = { "muted" }, TextTrimming = TextTrimming.CharacterEllipsis } },
            },
        };
        ToolTip.SetTip(item, $"{where} › {title}");
        Results.Items.Add(item);
    }

    /// <summary>The results the search lists (title, where).</summary>
    public IEnumerable<(SettingsPage Page, SettingRow? Row)> SearchResults() =>
        Results.Items.OfType<ListBoxItem>().Select(i => i.Tag).OfType<(SettingsPage, SettingRow?)>();

    void OpenResult(ListBoxItem? item)
    {
        if (item?.Tag is not (SettingsPage page, var row)) return;
        var nav = _pageKeys[Pages.First(p => p.Page == page).Key];
        Nav.SelectedItem = nav;
        PageHost.Content = page;
        if (row is SettingRow r) page.ShowRow(r);
    }

    public void OpenFirstResult()
    {
        if (Results.IsVisible && Results.ItemCount > 0) OpenResult(Results.Items[0] as ListBoxItem);
    }

    // =====================================================
    // RESTART
    // =====================================================
    void UpdateRestartBanner()
    {
        var changed = _restartSettings.Count(s => !Core.Json.SameValue(s.Value(), s.StartValue));
        BannerBox.IsVisible = changed > 0;
        if (changed == 0) return;
        _restartBanner.SetText(changed == 1
            ? T("1 change takes effect after HyperDrive restarts.")
            : string.Format(T("{0} changes take effect after HyperDrive restarts."), changed));
    }

    public bool RestartBannerShown => BannerBox.IsVisible;

    /// <summary>Closes HyperDrive and starts it again once it's closed.</summary>
    public static void Restart()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        var path = Environment.ProcessPath;
        var args = Environment.GetCommandLineArgs().Skip(1).ToList();
        var folder = Directory.GetCurrentDirectory();
        desktop.Exit += (_, _) =>
        {
            if (path is null) return;
            try
            {
                var start = new ProcessStartInfo(path) { WorkingDirectory = folder, UseShellExecute = false };
                // Run through dotnet (dotnet HyperDrive.App.dll): the program is its first argument
                if (Path.GetFileNameWithoutExtension(path) == "dotnet") start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
                foreach (var arg in args) start.ArgumentList.Add(arg);
                Process.Start(start);
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { }
        };
        if (desktop.MainWindow is { } main) main.Close();
        else desktop.Shutdown();
    }
}
