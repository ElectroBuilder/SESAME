using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sesame.Models;
using Sesame.Services;

namespace Sesame;

public partial class StoreView : UserControl
{
    private readonly PackStore _store = new();
    private readonly ObservableCollection<PackHit> _hits = new();
    private readonly ListCollectionView _hitView;
    private readonly ObservableCollection<ImageSource> _shots = new();
    private CancellationTokenSource? _infoCts;
    private CancellationTokenSource? _shotCts;
    private StoreGameInfo? _gameInfo;
    private PackHit? _detailHit;

    public event Action<PackHit>? InstallRequested;
    public event Action<PackHit>? DeleteRequested;
    public event Action<PackHit, bool>? ToggleRequested;
    public Func<PackHit, string?>? TargetResolver { get; set; }
    public ModLibrary Mods => _mods;

    public StoreView()
    {
        InitializeComponent();
        _hitView = new ListCollectionView(_hits);
        _hitView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(PackHit.Section)));
        _hitView.IsLiveSorting = true;
        _hitView.IsLiveFiltering = true;
        ResultList.ItemsSource = _hitView;
        ShotList.ItemsSource = _shots;
        _hitView.Filter = HitPassesFilter;
        InitFilters();
    }

    private readonly StoreWorkspace _workspace = new();
    private ModLibrary _mods => _workspace.Mods;
    private readonly List<StoreGame> _games = [StoreGame.All];
    private bool _changing;
    private StoreSort _sort => SortBox.SelectedItem as StoreSort ?? StoreSort.Popular;
    public StoreGame SelectedStoreGame => GameBox.SelectedItem as StoreGame ?? StoreGame.All;

    public event Action? ScanRequested;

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
        NoGames.Visibility = games.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void QuickGame_Click(object sender, RoutedEventArgs e)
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

    private void MyPacks_Click(object sender, RoutedEventArgs e) => Reset(true);
    private void Clear_Click(object sender, RoutedEventArgs e) => Reset(false);
    private async void More_Click(object sender, RoutedEventArgs e) => await _workspace.MoreAsync();

    private void Query_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; _ = SearchAsync(); }
        if (e.Key == Key.Escape) { e.Handled = true; Reset(false); }
    }

    private void Search_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace.Searching) _workspace.Stop();
        else _ = SearchAsync(true);
    }

    private Task SearchAsync(bool refresh = false)
    {
        var game = SelectedStoreGame;
        var kind = KindBox.SelectedIndex <= 0 ? "All" : KindBox.SelectedItem?.ToString() ?? "All";
        var query = new StoreQuery(game, QueryBox.Text?.Trim() ?? "", SourceBox.SelectedItem?.ToString() ?? "All sources", kind, _sort);
        _ = LoadGameInfoAsync(game);
        return _workspace.StartAsync(query, refresh);
    }

    private void UpdateSearch()
    {
        var count = _hitView.Count;
        QuickGames.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailPane.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchButton.Content = _workspace.Searching ? "Stop" : "Search";
        MoreButton.Visibility = _workspace.HasMore ? Visibility.Visible : Visibility.Collapsed;
        EmptyResults.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = _workspace.Searching ? "Searching…" :
            StatusFilterBox.SelectedIndex > 0 ? "No packs with this status" :
            _workspace.CurrentText.Length > 1 || !SelectedStoreGame.IsAll ? "No matching packs" : "Find packs for your library";
        HintText.Text = $"{count} packs   ·   {_workspace.Message}";
    }

    private void ShowRows()
    {
        var rows = _workspace.Rows().ToList();
        ReplaceHits(rows);
        ApplyLocalState();
        _ = PrefetchThumbsAsync(rows, _workspace.Token);
    }

    private async Task LoadGameInfoAsync(StoreGame game)
    {
        _infoCts?.Cancel();
        _gameInfo = null;
        _infoCts = new CancellationTokenSource();
        var ct = _infoCts.Token;
        if (game.IsAll || SourceBox.SelectedIndex > 1)
        {
            GameHeader.Visibility = Visibility.Collapsed;
            return;
        }

        GameHeader.Visibility = Visibility.Visible;
        GameTitle.Text = game.Name;
        GameMeta.Text = game.IdentityText;
        GameDesc.Text = "Loading game details…";
        GameCover.Source = null;
        try
        {
            var info = await _store.GetGameInfoAsync(game, ct);
            if (ct.IsCancellationRequested) return;
            _gameInfo = info;
            GameTitle.Text = info.Name;
            GameMeta.Text = string.IsNullOrWhiteSpace(info.Meta) ? info.IdentityText : info.Meta;
            GameDesc.Text = info.Description;
            var cover = await StoreImageCache.LoadAsync(info.CoverUrl ?? info.BannerUrl, 160, ct);
            if (cover is not null && !ct.IsCancellationRequested)
            {
                info.Cover = cover;
                GameCover.Source = cover;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!ct.IsCancellationRequested) GameDesc.Text = game.IdentityText;
        }
    }

    private void MergeHits(IEnumerable<PackHit> incoming, bool replaceMissing)
    {
        var incomingList = incoming.ToList();
        var map = _hits
            .GroupBy(StoreResultCache.HitKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var hit in incomingList)
        {
            var key = StoreResultCache.HitKey(hit);
            if (map.TryGetValue(key, out var existing))
                CopyLive(existing, hit);
            else
            {
                _hits.Add(hit);
                map[key] = hit;
            }
        }
        if (replaceMissing)
        {
            var keep = incomingList.Select(StoreResultCache.HitKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var i = _hits.Count - 1; i >= 0; i--)
                if (!keep.Contains(StoreResultCache.HitKey(_hits[i])))
                    _hits.RemoveAt(i);
        }
        _hitView.Refresh();
    }

    private void ReplaceHits(IReadOnlyList<PackHit> live)
    {
        var selected = ResultList.SelectedItem is PackHit hit ? StoreResultCache.HitKey(hit) : null;
        MergeHits(live, replaceMissing: true);
        if (selected is null) return;
        var match = _hits.FirstOrDefault(h =>
            string.Equals(StoreResultCache.HitKey(h), selected, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            ResultList.SelectedItem = match;
    }

    private static void CopyLive(PackHit dest, PackHit src)
    {
        dest.Title = src.Title;
        dest.Kind = src.Kind;
        dest.Author = src.Author;
        dest.Version = src.Version;
        dest.Summary = src.Summary;
        dest.AddedUtc = src.AddedUtc;
        dest.UpdatedUtc = src.UpdatedUtc;
        dest.LikeCount = src.LikeCount;
        dest.DownloadCount = src.DownloadCount;
        dest.ViewCount = src.ViewCount;
        dest.PostCount = src.PostCount;
        dest.WasFeatured = src.WasFeatured;
        dest.SearchRank = src.SearchRank;
        dest.DownloadUrl = src.DownloadUrl ?? dest.DownloadUrl;
        dest.FileName = src.FileName ?? dest.FileName;
        dest.ItemId = src.ItemId ?? dest.ItemId;
        dest.ImageUrl = src.ImageUrl ?? dest.ImageUrl;
        if (src.ScreenshotUrls.Count > dest.ScreenshotUrls.Count)
            dest.ScreenshotUrls = src.ScreenshotUrls;
        else if (src.ScreenshotUrls.Count > 0 && dest.ScreenshotUrls.Count == 0)
            dest.ScreenshotUrls = src.ScreenshotUrls;
        if (src.Size > 0) dest.Size = src.Size;
        dest.SourceGameId = src.SourceGameId ?? dest.SourceGameId;
        dest.GameName = string.IsNullOrWhiteSpace(src.GameName) ? dest.GameName : src.GameName;
    }

    private bool HitPassesFilter(object obj) => obj is PackHit hit &&
        StoreBrowser.Status(hit, StatusFilterBox.SelectedIndex) && (!_sort.ThisWeek || StoreBrowser.Recent(hit));

    private void ApplyViewFilter()
    {
        using (_hitView.DeferRefresh())
        {
            _hitView.SortDescriptions.Clear();
            _hitView.SortDescriptions.Add(new SortDescription(nameof(PackHit.PinRank), ListSortDirection.Descending));
            _hitView.SortDescriptions.Add(_sort.UsesApi && !_sort.ThisWeek
                ? new SortDescription(nameof(PackHit.SearchRank), ListSortDirection.Ascending)
                : new SortDescription(_sort.ClientProperty, _sort.Direction));
        }
        _hitView.Refresh();
        if (_hitView.Count > 0 && ResultList.SelectedIndex < 0) ResultList.SelectedIndex = 0;
        if (_hitView.Count == 0) ClearDetail();
        UpdateSearch();
    }

    private async Task PrefetchThumbsAsync(IReadOnlyList<PackHit> hits, CancellationToken ct)
    {
        try
        {
            await Parallel.ForEachAsync(hits.Take(24),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (hit, token) =>
                {
                    var bmp = await StoreImageCache.LoadAsync(hit.BestImageUrl, 220, token);
                    if (bmp is null) return;
                    await Dispatcher.InvokeAsync(() => hit.Thumbnail = bmp);
                });
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Result_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!IsLoaded || _hits.Count == 0 || _workspace.Token.IsCancellationRequested) return;
        var visible = new List<PackHit>();
        for (var i = 0; i < ResultList.Items.Count && visible.Count < 16; i++)
        {
            if (ResultList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement { IsVisible: true })
                continue;
            if (ResultList.Items[i] is PackHit { HasThumbnail: false } hit)
                visible.Add(hit);
        }
        if (visible.Count > 0)
            _ = PrefetchThumbsAsync(visible, _workspace.Token);
    }

    private async void Result_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ResultList.SelectedItem is not PackHit hit)
        {
            ClearDetail();
            return;
        }

        BindDetail(hit);
        BindDetailMeta(hit);
        ShowRomHackDetail(hit);
        UpdateDetailStatus(hit);
        UpdateDetailActions(hit);
        _ = InspectSelectedAsync(hit);
        await LoadScreenshotsAsync(hit);
    }

    private void BindDetailMeta(PackHit hit)
    {
        DetailTitle.Text = hit.Title;
        var dates = new List<string>();
        if (!string.IsNullOrWhiteSpace(hit.SizeText)) dates.Add(hit.SizeText);
        if (hit.LikeCount > 0) dates.Add(hit.LikeCount + " likes");
        if (hit.DownloadCount > 0) dates.Add(hit.DownloadCount + " downloads");
        if (hit.ViewCount > 0) dates.Add(hit.ViewCount + " views");
        if (hit.WasFeatured) dates.Add("featured");
        if (!string.IsNullOrEmpty(hit.AddedText)) dates.Add("added " + hit.AddedText);
        if (!string.IsNullOrEmpty(hit.UpdatedText)) dates.Add("updated " + hit.UpdatedText);
        var meta = string.IsNullOrWhiteSpace(hit.GameLabel)
            ? hit.CardMeta
            : hit.GameLabel + " · " + hit.CardMeta;
        if (dates.Count > 0)
            meta = string.IsNullOrWhiteSpace(meta) ? string.Join(" · ", dates) : meta + " · " + string.Join(" · ", dates);
        DetailMeta.Text = meta;
        DetailSummary.Text = hit.Summary;
    }

    private async Task LoadScreenshotsAsync(PackHit hit)
    {
        _shotCts?.Cancel();
        _shotCts = new CancellationTokenSource();
        var ct = _shotCts.Token;
        PreviewImage.Source = (hit.Preview as ImageSource) ?? (hit.Thumbnail as ImageSource);
        PreviewPlaceholder.Visibility = PreviewImage.Source is null ? Visibility.Visible : Visibility.Collapsed;
        _shots.Clear();
        ShotList.Visibility = Visibility.Collapsed;

        var urls = hit.ScreenshotUrls.Count > 0
            ? hit.ScreenshotUrls
            : string.IsNullOrEmpty(hit.ImageUrl) ? [] : [hit.ImageUrl];
        foreach (var url in urls.Take(8))
        {
            BitmapImage? bmp;
            try { bmp = await StoreImageCache.LoadAsync(url, 480, ct); }
            catch (OperationCanceledException) { return; }
            if (bmp is null || ct.IsCancellationRequested || !ReferenceEquals(_detailHit, hit)) return;
            if (!hit.HasPreview)
            {
                hit.Preview = bmp;
                PreviewImage.Source = bmp;
                PreviewPlaceholder.Visibility = Visibility.Collapsed;
            }
            if (!hit.HasThumbnail)
                hit.Thumbnail = bmp;
            _shots.Add(bmp);
            if (_shots.Count > 1) ShotList.Visibility = Visibility.Visible;
        }
    }

    private void Shot_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ShotList.SelectedItem is ImageSource img)
        {
            PreviewImage.Source = img;
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowRomHackDetail(PackHit hit)
    {
        if (hit.IsRomHack)
        {
            DetailRom.Visibility = Visibility.Visible;
            var rom = hit.RequiredRomName ?? hit.OriginalGame ?? hit.GameName;
            var hashes = new List<string>();
            if (!string.IsNullOrWhiteSpace(hit.FileSha1)) hashes.Add("SHA-1 " + hit.FileSha1);
            if (!string.IsNullOrWhiteSpace(hit.FileCrc32)) hashes.Add("CRC32 " + hit.FileCrc32);
            DetailRom.Text = PackStore.LegalHackNl + Environment.NewLine + Environment.NewLine +
                             (string.IsNullOrWhiteSpace(rom) ? "Basis-ROM: zie de hack-pagina." : "Basis-ROM: " + rom) +
                             (hashes.Count == 0 ? "" : Environment.NewLine + string.Join(" · ", hashes));
        }
        else
        {
            DetailRom.Visibility = Visibility.Collapsed;
        }
    }

    private async Task InspectSelectedAsync(PackHit hit)
    {
        try
        {
            await _store.InspectHitAsync(hit);
            if (!ReferenceEquals(_detailHit, hit)) return;
            BindDetailMeta(hit);
            ShowRomHackDetail(hit);
            if (TargetResolver is not null)
                hit.TargetPath = TargetResolver(hit);
            UpdateDetailStatus(hit);
            if (hit.ScreenshotUrls.Count > 0 && _shots.Count == 0)
                await LoadScreenshotsAsync(hit);
        }
        catch
        {
            // inspect is optioneel
        }
    }

    private void BindDetail(PackHit hit)
    {
        if (_detailHit is not null)
            _detailHit.PropertyChanged -= Hit_PropertyChanged;
        _detailHit = hit;
        hit.PropertyChanged += Hit_PropertyChanged;
    }

    private void Hit_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is PackHit hit &&
            e.PropertyName is nameof(PackHit.StatusText) or nameof(PackHit.StatusDetail)
                or nameof(PackHit.RemotePath) or nameof(PackHit.TargetPath) or nameof(PackHit.LocalFile)
                or nameof(PackHit.IsInstalled) or nameof(PackHit.IsDownloaded) or nameof(PackHit.IsEnabled)
                or nameof(PackHit.IsBusy) or nameof(PackHit.IsQueued)
                or nameof(PackHit.SizeText) or nameof(PackHit.CardMeta))
        {
            UpdateDetailStatus(hit);
            UpdateDetailActions(hit);
            BindDetailMeta(hit);
        }
    }

    private void UpdateDetailStatus(PackHit hit)
    {
        var text = hit.StatusDetail;
        if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(hit.TargetPath))
        {
            DetailStatus.Visibility = Visibility.Collapsed;
            return;
        }
        DetailStatus.Visibility = Visibility.Visible;
        DetailStatus.Text = string.IsNullOrWhiteSpace(text)
            ? "Destination · " + hit.TargetPath
            : text;
        DetailStatus.Foreground = hit.StatusKind switch
        {
            "ok" => (Brush)FindResource("Ok"),
            "err" => (Brush)FindResource("Danger"),
            "busy" => (Brush)FindResource("Accent"),
            "local" or "off" => (Brush)FindResource("Warn"),
            _ => (Brush)FindResource("Muted")
        };
        UpdateDetailActions(hit);
    }

    private void UpdateDetailActions(PackHit hit)
    {
        PageButton.IsEnabled = StoreUrls.NormalizeUrl(hit.PageUrl) != null;
        RefreshDownloads(hit);
        InstallButton.IsEnabled = !Working && !hit.IsBusy && !hit.IsQueued && (hit.IsRomHack || hit.CanDownload || hit.IsDownloaded);
        InstallButton.Content = InstallCaption(hit);
        var canToggle = !Working && CanToggle(hit);
        var canDelete = !Working && (hit.IsInstalled || hit.IsDownloaded) && !hit.IsBusy && !hit.IsQueued;
        EnableBtn.Visibility = canToggle && !hit.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        DisableBtn.Visibility = canToggle && hit.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        DeleteBtn.Visibility = canDelete ? Visibility.Visible : Visibility.Collapsed;
        DetailActions.Visibility = canToggle || canDelete ? Visibility.Visible : Visibility.Collapsed;
    }

    public void RefreshActions()
    {
        if (ResultList.SelectedItem is PackHit hit) UpdateDetailActions(hit);
        else RefreshDownloads(null);
    }

    private void ClearDetail()
    {
        if (_detailHit is not null)
            _detailHit.PropertyChanged -= Hit_PropertyChanged;
        _shotCts?.Cancel();
        RefreshDownloads(null);
        InstallButton.IsEnabled = PageButton.IsEnabled = false;
        _detailHit = null;
        DetailTitle.Text = "";
        DetailMeta.Text = "";
        DetailSummary.Text = "";
        DetailStatus.Text = "";
        DetailStatus.Visibility = Visibility.Collapsed;
        DetailActions.Visibility = Visibility.Collapsed;
        DetailRom.Visibility = Visibility.Collapsed;
        PreviewImage.Source = null;
        PreviewPlaceholder.Visibility = Visibility.Visible;
        _shots.Clear();
    }

    private void Install_Click(object sender, RoutedEventArgs e)
    {
        if (ResultList.SelectedItem is not PackHit hit)
        {
            MessageBox.Show("Select a result first to download.", "Store");
            return;
        }
        if (!hit.CanDownload && !hit.IsRomHack && !hit.IsDownloaded)
        {
            MessageBox.Show(
                "No automatic download for this item. The page will open so you can save the file yourself.",
                "Store");
            OpenPage(hit);
            return;
        }
        InstallRequested?.Invoke(hit);
    }

    private void Enable_Click(object sender, RoutedEventArgs e)
    {
        if (ContextHit() is PackHit hit)
            ToggleRequested?.Invoke(hit, true);
    }

    private void Disable_Click(object sender, RoutedEventArgs e)
    {
        if (ContextHit() is PackHit hit)
            ToggleRequested?.Invoke(hit, false);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (ContextHit() is PackHit hit)
            DeleteRequested?.Invoke(hit);
    }

    private void ResultMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (Mouse.DirectlyOver is DependencyObject src &&
            ItemsControl.ContainerFromElement(ResultList, src) is ListBoxItem item &&
            item.DataContext is PackHit hit)
            ResultList.SelectedItem = hit;

        var selected = ResultList.SelectedItem as PackHit;
        var canToggle = !Working && CanToggle(selected);
        var canDelete = selected is { IsBusy: false, IsQueued: false } &&
                        (selected.IsInstalled || selected.IsDownloaded);
        EnableMenu.Visibility = canToggle && selected is { IsEnabled: false }
            ? Visibility.Visible : Visibility.Collapsed;
        DisableMenu.Visibility = canToggle && selected is { IsEnabled: true }
            ? Visibility.Visible : Visibility.Collapsed;
        DeleteMenu.Visibility = canDelete ? Visibility.Visible : Visibility.Collapsed;
        if (selected is null)
            e.Handled = true;
    }

    private PackHit? ContextHit() =>
        ResultList.SelectedItem as PackHit ?? _detailHit;

    private void OpenPage_Click(object sender, RoutedEventArgs e)
    {
        if (ResultList.SelectedItem is PackHit hit)
            OpenPage(hit);
        else if (!string.IsNullOrWhiteSpace(_gameInfo?.PageUrl))
            Process.Start(new ProcessStartInfo(_gameInfo.PageUrl) { UseShellExecute = true });
    }

    private static void OpenPage(PackHit hit)
    {
        if (StoreUrls.NormalizeUrl(hit.PageUrl) is not string link) return;
        try { Process.Start(new ProcessStartInfo(link) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Open page"); }
    }
}
