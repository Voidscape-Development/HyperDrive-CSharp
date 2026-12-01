using System.Globalization;
using System.Text.Json.Nodes;
using HyperDrive.Core.Locale;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace HyperDrive.Core.Tournament;

/// <summary>
/// What the Tournament Info tab sends to the layouts about the event itself (TournamentInfoWidget.py
/// without its widgets): tournamentInfo.* in the program state. It's filled in from the loaded
/// event (the manager's TournamentDataUpdated) and anything can be changed afterwards: a field
/// changed since the last load counts as edited, and can go back to the event's value.
/// <para>The fields' values are kept here as the widgets had them: text (string), dates (DateOnly),
/// numbers (int) and the location type (string). The UI shows them and calls Set... on edits.</para>
/// </summary>
public sealed class TournamentInfo
{
    public const string LogoPath = "./layout/logo.png";
    public const string Tagline = "tagline";
    public const string TaglineSetting = "tournament_info_tagline";

    // The fields, by their key in tournamentInfo (also the dashboard's names for them)
    public static readonly string[] TextFields = ["tournamentName", "eventName", "address", "cityState", "shortLink", "timezone", "hashtag", "discord"];
    public static readonly string[] DateFields = ["startAt", "endAt"];
    /// <summary>The number fields and their maximum.</summary>
    public static readonly Dictionary<string, int> NumberFields = new() { ["numEntrants"] = 99999, ["numAttendees"] = 999999 };
    public static readonly string[] ChoiceFields = ["locationType"];
    /// <summary>The location type's values, with their text.</summary>
    public static readonly (string Value, string Text)[] LocationTypes =
    [
        ("", "Not set"), (TournamentDataProvider.LocationOffline, "In person"),
        (TournamentDataProvider.LocationOnline, "Online"), (TournamentDataProvider.LocationHybrid, "Hybrid"),
    ];
    /// <summary>A date field's value until it's set (QDateEdit's minimum).</summary>
    public static readonly DateOnly MinDate = new(2000, 1, 1);
    /// <summary>Values that aren't fields but go as dates: "%x" in Python's C locale.</summary>
    static readonly string[] DateValues = ["endAt", "eventStartAt", "eventEndAt"];

    readonly StateManager _state;
    readonly SettingsManager _settings;
    readonly LocaleService _locale;
    readonly TournamentDataManager _manager;
    readonly string _root;
    readonly HttpClient _http;
    readonly ILogger _log;
    readonly Lock _lock = new();
    readonly Dictionary<string, object> _values = [];

    public TournamentInfo(string root, StateManager state, SettingsManager settings, LocaleService locale, TournamentDataManager manager,
        HttpClient? http = null, ILogger? logger = null)
    {
        (_root, _state, _settings, _locale, _manager, _http, _log) = (root, state, settings, locale, manager, http ?? StartGGHttp.Shared, logger ?? NullLogger.Instance);
        foreach (var key in TextFields) _values[key] = "";
        foreach (var key in DateFields) _values[key] = MinDate;
        foreach (var key in NumberFields.Keys) _values[key] = 0;
        foreach (var key in ChoiceFields) _values[key] = "";
        _values[Tagline] = "";
        // The text fields and the location type are sent from the start; the tagline is the
        // user's own, kept in the settings
        foreach (var key in TextFields) Send(key, "");
        foreach (var key in ChoiceFields) Send(key, "");
        SetText(Tagline, (string?)(_settings.Get(TaglineSetting) as JsonValue) ?? "");
        manager.TournamentDataUpdated += Load;
    }

    /// <summary>The values the last load from the event gave each field (and "banner"), to tell
    /// which ones were changed since.</summary>
    public Dictionary<string, object> Loaded { get; private set; } = [];
    public DateTime? LoadedAt { get; private set; }

    /// <summary>A field or the banner changed.</summary>
    public event Action? Changed;
    /// <summary>The event's data couldn't be shown: the message for the user.</summary>
    public event Action<string>? LoadError;
    /// <summary>layout/logo.png changed.</summary>
    public event Action? LogoChanged;

    public static bool IsField(string key) => TextFields.Contains(key) || DateFields.Contains(key) || NumberFields.ContainsKey(key)
        || ChoiceFields.Contains(key) || key == Tagline;

    void Send(string key, JsonNode? value) => _state.Set($"tournamentInfo.{key}", value);

    public object FieldValue(string key)
    {
        lock (_lock) return _values[key];
    }

