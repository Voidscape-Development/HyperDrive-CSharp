using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using HyperDrive.App.Services;
using HyperDrive.Core;
using HyperDrive.Core.Tournament;

namespace HyperDrive.App.Panels;

public partial class TournamentInfoView : UserControl
{
    /// <summary>What the "Sent to layouts" list shows, in order.</summary>
    static readonly string[] SummaryKeys =
    [
        "tournamentName", "eventName", "tagline", "startAt", "endAt", "timezone", "numEntrants", "numAttendees",
        "locationType", "address", "cityState", "shortLink", "hashtag", "discord", "logo", "banner",
    ];

    static readonly Dictionary<string, string> ProviderNames = new() { ["StartGG"] = "start.gg", ["ParryGG"] = "parry.gg" };

    /// <summary>Below this width, the side column goes under the form.</summary>
    public const double NarrowWidth = 820;

    readonly AppServices _app;
    readonly TournamentInfo _info;
    readonly Dictionary<string, Control> _fields = [];
    readonly List<FieldBlock> _blocks;
    readonly Dictionary<string, TextBlock> _summary = [];
    // Set while the fields are filled in from the values, so they don't send them back
    bool _filling;
    string? _bannerUrl;
    CancellationTokenSource? _bannerLoad;

    public TournamentInfoView() : this(null!, null!) { }

