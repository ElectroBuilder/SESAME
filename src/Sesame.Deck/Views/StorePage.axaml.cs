using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Sesame.Models;
using Sesame.Services;
using Sesame.Services.GameOptimizer;
using System.Diagnostics;

namespace Sesame.Deck.Views;

public partial class StorePage : UserControl
{
    private CancellationTokenSource? _preview;
    private readonly PackStore _provider = new();
    private List<PackHit> _hits = [];

    public StorePage()
    {
        InitializeComponent();
        GameBox.DisplayMemberBinding = new Avalonia.Data.Binding(nameof(StoreGame.Label));
        SortBox.DisplayMemberBinding = new Avalonia.Data.Binding(nameof(StoreSort.Label));
        InitFilters();
    }

    private readonly StoreWorkspace _workspace = new();
    private ModLibrary _mods => _workspace.Mods;
    private readonly List<StoreGame> _games = [StoreGame.All];
    private bool _changing;
    private StoreSort _sort => SortBox.SelectedItem as StoreSort ?? StoreSort.Popular;
    public StoreGame SelectedStoreGame => GameBox.SelectedItem as StoreGame ?? StoreGame.All;

    public event Action? ScanRequested;
    public event Action<PackHit>? InstallRequested;
    public event Action<PackHit>? DeleteRequested;
    public event Action<PackHit, bool>? ToggleRequested;
    public Func<PackHit, string?>? TargetResolver { get; set; }
    public ModLibrary Mods => _mods;

    private void InitFilters()
    {
        GameBox.ItemsSource = _games;
        KindBox.ItemsSource = new[] { "All types", "Mods", "ROM hacks", "Texture packs", "Saves" };
        SourceBox.ItemsSource = new[] { "All sources", "GameBanana", "Emulation King", "HD Packs List", "GBAtemp", "Internet Archive" };
        StatusFilterBox.ItemsSource = new[] { "Any status", "Downloaded", "Installed", "In progress" };
        SortBox.ItemsSource = StoreSort.All;
        KindBox.SelectedIndex = SourceBox.SelectedIndex = StatusFilterBox.SelectedIndex = SortBox.SelectedIndex = GameBox.SelectedIndex = 0;
        ScanButton.Click += (_, _) => ScanRequested?.Invoke();
        GameFinder.TextChanged += (_, _) => FilterGames();
        FilterGames();
        GameBox.SelectionChanged += (_, _) =>
        {
            if (_changing) return;
            QueryBox.Text = "";
            _ = SearchAsync();
        };
        KindBox.SelectionChanged += (_, _) => { if (!_changing) _ = SearchAsync(); };
        SourceBox.SelectionChanged += (_, _) => { if (!_changing) _ = SearchAsync(); };
        StatusFilterBox.SelectionChanged += (_, _) => { if (!_changing) ApplyViewFilter(); };
        SortBox.SelectionChanged += (_, _) => { if (!_changing) _ = SearchAsync(); };
        _workspace.Changed += UpdateSearch;
        _workspace.ResultsChanged += ShowRows;
        _ = SearchAsync();
    }

    public void SetGames(IEnumerable<StoreGame> catalogGames, IEnumerable<StoreGame>? libraryGames = null)
    {
        var selected = SelectedStoreGame;
        _changing = true;
        GameBox.ItemsSource = null;
        _games.Clear();
        _games.AddRange(StoreBrowser.Games(catalogGames, libraryGames));
        GameBox.ItemsSource = _games;
        FilterGames();
        GameBox.SelectedItem = _games.FirstOrDefault(g => StoreBrowser.SameGame(g, selected)) ?? _games[0];
        _changing = false;
        if (!StoreBrowser.SameGame(selected, SelectedStoreGame)) _ = SearchAsync();
    }

    private void FilterGames()
    {
        var games = StoreBrowser.FindGames(_games, GameFinder.Text).ToList();
        GameChoices.ItemsSource = games;
        NoGames.Text = _games.Count == 1 ? "Scan your library to see games here." : "No games found";
        NoGames.IsVisible = games.Count == 0;
    }

