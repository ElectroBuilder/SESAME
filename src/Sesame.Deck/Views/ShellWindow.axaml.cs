using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Sesame.Deck.Input;
using Sesame.Models;
using Sesame.Services;
using Sesame.Services.GameOptimizer;
using Sesame;

namespace Sesame.Deck.Views;

public partial class ShellWindow : Window
{
    private const int TabDash = 0;
    private const int TabFiles = 1;
    private const int TabApps = 2;
    private const int TabGames = 3;
    private const int TabOptimize = 4;
    private const int TabStore = 5;
    private const int TabMiis = 6;
    private MiiView? _miis;
    private bool _closeAccepted;
    private bool _askingToClose;
    private bool Mutating => OtherWork || _busy || _drainingStoreQueue;
    private Button[] Tiles => [Tile0, Tile1, Tile2, Tile3, Tile4, Tile5, Tile6, Tile7];

    private readonly DeckSession _session = DeckSession.Current;
    private readonly bool _gameMode;
    private readonly GamepadPump _pad;
    private readonly QuickAccessStore _pins = new();
    private int _tile;
    private bool _tabsReady;
    private bool _workOpen;

    public ShellWindow()
    {
        InitializeComponent();
        _gameMode = HostEnvironment.UseGameModeUi;
        Title = AppBrand.WindowTitle + " " + AppVersion.Label;
        VersionLabel.Text = AppVersion.Label;
        try
        {
            Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://SESAME/Assets/sesame.ico")));
        }
        catch { /* ico is optioneel */ }
        DesktopRoot.IsVisible = !_gameMode;
        GameRoot.IsVisible = _gameMode;
        HintBar.Text = _gameMode
            ? "A confirm    B back    D-pad / stick navigate    L/R tabs"
            : "Open Files to add a folder, or review games in Library.";
        if (_gameMode)
        {
            WindowState = WindowState.FullScreen;
            Width = 1280;
            Height = 800;
            QuickPane.IsVisible = false;
            GameBackBtn.IsVisible = false;
            SessionsBtn.IsVisible = false;
            ConnectBtn.IsVisible = false;
            DisconnectBtn.IsVisible = false;
        }

        _pad = new GamepadPump(OnPad);
        InitializeTerminal();
        _session.Changed += RefreshStatus;
        _pins.Load();
        BuildQuickAccess();
        WirePanels();
        Closing += async (_, e) =>
        {
            if (_closeAccepted) return;
            if (Mutating)
            {
                e.Cancel = true;
                SetStatus("Finish the current operation before closing SESAME.");
                return;
            }
            if (_miis?.HasDraft != true) return;
            e.Cancel = true;
            if (_askingToClose) return;
            _askingToClose = true;
            try
            {
                if (await _miis.CanLeaveAsync() && !Mutating)
                {
                    _closeAccepted = true;
                    Close();
                }
            }
            finally { _askingToClose = false; }
        };
        Closed += (_, _) =>
        {
            ArtPanel.CancelBackgroundScan();
            _miis?.ShutDown();
            _pad.Dispose();
            _client.ShellOutput -= ShellOutput;
            _session.Client.Dispose();
        };
        Opened += async (_, _) =>
        {
            try
            {
                await _session.EnsureConnectedAsync();
                AfterConnect();

            }
            catch (Exception ex)
            {
                FooterStatus.Text = ex.Message;
            }
            RefreshStatus();
            _tabsReady = true;
            if (_gameMode) FocusTile(0);
        };
        RefreshStatus();
    }

    private void OpenMiis()
    {
        if (_miis == null)
        {
            _miis = new MiiView();
            _miis.Attach(_session.Client);
            _miis.StatusChanged += SetStatus;
            _miis.CanStartOperation = () => !_busy && !_drainingStoreQueue && !FilesPanel.Working && !StorePanel.Working && !_workOpen;
            _miis.BusyChanged += busy =>
            {
                HeaderControls.IsEnabled = !busy;
                WorkspaceGrid.IsEnabled = !busy;
            };
            MiiPanelHost.Content = _miis;
        }
        if (_session.Connected) _miis.OnConnected();
    }

