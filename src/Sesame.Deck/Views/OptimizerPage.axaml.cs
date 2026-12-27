using System.ComponentModel;
using Sesame.Services;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Sesame.Models;
using Sesame.Services.GameOptimizer;

namespace Sesame.Deck.Views;

public partial class OptimizerPage : UserControl
{
    private readonly List<OptimizerGame> _games = [];
    private List<OptimizerGame> _visible = [];
    private bool _busy;
    private bool _rescan;
    private bool _changing;
    private bool _compact;
    private int _generation;
    private CancellationTokenSource? _batch;
    private CancellationTokenSource? _lookup;
    private ListBox ActiveList => _compact ? TileList : GameList;
    private OptimizerGame? Current => ActiveList.SelectedItem as OptimizerGame;
    public event Action? ImportRequested;
    private void Import_Click(object? sender, RoutedEventArgs e) => ImportRequested?.Invoke();
    public event Action<string>? StatusChanged;
    public event Func<IReadOnlyList<RomFileHit>, IReadOnlyList<OptimizerGame>, Task>? LibraryScanned;
    public int Count => _games.Count;
    public int InSteamCount => _games.Count(g => g.InSteam);
    public int SelectedCount => _games.Count(g => g.Selected && g.Ready);
    public int ReviewCount => _games.Count(g => g.NeedsReview);
    public int MissingArtworkCount => _games.Count(g => !g.HasArtwork && !g.NeedsSystem && !g.OptimizeLocked);
    public List<object> Covers => _games.Where(g => g.HasArtwork && g.Cover != null).Take(3).Select(g => g.Cover!).ToList();

    public OptimizerPage()
    {
        InitializeComponent();
        StateFilter.ItemsSource = LibraryManager.Filters;
        RecompButton.Content = RecompDirectory.ButtonText;
        StateFilter.SelectedIndex = 0;
        SystemFilter.ItemsSource = new[] { "All systems" };
        SystemFilter.SelectedIndex = 0;
        StateFilter.SelectionChanged += (_, _) => RefreshView();
        SystemFilter.SelectionChanged += (_, _) => RefreshView();
        SearchBox.TextChanged += (_, _) => RefreshView();
        GameList.SelectionChanged += (_, _) => ShowGame();
        TileList.SelectionChanged += (_, _) => ShowGame();
        LockBox.IsCheckedChanged += (_, _) =>
        {
            if (_changing || Current is not { } game) return;
            game.OptimizeLocked = LockBox.IsChecked == true;
            ShowGame();
        };
        RefreshView();
    }

    public void SetCompact(bool compact)
    {
        _compact = compact;
        NativeBox.Content = compact ? "X · Use native recomp" : "Use native recomp on sync";
        GamepadsBox.Content = compact ? "Y · Automatic gamepads" : "Automatic gamepads (Steam Input)";
        CheckPads.Content = compact ? "R3 · Check controllers" : "Check Deck controllers";
        GameList.IsVisible = !compact;
        TileList.IsVisible = compact;
        RefreshView();
    }

    public void CancelBackgroundScan()
    {
        _generation++;
        _rescan = false;
        _batch?.Cancel();
        _batch = null;
        FillButton.Content = "Find covers";
        _lookup?.Cancel();
        _busy = false;
        HideBusy();
    }

    public async void OnConnected()
    {
        var session = DeckSession.Current;
        if (!session.Connected) return;
        CancelBackgroundScan();
        var generation = _generation;
        var id = session.Client.ActiveProfile?.Id ?? "local";
        var host = session.Client.ActiveProfile?.Host ?? "local";
        OptimizerPicks.CurrentKey = host;
        Replace([]);
        var cached = await Task.Run(() => OptimizerLibraryCache.Load(id, host));
        if (generation != _generation) return;
        if (cached.Count > 0) Replace(cached);
        if (LibraryPaths.Current.AutoScan)
        {
            await ScanLibraryAsync(false);
            return;
        }
        if (cached.Count == 0) return;
        await Task.Run(() => SteamGridArt.AttachAll(session.Client, cached));
        if (generation != _generation) return;
        foreach (var game in cached) DeckCovers.ApplyBytes(game);
        ShowGame();
        await PrefetchAsync(false);
    }

