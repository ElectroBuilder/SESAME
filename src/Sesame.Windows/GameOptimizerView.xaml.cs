using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sesame.Models;
using Sesame.Services;
using Sesame.Services.GameOptimizer;

namespace Sesame;

public partial class GameOptimizerView : UserControl
{
    private readonly ObservableCollection<OptimizerGame> _games = new();
    private readonly ListCollectionView _view;
    private DeckClient? _client;
    private AppCatalog? _catalog;
    private bool _busy;
    private bool _scanning;
    private bool _bindingArt;
    private bool _loadingMask;
    private CancellationTokenSource? _coverCts;
    private CancellationTokenSource? _scanCts;
    private Task? _scanTask;
    private DateTime _progressStarted;

    private CancellationTokenSource? _batch;
    private bool _changingSelection;
    public event Action? ImportRequested;
    private void Import_Click(object? sender, RoutedEventArgs e) => ImportRequested?.Invoke();
    public event Action<string>? StatusChanged;
    public event Func<IReadOnlyList<RomFileHit>, IReadOnlyList<OptimizerGame>, Task>? LibraryScanned;
    public int ReviewCount => _games.Count(g => g.NeedsReview);
    public List<object> Covers => _games.Where(g => g.HasArtwork && g.Cover != null).Take(3).Select(g => g.Cover!).ToList();

    public int Count => _games.Count;
    public int InSteamCount => _games.Count(g => g.InSteam);
    public int SelectedCount => _games.Count(g => g.Selected && g.Ready);
    public int LockedCount => _games.Count(g => g.OptimizeLocked);
    public int MissingArtworkCount => _games.Count(g => !g.HasArtwork && !g.OptimizeLocked && !g.NeedsSystem);

