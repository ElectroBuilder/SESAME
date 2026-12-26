using System.Windows;
using System.Windows.Controls;
using Sesame.Services;

namespace Sesame;

public sealed class DashboardStats
{
    public bool Connected { get; init; }
    public int ReviewCount { get; init; }
    public List<object> Covers { get; init; } = [];
    public int FileCount { get; init; }
    public string Folder { get; init; } = "";
    public int AppCount { get; init; }
    public int GameCount { get; init; }
    public int OptimizeCount { get; init; }
    public int InSteamCount { get; init; }
    public int SelectedCount { get; init; }
    public int LockedCount { get; init; }
    public int MissingArtworkCount { get; init; }
    public int StoreCount { get; init; }
}

public partial class DashboardView : UserControl
{
    public event Action<string>? OpenTab;
    public event Action<int>? ReviewRequested;
    public event Action? ScanRequested;
    public event Action? OptimizeRequested;
    public event Action? SettingsRequested;

    private AppRelease? _release;

    public DashboardView()
    {
        InitializeComponent();
        VersionLabel.Text = AppVersion.Label;
    }

    public void UpdateStats(DashboardStats stats)
    {
        var on = stats.Connected;
        string Count(int n) => on ? n.ToString() : "—";
        Eyebrow.Text = on ? "STEAM DECK    /    CONNECTED" : "STEAM DECK    /    OFFLINE";
        Headline.Text = on && stats.OptimizeCount > 0 ? $"{stats.OptimizeCount} titles" : "Your game library";
        HintText.Text = !on ? "Choose a session and connect your Deck. SESAME can find games and covers even when several systems share a folder."
            : stats.OptimizeCount == 0 ? "Open Files and add a folder to your library, or scan the folders in Settings → Paths."
            : $"{stats.SelectedCount} selected for Steam. Review uncertain matches or sync the selection. Your game files stay in place.";
        SteamCount.Text = Count(stats.InSteamCount);
        MissingCount.Text = Count(stats.MissingArtworkCount);
        ReviewCount.Text = Count(stats.ReviewCount);
        FilesCount.Text = Count(stats.FileCount);
        AppsCount.Text = Count(stats.AppCount);
        GamesCount.Text = Count(stats.GameCount);
        StoreCount.Text = stats.StoreCount > 0 ? stats.StoreCount.ToString() : "";
        ScanButton.IsEnabled = on;
        ApplyButton.IsEnabled = on && stats.SelectedCount > 0;
        Shelf.ItemsSource = on ? stats.Covers : null;
        Brand.Visibility = on && stats.Covers.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Steam_Click(object sender, RoutedEventArgs e) => ReviewRequested?.Invoke(4);
    private void Review_Click(object sender, RoutedEventArgs e) => ReviewRequested?.Invoke(1);
    private void Missing_Click(object sender, RoutedEventArgs e) => ReviewRequested?.Invoke(2);
    private void Scan_Click(object sender, RoutedEventArgs e) => ScanRequested?.Invoke();
    private void Optimize_Click(object sender, RoutedEventArgs e) => OptimizeRequested?.Invoke();
    private void Files_Click(object sender, RoutedEventArgs e) => OpenTab?.Invoke("files");
    private void Apps_Click(object sender, RoutedEventArgs e) => OpenTab?.Invoke("apps");
    private void Games_Click(object sender, RoutedEventArgs e) => OpenTab?.Invoke("games");
    private void OptimizeTab_Click(object sender, RoutedEventArgs e) => OpenTab?.Invoke("optimize");
    private void Store_Click(object sender, RoutedEventArgs e) => OpenTab?.Invoke("store");
    private void Settings_Click(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        UpdateStatus.Text = "Checking GitHub…";
        InstallUpdateBtn.IsEnabled = false;
        try
        {
            _release = await AppUpdate.CheckAsync();
            if (_release is null)
            {
                UpdateStatus.Text = "No versioned GitHub release found yet.";
                return;
            }

            VersionLabel.Text = AppVersion.Label;
            if (_release.IsNewer)
            {
                InstallUpdateBtn.IsEnabled = true;
                UpdateStatus.Text = "Update ready: v" + _release.Version;
            }
            else
                UpdateStatus.Text = "You already have the latest (v" + _release.Version + ").";
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = ex.Message;
        }
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_release is not { IsNewer: true }) return;
        if (MessageBox.Show(Window.GetWindow(this),
                "Download SESAME " + _release.Version + " from GitHub, replace this install and restart?",
                "Update SESAME", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        InstallUpdateBtn.IsEnabled = false;
        var progress = new Progress<string>(text => UpdateStatus.Text = text);
        try
        {
            await AppUpdate.ApplyAsync(_release, progress);
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = ex.Message;
            InstallUpdateBtn.IsEnabled = true;
        }
    }
}
