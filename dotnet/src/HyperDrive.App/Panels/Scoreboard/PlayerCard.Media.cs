using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using HyperDrive.App.Windows;
using HyperDrive.Core;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>The card's socials editor, its Media... button and the seeds set in the seed editor
/// (ScoreboardPlayerWidget.py's SocialsButton, OpenMedia and SeedOverrideChanged).</summary>
public partial class PlayerCard
{
    void SetupMedia()
    {
        // Twitter keeps its field, the other socials are edited from the button
        SocialsButton.TwitterBox = Twitter;
        SocialsButton.Changed += () =>
        {
            var others = SocialsButton.Others;
            CommitText("twitter", Twitter.Text);
            SetOtherSocials(others);
            ExportSocials();
        };
        MediaButton.Click += (_, _) => OpenMedia();
        _app.Seeds.SeedChanged += SeedChangedElsewhere;
    }

    void DetachMedia() => _app.Seeds.SeedChanged -= SeedChangedElsewhere;

    void SyncSocialsButton() => SocialsButton.SetOthers(_otherSocials, notify: false);

    /// <summary>The player's media in the player database window.</summary>
    public void OpenMedia() => AppWindows.OpenPlayerMedia(_app, TopLevel.GetTopLevel(this) as Window, SponsorText.Trim(), GamerTag.Trim());

    // =====================================================
    // SEEDS SET BY HAND
    // =====================================================
    void SeedChangedElsewhere(string tag) => Dispatcher.UIThread.Post(() => SeedOverrideChanged(tag));

    /// <summary>Updates the seed shown when the seed editor changes this player's ("" for every player's).</summary>
    public void SeedOverrideChanged(string tag)
    {
        var current = CurrentPlayerTag;
        if (current == "" || (tag != "" && tag != current)) return;
        var seed = _app.Seeds.GetSeed(current);
        // Clearing every seed shouldn't wipe a seed that came with the set
        if (seed is null && tag == "") return;
        Seed.Value = seed ?? 0;
    }

    /// <summary>Seeds set by hand in the seed editor win over loaded ones.</summary>
    void ApplySeedOverride(JsonObject data)
    {
        if (Json.Truthy(data["gamerTag"]) && _app.Seeds.GetOverride(CurrentPlayerTag) is { } seed) Seed.Value = seed;
    }

    public Controls.SocialsButton SocialsEditor => SocialsButton;

    // =====================================================
    // LOADING A PLAYER
    // =====================================================
    int _loadingData;

    /// <summary>While a player is loaded: the tag box picking the tag typed in isn't the user
    /// picking a player of the database, which would load them again, and again.</summary>
    IDisposable LoadingData()
    {
        _loadingData++;
        return new Done(() => _loadingData--);
    }

    sealed class Done(Action done) : IDisposable
    {
        public void Dispose() => done();
    }
}