    private void WirePanels()
    {
        FilesPanel.PathChanged += path =>
        {
            FooterStatus.Text = path;
            RefreshDashboard();
        };
        AppsPanel.StatusChanged += text =>
        {
            SetStatus(text);
            RefreshDashboard();
        };
        AppsPanel.ManualChanged += ArtPanel.UpsertManual;
        AppsPanel.ManualRemoved += ArtPanel.RemoveManual;
        GamesPanel.StatusChanged += text =>
        {
            SetStatus(text);
            RefreshDashboard();
        };
        FilesPanel.CanStartOperation = () => !_busy && !_drainingStoreQueue && !StorePanel.Working && _miis?.IsWorking != true;
        GamesPanel.ModsScanned += StorePanel.RefreshLocalState;
        GamesPanel.GamesChanged += () =>
            StorePanel.SetGames(_session.Catalog.StoreGames, GamesPanel.Items.Select(g => g.Identity));
        GamesPanel.ManualChanged += ArtPanel.UpsertManual;
        GamesPanel.ManualRemoved += ArtPanel.RemoveManual;
        GamesPanel.OpenFolder += path =>
        {
            MainTabs.SelectedIndex = TabFiles;
            FilesPanel.OpenPath(path);
        };
        GamesPanel.InstallMod += InstallModAsync;
        GamesPanel.TranslateDutch += TranslateDutchAsync;
        GamesPanel.PatchRom += ApplyPatchAsync;
        GamesPanel.SearchPacks += game =>
        {
            MainTabs.SelectedIndex = TabStore;
            StorePanel.Prefill(game);
        };
        ArtPanel.LibraryScanned += async (files, games) =>
        {
            AppsPanel.SetApps(games.Where(g => g.ShortcutKind == ShortcutKind.App).ToList());
            await GamesPanel.ScanAsync(false, files);
        };
        ArtPanel.StatusChanged += text =>
        {
            SetStatus(text);
            RefreshDashboard();
        };
        ArtPanel.SetCompact(_gameMode);
        StorePanel.SetGames(_session.Catalog.StoreGames, []);
        DashPanel.SettingsRequested += () => _ = OpenSettingsAsync();
        DashPanel.OpenTab += OpenDashboardTab;
        DashPanel.ReviewRequested += filter =>
        {
            MainTabs.SelectedIndex = TabOptimize;
            ArtPanel.ShowFilter(filter);
        };
        DashPanel.ScanRequested += () => _ = DashboardScanAsync();
        StorePanel.CanStartDownload = () => !_busy && !_drainingStoreQueue && !OtherWork;
        StorePanel.InstallRequested += EnqueueStoreInstall;
        StorePanel.DeleteRequested += async hit => { await DeletePackAsync(hit); StorePanel.RefreshActions(); };
        StorePanel.ToggleRequested += async (hit, enabled) => { await TogglePackAsync(hit, enabled); StorePanel.RefreshActions(); };
        StorePanel.TargetResolver = PreviewPackPath;
        ArtPanel.ImportRequested += PickGames;
        DragDrop.SetAllowDrop(MainTabs, true);
        MainTabs.AddHandler(DragDrop.DragOverEvent, LibraryDrag);
        MainTabs.AddHandler(DragDrop.DropEvent, LibraryDrop);
        StorePanel.ScanRequested += () => _ = DashboardScanAsync();
        DashPanel.OptimizeRequested += () => _ = DashboardOptimizeAsync();
    }

    private void AfterConnect()
    {
        FilesPanel.OnConnected();
        AppsPanel.OnConnected();
        GamesPanel.OnConnected();
        ArtPanel.OnConnected();
        if (MainTabs.SelectedIndex == TabMiis) OpenMiis();
        if (_gameMode)
            ArtPanel.SetCompact(true);
        RefreshDashboard();
    }

    private void BuildQuickAccess()
    {
        QuickList.ItemsSource = _pins.Combined(_session.Catalog.EffectiveQuickAccess()).ToList();
    }

