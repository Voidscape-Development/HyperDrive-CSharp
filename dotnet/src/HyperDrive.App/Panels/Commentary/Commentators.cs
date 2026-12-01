using System.Text.Json.Nodes;
using Avalonia.Threading;
using HyperDrive.App.Panels.Stage;
using HyperDrive.App.Services;

namespace HyperDrive.App.Panels.Commentary;

/// <summary>
/// The commentators and the Commentary panel's options, without its view (CommentaryWidget.py):
/// how many commentators, the characters each has, which of their fields are shown and whether
/// their cards are compact. Starts with two commentators.
/// </summary>
public sealed class Commentators
{
    /// <summary>The fields that can be hidden from the cards: their name, the card's fields and
    /// the display_options setting that has them shown (true by default).</summary>
    public static readonly (string Label, string[] Fields, string Setting)[] Elements =
    [
        ("Real Name", ["real_name"], "show_name"),
        ("Socials", ["twitter", "twitterLabel", "socials"], "show_social"),
        ("Seed", ["seed", "seedLabel"], "show_seed"),
        ("Birthday", ["birthday"], "show_birthday"),
        ("Location", ["locationLabel", "state", "country"], "show_location"),
        ("Characters", ["characters"], "show_characters"),
        ("Pronouns", ["pronoun"], "show_pronouns"),
        ("Additional information", ["custom_textbox"], "show_additional"),
    ];

    /// <summary>Fields folded away on compact cards: the tag, sponsor and characters stay.</summary>
    public static readonly string[] DetailFields =
        ["seedLabel", "seed", "real_name", "pronoun", "twitterLabel", "twitter", "socials", "birthday", "locationLabel", "country", "state", "custom_textbox"];

    readonly AppServices _app;
    readonly List<Commentator> _all = [];

    public Commentators(AppServices app)
    {
        _app = app;
        foreach (var (_, _, setting) in Elements) Shown[setting] = app.Settings.Get($"display_options.{setting}", true);
        Compact = app.Settings.Get("display_options.compact_commentators", false);
        app.State.Set("commentary", new JsonObject());
        SetCount(2);
        SetCharacters(1);
        // A seed set by hand in the seed editor shows on the commentator it's for, as on the scoreboard
        app.Seeds.SeedChanged += tag => OnUi(() =>
        {
            foreach (var c in _all) c.SeedOverrideChanged(tag);
        });
        app.Games.GameLoaded += () => OnUi(() =>
        {
            foreach (var c in _all) c.ReloadCharacters();
            SetDefaultsFromAssets();
        });
    }

    static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    /// <summary>Commentators were added or removed, or an option changed.</summary>
    public event Action? Changed;

    public IReadOnlyList<Commentator> All => _all;
    public int Count => _all.Count;
    public int CharactersPerPlayer { get; private set; } = 1;
    /// <summary>Setting (show_name...) -> whether its fields are shown.</summary>
    public Dictionary<string, bool> Shown { get; } = [];
    public bool Compact { get; private set; }

    /// <summary>Adds or removes commentators at the end; their state goes with them.</summary>
    public void SetCount(int number)
    {
        number = Math.Clamp(number, 0, 99);
        while (_all.Count < number)
        {
            var commentator = new Commentator(_app, _all.Count + 1) { DetailsShown = !Compact };
            commentator.SetCharactersPerPlayer(CharactersPerPlayer);
            _all.Add(commentator);
        }
        if (_all.Count > number) _all.RemoveRange(number, _all.Count - number);
        foreach (var (key, _) in (_app.State.Get("commentary") as JsonObject ?? []).ToList())
            if (!int.TryParse(key, out var n) || !key.All(char.IsAsciiDigit) || n > number) _app.State.Unset($"commentary.{key}");
        Changed?.Invoke();
    }

    public void SetCharacters(int value)
    {
        CharactersPerPlayer = Math.Clamp(value, 0, 99);
        foreach (var c in _all) c.SetCharactersPerPlayer(CharactersPerPlayer);
        Changed?.Invoke();
    }

    /// <summary>The game's characters per player, from its defaults.</summary>
    void SetDefaultsFromAssets() =>
        SetCharacters(Rulesets.Truthy(_app.State.Get("game.defaults")) && Core.Json.Number(_app.State.Get("game.defaults.characters_per_player")) is { } n ? (int)n : 1);

    /// <summary>Commentator index (from 0), added when there aren't that many.</summary>
    public Commentator At(int index)
    {
        if (index >= _all.Count) SetCount(index + 1);
        return _all[index];
    }

    /// <summary>Data from the web (/update-commentary-&lt;n&gt;), over what the commentator has.</summary>
    public void SetData(int index, JsonObject data) => At(index).SetData(data, clear: false);

    /// <summary>Loads the player database's player with this tag; false if there's none.</summary>
    public bool LoadFromTag(int index, string tag, bool noMains)
    {
        var commentator = At(index);
        if (_app.Players.GetPlayerFromTag(tag) is not { } player) return false;
        commentator.SetData(player, dontLoadFromDB: false, clear: true, noMains);
        return true;
    }

    public void MoveUp(int index)
    {
        if (index > 0) _all[index].SwapWith(_all[index - 1]);
    }

    public void MoveDown(int index)
    {
        if (index < _all.Count - 1) _all[index].SwapWith(_all[index + 1]);
    }

    /// <summary>Moves a commentator to another's place (dragged by its grip): the ones in between
    /// shift, one swap at a time as the move buttons do (PlayerDrag.py).</summary>
    public void Move(int from, int to)
    {
        if (from < 0 || to < 0 || from >= _all.Count || to >= _all.Count || from == to) return;
        using var _ = _app.State.SaveBlock();
        foreach (var (a, b) in Scoreboard.ScoreboardView.MovePairs<Commentator>([_all], _all[from], _all[to])) a.SwapWith(b);
    }

    /// <summary>Shows or hides the fields of a display option (not saved, as in Python).</summary>
    public void SetShown(string setting, bool shown)
    {
        Shown[setting] = shown;
        Changed?.Invoke();
    }

    /// <summary>Cards with only the tag, sponsor and characters; each card can still show its other fields.</summary>
    public void SetCompact(bool compact)
    {
        Compact = compact;
        foreach (var c in _all) c.DetailsShown = !compact;
        Changed?.Invoke();
    }

    /// <summary>Whether a card's field is shown.</summary>
    public bool IsShown(Commentator commentator, string field) =>
        Elements.Where(e => e.Fields.Contains(field)).All(e => Shown[e.Setting]) && (commentator.DetailsShown || !DetailFields.Contains(field));
}