    public GameOptimizerView()
    {
        InitializeComponent();
        _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_games);
        _view.Filter = FilterGame;
        GameList.ItemsSource = _view;
        ListColumns.Attach(GameList, _view, filterBoxes: false, properties: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["FPS"] = nameof(OptimizerGame.Fps)
        });
        SystemFilter.Items.Add("All systems");
        SystemFilter.SelectedIndex = 0;
        StateFilter.ItemsSource = LibraryManager.Filters;
        RecompButton.Content = RecompDirectory.ButtonText;
        StateFilter.SelectedIndex = 0;
        SearchBox.TextChanged += (_, _) => RefreshView();
        _loadingMask = true;
        MaskBox.IsChecked = OptimizerSettings.UseMasks;
        _loadingMask = false;
        UpdateHint();
        ShowGame(null);
    }

    public void Attach(DeckClient client, AppCatalog catalog)
    {
        _client = client;
        _catalog = catalog;
    }

    public async void OnConnected()
    {
        CancelBackgroundScan();
        ClearGames();
        var key = CacheKey();
        var host = CacheHost();
        OptimizerPicks.CurrentKey = key;
        HintText.Text = "Opening library…";
        var generation = _scanCts;
        var cached = await Task.Run(() => OptimizerLibraryCache.Load(key, host));
        if (_client is not { IsConnected: true } || CacheKey() != key || generation != _scanCts) return;
        if (cached.Count > 0) ApplyScanResults(cached, prefetch: false);
        if (LibraryPaths.Current.AutoScan)
        {
            await ScanLibraryAsync(false);
            return;
        }
        HintText.Text = "Scan to refresh games, apps and launchers.";
        if (cached.Count == 0) return;
        await Task.Run(() => SteamGridArt.AttachAll(_client, cached));
        if (key == CacheKey() && generation == _scanCts) await PrefetchCoversAsync();
    }

    public void LoadCachedLibrary()
    {
        OnConnected();
    }

    public async Task RefreshAfterImportAsync()
    {
        if (_scanTask is { IsCompleted: false }) await _scanTask;
        await ScanLibraryAsync(false);
    }

    public void StartBackgroundScan() => _ = ScanLibraryAsync();

    public void CancelBackgroundScan()
    {
        _batch?.Cancel();
        _batch = null;
        FillButton.Content = "Find covers";
        _choiceCts?.Cancel();
        _coverCts?.Cancel();
        _scanCts?.Cancel();
        _scanCts = null;
        _scanning = false;
        HideProgress();
    }

    public void OnSettingsClosed(bool keyChanged, bool launchersChanged)
    {
        UpdateHint();
        _loadingMask = true;
        MaskBox.IsChecked = OptimizerSettings.UseMasks;
        _loadingMask = false;
        RefreshMasks();
        if (keyChanged)
        {
            foreach (var game in _games)
            {
                if (string.IsNullOrEmpty(game.SelectedGridUrl))
                {
                    game.Cover = null;
                    game.CoverWide = null;
                }
            }
            if (GameList.SelectedItem is OptimizerGame selected)
                ShowGame(selected);
            _ = PrefetchCoversAsync();
        }
        if (launchersChanged)
            HintText.Text = "Emulator settings changed. Refreshing launchers…";
    }

    private void UpdateHint()
    {
        HintText.Text = OptimizerSettings.HasSteamGridDb
            ? "Connect, then Scan. SESAME writes its own shortcuts only; Hydra and Steam ROM Manager stay."
            : "Covers are available without a key. Add SteamGridDB in Settings for more choices.";
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await ScanLibraryAsync();

    public Task ScanLibraryAsync(bool overlay = true)
    {
        if (_busy) return Task.CompletedTask;
        if (_scanning && _scanTask is { IsCompleted: false }) return _scanTask;
        _scanTask = ScanLibraryCoreAsync(overlay);
        return _scanTask;
    }

    private async Task ScanLibraryCoreAsync(bool overlay)
    {
        if (_client is not { IsConnected: true } || _catalog is null) return;
        if (_busy || _scanning) return;
        _batch?.Cancel();
        _scanning = true;
        _scanCts?.Cancel();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        if (overlay)
        {
            ShowProgress(new OptimizeProgress
            {
                Title = "Scanning library",
                Detail = "Reading ROMs, Hydra games and apps on the Deck…",
                Indeterminate = true
            });
        }
        HintText.Text = "Scanning library…";
        StatusChanged?.Invoke("Optimize: scanning…");
        try
        {
            var catalog = _catalog;
            var client = _client;
            var scanKey = CacheKey();
            OptimizerPicks.CurrentKey = scanKey;
            var progress = overlay
                ? new Progress<OptimizeProgress>(p => Dispatcher.Invoke(() => ShowProgress(p)))
                : new Progress<OptimizeProgress>(p => Dispatcher.Invoke(() =>
                    StatusChanged?.Invoke(string.IsNullOrEmpty(p.Detail) ? p.Title : p.Title + " — " + p.Detail)));
            var (snapshot, games) = await Task.Run(() =>
            {
                var files = RomScan.ListFiles(client, catalog);
                cts.Token.ThrowIfCancellationRequested();
                return (files, GameOptimizerService.Scan(client, catalog, progress, files));
            }, cts.Token);
            if (cts.IsCancellationRequested) return;
            if (!string.Equals(CacheKey(), scanKey, StringComparison.OrdinalIgnoreCase)) return;
            ApplyScanResults(games, prefetch: true);
            _ = CheckDirectoryAsync();
            Persist();
            if (LibraryScanned != null) await LibraryScanned(snapshot, games);
            if (cts.IsCancellationRequested) return;
            var ready = games.Count(g => g.Ready);
            HintText.Text = $"{ready} ready to launch. Changes reach Steam only after you confirm a sync.";
            StatusChanged?.Invoke($"Library: {games.Count} titles");
        }
        catch (OperationCanceledException)
        {
            /* disconnected */
        }
        catch (Exception ex)
        {
            HintText.Text = "Scan failed: " + ex.Message;
            StatusChanged?.Invoke("Optimize: scan failed");
        }
        finally
        {
            if (ReferenceEquals(_scanCts, cts))
            {
                _scanning = false;
                if (overlay) HideProgress();
            }
        }
    }

    private void ApplyScanResults(IReadOnlyList<OptimizerGame> games, bool prefetch)
    {
        var previous = _games.ToList();
        var previousByKey = previous
            .GroupBy(ExtraShortcuts.KeyOf, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var selectedKey = GameList.SelectedItem is OptimizerGame selected
            ? ExtraShortcuts.KeyOf(selected)
            : "";
        var filter = SystemFilter.SelectedItem as string;
        foreach (var old in _games)
            old.PropertyChanged -= Game_PropertyChanged;
        _games.Clear();
        SystemFilter.Items.Clear();
        SystemFilter.Items.Add("All systems");
        foreach (var system in games.Select(g => g.SystemName).Distinct().OrderBy(s => s))
            SystemFilter.Items.Add(system);
        if (filter is not null && SystemFilter.Items.Contains(filter))
            SystemFilter.SelectedItem = filter;
        else
            SystemFilter.SelectedIndex = 0;
        foreach (var game in games)
        {
            if (!game.NeedsSystem && previousByKey.TryGetValue(ExtraShortcuts.KeyOf(game), out var olds))
            {
                if (!game.IsRom) ExtraShortcuts.UnionChoices(game, olds);
                var old = olds[0];
                // In-session checkbox / lock wins over disk when both exist.
                game.OptimizeLocked = old.OptimizeLocked;
                if (old.SystemId == game.SystemId && !game.Duplicate) game.Selected = game.Ready && old.Selected;
                CopyPreview(old, game);
            }
            game.PropertyChanged += Game_PropertyChanged;
            _games.Add(game);
        }
        RefreshView();
        if (selectedKey.Length > 0)
        {
            var match = _games.FirstOrDefault(g =>
                string.Equals(ExtraShortcuts.KeyOf(g), selectedKey, StringComparison.OrdinalIgnoreCase));
            if (match is not null) GameList.SelectedItem = match;
            else if (_games.Count > 0) GameList.SelectedIndex = 0;
        }
        else if (_games.Count > 0 && GameList.SelectedItem is null)
            GameList.SelectedIndex = 0;
        if (prefetch)
            _ = PrefetchCoversAsync();
    }

    private static void CopyPreview(OptimizerGame from, OptimizerGame to)
    {
        if (from.Cover is null || to.GridBytes != null || to.SystemId != from.SystemId) return;
        if (to.SelectedGridUrl is not null && from.SelectedGridUrl is not null &&
            !string.Equals(from.SelectedGridUrl, to.SelectedGridUrl, StringComparison.Ordinal))
            return;
        to.Cover = from.Cover;
        to.CoverWide = from.CoverWide;
        to.Hero = from.Hero;
        to.Logo = from.Logo;
        to.Icon = from.Icon;
        to.GridBytes ??= from.GridBytes;
        to.WideBytes ??= from.WideBytes;
        to.HeroBytes ??= from.HeroBytes;
        to.LogoBytes ??= from.LogoBytes;
        to.IconBytes ??= from.IconBytes;
        to.ArtworkChoices.Clear();
        to.ArtworkChoices.AddRange(from.ArtworkChoices);
    }

    private async void OptimizeSelected_Click(object sender, RoutedEventArgs e) =>
        await RunOptimizeInteractiveAsync();

    public async Task RunOptimizeInteractiveAsync()
    {
        if (_scanTask is { IsCompleted: false }) await _scanTask;
        var selected = _games.Where(g => g.Selected && g.Ready).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("Select at least one unlocked game.", "Sync to Steam");
            return;
        }
        if (_client is not { IsConnected: true })
        {
            MessageBox.Show("Connect to the Steam Deck first.", "Sync to Steam");
            return;
        }

        // Do not Detect() on the UI thread here — that used to freeze for many seconds
        // before the options dialog (or progress UI) appeared.
        var steamNote = $"{selected.Count(g => !g.InSteam)} new · {selected.Count(g => g.InSteam)} existing · " +
            $"{selected.Count(g => !g.HasArtwork)} without covers. Includes selected titles outside this view. " +
            "Only the most recently active Steam account is updated. " +
            "Steam is always paused briefly so shortcuts, artwork and collections can be written. " +
            "If the Deck is in Game Mode, SESAME switches to Desktop Mode, writes, then turns Game Mode back on.";

        var dlg = new OptimizeOptionsWindow { Owner = Window.GetWindow(this) };
        dlg.Bind(selected.Count,
            OptimizerSettings.OverwriteShortcuts,
            OptimizerSettings.OverwriteArtwork,
            OptimizerSettings.UseMasks,
            steamNote + NativeRecomp.SyncNotice(selected),
            selected.Any(g => !g.UseRecomp && g.SystemId == "wii" && DolphinInput.IsBound(g)) ? DolphinInput.DutchGyroHint : null);
        if (dlg.ShowDialog() != true) return;

        OptimizerSettings.OverwriteShortcuts = dlg.OverwriteShortcuts;
        OptimizerSettings.OverwriteArtwork = dlg.OverwriteArtwork;
        OptimizerSettings.UseMasks = dlg.UseMasks;
        OptimizerSettings.Save();
        _loadingMask = true;
        MaskBox.IsChecked = OptimizerSettings.UseMasks;
        _loadingMask = false;
        RefreshMasks();
        await OptimizeAsync(_games.ToList());
    }

    private void Mask_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingMask) return;
        OptimizerSettings.UseMasks = MaskBox.IsChecked == true;
        OptimizerSettings.Save();
        RefreshMasks();
    }

    private void RefreshMasks()
    {
        if (GameList.SelectedItem is OptimizerGame game) ShowGame(game);
    }

    private async Task OptimizeAsync(IReadOnlyList<OptimizerGame> games)
    {
        if (_client is not { IsConnected: true } || _catalog is null)
        {
            MessageBox.Show("Connect to the Steam Deck first.", "Sync to Steam");
            return;
        }
        if (_busy) return;
        if (!_games.Any(g => g.Selected))
        {
            MessageBox.Show("Select at least one game.", "Sync to Steam");
            return;
        }

        if (_scanTask is { IsCompleted: false })
            await _scanTask;

        _batch?.Cancel();
        _choiceCts?.Cancel();
        _coverCts?.Cancel();
        _busy = true;
        var catalog = _catalog;
        var client = _client;
        var progress = new Progress<OptimizeProgress>(p =>
        {
            ShowProgress(p);
            StatusChanged?.Invoke(string.IsNullOrEmpty(p.Detail) ? p.Title : p.Title + " — " + p.Detail);
        });
        ShowProgress(new OptimizeProgress
        {
            Title = "Prepare Steam",
            Detail = "Checking the Deck session and selected games…",
            Indeterminate = true
        });
        OptimizeReport? report = null;
        try
        {
            report = await Task.Run(() =>
                GameOptimizerService.ApplyAsync(client, catalog, games, progress, CancellationToken.None));
            HintText.Text = report.Summary;
            StatusChanged?.Invoke(report.Summary);
            Persist();
            ShowGame(GameList.SelectedItem as OptimizerGame);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Sync to Steam");
        }
        finally
        {
            _busy = false;
            HideProgress();
        }
        if (report is { Errors.Count: > 0 })
            MessageBox.Show(string.Join(Environment.NewLine, report.Errors.Take(8)), "Sync to Steam");
    }

    private void ShowProgress(OptimizeProgress p)
    {
        if (ProgressOverlay.Visibility != Visibility.Visible)
        {
            ProgressOverlay.Visibility = Visibility.Visible;
            _progressStarted = DateTime.UtcNow;
        }
        OverlayTitle.Text = string.IsNullOrWhiteSpace(p.Title) ? "Working…" : p.Title;
        OverlayDetail.Text = p.Detail ?? "";
        OverlayCount.Text = p.Total > 0
            ? (p.Current > 0 ? $"Game {p.Current}/{p.Total}" : $"{p.Total} games")
            : "";
        OverlayCount.Visibility = string.IsNullOrEmpty(OverlayCount.Text)
            ? Visibility.Collapsed : Visibility.Visible;
        if (p.Indeterminate)
        {
            OverlayBar.IsIndeterminate = true;
            OverlayPercent.Text = "";
            OverlayEta.Text = "";
            return;
        }
        OverlayBar.IsIndeterminate = false;
        var pct = Math.Clamp(p.Percent, 0, 100);
        OverlayBar.Value = pct;
        OverlayPercent.Text = Math.Round(pct).ToString("0") + "%";
        OverlayEta.Text = EtaText(pct);
    }

    private void HideProgress()
    {
        OverlayBar.IsIndeterminate = false;
        ProgressOverlay.Visibility = Visibility.Collapsed;
    }

    private string EtaText(double percent)
    {
        if (percent < 8) return "";
        var elapsed = DateTime.UtcNow - _progressStarted;
        if (elapsed.TotalSeconds < 3) return "";
        var remain = TimeSpan.FromSeconds(elapsed.TotalSeconds * (100 - percent) / percent);
        if (remain.TotalSeconds < 8) return "Almost done…";
        if (remain.TotalHours >= 1)
            return $"About {remain.Hours} h {remain.Minutes} min left";
        if (remain.TotalMinutes >= 1.5)
            return $"About {Math.Ceiling(remain.TotalMinutes)} min left";
        return $"About {Math.Max(10, Math.Ceiling(remain.TotalSeconds / 5) * 5)} s left";
    }

    public void UpsertManual(OptimizerGame game)
    {
        var key = ExtraShortcuts.KeyOf(game);
        var existing = _games.FirstOrDefault(g =>
            string.Equals(ExtraShortcuts.KeyOf(g), key, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            ExtraShortcuts.UnionChoices(game, [existing]);
            game.OptimizeLocked = existing.OptimizeLocked;
            game.Selected = existing.OptimizeLocked ? false : existing.Selected;
            CopyPreview(existing, game);
            existing.PropertyChanged -= Game_PropertyChanged;
            var i = _games.IndexOf(existing);
            game.PropertyChanged += Game_PropertyChanged;
            _games[i] = game;
        }
        else
        {
            game.PropertyChanged += Game_PropertyChanged;
            _games.Add(game);
            if (!SystemFilter.Items.Contains(game.SystemName))
                SystemFilter.Items.Add(game.SystemName);
        }
        Persist();
        _view.Refresh();
    }

    public void RemoveManual(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        var hit = _games.FirstOrDefault(g => g.ManualId == id);
        if (hit is null) return;
        hit.PropertyChanged -= Game_PropertyChanged;
        _games.Remove(hit);
        Persist();
        _view.Refresh();
    }

    private void PickLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is not OptimizerGame game)
        {
            MessageBox.Show(Window.GetWindow(this), "Select a row first.", "Choose launch");
            return;
        }

        if (game.LaunchChoices.Count == 0)
            game.LaunchChoices.Add(new LaunchChoice
            {
                Exe = game.Target,
                StartDir = game.StartDir,
                Options = game.LaunchOptions,
                RomPath = game.RomPath
            });
        var win = new PickLaunchWindow(game) { Owner = Window.GetWindow(this) };
        if (win.ShowDialog() != true || win.Chosen is null) return;
        ExtraShortcuts.ApplyLaunch(game, win.Chosen);
        game.Selected = game.Ready;
        Persist();
        ShowGame(game);
    }

    public void ShowFilter(int index)
    {
        SearchBox.Clear();
        SystemFilter.SelectedIndex = 0;
        StateFilter.SelectedIndex = index;
        RefreshView();
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e) => RefreshView();

    private void RefreshView()
    {
        if (_view == null) return;
        _view.Refresh();
        Summary.Text = LibraryManager.Summary(_games, _view.Count);
        EmptyMessage.Visibility = _view.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyMessage.Text = _games.Count == 0 ? "Add a folder in Files or scan your Deck to get started."
            : "No titles match. Try All titles or clear your search.";
        if (_view.Count > 0 && GameList.SelectedIndex < 0) GameList.SelectedIndex = 0;
    }

    private void SelectVisible_Click(object sender, RoutedEventArgs e) => SelectVisible(true, true);
    private void ClearSelection_Click(object sender, RoutedEventArgs e) => SelectVisible(false, true);
    private void SelectAll_Click(object sender, RoutedEventArgs e) => SelectVisible(SelectAllBox.IsChecked == true, false);

    private void SelectVisible(bool select, bool replace)
    {
        var visible = _view.Cast<OptimizerGame>().ToHashSet();
        _changingSelection = true;
        try
        {
            foreach (var game in _games)
                if (replace || visible.Contains(game))
                    game.Selected = select && visible.Contains(game) && game.Ready;
        }
        finally { _changingSelection = false; }
        RefreshView();
        Persist();
    }

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) SearchBox.Clear();
        if (e.Key == Key.Enter) RefreshView();
    }

    private bool FilterGame(object obj) => obj is OptimizerGame game &&
        LibraryManager.Matches(game, StateFilter.SelectedIndex, SystemFilter.SelectedItem as string, SearchBox.Text);

    private async void SetPlatform_Click(object sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is not OptimizerGame game || _client == null || _scanning ||
            PlatformChoice.SelectedItem is not SystemProfile profile) return;
        try
        {
            LibraryManager.SetSystem(_client, game, profile.Id == "" ? null : profile);
            await ScanLibraryAsync();
        }
        catch (Exception ex) { HintText.Text = ex.Message; }
    }

    private void Game_Changed(object sender, SelectionChangedEventArgs e) =>
        ShowGame(GameList.SelectedItem as OptimizerGame);

    private void Name_LostFocus(object sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is not OptimizerGame game || game.OptimizeLocked) return;
        var name = NameBox.Text?.Trim();
        var query = QueryBox.Text?.Trim();
        if (!string.IsNullOrEmpty(name) && name != game.DisplayName)
        {
            if (string.IsNullOrEmpty(query) || query == game.DisplayName || query == LibraryManager.SearchTitle(game.DisplayName))
                QueryBox.Text = query = LibraryManager.SearchTitle(name);
            game.DisplayName = name;
        }
        game.SearchQuery = query ?? game.SearchQuery;
        Remember(game);
    }

    private async Task CheckDirectoryAsync()
    {
        try
        {
            await RecompDirectory.RefreshAsync(installed: _games.Select(g => g.Generated).OfType<PortProfile>().ToList());
            RecompButton.Content = RecompDirectory.ButtonText;
            if (StateFilter.SelectedIndex is 8 or 9) RefreshView();
            else if ((GameList.SelectedItem as OptimizerGame) is { } game) RecompInfo.Text = NativeRecomp.Description(game);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    private void Recomps_Click(object sender, RoutedEventArgs e)
    {
        var window = new RecompWindow(_games.ToList(), _client?.IsConnected == true && !_busy && !_scanning)
            { Owner = Window.GetWindow(this) };
        window.ShowDialog();
        if (window.Queued is { } game)
        {
            if (!_games.Contains(game)) UpsertManual(game);
            else Persist();
            ShowFilter(7);
            GameList.SelectedItem = game;
            HintText.Text = game.DisplayName + " queued. Review selection, then Sync to Steam.";
        }
        RecompButton.Content = RecompDirectory.ButtonText;
        RefreshView();
    }

    private async void CheckPads_Click(object sender, RoutedEventArgs e)
    {
        var client = _client;
        if ((GameList.SelectedItem as OptimizerGame) is not { } game) return;
        if (client?.IsConnected != true) { PadReport.Text = "Connect to the Deck first."; return; }
        CheckPads.IsEnabled = false;
        PadReport.Text = "Reading SDL gamepads on the Deck…";
        try
        {
            var report = await Task.Run(() => NativeRecomp.CheckGamepads(client, game));
            if ((GameList.SelectedItem as OptimizerGame) == game) PadReport.Text = report;
        }
        catch (Exception ex) { if ((GameList.SelectedItem as OptimizerGame) == game) PadReport.Text = ex.Message; }
        finally { CheckPads.IsEnabled = true; }
    }

    private void LaunchMode_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || GameList.SelectedItem is not OptimizerGame { CanSelect: true } game) return;
        if (sender == NativeBox)
        {
            if (NativeBox.IsChecked == true && !game.HasRecomp && RecompDirectory.Suggest(game) is { } plan)
                PortProfile.Choose(game, plan);
            game.PreferNative = NativeBox.IsChecked == true;
            game.Selected = game.Ready;
        }
        else game.AutoGamepads = GamepadsBox.IsChecked == true;
        Persist();
        RefreshView();
        ShowGame(GameList.SelectedItem as OptimizerGame);
    }

    private async void ShowGame(OptimizerGame? game)
    {
        _choiceCts?.Cancel();
        _coverCts?.Cancel();
        ArtworkGrid.Visibility = game is { NeedsSystem: false } ? Visibility.Visible : Visibility.Collapsed;
        ArtTabs.Visibility = ArtworkGrid.Visibility;
        PlatformPanel.Visibility = Visibility.Collapsed;
        LaunchButton.Visibility = game?.HasLaunchChoices == true && !game.OptimizeLocked ? Visibility.Visible : Visibility.Collapsed;
        RecompInfo.Text = game == null ? "" : NativeRecomp.Description(game);
        RecompInfo.Visibility = RecompInfo.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        NativeBox.Visibility = game is { CanSelect: true } && (game.HasRecomp || RecompDirectory.Suggest(game) != null)
            ? Visibility.Visible : Visibility.Collapsed;
        NativeBox.IsChecked = game?.UseRecomp == true;
        GamepadsBox.Visibility = game is { ManageGamepads: true, CanSelect: true } ? Visibility.Visible : Visibility.Collapsed;
        GamepadsBox.IsChecked = game?.AutoGamepads == true;
        CheckPads.Visibility = game?.ManageGamepads == true ? Visibility.Visible : Visibility.Collapsed;
        PadReport.Text = "";
        SourcePath.Text = game?.RomPath ?? "";
        if (game is { IsRom: true, OptimizeLocked: false } && SystemCatalog.Candidates(game.FileName) is { Count: > 1 } options)
        {
            PlatformPanel.Visibility = Visibility.Visible;
            PlatformChoice.ItemsSource = options.Prepend(new SystemProfile { Name = "Automatic" }).ToList();
            PlatformChoice.SelectedItem = options.FirstOrDefault(p => p.Id == game.SystemId);
            if (PlatformChoice.SelectedIndex < 0) PlatformChoice.SelectedIndex = 0;
        }
        CoverImage.Source = null;
        WideImage.Source = null;
        HeroImage.Source = null;
        LogoImage.Source = null;
        IconImage.Source = null;
        if (game is null || game.NeedsSystem)
        {
            NameBox.Text = "";
            QueryBox.Text = "";
            NameBox.IsEnabled = false;
            QueryBox.IsEnabled = false;
            SearchArtBtn.IsEnabled = false;
            ArtTabs.IsEnabled = false;
            MetaText.Text = "";
            NoteText.Text = game?.Note ?? "";
            ClearArtLists();
            return;
        }

        NameBox.Text = game.DisplayName;
        QueryBox.Text = string.IsNullOrWhiteSpace(game.SearchQuery) ? game.DisplayName : game.SearchQuery;
        NameBox.IsEnabled = !game.OptimizeLocked;
        QueryBox.IsEnabled = !game.OptimizeLocked;
        SearchArtBtn.IsEnabled = !game.OptimizeLocked;
        ArtTabs.IsEnabled = !game.OptimizeLocked;
        MetaText.Text = !game.UseRecomp && string.IsNullOrEmpty(game.Target)
            ? $"{game.SystemName} · {game.FpsText} · no launcher"
            : $"{game.SystemName} · {game.FpsText} · {game.LaunchLabel}";
        NoteText.Text = game.OptimizeLocked
            ? (string.IsNullOrWhiteSpace(game.Note) ? "Locked — skipped during sync." : game.Note + " · Locked")
            : game.Note;

        var cts = new CancellationTokenSource();
        _coverCts = cts;
        try
        {
            ClearArtLists();
            CoverImage.Source = game.Cover as ImageSource;
            if (game.GridBytes != null) await PreviewAsync(game, cts.Token);
            if (cts.IsCancellationRequested || game.OptimizeLocked || !LibraryPaths.Current.AutoCovers) return;
            if (game.GridBytes != null) await LoadExtrasAsync(game, cts.Token);
            if (cts.IsCancellationRequested) return;
            BindArtTabs(game);
            if (game.GridBytes != null && game.ArtworkChoices.Count == 0) await LoadChoicesAsync(game, cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!cts.IsCancellationRequested) NoteText.Text = ex.Message; }
    }

    private async void Fill_Click(object sender, RoutedEventArgs e)
    {
        if (_batch is { IsCancellationRequested: false }) { _batch.Cancel(); return; }
        await PrefetchCoversAsync(true);
    }

    private async Task PrefetchCoversAsync(bool manual = false)
    {
        _batch?.Cancel();
        var batch = _batch = new CancellationTokenSource();
        var ct = batch.Token;
        FillButton.Content = "Stop lookup";
        var games = manual ? _view.Cast<OptimizerGame>().ToList() : _games.ToList();
        try
        {
            foreach (var game in games.Where(g => g.GridBytes != null && g.Cover == null))
            {
                ct.ThrowIfCancellationRequested();
                Thumbnail(game);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            }
            await ArtworkClient.FillMissingAsync(games, ct, Thumbnail,
                (n, total) => Summary.Text = $"Finding covers   ·   {n} of {total}", manual);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { HintText.Text = ex.Message; }
        finally
        {
            if (_batch == batch)
            {
                _batch = null;
                FillButton.Content = "Find covers";
                if (_client is { IsConnected: true }) Persist();
                RefreshView();
                StatusChanged?.Invoke(Summary.Text);
            }
        }
    }

    private void Thumbnail(OptimizerGame game)
    {
        if (game.GridBytes == null) return;
        try { game.Cover = ToBitmap(game.GridBytes, 132); }
        catch { game.HasArtwork = false; return; }
        if (!ReferenceEquals(GameList.SelectedItem, game)) return;
        if (QueryBox.IsKeyboardFocusWithin || NameBox.IsKeyboardFocusWithin)
            CoverImage.Source = game.Cover as ImageSource;
        else ShowGame(game);
    }

    private async Task PreviewAsync(OptimizerGame game, CancellationToken ct)
    {
        var profile = ProfileOf(game);
        if (game.WideBytes == null && LibraryPaths.Current.AutoCovers && !game.OptimizeLocked)
            game.WideBytes = await ArtworkClient.DownloadAsync(game.SelectedWideUrl, ct);
        if (ct.IsCancellationRequested) return;
        var portrait = game.GridBytes;
        var landscape = game.WideBytes ?? portrait;
        var pair = await Task.Run(() => (
            ToBitmap(CoverMask.Portrait(portrait, profile, game.IsRomHack, game.IsTranslation), 270),
            ToBitmap(CoverMask.Landscape(landscape, profile, game.IsRomHack, game.IsTranslation), 410)), ct);
        if (ct.IsCancellationRequested || !ReferenceEquals(GameList.SelectedItem, game)) return;
        CoverImage.Source = pair.Item1;
        WideImage.Source = pair.Item2;
    }

    private async Task LoadExtrasAsync(OptimizerGame game, CancellationToken ct)
    {
        if (game.HeroBytes is null && !string.IsNullOrEmpty(game.SelectedHeroUrl))
            game.HeroBytes = await ArtworkClient.DownloadAsync(game.SelectedHeroUrl, ct);
        if (game.LogoBytes is null && !string.IsNullOrEmpty(game.SelectedLogoUrl))
            game.LogoBytes = await ArtworkClient.DownloadAsync(game.SelectedLogoUrl, ct);
        if (game.IconBytes is null && !string.IsNullOrEmpty(game.SelectedIconUrl))
            game.IconBytes = await ArtworkClient.DownloadAsync(game.SelectedIconUrl, ct);
        if (game.SteamGridDbId is int gid &&
            (game.SelectedHeroUrl is null || game.SelectedLogoUrl is null || game.SelectedIconUrl is null))
        {
            var extra = new ArtworkSet
            {
                HeroUrl = game.SelectedHeroUrl,
                LogoUrl = game.SelectedLogoUrl,
                IconUrl = game.SelectedIconUrl
            };
            await ArtworkClient.EnsureExtraAssetsAsync(extra, gid, ct);
            game.SelectedHeroUrl ??= extra.HeroUrl;
            game.SelectedLogoUrl ??= extra.LogoUrl;
            game.SelectedIconUrl ??= extra.IconUrl;
            game.HeroBytes ??= await ArtworkClient.DownloadAsync(game.SelectedHeroUrl, ct);
            game.LogoBytes ??= await ArtworkClient.DownloadAsync(game.SelectedLogoUrl, ct);
            game.IconBytes ??= await ArtworkClient.DownloadAsync(game.SelectedIconUrl, ct);
        }
        if (ct.IsCancellationRequested) return;
        if (game.HeroBytes is { Length: > 0 }) game.Hero = ToBitmap(game.HeroBytes);
        if (game.LogoBytes is { Length: > 0 }) game.Logo = ToBitmap(game.LogoBytes);
        if (game.IconBytes is { Length: > 0 }) game.Icon = ToBitmap(game.IconBytes);
        Dispatcher.Invoke(() =>
        {
            if (!ReferenceEquals(GameList.SelectedItem, game)) return;
            HeroImage.Source = game.Hero as ImageSource;
            LogoImage.Source = game.Logo as ImageSource;
            IconImage.Source = game.Icon as ImageSource;
        });
    }

    private void ApplyPreview(OptimizerGame game, SystemProfile profile)
    {
        // Unmasked platforms (Hydra/apps): show the chosen grid as-is so the preview
        // matches the thumbnail — CoverMask fill was cropping titles off.
        byte[] portrait;
        byte[] landscape;
        if (!OptimizerSettings.UseMaskFor(profile.Id) && game.GridBytes is { Length: > 0 })
        {
            portrait = CoverMask.FitOnlyPublic(game.GridBytes, CoverMask.PortraitWidth, CoverMask.PortraitHeight);
            landscape = CoverMask.FitOnlyPublic(
                game.WideBytes ?? game.GridBytes, CoverMask.LandscapeWidth, CoverMask.LandscapeHeight);
        }
        else
        {
            portrait = CoverMask.Portrait(game.GridBytes ?? game.WideBytes, profile, game.IsRomHack, game.IsTranslation);
            landscape = CoverMask.Landscape(game.WideBytes ?? game.GridBytes, profile, game.IsRomHack, game.IsTranslation);
        }
        var portraitBmp = ToBitmap(portrait);
        var wideBmp = ToBitmap(landscape);
        game.Cover = portraitBmp;
        game.CoverWide = wideBmp;
        game.HasArtwork = game.GridBytes is { Length: > 0 } || game.WideBytes is { Length: > 0 };
        if (game.HasArtwork && OptimizerSettings.UseMaskFor(profile.Id) &&
            !game.ArtworkSource.Contains("mask", StringComparison.OrdinalIgnoreCase))
            game.ArtworkSource = (string.IsNullOrEmpty(game.ArtworkSource) || game.ArtworkSource == "—"
                ? "SteamGridDB" : game.ArtworkSource) + " + mask";
        Dispatcher.Invoke(() =>
        {
            if (!ReferenceEquals(GameList.SelectedItem, game)) return;
            CoverImage.Source = portraitBmp;
            WideImage.Source = wideBmp;
            HeroImage.Source = game.Hero as ImageSource;
            LogoImage.Source = game.Logo as ImageSource;
            IconImage.Source = game.Icon as ImageSource;
            NoteText.Text = game.Note;
        });
    }

    private async void SearchArt_Click(object sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is not OptimizerGame game || game.OptimizeLocked) return;
        game.SearchQuery = QueryBox.Text?.Trim() ?? game.DisplayName;
        _choiceCts?.Cancel();
        _coverCts?.Cancel();
        var cts = _coverCts = new CancellationTokenSource();
        NoteText.Text = "Looking for artwork…";
        try
        {
            if (!await ArtworkClient.LoadCoverAsync(game, cts.Token, replace: true, manual: true))
            {
                if (!cts.IsCancellationRequested) NoteText.Text = "No matching cover. Try a different title. Existing artwork kept.";
                return;
            }
            ClearArtLists();
            game.Cover = ToBitmap(game.GridBytes!, 132);
            await PreviewAsync(game, cts.Token);
            await LoadExtrasAsync(game, cts.Token);
            await LoadChoicesAsync(game, cts.Token);
            if (!cts.IsCancellationRequested) NoteText.Text = game.ArtworkSource;
            Remember(game);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!cts.IsCancellationRequested) NoteText.Text = ex.Message; }
    }

    private async Task LoadChoicesAsync(OptimizerGame game, CancellationToken ct)
    {
        try
        {
            var choices = await ArtworkGallery.SearchAsync(game, ct);
            if (choices.Count == 0 || ct.IsCancellationRequested) return;
            game.ArtworkChoices.Clear();
            game.ArtworkChoices.AddRange(choices.Take(100));
            Dispatcher.Invoke(() => BindArtTabs(game));
            foreach (var choice in game.ArtworkChoices)
            {
                var bytes = await ArtworkClient.DownloadAsync(choice.ThumbUrl, ct);
                if (bytes is null || ct.IsCancellationRequested) continue;
                var bmp = ToBitmap(bytes);
                choice.Preview = bmp;
            }
        }
        catch (OperationCanceledException)
        {
            /* volgende selectie */
        }
        catch
        {
            /* galerij is optioneel */
        }
    }

    private void BindArtTabs(OptimizerGame game)
    {
        _bindingArt = true;
        CoverList.ItemsSource = game.ArtworkChoices.Where(c => c.Kind == "cover").ToList();
        WideList.ItemsSource = game.ArtworkChoices.Where(c => c.Kind == "wide").ToList();
        HeroList.ItemsSource = game.ArtworkChoices.Where(c => c.Kind == "hero").ToList();
        LogoList.ItemsSource = game.ArtworkChoices.Where(c => c.Kind == "logo").ToList();
        IconList.ItemsSource = game.ArtworkChoices.Where(c => c.Kind == "icon").ToList();
        SetList.ItemsSource = ArtworkPacks.Build(game.ArtworkChoices);
        SelectUrl(CoverList, game.SelectedGridUrl);
        SelectUrl(WideList, game.SelectedWideUrl);
        SelectUrl(HeroList, game.SelectedHeroUrl);
        SelectUrl(LogoList, game.SelectedLogoUrl);
        SelectUrl(IconList, game.SelectedIconUrl);
        _bindingArt = false;
    }

    private static void SelectUrl(ListBox list, string? url)
    {
        if (string.IsNullOrEmpty(url) || list.ItemsSource is not IEnumerable<ArtworkChoice> items)
            return;
        list.SelectedItem = items.FirstOrDefault(c => c.Url == url);
    }

    private void ClearArtLists()
    {
        _bindingArt = true;
        CoverList.ItemsSource = null;
        WideList.ItemsSource = null;
        HeroList.ItemsSource = null;
        LogoList.ItemsSource = null;
        IconList.ItemsSource = null;
        SetList.ItemsSource = null;
        _bindingArt = false;
    }

    private async void UseSet_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement el || el.Tag is not ArtworkPack pack) return;
        await ApplyPackAsync(pack);
    }

    private async void Set_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_bindingArt) return;
        if (SetList.SelectedItem is not ArtworkPack pack) return;
        await ApplyPackAsync(pack);
    }

    private Task ApplyPackAsync(ArtworkPack pack) => ApplyChoicesAsync(pack.Pieces);

    private async void Art_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_bindingArt || sender is not ListBox { SelectedItem: ArtworkChoice choice }) return;
        await ApplyChoicesAsync([choice]);
    }

    private CancellationTokenSource? _choiceCts;

    private async Task ApplyChoicesAsync(IEnumerable<ArtworkChoice> choices)
    {
        if (GameList.SelectedItem is not OptimizerGame game || game.OptimizeLocked) return;
        _choiceCts?.Cancel();
        var cts = _choiceCts = new CancellationTokenSource();
        try
        {
            var ok = await ArtworkGallery.ApplyAsync(game, choices,
                () => ReferenceEquals(GameList.SelectedItem, game), cts.Token);
            if (!ReferenceEquals(GameList.SelectedItem, game) || cts.IsCancellationRequested) return;
            if (!ok) { NoteText.Text = "Could not load the selection. Previous artwork kept."; return; }
            if (game.HeroBytes != null) game.Hero = ToBitmap(game.HeroBytes);
            if (game.LogoBytes != null) game.Logo = ToBitmap(game.LogoBytes);
            if (game.IconBytes != null) game.Icon = ToBitmap(game.IconBytes);
            ApplyPreview(game, ProfileOf(game));
            Remember(game);
            NoteText.Text = "Selection saved for the next Steam sync.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!cts.IsCancellationRequested) NoteText.Text = ex.Message; }
        finally
        {
            if (_choiceCts == cts) _choiceCts = null;
            cts.Dispose();
        }
    }

    private void ArtPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not ListBox box) return;
        if (FindChild<WrapPanel>(box) is { } wrap)
            wrap.Width = Math.Max(80, box.ActualWidth - 16);
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void Game_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_changingSelection) return;
        if (e.PropertyName is nameof(OptimizerGame.Selected) or nameof(OptimizerGame.DisplayName)
            or nameof(OptimizerGame.OptimizeLocked))
        {
            Summary.Text = LibraryManager.Summary(_games, _view.Count);
            Persist();
            if (e.PropertyName == nameof(OptimizerGame.OptimizeLocked) &&
                sender is OptimizerGame locked &&
                ReferenceEquals(GameList.SelectedItem, locked))
                ShowGame(locked);
        }
    }

    private void Remember(OptimizerGame game)
    {
        Persist();
    }

    private void Persist()
    {
        if (_client is not { IsConnected: true }) return;
        OptimizerPicks.RememberAll(_games);
        OptimizerLibraryCache.Save(CacheKey(), CacheHost(), _games);
    }

    private void ClearGames()
    {
        foreach (var old in _games)
            old.PropertyChanged -= Game_PropertyChanged;
        _games.Clear();
        SystemFilter.Items.Clear();
        SystemFilter.Items.Add("All systems");
        SystemFilter.SelectedIndex = 0;
    }

    private string CacheKey() => _client?.ActiveProfile?.Id ?? "";

    private string CacheHost() => _client?.ActiveProfile?.Host ?? "";

    private static SystemProfile ProfileOf(OptimizerGame game) => ArtworkGallery.Profile(game);

    private static BitmapImage ToBitmap(byte[] png, int width = 0)
    {
        var bmp = new BitmapImage();
        using var ms = new MemoryStream(png);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        if (width > 0) bmp.DecodePixelWidth = width;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}