    /// <summary>A date as the export language writes it short.</summary>
    public string DateText(DateOnly date)
    {
        CultureInfo culture;
        try { culture = CultureInfo.GetCultureInfo(_locale.ExportLocale); }
        catch (CultureNotFoundException) { culture = CultureInfo.InvariantCulture; }
        return date.ToString(culture.DateTimeFormat.ShortDatePattern, culture);
    }

    // =====================================================
    // EDITING
    // =====================================================
    /// <summary>A text field was edited (or the tagline). A hashtag loses its "#".</summary>
    public void SetText(string key, string text)
    {
        if (key == "hashtag") text = text.TrimStart('#');
        lock (_lock) _values[key] = text;
        Send(key, text);
        if (key == Tagline && (string?)(_settings.Get(TaglineSetting) as JsonValue) != text) _settings.Set(TaglineSetting, text);
        Changed?.Invoke();
    }

    /// <summary>Sent only when it changes, as a spin box does.</summary>
    public void SetNumber(string key, int value)
    {
        value = Math.Clamp(value, 0, NumberFields[key]);
        lock (_lock)
        {
            if ((int)_values[key] == value) return;
            _values[key] = value;
        }
        Send(key, value);
        Changed?.Invoke();
    }

    public void SetDate(string key, DateOnly date)
    {
        if (date < MinDate) date = MinDate;
        lock (_lock)
        {
            if ((DateOnly)_values[key] == date) return;
            _values[key] = date;
        }
        Send(key, DateText(date));
        Changed?.Invoke();
    }

    /// <summary>One of the choice's values; anything else picks the first one.</summary>
    public void SetChoice(string key, string? value)
    {
        value = LocationTypes.Any(t => t.Value == value) ? value! : "";
        lock (_lock)
        {
            if ((string)_values[key] == value) return;
            _values[key] = value;
        }
        Send(key, value);
        Changed?.Invoke();
    }

    /// <summary>Fields the web dashboard sets by key (WebDashboard.tournament_info_set): numbers
    /// as numbers, dates as yyyy-MM-dd (others are ignored), the location type if it's one.</summary>
    public void SetFromDashboard(JsonObject data)
    {
        foreach (var (key, value) in data)
        {
            if (NumberFields.ContainsKey(key)) SetNumber(key, TryPyInt(value) ?? 0);
            else if (DateFields.Contains(key))
            {
                if (DateOnly.TryParseExact(Text(value), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) SetDate(key, date);
            }
            else if (ChoiceFields.Contains(key))
            {
                if (LocationTypes.Any(t => t.Value == Text(value))) SetChoice(key, Text(value));
            }
            else if (IsField(key)) SetText(key, Text(value));
        }
    }

    // str(value or "")
    static string Text(JsonNode? value) => Json.Truthy(value) ? Json.PyText(value) : "";

    // =====================================================
    // CHANGES SINCE THE LAST LOAD
    // =====================================================
    public bool IsEdited(string key)
    {
        lock (_lock) return IsField(key) && Loaded.TryGetValue(key, out var loaded) && !Equals(_values[key], loaded);
    }

    public bool BannerRemoved => Loaded.TryGetValue("banner", out var banner) && banner is string { Length: > 0 }
        && !Json.Truthy(_state.Get("tournamentInfo.banner"));

    public int EditedCount
    {
        get
        {
            List<string> keys;
            lock (_lock) keys = [.. _values.Keys];
            return keys.Count(IsEdited) + (BannerRemoved ? 1 : 0);
        }
    }

    /// <summary>The fields go back to the event's values.</summary>
    public void Revert(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            if (!Loaded.TryGetValue(key, out var loaded) || !IsField(key)) continue;
            switch (loaded)
            {
                case DateOnly date: SetDate(key, date); break;
                case int number: SetNumber(key, number); break;
                case string text when ChoiceFields.Contains(key): SetChoice(key, text); break;
                case string text: SetText(key, text); break;
            }
        }
    }

    // =====================================================
    // BANNER AND LOGO
    // =====================================================
    public void SetBanner(string? url)
    {
        Send("banner", url ?? "");
        Changed?.Invoke();
    }

    public void RestoreBanner() => SetBanner(Loaded.GetValueOrDefault("banner") as string ?? "");

    /// <summary>An image saved as the layouts' logo (as PNG). False if it isn't one.</summary>
    public bool SetLogo(byte[] image)
    {
        try
        {
            using var bitmap = SKBitmap.Decode(image);
            if (bitmap is null) return false;
            var path = Path.Combine(_root, LogoPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = File.Create(path)) bitmap.Encode(file, SKEncodedImageFormat.Png, 100);
            LogoChanged?.Invoke();
            return true;
        }
        catch (Exception e)
        {
            _log.LogError(e, "Saving the logo failed");
            return false;
        }
    }