    public TournamentInfoView(AppServices app, TournamentInfo info)
    {
        InitializeComponent();
        (_app, _info) = (app, info);
        _blocks = [.. this.GetLogicalDescendants().OfType<FieldBlock>()];
        if (app is null) return;

        btClearInfo.SetValue(ToolTip.TipProperty, Tr.App("Empty every field, including the tournament's images"));
        LogoTile.SetValue(ToolTip.TipProperty, Tr.App("The tournament's logo. Drop an image here to use it instead."));
        cityState.SetValue(ToolTip.TipProperty, Tr.App("The venue's city and state, for layouts that don't show the whole address"));
        timezone.SetValue(ToolTip.TipProperty, Tr.App("The tournament's time zone, for layouts to show its local times"));
        timezone.ItemsSource = TimeZoneInfo.GetSystemTimeZones().Select(z => z.Id).Order().ToList();
        locationType.ItemsSource = TournamentInfo.LocationTypes.Select(t => Tr.App(t.Text)).ToList();

        foreach (var key in TournamentInfo.TextFields.Append(TournamentInfo.Tagline))
        {
            var field = this.FindControl<Control>(key)!;
            _fields[key] = field;
            field.LostFocus += (_, _) => CommitText(key);
            field.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) CommitText(key);
            };
        }
        foreach (var key in TournamentInfo.DateFields)
        {
            var field = this.FindControl<CalendarDatePicker>(key)!;
            _fields[key] = field;
            field.DisplayDateStart = TournamentInfo.MinDate.ToDateTime(TimeOnly.MinValue);
            // SelectedDateChanged only comes from the calendar, not from typing or code
            field.PropertyChanged += (_, e) =>
            {
                if (e.Property == CalendarDatePicker.SelectedDateProperty && !_filling && field.SelectedDate is { } date)
                    _info.SetDate(key, DateOnly.FromDateTime(date));
            };
        }
        foreach (var key in TournamentInfo.NumberFields.Keys)
        {
            var field = this.FindControl<NumericUpDown>(key)!;
            _fields[key] = field;
            field.ValueChanged += (_, _) =>
            {
                if (!_filling) _info.SetNumber(key, (int)(field.Value ?? 0));
            };
        }
        _fields["locationType"] = locationType;
        locationType.SelectionChanged += (_, _) =>
        {
            if (!_filling && locationType.SelectedIndex >= 0) _info.SetChoice("locationType", TournamentInfo.LocationTypes[locationType.SelectedIndex].Value);
        };
        foreach (var block in _blocks)
        {
            var keys = block.KeyList.ToList();
            block.Revert.Click += (_, _) => _info.Revert(keys);
        }

        for (var i = 0; i < SummaryKeys.Length; i++)
        {
            Summary.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var name = new TextBlock { Text = SummaryKeys[i], Classes = { "muted" }, FontFamily = Mono, Margin = new Thickness(0, 3) };
            var value = new TextBlock { FontFamily = Mono, TextAlignment = TextAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3) };
            Grid.SetRow(name, i);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 2);
            Summary.Children.Add(name);
            Summary.Children.Add(value);
            _summary[SummaryKeys[i]] = value;
        }

        btClearInfo.Click += (_, _) => _info.ClearAll();
        btLoadInfoFromTournament.Click += (_, _) => _ = _app.Tournament.GetTournamentData();
        btLoadIconFile.Click += async (_, _) => await PickLogo();
        btDownloadIcon.Click += async (_, _) => await _info.DownloadIconAsync();
        btClearIcon.Click += (_, _) => _info.SetDefaultIcon();
        btRemoveBanner.Click += (_, _) => _info.SetBanner("");
        btRestoreBanner.Click += (_, _) => _info.RestoreBanner();
        CopyLink.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(shortLink.Text ?? "");
        };
        LogoTile.AddHandler(DragDrop.DragEnterEvent, (_, e) => LogoTile.Classes.Set("dragging", DroppedImage(e) is not null));
        LogoTile.AddHandler(DragDrop.DragLeaveEvent, (_, _) => LogoTile.Classes.Set("dragging", false));
        LogoTile.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            LogoTile.Classes.Set("dragging", false);
            if (DroppedImage(e) is { } path) _info.SetLogoFile(path);
        });
        Body.SizeChanged += (_, _) => UpdateNarrow();

        _info.Changed += () => Py.OnUi(Refresh);
        _info.LogoChanged += () => Py.OnUi(UpdateLogo);
        _info.LoadError += message => Py.OnUi(() => ShowError(message));
        _app.Tournament.TournamentChanged += () => Py.OnUi(Refresh);
        ActualThemeVariantChanged += (_, _) => Refresh();
        UpdateLogo();
        Refresh();
    }

    static readonly FontFamily Mono = new("Cascadia Mono, Consolas, DejaVu Sans Mono, Menlo, monospace");

    void CommitText(string key)
    {
        var field = _fields[key];
        var text = field is AutoCompleteBox box ? box.Text ?? "" : ((TextBox)field).Text ?? "";
        if (!_filling) _info.SetText(key, text);
    }

    static string? DroppedImage(DragEventArgs e) => e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath())
        .FirstOrDefault(p => p is not null && new[] { ".png", ".jpg", ".jpeg", ".bmp" }.Contains(Path.GetExtension(p).ToLowerInvariant()));

    async Task PickLogo()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Tr.App("Open Image"),
            FileTypeFilter = [new FilePickerFileType(Tr.App("Image Files")) { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp"] }],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) _info.SetLogoFile(path);
    }

    void ShowError(string message)
    {
        if (TopLevel.GetTopLevel(this) is Window window) _ = Views.InputDialog.Show(window, Tr.App("Error"), message);
    }

    // =====================================================
    // SHOWING THE VALUES
    // =====================================================
    /// <summary>Shows the values, what's edited, the header, the side column and the banner.</summary>
    public void Refresh()
    {
        _filling = true;
        try
        {
            foreach (var (key, field) in _fields)
            {
                var value = _info.FieldValue(key);
                switch (field)
                {
                    case TextBox box when box.Text != (string)value: box.Text = (string)value; break;
                    case AutoCompleteBox box when box.Text != (string)value: box.Text = (string)value; break;
                    case CalendarDatePicker date: date.SelectedDate = ((DateOnly)value).ToDateTime(TimeOnly.MinValue); break;
                    case NumericUpDown number when number.Value != (int)value: number.Value = (int)value; break;
                    case ComboBox combo: combo.SelectedIndex = Math.Max(Array.FindIndex(TournamentInfo.LocationTypes, t => t.Value == (string)value), 0); break;
                }
            }
        }
        finally { _filling = false; }

        foreach (var block in _blocks)
        {
            var edited = block.KeyList.Where(_info.IsEdited).ToList();
            block.Badge.IsVisible = block.Revert.IsVisible = edited.Count > 0;
            ToolTip.SetTip(block.Revert, edited.Count > 0
                ? Tr.App("Go back to the tournament's value: {0}").Replace("{0}", string.Join(", ", edited.Select(LoadedText))) : null);
            foreach (var key in block.KeyList) _fields[key].Classes.Set("edited", edited.Contains(key));
        }
        btRestoreBanner.IsVisible = _info.BannerRemoved;
        UpdateHeader();
        RefreshSummary();
        UpdateBanner();
    }

    string LoadedText(string key) => _info.Loaded.GetValueOrDefault(key) switch
    {
        DateOnly date => date.ToString("d", CultureInfo.CurrentCulture),
        string value when key == "locationType" => Tr.App(TournamentInfo.LocationTypes.FirstOrDefault(t => t.Value == value).Text ?? "Not set"),
        var value => value?.ToString() ?? "",
    };

    void UpdateHeader()
    {
        var provider = _app.Tournament.Provider;
        var source = provider is null ? "" : ProviderNames.GetValueOrDefault(provider.Name, "");
        LoadText.Text = source != "" ? Tr.App("Load from {0}").Replace("{0}", source) : Tr.App("Load from tournament");
        btLoadInfoFromTournament.IsEnabled = btDownloadIcon.IsEnabled = provider is not null;

        string title;
        List<string> parts;
        if (provider is null)
        {
            title = Tr.App("No tournament loaded");
            parts = [Tr.App("Fill these in by hand, or load a tournament to fill them in.")];
        }
        else if (_info.LoadedAt is null)
        {
            title = Tr.App("Not loaded from the tournament");
            parts = [Tr.App("{0} fills these in from the tournament.").Replace("{0}", LoadText.Text)];
        }
        else
        {
            title = source != "" ? Tr.App("Loaded from {0}").Replace("{0}", source) : Tr.App("Loaded from the tournament");
            parts = [provider.Url.Replace("https://", ""), Tr.App("at {0}").Replace("{0}", _info.LoadedAt.Value.ToString("t", CultureInfo.CurrentCulture))];
        }
        StatusDot.Fill = provider is not null && _info.LoadedAt is not null ? Brush("HdStatusOk") : Brush("HdDisabled");
        HeaderTitle.Text = title;
        HeaderDetail.Inlines = [new Avalonia.Controls.Documents.Run(string.Join(" · ", parts.Where(p => p != "")))];
        var edited = _info.EditedCount;
        if (edited > 0)
            HeaderDetail.Inlines.Add(new Avalonia.Controls.Documents.Run(" · " + (edited == 1 ? Tr.App("1 field changed by you")
                : Tr.App("{0} fields changed by you").Replace("{0}", edited.ToString()))) { Foreground = Brush("HdAccentText") });
    }

    IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var brush) ? brush as IBrush : null;

    void RefreshSummary()
    {
        var edited = SummaryKeys.Where(_info.IsEdited).ToHashSet();
        if (_info.BannerRemoved) edited.Add("banner");
        foreach (var (key, label) in _summary)
        {
            var value = _app.State.Get($"tournamentInfo.{key}");
            var text = value is null ? "" : Json.PyText(value);
            var empty = text == "" || text == "0" && key == "numEntrants";
            var shown = empty ? Tr.App("empty") : text;
            label.Text = edited.Contains(key) ? "● " + shown : shown;
            label.Foreground = Brush(edited.Contains(key) ? "HdAccentText" : empty ? "HdMuted" : "HdText");
            ToolTip.SetTip(label, text == "" ? null : text);
        }

        string Info(string key) => _app.State.Get($"tournamentInfo.{key}") is { } v ? Json.PyText(v) : "";
        PreviewName.Text = Info("tournamentName") is { Length: > 0 } name ? name : Tr.App("Tournament Name");
        var entrants = _app.State.Get("tournamentInfo.numEntrants") is { } n ? Json.Number(n) ?? 0 : 0;
        PreviewDetail.Text = string.Join(" · ", new[] { Info("eventName"), entrants > 0 ? Tr.App("{0} entrants").Replace("{0}", entrants.ToString(CultureInfo.InvariantCulture)) : "" }.Where(d => d != ""));
        PreviewLink.Text = Info("shortLink");
        PreviewLinkChip.IsVisible = PreviewLink.Text != "";
        PreviewTagline.Text = Info("tagline");
        // The window's background, darkened, as a stream would be
        Preview.Background = Brush("HdWindow") is ISolidColorBrush window
            ? new SolidColorBrush(Color.FromRgb((byte)(window.Color.R * 0.55), (byte)(window.Color.G * 0.55), (byte)(window.Color.B * 0.55))) : null;
    }

    /// <summary>Narrow: the side column goes under the form.</summary>
    void UpdateNarrow()
    {
        var narrow = Body.Bounds.Width < NarrowWidth;
        if (narrow == IsNarrow) return;
        Grid.SetColumn(Rail, narrow ? 0 : 1);
        Grid.SetRow(Rail, narrow ? 1 : 0);
        Rail.Width = narrow ? double.NaN : 280;
        Rail.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(14, 0, 0, 0);
    }

    public bool IsNarrow => Grid.GetRow(Rail) == 1;

    // =====================================================
    // LOGO AND BANNER
    // =====================================================
    void UpdateLogo()
    {
        var bitmap = LoadBitmap(Path.Combine(_app.Root, TournamentInfo.LogoPath));
        Logo.Source = PreviewLogo.Source = bitmap;
        // Something's wrong with the logo
        NoLogo.IsVisible = bitmap is null;
    }

    static Bitmap? LoadBitmap(string path)
    {
        try { return File.Exists(path) ? new Bitmap(new MemoryStream(File.ReadAllBytes(path))) : null; }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The banner, once it's loaded.</summary>
    public Bitmap? BannerBitmap => BannerImage.Source as Bitmap;

    void UpdateBanner()
    {
        var url = _app.State.Get("tournamentInfo.banner") is { } b ? Json.PyText(b) : "";
        btRemoveBanner.IsEnabled = url != "";
        if (url == _bannerUrl) return;
        _bannerUrl = url;
        _bannerLoad?.Cancel();
        BannerImage.Source = null;
        if (url == "")
        {
            BannerText.Text = Tr.App("No banner");
            return;
        }
        if (!url.StartsWith("http:") && !url.StartsWith("https:") && !url.StartsWith("file:"))
        {
            BannerText.Text = url;
            return;
        }
        BannerText.Text = Tr.App("Loading the banner…");
        var cancel = _bannerLoad = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            Bitmap? bitmap = null;
            try
            {
                var bytes = url.StartsWith("file:") ? await File.ReadAllBytesAsync(new Uri(url).LocalPath, cancel.Token)
                    : await _app.Http.GetByteArrayAsync(url, cancel.Token);
                bitmap = new Bitmap(new MemoryStream(bytes));
            }
            catch (Exception) when (!cancel.IsCancellationRequested) { }
            catch (OperationCanceledException) { return; }
            Py.OnUi(() =>
            {
                if (cancel.IsCancellationRequested) return;
                BannerImage.Source = bitmap;
                BannerText.Text = bitmap is null ? Tr.App("The banner could not be loaded") : "";
            });
        });
    }
}