    public void UpsertManual(OptimizerGame game)
    {
        var existing = _games.FirstOrDefault(g =>
            string.Equals(ExtraShortcuts.KeyOf(g), ExtraShortcuts.KeyOf(game), StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            var i = _games.IndexOf(existing);
            _games[i] = game;
        }
        else
            _games.Add(game);
        Replace(_games.ToList());
        Persist();
    }

    public void RemoveManual(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        var hit = _games.FirstOrDefault(g => g.ManualId == id);
        if (hit is not null) _games.Remove(hit);
        Replace(_games.ToList());
        Persist();
    }

    private async void Scan_Click(object? sender, RoutedEventArgs e) => await ScanLibraryAsync();

    public async Task ScanLibraryAsync(bool overlay = true)
    {
        if (_busy) { _rescan = true; return; }
        _rescan = false;
        var session = DeckSession.Current;
        if (!session.Connected)
        {
            Hint.Text = "Connect first.";
            return;
        }
        var generation = ++_generation;
        _busy = true;
        _batch?.Cancel();
        Hint.Text = "Scanning games and apps…";
        if (overlay) ShowBusy("Scanning library", Hint.Text);
        StatusChanged?.Invoke(Hint.Text);
        try
        {
            var progress = new Progress<OptimizeProgress>(p =>
            {
                if (generation != _generation || !_busy) return;
                if (overlay) ShowBusy(p.Title, p.Detail);
                else StatusChanged?.Invoke(p.Detail);
            });
            OptimizerPicks.CurrentKey = session.Client.ActiveProfile?.Host ?? "local";
            var (snapshot, games) = await Task.Run(() =>
            {
                var files = RomScan.ListFiles(session.Client, session.Catalog);
                return (files, GameOptimizerService.Scan(session.Client, session.Catalog, progress, files));
            });
            if (generation != _generation || !session.Connected) return;
            Replace(games);
            _ = CheckDirectoryAsync();
            Persist();
            _ = PrefetchAsync(false);
            if (LibraryScanned != null) await LibraryScanned(snapshot, games);
            if (generation != _generation) return;
            Hint.Text = "Changes reach Steam only after you confirm a sync.";
            StatusChanged?.Invoke(Summary.Text ?? "");
        }
        catch (Exception ex)
        {
            Hint.Text = ex.Message;
            StatusChanged?.Invoke("Scan failed. " + ex.Message);
        }
        finally
        {
            if (generation == _generation)
            {
                _busy = false;
                if (overlay) HideBusy();
                if (_rescan) await ScanLibraryAsync(false);
            }
        }
    }

    private async void Apply_Click(object? sender, RoutedEventArgs e) =>
        await RunOptimizeInteractiveAsync();

    public async Task RunOptimizeInteractiveAsync()
    {
        if (_busy) return;
        var session = DeckSession.Current;
        if (!session.Connected)
        {
            Hint.Text = "Connect first.";
            return;
        }

        if (SelectedCount == 0)
        {
            Hint.Text = "Select at least one game.";
            return;
        }
        if (session.Client.IsLocal && HostEnvironment.RunningInGamescope)
        {
            Hint.Text = "Your choices are saved. Open SESAME in Desktop Mode to sync. Steam must close briefly.";
            return;
        }

        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;
        {
            var selected = _games.Where(g => g.Selected && g.Ready).ToList();
            var count = selected.Count;
            var msg = $"Sync {count} titles to the most recently active Steam account? " +
                $"{selected.Count(g => !g.InSteam)} new · {selected.Count(g => g.InSteam)} existing · " +
                $"{selected.Count(g => !g.HasArtwork)} without covers. Includes selections outside this view. " +
                "Steam may pause while SESAME writes shortcuts, artwork and collections.";
            msg += NativeRecomp.SyncNotice(selected);
            if (selected.Any(g => !g.UseRecomp && g.SystemId == "wii" && DolphinInput.IsBound(g)))
                msg += "\n\n" + DolphinInput.DutchGyroHint;
            var ok = await ConfirmWindow.Ask(owner, "Sync to Steam", msg);
            if (!ok) return;
        }

        _batch?.Cancel();
        _lookup?.Cancel();
        _busy = true;
        ShowBusy("Preparing sync", "Checking the Deck session and selected games…");
        try
        {
            var progress = new Progress<OptimizeProgress>(p =>
            {
                if (_busy) ShowBusy(p.Title, p.Detail);
            });
            var games = _games.ToList();
            var report = await Task.Run(() => GameOptimizerService.ApplyAsync(
                session.Client, session.Catalog, games, progress, CancellationToken.None));
            await Task.Run(() => SteamGridArt.AttachAll(session.Client, _games));
            foreach (var game in _games)
                DeckCovers.ApplyBytes(game);
            RefreshView();
            Hint.Text = report.Summary + " " + string.Join(" · ", report.Errors.Take(3));
            StatusChanged?.Invoke(report.Summary);
            Persist();
        }
        catch (Exception ex)
        {
            Hint.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            HideBusy();
            if (_rescan) await ScanLibraryAsync(false);
        }
    }

    private async void Pick_Click(object? sender, RoutedEventArgs e)
    {
        if (Current is not { } game || game.OptimizeLocked) return;
        if (game.LaunchChoices.Count == 0)
            ExtraShortcuts.UnionChoices(game, [game]);
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;
        var dlg = new PickLaunchWindow(game.LaunchChoices);
        if (await dlg.ShowDialog<bool>(owner) != true || dlg.Chosen is null) return;
        ExtraShortcuts.ApplyLaunch(game, dlg.Chosen);
        game.Selected = game.Ready;
        Persist();
    }

    internal bool HandlePad(Input.PadAction action)
    {
        if (_busy) return true;
        if (action == Input.PadAction.Projects)
        {
            Recomps_Click(this, new RoutedEventArgs());
            return true;
        }
        if (action == Input.PadAction.CheckPads)
        {
            if (CheckPads.IsVisible && CheckPads.IsEnabled && Current != null)
            {
                CheckPads_Click(this, new RoutedEventArgs());
                PadReport.BringIntoView();
            }
            return true;
        }
        if (action == Input.PadAction.Menu)
        {
            _ = RunOptimizeInteractiveAsync();
            return true;
        }
        if (_visible.Count == 0) return false;
        if (action is Input.PadAction.Native or Input.PadAction.Gamepads)
        {
            var box = action == Input.PadAction.Native ? NativeBox : GamepadsBox;
            if (box.IsVisible && Current is { CanSelect: true })
            {
                box.IsChecked = box.IsChecked != true;
                LaunchMode_Click(box, new RoutedEventArgs());
                box.BringIntoView();
            }
            return true;
        }
        var columns = _compact ? Math.Max(1, (int)(TileList.Bounds.Width / 166)) : 1;
        var delta = action switch
        {
            Input.PadAction.Up => -columns, Input.PadAction.Down => columns,
            Input.PadAction.Left => -1, Input.PadAction.Right => 1,
            _ => 0
        };
        if (delta != 0)
        {
            ActiveList.SelectedIndex = Math.Clamp(ActiveList.SelectedIndex + delta, 0, _visible.Count - 1);
            ActiveList.ScrollIntoView(ActiveList.SelectedIndex);
            return true;
        }
        if (action != Input.PadAction.Confirm || Current == null) return false;
        if (Current.NeedsSystem) PlatformChoice.Focus();
        else if (Current.HasLaunchChoices && !Current.Ready) Pick_Click(this, new RoutedEventArgs());
        else if (Current.Ready) Current.Selected = !Current.Selected;
        return true;
    }

    public void ShowFilter(int index)
    {
        SearchBox.Text = "";
        SystemFilter.SelectedIndex = 0;
        StateFilter.SelectedIndex = index;
        RefreshView();
    }

    private void RefreshView()
    {
        if (_changing) return;
        var current = Current;
        _visible = _games.Where(g => LibraryManager.Matches(g, StateFilter.SelectedIndex,
            SystemFilter.SelectedItem as string, SearchBox.Text)).ToList();
        ActiveList.ItemsSource = _visible;
        ActiveList.SelectedItem = current != null && _visible.Contains(current) ? current : _visible.FirstOrDefault();
        Summary.Text = LibraryManager.Summary(_games, _visible.Count);
        EmptyMessage.IsVisible = _visible.Count == 0;
        EmptyMessage.Text = Count == 0 ? "Add a folder in Files or scan your Deck to get started."
            : "No titles match. Try All titles or clear your search.";
        ShowGame();
    }

    private void ShowGame()
    {
        if (_changing) return;
        _lookup?.Cancel();
        var game = Current;
        Detail.IsVisible = game != null;
        if (game == null) return;
        _changing = true;
        LockBox.IsChecked = game.OptimizeLocked;
        _changing = false;
        LockBox.IsEnabled = !game.NeedsSystem;
        Preview.Source = game.Cover as Avalonia.Media.IImage;
        Preview.IsVisible = game.Cover != null;
        Meta.Text = game.SystemName + " · " + game.LibraryStatus;
        SourcePath.Text = game.RomPath;
        Note.Text = game.Note;
        NameBox.Text = game.DisplayName;
        QueryBox.Text = ArtworkClient.ArtworkSearchQuery(game);
        NameBox.IsEnabled = QueryBox.IsEnabled = SearchButton.IsEnabled = GalleryButton.IsEnabled = game.CanSelect;
        LaunchButton.IsVisible = game.HasLaunchChoices && !game.OptimizeLocked;
        RecompInfo.Text = NativeRecomp.Description(game);
        RecompInfo.IsVisible = !string.IsNullOrEmpty(RecompInfo.Text);
        NativeBox.IsVisible = game.CanSelect && (game.HasRecomp || RecompDirectory.Suggest(game) != null);
        NativeBox.IsChecked = game.UseRecomp;
        GamepadsBox.IsVisible = game.ManageGamepads && game.CanSelect;
        GamepadsBox.IsChecked = game.AutoGamepads;
        CheckPads.IsVisible = game.ManageGamepads;
        PadReport.Text = "";
        var options = SystemCatalog.Candidates(game.FileName);
        PlatformPanel.IsVisible = !game.OptimizeLocked && game.IsRom && options.Count > 1;
        PlatformChoice.ItemsSource = options.Prepend(new SystemProfile { Name = "Automatic" }).ToList();
        PlatformChoice.SelectedItem = options.FirstOrDefault(p => p.Id == game.SystemId);
        if (PlatformChoice.SelectedIndex < 0) PlatformChoice.SelectedIndex = 0;
    }

    private async Task CheckDirectoryAsync()
    {
        try
        {
            await RecompDirectory.RefreshAsync(installed: _games.Select(g => g.Generated).OfType<PortProfile>().ToList());
            RecompButton.Content = RecompDirectory.ButtonText;
            if (StateFilter.SelectedIndex is 8 or 9) RefreshView();
            else if (Current is { } game) RecompInfo.Text = NativeRecomp.Description(game);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    private async void Recomps_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var window = new RecompWindow(_games.ToList(), DeckSession.Current.Connected && !_busy);
        await window.ShowDialog(owner);
        if (window.Queued is { } game)
        {
            if (!_games.Contains(game)) UpsertManual(game);
            else Persist();
            ShowFilter(7);
            ActiveList.SelectedItem = game;
            Hint.Text = game.DisplayName + " queued. Review selection, then Sync to Steam.";
        }
        RecompButton.Content = RecompDirectory.ButtonText;
        RefreshView();
    }

    private async void CheckPads_Click(object? sender, RoutedEventArgs e)
    {
        var client = DeckSession.Current.Client;
        if (Current is not { } game) return;
        if (client?.IsConnected != true) { PadReport.Text = "Connect to the Deck first."; return; }
        CheckPads.IsEnabled = false;
        PadReport.Text = "Reading SDL gamepads on the Deck…";
        try
        {
            var report = await Task.Run(() => NativeRecomp.CheckGamepads(client, game));
            if (Current == game) PadReport.Text = report;
        }
        catch (Exception ex) { if (Current == game) PadReport.Text = ex.Message; }
        finally { CheckPads.IsEnabled = true; }
    }

    private void LaunchMode_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy || Current is not { CanSelect: true } game) return;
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
    }