    private void QuickGame_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: StoreGame game }) return;
        _changing = true;
        GameBox.SelectedItem = game;
        QueryBox.Text = "";
        StatusFilterBox.SelectedIndex = 0;
        _changing = false;
        _ = SearchAsync();
    }

    public void Prefill(StoreGame? game, string query = "", string? kind = null)
    {
        _changing = true;
        if (game is { IsAll: false })
        {
            var match = _games.FirstOrDefault(g => StoreBrowser.SameGame(g, game));
            if (match == null)
            {
                GameBox.ItemsSource = null;
                _games.Add(match = game.Clone());
                GameBox.ItemsSource = _games;
            }
            else match.MergeFrom(game);
            GameBox.SelectedItem = match;
            QueryBox.Text = query.Contains(game.Name, StringComparison.OrdinalIgnoreCase) ? "" : query;
        }
        else { GameBox.SelectedIndex = 0; QueryBox.Text = query; }
        StatusFilterBox.SelectedIndex = SourceBox.SelectedIndex = KindBox.SelectedIndex = 0;
        if (!string.IsNullOrEmpty(kind))
        {
            KindBox.SelectedItem = kind.Replace("ROM-hacks", "ROM hacks");
            if (KindBox.SelectedIndex < 0) KindBox.SelectedIndex = 0;
        }
        _changing = false;
        _ = SearchAsync();
    }

    private void Reset(bool local)
    {
        _changing = true;
        QueryBox.Text = "";
        GameFinder.Text = "";
        GameBox.SelectedIndex = KindBox.SelectedIndex = SortBox.SelectedIndex = SourceBox.SelectedIndex = 0;
        StatusFilterBox.SelectedIndex = local ? 1 : 0;
        _changing = false;
        _ = SearchAsync();
    }

    private void MyPacks_Click(object? sender, RoutedEventArgs e) => Reset(true);
    private void Clear_Click(object? sender, RoutedEventArgs e) => Reset(false);
    private async void More_Click(object? sender, RoutedEventArgs e) => await _workspace.MoreAsync();

    private void Query_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; _ = SearchAsync(); }
        if (e.Key == Key.Escape) { e.Handled = true; Reset(false); }
    }

    private void Search_Click(object? sender, RoutedEventArgs e)
    {
        if (_workspace.Searching) _workspace.Stop();
        else _ = SearchAsync(true);
    }

    private Task SearchAsync(bool refresh = false)
    {
        var game = SelectedStoreGame;
        var kind = KindBox.SelectedIndex <= 0 ? "All" : KindBox.SelectedItem?.ToString() ?? "All";
        var query = new StoreQuery(game, QueryBox.Text?.Trim() ?? "", SourceBox.SelectedItem?.ToString() ?? "All sources", kind, _sort);

        return _workspace.StartAsync(query, refresh);
    }

    private void UpdateSearch()
    {
        var count = ResultList.ItemCount;
        QuickGames.IsVisible = count == 0;
        DetailPane.IsVisible = count > 0;
        SearchButton.Content = _workspace.Searching ? "Stop" : "Search";
        MoreButton.IsVisible = _workspace.HasMore;
        EmptyResults.IsVisible = count == 0;
        EmptyTitle.Text = _workspace.Searching ? "Searching…" :
            StatusFilterBox.SelectedIndex > 0 ? "No packs with this status" :
            _workspace.CurrentText.Length > 1 || !SelectedStoreGame.IsAll ? "No matching packs" : "Find packs for your library";
        HintText.Text = $"{count} packs   ·   {_workspace.Message}";
    }

    private void ShowRows()
    {
        _hits = _workspace.Rows().ToList();
        ApplyLocalState();
        _ = LoadPreviewsAsync(_hits, _workspace.Token);
    }

    private void ApplyViewFilter()
    {
        var old = ResultList.SelectedItem is PackHit previous ? StoreResultCache.HitKey(previous) : null;
        var rows = StoreBrowser.Sorted(_hits.Where(h => StoreBrowser.Status(h, StatusFilterBox.SelectedIndex) &&
            (!_sort.ThisWeek || StoreBrowser.Recent(h))), _sort).ToList();
        ResultList.ItemsSource = rows;
        ResultList.SelectedItem = rows.FirstOrDefault(h => StoreResultCache.HitKey(h) == old) ?? rows.FirstOrDefault();
        UpdateSearch();
    }

    private static async Task<Bitmap?> PreviewAsync(string? url, int width, CancellationToken ct)
    {
        if (StoreUrls.NormalizeUrl(url) is not string link) return null;
        try
        {
            var bytes = await ArtworkClient.DownloadAsync(link, ct);
            if (bytes == null || ct.IsCancellationRequested) return null;
            using var stream = new MemoryStream(bytes);
            return Bitmap.DecodeToWidth(stream, width);
        }
        catch { return null; }
    }

    private static async Task LoadPreviewsAsync(IEnumerable<PackHit> hits, CancellationToken ct)
    {
        foreach (var group in hits.Where(h => !h.HasThumbnail).Take(45).Chunk(3))
        {
            if (ct.IsCancellationRequested) break;
            await Task.WhenAll(group.Select(async h =>
            {
                if (await PreviewAsync(h.BestImageUrl, 165, ct) is { } bitmap) h.Thumbnail = bitmap;
            }));
        }
    }

    private async void Result_Changed(object? sender, SelectionChangedEventArgs e)
    {
        _preview?.Cancel();
        var hit = ResultList.SelectedItem as PackHit;
        PreviewImage.Source = hit?.Thumbnail as Bitmap;
        DetailTitle.Text = hit?.Title ?? "";
        DetailMeta.Text = hit?.CardMeta ?? "";
        DetailSummary.Text = hit?.Summary ?? "";
        DetailStatus.Text = hit?.StatusDetail ?? "";
        UpdateButtons();
        if (hit == null) return;
        var ct = (_preview = new()).Token;
        try
        {
            if (!hit.IsDownloaded && !hit.IsBusy) await _provider.InspectHitAsync(hit, ct);
            if (ct.IsCancellationRequested) return;
            DetailMeta.Text = hit.CardMeta;
            DetailSummary.Text = hit.Summary;
            UpdateButtons();
            var preview = await PreviewAsync(hit.BestImageUrl, 550, ct);
            if (!ct.IsCancellationRequested && preview != null) PreviewImage.Source = preview;
        }
        catch (Exception) { /* Metadata is optional. */ }
    }

    private void UpdateButtons()
    {
        var hit = ResultList.SelectedItem as PackHit;
        PageButton.IsEnabled = StoreUrls.NormalizeUrl(hit?.PageUrl) != null;
        RefreshDownloads(hit);
        var idle = hit is { IsBusy: false, IsQueued: false } && !Working;
        InstallButton.IsEnabled = idle && hit != null && (hit.IsRomHack || hit.CanDownload || hit.IsDownloaded);
        InstallButton.Content = InstallCaption(hit);
        ToggleBtn.IsVisible = hit?.IsInstalled == true;
        ToggleBtn.IsEnabled = idle && CanToggle(hit);
        ToggleBtn.Content = hit?.IsEnabled == true ? "Disable" : "Enable";
        DeleteBtn.IsVisible = hit != null && (hit.IsInstalled || hit.IsDownloaded);
        DeleteBtn.IsEnabled = idle;
        if (hit is null) { DetailStatus.Text = ""; return; }
        if (idle && !hit.IsInstalled) hit.TargetPath = TargetResolver?.Invoke(hit);
        DetailStatus.Text = hit.StatusDetail;
        if (!hit.IsInstalled && !string.IsNullOrEmpty(hit.TargetPath))
            DetailStatus.Text += "\nDestination · " + hit.TargetPath;
    }

    private void Install_Click(object? sender, RoutedEventArgs e)
    {
        if (ResultList.SelectedItem is PackHit hit) InstallRequested?.Invoke(hit);
    }

    private void Toggle_Click(object? sender, RoutedEventArgs e)
    {
        if (ResultList.SelectedItem is PackHit hit) ToggleRequested?.Invoke(hit, !hit.IsEnabled);
    }

    private void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (ResultList.SelectedItem is PackHit hit) DeleteRequested?.Invoke(hit);
    }

    public void RefreshActions() => UpdateButtons();

    private void OpenPage_Click(object? sender, RoutedEventArgs e)
    {
        if (ResultList.SelectedItem is PackHit hit && StoreUrls.NormalizeUrl(hit.PageUrl) is string url)
            Open(url);
    }
}
