using Avalonia.Controls;
using HyperDrive.App.Windows;

namespace HyperDrive.App.Panels.Commentary;

/// <summary>The card's socials editor and its Media... button (SocialsWidget.py's SocialsButton,
/// ScoreboardPlayerWidget.py's OpenMedia).</summary>
public partial class CommentatorCard
{
    void SetupMedia()
    {
        // Twitter keeps its field, the other socials are edited from the button
        SocialsButton.TwitterBox = TwitterBox;
        SocialsButton.Changed += () =>
        {
            if (_updating) return;
            var others = SocialsButton.Others;
            if ((TwitterBox.Text ?? "") != Commentator.Twitter) Commentator.SetText("twitter", TwitterBox.Text ?? "");
            Commentator.SetOtherSocials(others);
        };
        MediaButton.Click += (_, _) => OpenMedia();
    }

    void RefreshMedia()
    {
        SocialsButton.SetOthers(Commentator.OtherSocials, notify: false);
        SocialsButton.IsVisible = TwitterBox.IsVisible;
    }

    /// <summary>The commentator's media in the player database window.</summary>
    public void OpenMedia() => AppWindows.OpenPlayerMedia(_app, TopLevel.GetTopLevel(this) as Window, Commentator.Team.Trim(), Commentator.Name.Trim());

    public Controls.SocialsButton SocialsEditor => SocialsButton;
}