    private void Quick_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_tabsReady) return;
        if (QuickList.SelectedItem is not QuickPath path) return;
        MainTabs.SelectedIndex = TabFiles;
        FilesPanel.OpenPath(path.Path);
    }

    private void Tabs_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_tabsReady || !ReferenceEquals(e.Source, MainTabs)) return;
        if (MainTabs.SelectedIndex == TabMiis) OpenMiis();
        HintBar.Text = MainTabs.SelectedIndex == TabMiis
            ? (_gameMode ? "D-pad move   A select   Menu next control   L/R part   B back" : "Edits stay in your draft until you save.")
            : (_gameMode ? "A confirm    B back    D-pad / stick navigate    L/R tabs" : "Open Files to add a folder, or review games in Library.");
        var files = MainTabs.SelectedIndex == TabFiles && !_gameMode;
        QuickPane.IsVisible = QuickSplit.IsVisible = files;
        WorkspaceGrid.ColumnDefinitions[0].Width = new GridLength(files ? 228 : 0);
        WorkspaceGrid.ColumnDefinitions[1].Width = new GridLength(files ? 6 : 0);
        if (MainTabs.SelectedIndex == TabDash)
            RefreshDashboard();
    }

    private void RefreshStatus()
    {
        var status = _session.Status;
        if (string.IsNullOrWhiteSpace(status))
            status = _session.Connected ? "" : "Not connected";
        StatusLabel.Text = string.IsNullOrWhiteSpace(status) ? "Connected" : status;
        StatusLabel.IsVisible = true;
        GameStatus.Text = string.IsNullOrWhiteSpace(_session.Status)
            ? HostEnvironment.RuntimeLabel
            : _session.Status + " · " + HostEnvironment.RuntimeLabel;
        if (!string.IsNullOrWhiteSpace(_session.Status))
            FooterStatus.Text = _session.Status;
        ConnectBtn.IsEnabled = !_session.Connected;
        DisconnectBtn.IsEnabled = _session.Connected;
        RefreshDashboard();
    }

    private void OpenDashboardTab(string id)
    {
        MainTabs.SelectedIndex = id switch
        {
            "files" => TabFiles,
            "apps" => TabApps,
            "games" => TabGames,
            "optimize" => TabOptimize,
            "store" => TabStore,
            "miis" => TabMiis,
            _ => TabDash
        };
    }

    private async void AddSource_Click(object? sender, RoutedEventArgs e)
    {
        var folder = FilesPanel.CurrentPath.TrimEnd('/');
        if (!_session.Connected || LibraryPaths.ParseScanFolders(folder).Count == 0) return;
        try
        {
            var paths = LibraryPaths.Current;
            if (paths.RomsRoot != folder && !paths.ScanFolders.Contains(folder))
            {
                paths.ScanFolders.Add(folder);
                LibraryPaths.Save(syncLaunchers: false);
            }
            MainTabs.SelectedIndex = TabOptimize;
            await ArtPanel.ScanLibraryAsync();
        }
        catch (Exception ex) { FooterStatus.Text = ex.Message; }
    }

    private async Task DashboardScanAsync()
    {
        if (!_session.Connected)
        {
            FooterStatus.Text = "Connect to the Steam Deck first.";
            return;
        }
        ShowWork("Scanning library", "Looking for games, apps and existing artwork…");
        try { await ArtPanel.ScanLibraryAsync(overlay: false); }
        finally
        {
            HideWork();
            RefreshDashboard();
        }
    }

    private async Task DashboardOptimizeAsync()
    {
        if (!_session.Connected)
        {
            FooterStatus.Text = "Connect to the Steam Deck first.";
            return;
        }
        if (ArtPanel.Count == 0)
        {
            ShowWork("Scanning library…", "Reading ROMs, Hydra games and apps on the Deck.");
            try { await ArtPanel.ScanLibraryAsync(overlay: false); }
            finally { HideWork(); }
            RefreshDashboard();
            if (ArtPanel.Count == 0)
            {
                FooterStatus.Text = "No games found. Scan first.";
                return;
            }
        }
        MainTabs.SelectedIndex = TabOptimize;
        await ArtPanel.RunOptimizeInteractiveAsync();
        RefreshDashboard();
    }

    private void RefreshDashboard()
    {
        DashPanel.UpdateStats(new DashboardStats
        {
            Connected = _session.Connected,
            FileCount = FilesPanel.ItemCount,
            Folder = FilesPanel.CurrentPath,
            AppCount = AppsPanel.Count,
            GameCount = GamesPanel.Items.Count,
            ReviewCount = ArtPanel.ReviewCount,
            Covers = ArtPanel.Covers,
            OptimizeCount = ArtPanel.Count,
            InSteamCount = ArtPanel.InSteamCount,
            SelectedCount = ArtPanel.SelectedCount,
            MissingArtworkCount = ArtPanel.MissingArtworkCount,
            StoreCount = _session.Catalog.StoreGames.Count
        });
    }

    private void SetStatus(string text)
    {
        FooterStatus.Text = text;
        if (_workOpen)
            WorkDetail.Text = text;
    }

    private void ShowWork(string title, string detail)
    {
        _workOpen = true;
        WorkOverlay.IsVisible = true;
        WorkTitle.Text = title;
        WorkDetail.Text = detail;
    }

    private void HideWork()
    {
        _workOpen = false;
        WorkOverlay.IsVisible = false;
    }

    private void OpenTab(int index, bool compactArt)
    {
        ArtPanel.SetCompact(compactArt);
        MainTabs.SelectedIndex = index;
        if (!_gameMode) return;
        GameHome.IsVisible = false;
        DesktopRoot.IsVisible = true;
        GameBackBtn.IsVisible = true;
        GameRoot.IsVisible = false;
    }

    private void ShowHome()
    {
        if (!_gameMode) return;
        DesktopRoot.IsVisible = false;
        GameRoot.IsVisible = true;
        GameHome.IsVisible = true;
        GameBackBtn.IsVisible = false;
        FocusTile(_tile);
    }

    private async void NavSettings_Click(object? sender, RoutedEventArgs e) => await OpenSettingsAsync();

    private async Task OpenSettingsAsync()
    {
        static string SettingsSnapshot() => System.Text.Json.JsonSerializer.Serialize(new { LibraryPaths.Current, Launchers = LaunchConfigStore.Current });
        var before = SettingsSnapshot();
        var win = new SettingsWindow { CanUpdate = () => !Mutating && _miis?.HasDraft != true };
        await win.ShowDialog(this);
        if (_session.Connected && before != SettingsSnapshot())
            await ArtPanel.ScanLibraryAsync(false);
        BuildQuickAccess();
    }

    private void PinCurrent_Click(object? sender, RoutedEventArgs e)
    {
        var path = FilesPanel.CurrentPath;
        if (string.IsNullOrWhiteSpace(path)) return;
        _pins.Add(System.IO.Path.GetFileName(path.TrimEnd('/')), path, "Pinned");
        BuildQuickAccess();
    }

    private async void Connect_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (HostEnvironment.LocalAvailable)
                await _session.ConnectLocalAsync();
            else
            {
                var dlg = new RemoteDialog();
                await dlg.ShowDialog(this);
                if (!dlg.Connected) return;
            }
            AfterConnect();
        }
        catch (Exception ex)
        {
            FooterStatus.Text = ex.Message;
        }
        RefreshStatus();
    }

    private async void Disconnect_Click(object? sender, RoutedEventArgs e)
    {
        if (!await CanChangeSession()) return;
        EndSession();
    }

    private async Task<bool> CanChangeSession()
    {
        if (Mutating) { SetStatus("Finish the current task first."); return false; }
        return _miis == null || await _miis.CanLeaveAsync();
    }

    private void EndSession()
    {
        _miis?.OnDisconnected();
        FilesPanel.Clear();
        GamesPanel.Clear();
        AppsPanel.Clear();
        StorePanel.SetGames(_session.Catalog.StoreGames);
        ArtPanel.CancelBackgroundScan();
        StorePanel.RefreshLocalState(new Dictionary<string, IReadOnlyList<string>>());
        _session.Disconnect();
        ClearTerminal();
        RefreshStatus();
        RefreshDashboard();
    }

    private void Tile0_Click(object? sender, RoutedEventArgs e)
    {
        _tile = 0;
        OpenTab(TabOptimize, compactArt: true);
    }

    private void Tile1_Click(object? sender, RoutedEventArgs e)
    {
        _tile = 1;
        OpenTab(TabGames, compactArt: false);
    }

    private void Tile2_Click(object? sender, RoutedEventArgs e)
    {
        _tile = 2;
        OpenTab(TabFiles, compactArt: false);
        FilesPanel.OnConnected();
    }

    private async void Tile3_Click(object? sender, RoutedEventArgs e)
    {
        _tile = 3;
        await OpenSettingsAsync();
    }

    private void Tile4_Click(object? sender, RoutedEventArgs e) { _tile = 4; OpenTab(TabMiis, false); }
    private void Tile5_Click(object? sender, RoutedEventArgs e) { _tile = 5; OpenTab(TabStore, false); }
    private void Tile6_Click(object? sender, RoutedEventArgs e) { _tile = 6; OpenTab(TabApps, false); }
    private void Tile7_Click(object? sender, RoutedEventArgs e) { _tile = 7; Remote_Click(sender, e); }

    private void GameBack_Click(object? sender, RoutedEventArgs e) => ShowHome();

    private async void Remote_Click(object? sender, RoutedEventArgs e)
    {
        if (!await CanChangeSession()) return;
        var dlg = new RemoteDialog();
        dlg.BeforeConnect = EndSession;
        await dlg.ShowDialog(this);
        if (dlg.Connected)
            AfterConnect();
        RefreshStatus();
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_gameMode || e.Source is TextBox || e.Handled) return;
        if (DesktopRoot.IsVisible && MainTabs.SelectedIndex == TabOptimize && e.Key is Key.F2 or Key.F3)
        {
            OnPad(e.Key == Key.F2 ? PadAction.Native : PadAction.Gamepads);
            e.Handled = true;
            return;
        }
        if (GamepadPump.TryKey(e.Key, out var action))
        {
            OnPad(action);
            e.Handled = true;
        }
    }

    private void OnPad(PadAction action)
    {
        if (!IsActive)
        {
            if (_gameMode && OwnedWindows.OfType<ConfirmWindow>().FirstOrDefault(w => w.IsActive) is { } confirmation)
                confirmation.HandlePad(action);
            else if (_gameMode && OwnedWindows.OfType<RecompWindow>().FirstOrDefault(w => w.IsActive) is { } projects)
                projects.HandlePad(action);
            return;
        }
        if (_miis?.IsWorking == true || _askingToClose) return;
        if (action is PadAction.Native or PadAction.Gamepads or PadAction.Projects or PadAction.CheckPads)
        {
            if (_gameMode && DesktopRoot.IsVisible && MainTabs.SelectedIndex == TabOptimize)
                ArtPanel.HandlePad(action);
            return;
        }
        if (_gameMode && GameHome.IsVisible)
        {
            _tile = action switch
            {
                PadAction.Left => _tile % 4 > 0 ? _tile - 1 : _tile,
                PadAction.Right => _tile % 4 < 3 ? _tile + 1 : _tile,
                PadAction.Up => _tile >= 4 ? _tile - 4 : _tile,
                PadAction.Down => _tile < 4 ? _tile + 4 : _tile,
                _ => _tile
            };
            FocusTile(_tile);
            if (action == PadAction.Confirm)
            {
                Tiles[_tile].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            return;
        }

        if (_gameMode && DesktopRoot.IsVisible && MainTabs.SelectedIndex == TabMiis &&
            _miis?.HandlePad(action) == true) return;
        if (action == PadAction.Back && _gameMode && DesktopRoot.IsVisible)
        {
            ShowHome();
            return;
        }

        if (_gameMode && DesktopRoot.IsVisible && MainTabs.SelectedIndex == TabOptimize &&
            ArtPanel.HandlePad(action)) return;

        if (action is PadAction.PrevTab or PadAction.NextTab)
        {
            if (DesktopRoot.IsVisible)
            {
                var next = MainTabs.SelectedIndex + (action == PadAction.NextTab ? 1 : -1);
                MainTabs.SelectedIndex = Math.Clamp(next, 0, Math.Max(0, MainTabs.ItemCount - 1));
            }
        }
    }

    private void FocusTile(int index)
    {
        Tiles[Math.Clamp(index, 0, Tiles.Length - 1)].Focus();
    }
}
