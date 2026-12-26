using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Sesame.Deck.Views;

public sealed class DashboardStats
{
    public bool Connected { get; init; }
    public int ReviewCount { get; init; }
    public List<object> Covers { get; init; } = [];
    public int MissingArtworkCount { get; init; }
    public int FileCount { get; init; }
    public string Folder { get; init; } = "";
    public int AppCount { get; init; }
    public int GameCount { get; init; }
    public int OptimizeCount { get; init; }
    public int InSteamCount { get; init; }
    public int SelectedCount { get; init; }
    public int StoreCount { get; init; }
}

public partial class DashboardPage : UserControl
{
    public event Action<string>? OpenTab;
    public event Action<int>? ReviewRequested;
    public event Action? ScanRequested;
    public event Action? OptimizeRequested;

    public event Action? SettingsRequested;

    public DashboardPage() => InitializeComponent();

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
        Brand.IsVisible = !on || stats.Covers.Count == 0;
    }

    private void Steam_Click(object sender, RoutedEventArgs e) => ReviewRequested?.Invoke(4);
    private void Review_Click(object sender, RoutedEventArgs e) => ReviewRequested?.Invoke(1);
    private void Missing_Click(object sender, RoutedEventArgs e) => ReviewRequested?.Invoke(2);
    private void Scan_Click(object? sender, RoutedEventArgs e) => ScanRequested?.Invoke();
    private void Optimize_Click(object? sender, RoutedEventArgs e) => OptimizeRequested?.Invoke();
    private void Files_Click(object? sender, RoutedEventArgs e) => OpenTab?.Invoke("files");
    private void Apps_Click(object? sender, RoutedEventArgs e) => OpenTab?.Invoke("apps");
    private void Games_Click(object? sender, RoutedEventArgs e) => OpenTab?.Invoke("games");
    private void OptimizeTab_Click(object? sender, RoutedEventArgs e) => OpenTab?.Invoke("optimize");
    private void Store_Click(object? sender, RoutedEventArgs e) => OpenTab?.Invoke("store");
    private void Settings_Click(object? sender, RoutedEventArgs e) => SettingsRequested?.Invoke();
}