    private async void SetPlatform_Click(object? sender, RoutedEventArgs e)
    {
        if (Current is not { } game || PlatformChoice.SelectedItem is not SystemProfile profile || _busy) return;
        try
        {
            LibraryManager.SetSystem(DeckSession.Current.Client, game, profile.Id == "" ? null : profile);
            await ScanLibraryAsync();
        }
        catch (Exception ex) { Hint.Text = ex.Message; }
    }

    private void SaveTitle_Click(object? sender, RoutedEventArgs e)
    {
        if (Current is not { CanSelect: true } game) return;
        if (!string.IsNullOrWhiteSpace(NameBox.Text) && game.DisplayName != NameBox.Text.Trim())
        {
            var query = QueryBox.Text?.Trim();
            if (string.IsNullOrEmpty(query) || query == game.DisplayName || query == LibraryManager.SearchTitle(game.DisplayName))
                QueryBox.Text = LibraryManager.SearchTitle(NameBox.Text.Trim());
            game.DisplayName = NameBox.Text.Trim();
        }
        game.SearchQuery = QueryBox.Text?.Trim() ?? game.DisplayName;
        Persist();
        Note.Text = "Title saved for Steam.";
    }

    private async void Gallery_Click(object? sender, RoutedEventArgs e)
    {
        if (Current is not { CanSelect: true } game || TopLevel.GetTopLevel(this) is not Window owner) return;
        _lookup?.Cancel();
        SaveTitle_Click(sender, e);
        var gallery = new ArtworkWindow(game, Persist);
        await gallery.ShowDialog(owner);
        if (Current == game) ShowGame();
    }