    public bool SetLogoFile(string file)
    {
        try { return SetLogo(File.ReadAllBytes(file)); }
        catch (IOException e)
        {
            _log.LogError(e, "Reading the logo failed");
            return false;
        }
    }

    /// <summary>The event's icon from the provider, as the logo.</summary>
    public async Task<bool> DownloadIconAsync()
    {
        try
        {
            if (_manager.Provider?.GetIconURL() is not { Length: > 0 } url) return false;
            _log.LogInformation("Icon URL: {Url}", url);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("client-version", "20");
            request.Headers.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Linux; Android 6.0; Nexus 5 Build/MRA58N) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/119.0.0.0 Mobile Safari/537.36");
            using var response = await _http.SendAsync(request);
            return SetLogo(await response.Content.ReadAsByteArrayAsync());
        }
        catch (Exception e)
        {
            _log.LogError(e, "Downloading the icon failed");
            return false;
        }
    }

    public void SetDefaultIcon()
    {
        try
        {
            var path = Path.Combine(_root, LogoPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(Path.Combine(_root, "assets/icons/icon.png"), path, true);
            LogoChanged?.Invoke();
        }
        catch (IOException e) { _log.LogError(e, "Copying the default icon failed"); }
    }

    // =====================================================
    // THE EVENT'S DATA
    // =====================================================
    /// <summary>The event's data (UpdateData): every field is emptied first, but on the initial
    /// load (the fields kept from last time stay); the tagline is kept. Dates are Unix times
    /// ("" leaves the field as it is).</summary>
    public void Load(JsonObject data)
    {
        _log.LogInformation("Tournament Data: {Data}", data.ToJsonString());
        if (!Json.Truthy(data["initial_load"]))
        {
            foreach (var key in TextFields) SetText(key, "");
            foreach (var key in NumberFields.Keys) SetNumber(key, 0);
            foreach (var key in ChoiceFields) SetChoice(key, "");
            // The event's images, which have no field
            Send("logo", "");
            Send("banner", "");
        }

        var loaded = new Dictionary<string, object>();
        foreach (var (key, value) in data.ToList())
        {
            try
            {
                if (IsField(key) && value is not null)
                {
                    if (DateFields.Contains(key))
                    {
                        // A timestamp, shown as a date in local time
                        if (value is JsonValue v && v.TryGetValue(out string? s) && s == "") continue;
                        SetDate(key, DateOnly.FromDateTime(FromTimestamp(value)));
                    }
                    else if (NumberFields.ContainsKey(key)) SetNumber(key, TryPyInt(value) ?? throw new FormatException($"{key}: {value.ToJsonString()}"));
                    else if (ChoiceFields.Contains(key)) SetChoice(key, Json.PyText(value));
                    else SetText(key, Json.PyText(value));
                    loaded[key] = FieldValue(key);
                }
                else
                {
                    var info = value?.DeepClone();
                    if (DateValues.Contains(key) && value is not null && !(value is JsonValue v && v.TryGetValue(out string? s) && s == ""))
                        info = FromTimestamp(value).ToString("MM/dd/yy", CultureInfo.InvariantCulture);
                    Send(key, info);
                    if (key == "banner") loaded[key] = Json.Truthy(info) ? Json.PyText(info) : "";
                }
            }
            catch (Exception e)
            {
                _log.LogError(e, "Tournament data");
                _settings.Set("TOURNAMENT_URL", "");
                LoadError?.Invoke("The tournament URL could not be loaded.\n"
                    + "Make sure that your tournament URL is correctly formatted and points to an existing event, and try again.");
                break;
            }
        }
        Loaded = loaded;
        LoadedAt = loaded.Count > 0 ? DateTime.Now : null;
        Changed?.Invoke();
    }

    /// <summary>Empties everything, the tagline too, which loading keeps.</summary>
    public void ClearAll()
    {
        SetText(Tagline, "");
        Load([]);
    }

    /// <summary>A Unix time (a number or a text of one) in local time.</summary>
    static DateTime FromTimestamp(JsonNode? value)
    {
        var seconds = Json.Number(value) ?? double.Parse(Json.PyText(value), CultureInfo.InvariantCulture);
        return DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)).LocalDateTime;
    }

    /// <summary>Python's int(): numbers truncated, texts of a whole number, null otherwise.</summary>
    static int? TryPyInt(JsonNode? value) => value is JsonValue v && v.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
        ? (v.GetValue<bool>() ? 1 : 0) : SeedPerformance.ToInt(value);
}
