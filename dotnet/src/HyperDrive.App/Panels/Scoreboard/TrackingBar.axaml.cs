using System.Text.Json.Nodes;
using Avalonia.Controls;

namespace HyperDrive.App.Panels.Scoreboard;

/// <summary>What a scoreboard follows, when it checks again, the set on it now and the next one,
/// and buttons to change what it follows or stop (TrackingBar.py).</summary>
public partial class TrackingBar : UserControl
{
    public string Mode { get; private set; } = SetInfo.ModeSet;

    public event Action? ChangeClicked, StopClicked, LoadNowClicked, HoldClicked;

    public TrackingBar()
    {
        InitializeComponent();
        ChangeButton.Click += (_, _) => ChangeClicked?.Invoke();
        StopButton.Click += (_, _) => StopClicked?.Invoke();
        LoadNowButton.Click += (_, _) => LoadNowClicked?.Invoke();
        HoldButton.Click += (_, _) => HoldClicked?.Invoke();
        ToolTip.SetTip(StopButton, Tr.App("Stop updating the scoreboard from the bracket"));
    }

    public string Title => TitleLabel.Text ?? "";
    public string Now => NowLabel.Text ?? "";
    public string Next => NextLabel.Text ?? "";
    public bool ShowsNext => NextLabel.IsVisible;
    public bool ShowsNotice => Notice.IsVisible;
    public bool ShowsHold => HoldButton.IsVisible;
    public string NoticeText => NoticeLabel.Text ?? "";

    public void SetTracking(string mode, string name = "")
    {
        Mode = mode;
        TitleLabel.Text = SetInfo.TrackingTitle(mode, name);
        ToolTip.SetTip(ChangeButton, Tr.App(mode is SetInfo.ModeStream or SetInfo.ModeStation ? "Track another stream or station" : "Load another set"));
    }

    public void SetCountdown(long? remainingMs) => CountdownLabel.Text = "·  " + SetInfo.CountdownText(remainingMs);

    /// <summary>now: the set on the scoreboard, following: the next one queued. waiting: tracking
    /// from the next set, which hasn't come yet.</summary>
    public void SetSets(JsonObject? now, JsonObject? following, bool waiting = false)
    {
        NowLabel.Text = now is not null ? SetInfo.SetLine(now) : Tr.App(waiting ? "Waiting for the next set" : "No set yet");
        // A set has no queue
        var showNext = Mode is SetInfo.ModeStream or SetInfo.ModeStation;
        NextName.IsVisible = NextLabel.IsVisible = showNext;
        NextLabel.Text = following is not null ? SetInfo.SetLine(following) : Tr.App("Nothing queued");
        ToolTip.SetTip(NowLabel, NowLabel.Text);
        ToolTip.SetTip(NextLabel, NextLabel.Text);
    }

    /// <summary>The next set came up: it loads in remainingMs, or waits for Load now while held.</summary>
    public void ShowNextSet(JsonObject nextSet, long? remainingMs, bool held)
    {
        var title = SetInfo.SetTitle(nextSet);
        NoticeLabel.Text = held ? Py.App("Next set: {0} is held. Load it when you're ready.", title)
            // Rounded: a timer can run a few ms over its time
            : Py.App("Next set: {0} loads in {1}s.", title, Math.Max(0, (int)Math.Round((remainingMs ?? 0) / 1000.0)));
        ToolTip.SetTip(NoticeLabel, SetInfo.SetLine(nextSet));
        HoldButton.IsVisible = !held;
        Notice.IsVisible = true;
    }

    public void HideNextSet() => Notice.IsVisible = false;

    public string ReportText => Report.IsVisible ? ReportLabel.Text ?? "" : "";

    /// <summary>What's being sent to start.gg for the set (GameReportController.Status), hidden when empty.</summary>
    public void SetReportStatus(string text, Avalonia.Media.IBrush color)
    {
        ReportLabel.Text = text;
        ReportLabel.Foreground = color;
        ToolTip.SetTip(ReportLabel, text);
        Report.IsVisible = text != "";
    }
}