    private async void Search_Click(object? sender, RoutedEventArgs e)
    {
        if (Current is not { CanSelect: true } game) return;
        _lookup?.Cancel();
        var cts = _lookup = new CancellationTokenSource();
        SaveTitle_Click(sender, e);
        Note.Text = "Looking for artwork…";
        try
        {
            if (await ArtworkClient.LoadCoverAsync(game, cts.Token, replace: true, manual: true))
            {
                DeckCovers.ApplyBytes(game);
                Preview.Source = game.Cover as Avalonia.Media.IImage;
                Preview.IsVisible = true;
                Note.Text = game.ArtworkSource;
                Persist();
            }
            else if (!cts.IsCancellationRequested) Note.Text = "No matching cover. Existing artwork kept.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!cts.IsCancellationRequested) Note.Text = ex.Message; }
    }

    private async void Fill_Click(object? sender, RoutedEventArgs e)
    {
        if (_batch != null) { _batch.Cancel(); return; }
        await PrefetchAsync(true);
    }

    private async Task PrefetchAsync(bool manual)
    {
        _batch?.Cancel();
        var batch = _batch = new CancellationTokenSource();
        var generation = _generation;
        FillButton.Content = "Stop lookup";
        try
        {
            await ArtworkClient.FillMissingAsync(manual ? _visible : _games, batch.Token, game =>
            {
                DeckCovers.ApplyBytes(game);
                if (Current == game) { Preview.Source = game.Cover as Avalonia.Media.IImage; Preview.IsVisible = true; }
            }, (n, total) => Summary.Text = $"Finding covers   ·   {n} of {total}", manual);
        }
        catch (Exception ex) { Hint.Text = ex.Message; }
        finally
        {
            if (_batch == batch)
            {
                _batch = null;
                FillButton.Content = "Find covers";
                if (generation == _generation && DeckSession.Current.Connected)
                {
                    Persist();
                    Summary.Text = LibraryManager.Summary(_games, _visible.Count);
                    StatusChanged?.Invoke(Summary.Text);
                }
            }
        }
    }

    private void AllOn_Click(object? sender, RoutedEventArgs e) => SelectVisible(true);
    private void AllOff_Click(object? sender, RoutedEventArgs e) => SelectVisible(false);

    private void SelectVisible(bool select)
    {
        var visible = _visible.ToHashSet();
        _changing = true;
        foreach (var game in _games) game.Selected = select && visible.Contains(game) && game.Ready;
        _changing = false;
        RefreshView();
        Persist();
    }

    private void GameChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_changing || e.PropertyName is not (nameof(OptimizerGame.Selected) or nameof(OptimizerGame.OptimizeLocked))) return;
        Summary.Text = LibraryManager.Summary(_games, _visible.Count);
        Persist();
    }

    private void Replace(IReadOnlyList<OptimizerGame> games)
    {
        _changing = true;
        foreach (var old in _games) old.PropertyChanged -= GameChanged;
        _games.Clear();
        foreach (var game in games)
        {
            if (game.Cover == null) DeckCovers.ApplyBytes(game);
            game.PropertyChanged += GameChanged;
            _games.Add(game);
        }
        var filter = SystemFilter.SelectedItem as string;
        var systems = games.Select(g => g.SystemName).Distinct().Order().Prepend("All systems").ToList();
        SystemFilter.ItemsSource = systems;
        SystemFilter.SelectedIndex = Math.Max(0, systems.IndexOf(filter ?? ""));
        _changing = false;
        RefreshView();
    }

    private void Persist()
    {
        var session = DeckSession.Current;
        if (!session.Connected) return;
        OptimizerPicks.RememberAll(_games);
        OptimizerLibraryCache.Save(
            session.Client.ActiveProfile?.Id ?? "local",
            session.Client.ActiveProfile?.Host ?? "local",
            _games);
    }

    private void ShowBusy(string title, string detail)
    {
        BusyOverlay.IsVisible = true;
        BusyTitle.Text = string.IsNullOrWhiteSpace(title) ? "Working…" : title;
        BusyDetail.Text = detail ?? "";
        BusyBar.IsIndeterminate = true;
    }

    private void HideBusy() => BusyOverlay.IsVisible = false;
}
