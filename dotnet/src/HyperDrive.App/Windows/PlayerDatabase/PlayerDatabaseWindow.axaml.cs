using Avalonia.Controls;
using HyperDrive.App.Controls;
using HyperDrive.App.Services;

namespace HyperDrive.App.Windows.PlayerDatabase;

/// <summary>The player database window (PlayerDBWindow.py): its players, the seed editor, the
/// players' media and the sponsor and team logos, one tab each.</summary>
public partial class PlayerDatabaseWindow : Window
{
    public const int PlayersTabIndex = 0, SeedsTabIndex = 1, MediaTabIndex = 2, SponsorLogosTabIndex = 3, TeamLogosTabIndex = 4;

    bool _closing;

    public PlayersTab PlayersTab { get; }
    public SeedsTab SeedsTab { get; }
    public PlayerMediaTab MediaTab { get; }
    public LogoGrid SponsorLogos { get; }
    public LogoGrid TeamLogos { get; }

    public PlayerDatabaseWindow() : this(null!) { }

    public PlayerDatabaseWindow(AppServices app)
    {
        InitializeComponent();
        PlayersItem.Content = PlayersTab = new PlayersTab(app);
        SeedsItem.Content = SeedsTab = new SeedsTab(app);
        MediaItem.Content = MediaTab = new PlayerMediaTab(app);
        if (app is null)
        {
            SponsorLogos = TeamLogos = null!;
            return;
        }
        SponsorLogosItem.Content = SponsorLogos = LogoGrid.SponsorLogos(app);
        TeamLogosItem.Content = TeamLogos = LogoGrid.TeamLogos(app);

        // Unsaved changes are asked about first
        Closing += async (_, e) =>
        {
            if (_closing) return;
            e.Cancel = true;
            if (!await PlayersTab.ConfirmDiscard() || !await MediaTab.Editor.ConfirmDiscard()) return;
            PlayersTab.Revert();
            _closing = true;
            Close();
        };
    }

    public void Open(int tab = 0) => Tabs.SelectedIndex = tab;

    /// <summary>Opens the Player media tab on a person, e.g. from their Media button.</summary>
    public Task OpenMedia(string team, string name)
    {
        Open(MediaTabIndex);
        return MediaTab.Editor.SetPerson(team.Trim(), name.Trim());
    }

    public int SelectedTab => Tabs.SelectedIndex;
}
