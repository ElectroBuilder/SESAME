using System.Collections.ObjectModel;
using System.IO;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Renci.SshNet.Common;
using Sesame.Models;
using Sesame.Services;
using Sesame.Services.GameOptimizer;

namespace Sesame;

public partial class MainWindow : Window
{
    private const int TabDash = 0;
    private const int TabFiles = 1;
    private const int TabApps = 2;
    private const int TabGames = 3;
    private const int TabOptimize = 4;
    private const int TabStore = 5;
    private const int TabMiis = 6;
    private readonly AppCatalog _catalog = new();
    private readonly ProfileStore _profiles = new();
    private readonly QuickAccessStore _pins = new();
    private readonly DeckClient _client = new();
    private readonly GameLibrary _library = new();
    private readonly PackStore _store = new();
    private readonly ObservableCollection<ConnectionProfile> _targets = new();
    private readonly Stack<string> _back = new();
    private string _cwd = "/home/deck";
    private readonly TerminalDisplay _term = new();
    private bool _busy;
    private int _navGen;
    private bool _workOpen;
    private uint _termCols = 120;
    private uint _termRows = 32;
    private bool _termUi;
    private MiiView? _miiPanel;

    private IReadOnlyList<RemoteItem> _folderItems = [];
    public ObservableCollection<GameEntry> Games { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        Title = AppBrand.WindowTitle + " " + AppVersion.Label;
        VersionText.Text = AppVersion.Label;
        GameList.ItemsSource = Games;
        FileKind.ItemsSource = FileWorkspace.Filters;
        FileOrder.ItemsSource = FileWorkspace.Orders;
        FileKind.SelectedIndex = FileOrder.SelectedIndex = 0;
        FileKind.SelectionChanged += (_, _) => FilterFiles();
        FileOrder.SelectionChanged += (_, _) => FilterFiles();
        FileHidden.Click += (_, _) => FilterFiles();
        FileSearch.TextChanged += (_, _) => FilterFiles();
        FileList.SelectionChanged += (_, _) => FileStats();
        FileStats();
        System.Windows.Data.CollectionViewSource.GetDefaultView(Games).Filter = item =>
            item is GameEntry row && LibraryManager.Matches(row, GameSearch.Text);
        ListColumns.Attach(GameList, Games);
        GameSearch.TextChanged += (_, _) => ListColumns.Refresh(GameList);
        GameList.SelectionChanged += (_, _) => UpdateGameActions();
        UpdateGameActions();
        _profiles.Load(_catalog.Profiles);
        _pins.Load();
        RebuildTargets();
        BuildQuickAccess();
        LoadTerminalPref();
        ResetTerminal("Connect to the Steam Deck to run commands and scripts.");
        StorePanel.SetGames(_catalog.StoreGames, []);
        OptimizerPanel.ImportRequested += PickGames;
        OptimizerPanel.Attach(_client, _catalog);
        OptimizerPanel.StatusChanged += text => { SetStatus(text); RefreshDashboard(); };
        OptimizerPanel.LibraryScanned += async (files, games) =>
        {
            AppsPanel.SetApps(games.Where(g => g.ShortcutKind == ShortcutKind.App).ToList());
            await ScanGamesLibraryAsync(false, files);
        };
        AppsPanel.Attach(_client);
        AppsPanel.StatusChanged += SetStatus;
        AppsPanel.ManualChanged += OptimizerPanel.UpsertManual;
        AppsPanel.ManualRemoved += OptimizerPanel.RemoveManual;
        DashPanel.OpenTab += OpenDashboardTab;
        DashPanel.ReviewRequested += filter =>
        {
            MainTabs.SelectedIndex = TabOptimize;
            OptimizerPanel.ShowFilter(filter);
        };
        DashPanel.ScanRequested += () => _ = DashboardScanAsync();
        StorePanel.ScanRequested += () => _ = DashboardScanAsync();
        DashPanel.OptimizeRequested += () => _ = DashboardOptimizeAsync();
        DashPanel.SettingsRequested += () => Settings_Click(this, new RoutedEventArgs());
        StorePanel.CanStartDownload = () => !_busy && !_drainingStoreQueue && !OtherWork;
        StorePanel.InstallRequested += EnqueueStoreInstall;
        StorePanel.DeleteRequested += hit => _ = DeletePackAsync(hit);
        StorePanel.ToggleRequested += (hit, enabled) => _ = TogglePackAsync(hit, enabled);
        StorePanel.TargetResolver = PreviewPackPath;
        _client.ShellOutput += text => Dispatcher.BeginInvoke(() => AppendTerminal(text));
        Closing += (_, e) =>
        {
            if (_busy || StorePanel.Working || _drainingStoreQueue)
            {
                e.Cancel = true;
                SetStatus("Finish the current operation before closing SESAME.");
                return;
            }
            if (_miiPanel?.IsWorking != true)
            {
                if (_miiPanel?.CanLeave() == false) e.Cancel = true;
                return;
            }
            e.Cancel = true;
            MessageBox.Show(this, "Wait for the Mii operation to finish before closing SESAME.", "Mii operation");
        };
        Closed += (_, _) => { OptimizerPanel.CancelBackgroundScan(); _client.Dispose(); };
        Loaded += (_, _) =>
        {
            RefreshDashboard();
            _ = StartupConnectAsync();
        };
    }

    private MiiView EnsureMiiPanel()
    {
        if (_miiPanel is not null) return _miiPanel;

        _miiPanel = new MiiView();
        _miiPanel.Attach(_client);
        _miiPanel.StatusChanged += SetStatus;
        _miiPanel.CanStartOperation = () => !_busy && !StorePanel.Working && !_drainingStoreQueue;
        _miiPanel.BusyChanged += busy =>
        {
            HeaderControls.IsEnabled = !busy;
            WorkspaceGrid.IsEnabled = !busy;
            TermPanel.IsEnabled = !busy;
        };
        MiiPanelHost.Content = _miiPanel;
        return _miiPanel;
    }

    private async Task StartupConnectAsync()
    {
        if (HostEnvironment.LocalAvailable && !HostEnvironment.ForceRemote)
        {
            await ConnectToAsync(ConnectionProfile.LocalDeck(), quiet: true, trySiblings: false, wakeAttempts: 0);
            return;
        }

        var ordered = new List<ConnectionProfile>();
        if (ProfileBox.SelectedItem is ConnectionProfile selected && !selected.IsLocal)
            ordered.Add(selected.Clone());
        foreach (var p in _profiles.Profiles.Where(p => !p.IsLocal))
        {
            if (ordered.Any(o => o.Id == p.Id)) continue;
            ordered.Add(p.Clone());
        }

        if (ordered.Count == 0) return;

        ShowWork("Connecting…", "Looking for a Steam Deck session…");
        try
        {
            for (var i = 0; i < ordered.Count; i++)
            {
                var profile = ordered[i];
                ShowWork("Connecting…",
                    "Trying session " + profile.Name + " (" + (i + 1) + "/" + ordered.Count + ")…");
                await Dispatcher.Yield(DispatcherPriority.Render);
                ProfileBox.SelectedItem = _targets.FirstOrDefault(t => t.Id == profile.Id) ?? ProfileBox.SelectedItem;
                // No WoL loop on auto-connect — walk sessions fast with a short timeout.
                await ConnectToAsync(profile, quiet: true, trySiblings: false,
                    connectTimeoutSeconds: 5, wakeAttempts: 0, manageOverlay: false);
                if (_client.IsConnected) return;
                await Dispatcher.Yield(DispatcherPriority.Render);
            }

            FooterText.Text = "No session connected. Pick one and click Connect.";
            StatusText.Text = "Not connected";
        }
        finally
        {
            HideWork();
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var previous = System.Text.Json.JsonSerializer.Serialize(LibraryPaths.Current);
        var win = new SettingsWindow(_client) { Owner = this, CanUpdate = () => !_busy && !_drainingStoreQueue && !OtherWork && _miiPanel?.HasDraft != true };
        win.ShowDialog();
        OptimizerPanel.OnSettingsClosed(win.KeyChanged, win.LaunchersChanged);
        if (_client.IsConnected && (win.LaunchersChanged || previous != System.Text.Json.JsonSerializer.Serialize(LibraryPaths.Current)))
            _ = OptimizerPanel.RefreshAfterImportAsync();
        BuildQuickAccess();
    }

    private bool _terminalVisible = true;

    private void TermToggle_Click(object sender, RoutedEventArgs e) =>
        ApplyTerminalVisible(!_terminalVisible);

    private void LoadTerminalPref()
    {
        try
        {
            var path = TerminalPrefPath();
            if (!File.Exists(path) ||
                string.Equals(File.ReadAllText(path).Trim(), "hidden", StringComparison.OrdinalIgnoreCase))
            {
                ApplyTerminalVisible(false);
                return;
            }
        }
        catch
        {
            // standaard zichtbaar
        }
        ApplyTerminalVisible(true);
    }

    private void ApplyTerminalVisible(bool show)
    {
        _terminalVisible = show;
        TermRow.Height = show ? new GridLength(220) : new GridLength(0);
        TermSplitRow.Height = show ? new GridLength(6) : new GridLength(0);
        TermSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        TermPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        TermToggleBtn.Content = show ? "Hide terminal" : "Show terminal";
        if (show)
            Dispatcher.BeginInvoke(() => TermBox.Focus());
        try
        {
            var path = TerminalPrefPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, show ? "visible" : "hidden");
        }
        catch
        {
            // voorkeur is optioneel
        }
    }

    private static string TerminalPrefPath() => AppDataPaths.Combine("terminal.txt");

    private void BuildQuickAccess()
    {
        QuickTree.Items.Clear();
        var items = _pins.Combined(_catalog.EffectiveQuickAccess()).ToList();
        foreach (var sys in _library.Systems)
        {
            if (items.Any(p =>
                    string.Equals(p.Path.TrimEnd('/'), sys.Path.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(p.Group, "ROMs", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(p.Name, sys.Label, StringComparison.OrdinalIgnoreCase))))
                continue;
            items.Add(new QuickPath { Name = sys.Label, Path = sys.Path, Group = "ROMs" });
        }
        foreach (var group in items.GroupBy(p => p.Group))
        {
            var node = new TreeViewItem { Header = group.Key, IsExpanded = true };
            foreach (var item in group)
            {
                var child = new TreeViewItem { Header = item.Name, Tag = item };
                if (IsEdenUsersEntry(item))
                {
                    foreach (var user in _library.Eden.Users)
                    {
                        child.Items.Add(new TreeViewItem
                        {
                            Header = user.Name,
                            Tag = new QuickPath { Name = user.Name, Path = user.Folder, Group = "Eden" }
                        });
                    }
                    child.IsExpanded = true;
                }
                node.Items.Add(child);
            }
            QuickTree.Items.Add(node);
        }
    }

    private bool IsEdenUsersEntry(QuickPath item) =>
        string.Equals(item.Path, _catalog.EdenUsersRoot, StringComparison.OrdinalIgnoreCase)
        || item.Name.Contains("Eden account", StringComparison.OrdinalIgnoreCase);

    private void RebuildTargets()
    {
        var selectedId = (ProfileBox.SelectedItem as ConnectionProfile)?.Id;
        _targets.Clear();
        if (HostEnvironment.LocalAvailable)
            _targets.Add(ConnectionProfile.LocalDeck());
        foreach (var p in _profiles.Profiles)
            _targets.Add(p);
        ProfileBox.ItemsSource = _targets;
        var match = _targets.FirstOrDefault(p => p.Id == selectedId);
        if (match is not null)
            ProfileBox.SelectedItem = match;
        else if (_targets.Count > 0)
            ProfileBox.SelectedIndex = 0;
    }

    private void Sessions_Click(object sender, RoutedEventArgs e)
    {
        var win = new SessionsWindow(_profiles) { Owner = this };
        var ok = win.ShowDialog() == true;
        RebuildTargets();
        if (win.ProfileToOpen is not null)
        {
            var match = _profiles.Profiles.FirstOrDefault(p => p.Id == win.ProfileToOpen.Id);
            if (match is not null)
                ProfileBox.SelectedItem = match;
        }
        if (ok && win.ProfileToOpen is not null)
            _ = ConnectToAsync(win.ProfileToOpen);
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileBox.SelectedItem is not ConnectionProfile selected)
        {
            MessageBox.Show(this, "Create or pick a session first via Sessions…");
            return;
        }
        await ConnectToAsync(selected);
    }

    private async Task ConnectToAsync(
        ConnectionProfile selected,
        bool quiet = false,
        bool trySiblings = true,
        int connectTimeoutSeconds = 12,
        int wakeAttempts = 8,
        bool manageOverlay = true)
    {
        if (_busy || StorePanel.Working || _drainingStoreQueue || _miiPanel?.IsWorking == true) return;
        if (_client.ActiveProfile != null)
        {
            if (_miiPanel?.CanLeave() == false) return;
            EndSession();
        }
        var chosen = selected.Clone();
        var fallback = trySiblings
            ? _profiles.Profiles
                .Where(p => p.Id != chosen.Id && !p.IsLocal)
                .Select(p => p.Clone())
                .ToList()
            : [];
        TermHint.Text = "  ·  connecting…";
        ResetTerminal("");
        _busy = true;
        var detail = chosen.IsLocal
            ? "Opening local session…"
            : "Connecting to " + chosen.Host + "…";
        if (manageOverlay)
            ShowWork("Connecting…", detail);
        else
            SetStatus(detail);
        try
        {
            if (chosen.IsLocal)
                await Task.Run(() => _client.ConnectLocal());
            else
                await Task.Run(() => ConnectOrWake(chosen, fallback, connectTimeoutSeconds, wakeAttempts));
        }
        catch (Exception ex)
        {
            if (!quiet)
                MessageBox.Show(ex.Message, AppBrand.ShortName);
            else
                FooterText.Text = chosen.Name + ": " + ex.Message;
        }
        finally
        {
            _busy = false;
        }

        if (!_client.IsConnected)
        {
            TermHint.Text = "  ·  click here and type a command";
            if (manageOverlay) HideWork();
            return;
        }

        DisconnectBtn.IsEnabled = true;
        ConnectBtn.IsEnabled = false;
        var p = _client.ActiveProfile!;
        StatusText.Text = _client.IsLocal
            ? "Local on this Steam Deck"
            : $"Connected to {p.Name} ({p.Host})";
        StatusText.Foreground = (Brush)FindResource("Ok");
        TermHint.Text = "  ·  click in the window and type  ·  Enter runs  ·  Ctrl+C stops";
        SetStatus("Opening folders…");

        // List home first so the UI unlocks; MAC/layout must NOT hold the SSH gate beforehand.
        var home = _client.Home;
        _back.Clear();
        var gen = ++_navGen;
        await NavigateAsync(home, push: false, gen);

        var cols = _termCols;
        var rows = _termRows;
        _ = Task.Run(() =>
        {
            try { _client.ResizeShell(cols, rows); } catch { /* shell size is optional */ }
            try { LibraryLayout.Ensure(_client, _catalog); }
            catch { /* folders are created on first scan if this fails */ }
            try { RememberMac(); } catch { /* MAC learn is optional */ }
        });

        _ = Dispatcher.BeginInvoke(() =>
        {
            OptimizerPanel.OnConnected();
            AppsPanel.OnConnected();
            _miiPanel?.OnConnected();
            RefreshDashboard();
        }, DispatcherPriority.Background);

        if (manageOverlay) HideWork();
    }

    private void ConnectOrWake(
        ConnectionProfile chosen,
        List<ConnectionProfile> fallback,
        int timeoutSeconds = 12,
        int wakeAttempts = 8)
    {
        Exception? last = null;
        if (TryConnectOrWake(chosen, timeoutSeconds, wakeAttempts, out last)) return;
        if (last is not null && !LooksLikeNetworkFailure(last))
            throw last;
        foreach (var other in fallback)
        {
            if (TryConnectOrWake(other, timeoutSeconds, wakeAttempts, out last)) return;
            if (last is not null && !LooksLikeNetworkFailure(last))
                throw last;
        }
        throw last ?? new InvalidOperationException(
            "No SSH connection to the Steam Deck. Check host, port and key. If the Deck is asleep, fill in the MAC address under Sessions…");
    }

    private bool TryConnectOrWake(
        ConnectionProfile profile,
        int timeoutSeconds,
        int wakeAttempts,
        out Exception? error)
    {
        error = null;
        ReportConnect("Connecting to " + profile.Host + "…");
        try
        {
            _client.Connect(profile, timeoutSeconds);
            return true;
        }
        catch (Exception ex) when (!LooksLikeNetworkFailure(ex))
        {
            error = ex;
            return false;
        }
        catch (Exception ex)
        {
            error = ex;
        }

        // Auto-connect passes wakeAttempts: 0 — skip the long WoL reconnect loop.
        if (wakeAttempts <= 0) return false;

        var mac = WakeOnLan.ResolveMac(profile);
        if (mac is null) return false;

        ReportConnect("Waking Deck…");
        try { WakeOnLan.Send(mac, profile.Host); }
        catch { return false; }

        var max = Math.Clamp(wakeAttempts, 1, 10);
        for (var i = 0; i < max; i++)
        {
            if (i > 0) Thread.Sleep(1000);
            var n = i + 1;
            ReportConnect("Reconnecting… (" + n + "/" + max + ")");
            try
            {
                _client.Connect(profile, timeoutSeconds);
                return true;
            }
            catch (Exception ex)
            {
                error = ex;
                if (!LooksLikeNetworkFailure(ex)) return false;
                if (n is 4 or 8)
                {
                    try { WakeOnLan.Send(mac, profile.Host); } catch { /* extra magic packet */ }
                }
            }
        }
        return false;
    }

    private void ReportConnect(string text)
    {
        Dispatcher.BeginInvoke(() =>
        {
            FooterText.Text = text;
            if (_workOpen)
                WorkDetail.Text = text;
        });
    }

    private static bool LooksLikeNetworkFailure(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is SocketException or SshConnectionException or TimeoutException or SshOperationTimeoutException)
                return true;
            var msg = cur.Message ?? "";
            if (msg.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Connection refused", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("No connection could be made", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Connection reset", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Network is unreachable", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("host is down", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("could not connect", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void RememberMac()
    {
        if (_client.IsLocal || _client.ActiveProfile is null) return;
        // Already known — skip the slow remote scripts that used to block folder listing.
        if (!string.IsNullOrWhiteSpace(_client.ActiveProfile.MacAddress) &&
            WakeOnLan.TryParseMac(_client.ActiveProfile.MacAddress, out _))
            return;
        try
        {
            var listing = _client.Execute(WakeOnLan.LearnMacScript(), 8);
            var mac = WakeOnLan.PickMac(listing);
            if (string.IsNullOrEmpty(mac) || _client.ActiveProfile is null) return;
            _client.ActiveProfile.MacAddress = mac;
            var stored = _profiles.Profiles.FirstOrDefault(p => p.Id == _client.ActiveProfile.Id) ??
                         _profiles.Profiles.FirstOrDefault(p =>
                             string.Equals(p.Host, _client.ActiveProfile.Host, StringComparison.OrdinalIgnoreCase));
            if (stored is not null)
            {
                stored.MacAddress = mac;
                _profiles.Save();
            }
            try { _client.Execute(WakeOnLan.EnableWowlanScript(), 6); }
            catch { /* WoL inschakelen is best-effort */ }
        }
        catch
        {
            /* MAC onthouden is optioneel */
        }
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || StorePanel.Working || _drainingStoreQueue || _miiPanel?.IsWorking == true)
        {
            MessageBox.Show(this, "Wait for the current operation to finish before disconnecting.", "Mii operation");
            return;
        }
        if (_miiPanel?.CanLeave() == false) return;
        EndSession();
    }

    private void EndSession()
    {
        OptimizerPanel.CancelBackgroundScan();
        AppsPanel.Clear();
        _miiPanel?.OnDisconnected();
        ++_navGen;
        _client.Disconnect();
        _back.Clear();
        _folderItems = [];
        FileList.ItemsSource = null;
        PathBox.Clear();
        FileStats();
        Games.Clear();
        GameSearch.Clear();
        StorePanel.SetGames(_catalog.StoreGames);
        StorePanel.RefreshLocalState(new Dictionary<string, IReadOnlyList<string>>());
        _library.Eden.Users.Clear();
        BuildQuickAccess();
        DisconnectBtn.IsEnabled = false;
        ConnectBtn.IsEnabled = true;
        StatusText.Text = "Not connected";
        StatusText.Foreground = (Brush)FindResource("Muted");
        TermHint.Text = "  ·  click here and type a command";
        ResetTerminal("Disconnected.");
        RefreshDashboard();
    }

    private void QuickTree_Selected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is TreeViewItem { Tag: QuickPath path })
            Navigate(path.Path);
    }

    private void QuickTree_RightDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindParent<TreeViewItem>(e.OriginalSource as DependencyObject);
        if (item is not null) item.IsSelected = true;
    }

    private void QuickOpen_Click(object sender, RoutedEventArgs e)
    {
        if (QuickTree.SelectedItem is TreeViewItem { Tag: QuickPath path })
            Navigate(path.Path);
    }

    private void QuickUnpin_Click(object sender, RoutedEventArgs e)
    {
        if (QuickTree.SelectedItem is not TreeViewItem { Tag: QuickPath path }) return;
        if (!_pins.Contains(path.Path))
        {
            MessageBox.Show(this, "Only folders you added yourself can be unpinned.");
            return;
        }
        _pins.Remove(path.Path);
        BuildQuickAccess();
    }

    private void PinCurrent_Click(object sender, RoutedEventArgs e) => PinPath(_cwd, null);

    private void PinSelected_Click(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is RemoteItem item)
            PinPath(item.IsDirectory ? item.FullPath : _cwd, item.IsDirectory ? item.Name : null);
        else
            PinPath(_cwd, null);
    }

    private void PinPath(string path, string? name)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var label = name ?? path.TrimEnd('/').Split('/').LastOrDefault() ?? path;
        var custom = Prompt("Quick access", "Name in the sidebar:", label);
        if (string.IsNullOrWhiteSpace(custom)) return;
        _pins.Add(custom.Trim(), path);
        BuildQuickAccess();
        FooterText.Text = $"Pinned: {custom}";
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_back.Count == 0) return;
        Navigate(_back.Pop(), push: false);
    }

    private void Up_Click(object sender, RoutedEventArgs e) => Navigate(DeckClient.Parent(_cwd));
    private void Refresh_Click(object sender, RoutedEventArgs e) => Navigate(_cwd, push: false);
    private void Go_Click(object sender, RoutedEventArgs e) => Navigate(PathBox.Text);
    private void PathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Navigate(PathBox.Text);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_busy || OtherWork || _drainingStoreQueue)
        {
            e.Handled = true;
            return;
        }
        if (Keyboard.FocusedElement is TextBox or PasswordBox) return;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);

        if (ctrl && e.Key == Key.F && MainTabs.SelectedIndex == TabFiles)
        {
            FileSearch.Focus();
            FileSearch.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            if (MainTabs.SelectedIndex == TabGames) ScanGames_Click(sender, e);
            else if (MainTabs.SelectedIndex == TabOptimize) OptimizerPanel.StartBackgroundScan();
            else if (MainTabs.SelectedIndex == TabApps) _ = AppsPanel.ScanAsync();
            else if (MainTabs.SelectedIndex == TabDash) _ = DashboardScanAsync();
            else Refresh_Click(sender, e);
            e.Handled = true;
        }
        else if (alt && e.Key == Key.Left)
        {
            Back_Click(sender, e);
            e.Handled = true;
        }
        else if (alt && e.Key == Key.Up)
        {
            Up_Click(sender, e);
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.L)
        {
            MainTabs.SelectedIndex = TabFiles;
            PathBox.Focus();
            PathBox.SelectAll();
            e.Handled = true;
        }
    }

    private void FileList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox or PasswordBox) return;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        switch (e.Key)
        {
            case Key.Enter:
                Open_Click(sender, e);
                e.Handled = true;
                break;
            case Key.Back:
                Back_Click(sender, e);
                e.Handled = true;
                break;
            case Key.F2:
                Rename_Click(sender, e);
                e.Handled = true;
                break;
            case Key.Delete:
                Delete_Click(sender, e);
                e.Handled = true;
                break;
            case Key.N when ctrl:
                NewFolder_Click(sender, e);
                e.Handled = true;
                break;
            case Key.D when ctrl:
                PinSelected_Click(sender, e);
                e.Handled = true;
                break;
            case Key.C when ctrl:
                CopyPath_Click(sender, e);
                e.Handled = true;
                break;
            case Key.S when ctrl:
                Download_Click(sender, e);
                e.Handled = true;
                break;
            case Key.A when ctrl:
                FileList.SelectAll();
                e.Handled = true;
                break;
        }
    }

    private void FileList_RightDown(object sender, MouseButtonEventArgs e) =>
        SelectRow<ListViewItem>(e.OriginalSource as DependencyObject);

    private void GameList_RightDown(object sender, MouseButtonEventArgs e) =>
        SelectRow<ListViewItem>(e.OriginalSource as DependencyObject);

    private static void SelectRow<T>(DependencyObject? source) where T : ListBoxItem
    {
        var row = FindParent<T>(source);
        if (row is not null) row.IsSelected = true;
    }

    private void FileList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var scripts = FileList.SelectedItems.Cast<RemoteItem>().Where(IsDeckScript).ToList();
        RunOnDeckItem.IsEnabled = scripts.Count > 0;
        RunOnDeckItem.Header = scripts.Count > 1
            ? $"Run in terminal ({scripts.Count})"
            : "Run in terminal";
    }

    private void FileList_DoubleClick(object sender, RoutedEventArgs e) => Open_Click(sender, e);

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        var items = FileList.SelectedItems.Cast<RemoteItem>().ToList();
        if (items.Count == 0) return;
        var folder = items.FirstOrDefault(i => i.IsDirectory);
        if (folder is not null)
        {
            Navigate(folder.FullPath);
            return;
        }

        var large = items.Where(i => i.Size > LocalOpen.OpenLimitBytes).ToList();
        var openable = items.Except(large).ToList();
        if (large.Count > 0)
        {
            var names = string.Join(", ", large.Select(i => i.Name));
            if (MessageBox.Show(this,
                    $"{names} is larger than 80 MB. Download to Downloads instead of opening locally?",
                    AppBrand.ShortName, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                await RunBusy("Downloading…", () =>
                {
                    var dest = DownloadsFolder();
                    foreach (var item in large)
                        FileWorkspace.CopyTo(_client, item, dest, msg => Dispatcher.BeginInvoke(() => FooterText.Text = msg));
                });
            }
        }

        if (openable.Count == 0) return;
        await RunBusy("Opening on this PC…", () =>
        {
            foreach (var item in openable)
                LocalOpen.DownloadAndOpen(_client, item);
        });
        FooterText.Text = openable.Count == 1
            ? $"Opened: {openable[0].Name}"
            : $"{openable.Count} files opened locally";
    }

    private async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        var name = Prompt("New folder", "Folder name:");
        if (string.IsNullOrWhiteSpace(name)) return;
        var parent = _cwd;
        await RunBusy("Creating folder…", () => _client.CreateDirectory(FileWorkspace.Child(parent, name)));
        Navigate(_cwd, push: false);
    }

    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not RemoteItem item) return;
        var name = Prompt("Rename", "New name:", item.Name);
        if (string.IsNullOrWhiteSpace(name) || name == item.Name) return;
        await RunBusy("Renaming…", () => _client.RenameNew(item.FullPath, FileWorkspace.Child(DeckClient.Parent(item.FullPath), name)));
        Navigate(_cwd, push: false);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var items = FileList.SelectedItems.Cast<RemoteItem>().ToList();
        if (items.Count == 0 || items.Any(i => i.IsLink)) return;
        var label = items.Count == 1 ? items[0].Name : $"{items.Count} items";
        if (MessageBox.Show($"Permanently delete {label} from {_cwd}? Folder contents will also be deleted.", AppBrand.ShortName, MessageBoxButton.YesNo, MessageBoxImage.Warning)
            != MessageBoxResult.Yes)
            return;
        await RunBusy("Deleting…", () =>
        {
            foreach (var item in items)
                _client.Delete(item);
        });
        Navigate(_cwd, push: false);
    }

    private void Download_Click(object sender, RoutedEventArgs e) => _ = DownloadSelectedAsync();

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        var paths = FileList.SelectedItems.Cast<RemoteItem>().Select(i => i.FullPath).ToList();
        if (paths.Count > 0)
            Clipboard.SetText(string.Join(Environment.NewLine, paths));
    }

    private async Task DownloadSelectedAsync()
    {
        var items = FileList.SelectedItems.Cast<RemoteItem>().ToList();
        if (items.Count == 0) return;
        var dest = DownloadsFolder();
        await RunBusy("Downloading…", () =>
        {
            foreach (var item in items)
                FileWorkspace.CopyTo(_client, item, dest, msg => Dispatcher.BeginInvoke(() => FooterText.Text = msg));
        });

    }

    private async void ScanGames_Click(object sender, RoutedEventArgs e) => await ScanGamesLibraryAsync();

    private void OpenRom_Click(object sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is GameEntry { RomPath: var p } && !string.IsNullOrEmpty(p))
            Navigate(DeckClient.Parent(p));
    }

    private void OpenMods_Click(object sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is GameEntry g)
            OpenGameFolder(g.ModPath ?? _catalog.EdenMods, create: true);
    }

    private void OpenSaves_Click(object sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is not GameEntry g) return;
        OpenGameFolder(g.SavePath ?? _library.Eden.Primary?.Folder ?? _catalog.EdenUsersRoot, create: true);
    }

    private void OpenTextures_Click(object sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is GameEntry g)
            OpenGameFolder(g.TexturePath, create: true);
    }

    private void MainTabs_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, MainTabs) || QuickPane == null) return;
        var files = MainTabs.SelectedIndex == TabFiles;
        QuickPane.Visibility = QuickSplit.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceGrid.ColumnDefinitions[0].Width = new GridLength(files ? 228 : 0);
        WorkspaceGrid.ColumnDefinitions[1].Width = new GridLength(files ? 6 : 0);
        if (MainTabs.SelectedIndex == TabMiis)
        {
            var panel = EnsureMiiPanel();
            if (_client.IsConnected) panel.OnConnected();
        }
        if (MainTabs.SelectedIndex == TabDash)
            RefreshDashboard();
    }

    private void AddGame_Click(object sender, RoutedEventArgs e)
    {
        if (!_client.IsConnected)
        {
            MessageBox.Show(this, "Connect to the Steam Deck first.", "Add game");
            return;
        }

        var win = new ManualEntryWindow("Game", _client.IsLocal) { Owner = this };
        if (win.ShowDialog() != true) return;
        ManualShortcutStore.Upsert(win.Result);
        var game = ManualShortcutStore.ToGame(win.Result);
        var entry = ManualShortcutStore.ToLibraryEntry(win.Result);
        if (!Games.Any(g => string.Equals(g.RomPath, entry.RomPath, StringComparison.OrdinalIgnoreCase)))
            Games.Add(entry);
        StorePanel.SetGames(_catalog.StoreGames, Games.Select(x => x.Identity));
        OptimizerPanel.UpsertManual(game);
        FooterText.Text = entry.DisplayName + " added. It stays until you remove it.";
    }

    private void RemoveManualGame(GameEntry game)
    {
        if (!game.IsManual) return;
        if (!string.IsNullOrEmpty(game.ManualId))
        {
            ManualShortcutStore.Delete(game.ManualId);
            OptimizerPanel.RemoveManual(game.ManualId);
        }
        Games.Remove(game);
        StorePanel.SetGames(_catalog.StoreGames, Games.Select(x => x.Identity));
        FooterText.Text = game.DisplayName + " removed.";
    }

    private void SearchPacks_Click(object sender, RoutedEventArgs e)
    {
        MainTabs.SelectedIndex = TabStore;
        if (GameList.SelectedItem is GameEntry g)
            StorePanel.Prefill(g.Identity);
    }

    private void GameList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (GameList.SelectedItem is not GameEntry game)
        {
            e.Handled = true;
            return;
        }

        GameMenu.Items.Clear();
        AddMenu(GameMenu, "Open ROM folder", (_, _) =>
        {
            if (!string.IsNullOrEmpty(game.RomPath))
                Navigate(DeckClient.Parent(game.RomPath));
        }, enabled: !string.IsNullOrEmpty(game.RomPath));

        AddMenu(GameMenu, "Mods", (_, _) => OpenGameFolder(game.ModPath, create: true),
            enabled: !string.IsNullOrEmpty(game.ModPath));

        var saves = new MenuItem
        {
            Header = string.IsNullOrEmpty(game.SaveAccountName) ? "Saves" : $"Saves ({game.SaveAccountName})"
        };
        if (_library.Eden.Users.Count > 0 && string.Equals(game.System, "SWITCH", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var user in _library.Eden.Users)
            {
                var path = game.TitleId is null ? user.Folder : DeckClient.Combine(user.Folder, game.TitleId);
                var header = user == _library.Eden.Primary ? $"{user.Name} (default)" : user.Name;
                AddMenu(saves, header, (_, _) => OpenGameFolder(path, create: true));
            }
        }
        else
        {
            saves.Click += (_, _) => OpenGameFolder(game.SavePath, create: true);
            saves.IsEnabled = !string.IsNullOrEmpty(game.SavePath);
        }
        GameMenu.Items.Add(saves);

        AddMenu(GameMenu, "Texture packs", (_, _) => OpenGameFolder(game.TexturePath, create: true),
            enabled: !string.IsNullOrEmpty(game.TexturePath));
        GameMenu.Items.Add(new Separator());
        AddMenu(GameMenu, "Install mod…", InstallMod_Click);
        AddMenu(GameMenu, "Apply ROM hack…", ApplyRomHack_Click,
            enabled: !string.IsNullOrEmpty(game.RomPath));
        AddMenu(GameMenu, "To Dutch…", TranslateDutch_Click,
            enabled: !string.IsNullOrEmpty(game.RomPath) && CartRom.IsSupportedSystem(game.System));
        AddMenu(GameMenu, "Search packs…", (_, _) =>
        {
            MainTabs.SelectedIndex = TabStore;
            StorePanel.Prefill(game.Identity);
        });
        GameMenu.Items.Add(new Separator());
        AddMenu(GameMenu, "Pin ROM folder", (_, _) =>
        {
            if (!string.IsNullOrEmpty(game.RomPath))
                PinPath(DeckClient.Parent(game.RomPath), game.DisplayName);
        }, enabled: !string.IsNullOrEmpty(game.RomPath));
        if (game.IsManual)
        {
            GameMenu.Items.Add(new Separator());
            AddMenu(GameMenu, "Remove", (_, _) => RemoveManualGame(game));
        }
    }

    private static void AddMenu(ItemsControl parent, string header, RoutedEventHandler click, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += click;
        parent.Items.Add(item);
    }

    private void OpenGameFolder(string? path, bool create = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            MessageBox.Show(this, "No folder known for this item.");
            return;
        }
        try
        {
            if (create && !_client.Exists(path))
                _client.EnsureDirectory(path);
            Navigate(path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not open folder");
        }
    }

    private async void InstallMod_Click(object sender, RoutedEventArgs e) =>
        await InstallModAsync(GameList.SelectedItem as GameEntry);

    private async void TranslateDutch_Click(object sender, RoutedEventArgs e) =>
        await TranslateDutchAsync(GameList.SelectedItem as GameEntry);

    private async void ApplyRomHack_Click(object sender, RoutedEventArgs e) =>
        await ApplyPatchAsync(GameList.SelectedItem as GameEntry);

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Choose ROM, texture pack or mod" };
        if (dlg.ShowDialog() != true) return;
        await InstallLocalFiles(dlg.FileNames, _cwd);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (_busy || OtherWork || _drainingStoreQueue)
        {
            e.Handled = true;
            return;
        }
        e.Handled = true;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var paths = ((string[])e.Data.GetData(DataFormats.FileDrop)!)
            .Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        if (paths.Length == 0) return;
        if (MainTabs.SelectedIndex is TabDash or TabOptimize)
        {
            await ImportLibraryAsync(paths);
            return;
        }
        var dest = FolderAtDrop(e);
        await UploadLocalPaths(paths.Select(p => (p, dest)));
    }

    private string FolderAtDrop(DragEventArgs e)
    {
        try
        {
            var pos = e.GetPosition(FileList);
            if (pos.X >= 0 && pos.Y >= 0 && pos.X <= FileList.ActualWidth && pos.Y <= FileList.ActualHeight)
            {
                var hit = VisualTreeHelper.HitTest(FileList, pos);
                var row = FindParent<ListViewItem>(hit?.VisualHit);
                if (row?.DataContext is RemoteItem { IsDirectory: true } folder &&
                    !string.IsNullOrWhiteSpace(folder.FullPath))
                    return folder.FullPath;
            }
        }
        catch
        {
            // val terug op de geopende map
        }
        return _cwd;
    }

    private async Task InstallLocalFiles(IEnumerable<string> paths, string fallbackDir)
    {
        var jobs = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => (p, RouteDestination(p, fallbackDir)))
            .ToList();
        await UploadLocalPaths(jobs);
    }

    private async Task UploadLocalPaths(IEnumerable<(string path, string dest)> jobs)
    {
        var list = jobs.ToList();
        if (list.Count == 0) return;
        await RunBusy("Uploading…", () =>
        {
            foreach (var (path, dest) in list)
            {
                FileWorkspace.Upload(_client, path, dest, msg => Dispatcher.BeginInvoke(() => FooterText.Text = msg));
            }
        });
        Navigate(_cwd, push: false);
        await OptimizerPanel.RefreshAfterImportAsync();
    }

    private string RouteDestination(string localPath, string fallbackDir)
    {
        var ext = Path.GetExtension(localPath).ToLowerInvariant();
        if (GameList.SelectedItem is GameEntry game && MainTabs.SelectedIndex == TabGames)
        {
            if (SwitchModLayout.IsSwitch(game.System) && !string.IsNullOrWhiteSpace(game.TitleId))
                return game.ModPath ?? DeckClient.Combine(_catalog.EdenMods, game.TitleId);
            if (IsAmbiguousDiscImage(ext) && DiscPackRouting.IsDiscSystem(game.System))
                return _catalog.RomFolderFor(game.System) ?? fallbackDir;
        }
        if (SystemCatalog.Candidates(localPath).Count > 1)
            return DeckClient.Combine(LibraryPaths.Current.RomsRoot, "Inbox");
        if (!string.IsNullOrEmpty(ext) && _catalog.InstallRoutes.TryGetValue(ext, out var routed))
            return AppCatalog.RelocateKnownPath(routed);

        if (Directory.Exists(localPath) && Path.GetFileName(localPath).Contains("SUPER MARIO 64", StringComparison.OrdinalIgnoreCase))
            return DeckClient.Combine(
                DeckClient.Combine(LibraryPaths.Current.EmulationRoot, "bios/Mupen64plus/hires_texture"),
                "SUPER MARIO 64");

        return fallbackDir;
    }

    private static bool IsAmbiguousDiscImage(string extension) =>
        extension is ".iso" or ".bin" or ".img" or ".chd" or ".rvz" or ".ciso";

    private void TermBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System)
            return;

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);

        if (ctrl && !alt && e.Key == Key.C && TermBox.SelectionLength > 0)
            return;
        if (ctrl && !alt && e.Key == Key.A)
            return;
        if (ctrl && !alt && e.Key == Key.V)
        {
            PasteToShell();
            e.Handled = true;
            return;
        }

        var seq = MapTerminalKey(e.Key, ctrl, alt);
        if (seq is null) return;
        _client.SendShell(seq);
        e.Handled = true;
    }

    private void TermBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text)) return;
        _client.SendShell(ToLinuxInput(e.Text));
        e.Handled = true;
    }

    private void TermBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        PasteToShell();
        e.CancelCommand();
    }

    private void TermBox_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var cols = (uint)Math.Max(20, (int)(TermBox.ActualWidth / 7.4));
        var rows = (uint)Math.Max(8, (int)(TermBox.ActualHeight / 17.5));
        if (cols == _termCols && rows == _termRows) return;
        _termCols = cols;
        _termRows = rows;
        if (_client.HasShell)
            _client.ResizeShell(cols, rows);
    }

    private void TermClear_Click(object sender, RoutedEventArgs e) => ResetTerminal("");

    private void TermInterrupt_Click(object sender, RoutedEventArgs e) => _client.SendShell("\u0003");

    private async void TermScript_Click(object sender, RoutedEventArgs e)
    {
        if (!_client.IsConnected)
        {
            MessageBox.Show(this, "Connect to the Steam Deck first.");
            return;
        }
        var dlg = new OpenFileDialog
        {
            Title = "Script uitvoeren op de Steam Deck",
            Filter = "Scripts (*.sh;*.bash;*.py;*.ps1;*.zsh)|*.sh;*.bash;*.py;*.ps1;*.zsh;*.fish|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;

        await RunScriptFileAsync(dlg.FileName);
    }

    private void PasteToShell()
    {
        if (!Clipboard.ContainsText()) return;
        var text = ToLinuxInput(Clipboard.GetText().Replace("\r\n", "\n").Replace('\n', '\r'));
        if (text.Length > 0)
            _client.SendShell(text);
    }

    private void RunOnDeck_Click(object sender, RoutedEventArgs e)
    {
        var scripts = FileList.SelectedItems.Cast<RemoteItem>().Where(IsDeckScript).ToList();
        if (scripts.Count == 0) return;
        if (!_client.IsConnected)
        {
            MessageBox.Show(this, "Connect to the Steam Deck first.");
            return;
        }

        ApplyTerminalVisible(true);
        TermBox.Focus();
        foreach (var item in scripts)
        {
            var dir = DeckClient.ShQuote(DeckClient.Parent(item.FullPath));
            var file = DeckClient.ShQuote(item.FullPath);
            _client.SendShell("cd " + dir + " && " + ScriptCommand(file, Path.GetExtension(item.Name)) + "\r");
        }
        FooterText.Text = scripts.Count == 1
            ? "Script gestart: " + scripts[0].Name
            : scripts.Count + " scripts gestart in de terminal";
    }

    private void ResetTerminal(string message)
    {
        _term.Clear();
        if (!string.IsNullOrEmpty(message))
            _term.Write(message + "\n");
        RefreshTerminalBox();
    }

    private void AppendTerminal(string text)
    {
        _term.Write(text);
        RefreshTerminalBox();
    }

    private void TermBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_termUi) return;
        RefreshTerminalBox();
    }

    private void RefreshTerminalBox()
    {
        _termUi = true;
        try
        {
            TermBox.Text = _term.Text;
            TermBox.CaretIndex = TermBox.Text.Length;
            TermBox.ScrollToEnd();
        }
        finally
        {
            _termUi = false;
        }
    }

    private void ApplyDisplayAlias(RemoteItem item)
    {
        var id = GameLibrary.ExtractTitleId(item.Name);
        if (id is not null && _catalog.TitleIds.TryGetValue(id, out var friendly))
            item.DisplayName = friendly;
        else if (_library.Eden.Users.FirstOrDefault(u =>
                     string.Equals(u.Id, item.Name, StringComparison.OrdinalIgnoreCase)) is { } user)
            item.DisplayName = user.Name;
        else
            item.DisplayName = item.Name;
    }

    private void FileHome_Click(object sender, RoutedEventArgs e) => Navigate(_client.Home);

    private async void FileUpload_Click(object sender, RoutedEventArgs e)
    {
        if (!_client.IsConnected || _busy) return;
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Upload to " + _cwd + " · Keep both on conflicts" };
        if (dialog.ShowDialog(this) == true)
            await UploadLocalPaths(dialog.FileNames.Select(file => (file, _cwd)));
    }

    private void FileSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) FileSearch.Clear();
        if (e.Key == Key.Enter && FileList.Items.Count > 0)
        {
            FileList.SelectedIndex = 0;
            FileList.Focus();
            FileList.ScrollIntoView(FileList.SelectedItem);
        }
    }

    private void FilterFiles()
    {
        FileList.ItemsSource = FileWorkspace.View(_folderItems, FileSearch.Text, FileKind.SelectedIndex,
            FileOrder.SelectedIndex, FileHidden.IsChecked == true);
        FileStats();
    }

    private void FileStats()
    {
        var selection = FileList.SelectedItems.Cast<RemoteItem>().ToList();
        FileSummary.Text = FileWorkspace.Summary(_folderItems.Count, FileList.Items.Count, selection) +
            (selection.Count == 0 ? "   ·   Ctrl+F to find   ·   Copies keep both versions" : "");
        FileBack.IsEnabled = _back.Count > 0;
        FileOpen.IsEnabled = FileDownload.IsEnabled = selection.Count > 0;
        FileDelete.IsEnabled = selection.Count > 0 && !selection.Any(f => f.IsLink);
        FileRename.IsEnabled = selection.Count == 1;
    }

    private void Navigate(string path, bool push = true, bool showFilesTab = true)
    {
        if (!_client.IsConnected || string.IsNullOrWhiteSpace(path)) return;
        path = FileWorkspace.Resolve(path, _cwd, _client.Home);
        var gen = ++_navGen;
        if (showFilesTab)
            MainTabs.SelectedIndex = TabFiles;
        FooterText.Text = "Opening " + path + "…";
        _ = NavigateAsync(path, push, gen);
    }

    private async Task NavigateAsync(string path, bool push, int gen)
    {
        try
        {
            var items = await Task.Run(() => _client.List(path));
            if (gen != _navGen) return;
            if (push && !string.Equals(_cwd, path, StringComparison.Ordinal))
                _back.Push(_cwd);
            var changedFolder = path != _cwd;
            _cwd = path;
            PathBox.Text = path;
            _folderItems = items;
            foreach (var item in items) ApplyDisplayAlias(item);
            if (changedFolder)
            {
                FileSearch.Clear();
                FileKind.SelectedIndex = 0;
            }
            FilterFiles();
            FooterText.Text = $"{items.Count} items in {path}";
            RefreshDashboard();
        }
        catch (Exception ex)
        {
            if (gen != _navGen) return;
            MessageBox.Show(ex.Message, "Could not open folder");
        }
    }

    private async Task ScanGamesLibraryAsync(bool overlay = true, IReadOnlyList<RomFileHit>? snapshot = null)
    {
        if (!_client.IsConnected) return;
        if (overlay) ShowWork("Scanning games…", "Reading ROM folders and mods on the Deck. This can take a moment.");
        else FooterText.Text = "Scanning games…";
        try
        {
            var catalog = _catalog;
            var client = _client;
            var key = client.ActiveProfile?.Id;
            var (games, installed) = await Task.Run(() => _library.ScanWithMods(client, catalog, snapshot));
            if (!client.IsConnected || client.ActiveProfile?.Id != key) return;
            Games.Clear();
            foreach (var g in games) Games.Add(g);
            foreach (var item in ManualShortcutStore.Load()
                         .Where(x => x.AddedByUser &&
                                     x.Kind.Equals("Game", StringComparison.OrdinalIgnoreCase)))
            {
                var entry = ManualShortcutStore.ToLibraryEntry(item);
                if (!Games.Any(g => string.Equals(g.RomPath, entry.RomPath, StringComparison.OrdinalIgnoreCase)))
                    Games.Add(entry);
            }
            BuildQuickAccess();
            StorePanel.SetGames(_catalog.StoreGames, Games.Select(x => x.Identity));
            StorePanel.RefreshLocalState(installed);
            FooterText.Text = $"Games: {Games.Count}";
            RefreshDashboard();
        }
        catch (Exception ex)
        {
            if (overlay) MessageBox.Show(ex.Message, AppBrand.ShortName);
            else FooterText.Text = ex.Message;
        }
        finally
        {
            if (overlay) HideWork();
        }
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
            _ => TabDash
        };
    }

    private async void AddSource_Click(object sender, RoutedEventArgs e)
    {
        var folder = _cwd.TrimEnd('/');
        if (!_client.IsConnected || LibraryPaths.ParseScanFolders(folder).Count == 0) return;
        try
        {
            var paths = LibraryPaths.Current;
            if (paths.RomsRoot != folder && !paths.ScanFolders.Contains(folder))
            {
                paths.ScanFolders.Add(folder);
                LibraryPaths.Save(syncLaunchers: false);
            }
            MainTabs.SelectedIndex = TabOptimize;
            await OptimizerPanel.RefreshAfterImportAsync();
        }
        catch (Exception ex) { FooterText.Text = ex.Message; }
    }

    private async Task DashboardScanAsync()
    {
        if (!_client.IsConnected)
        {
            FooterText.Text = "Connect to the Steam Deck first.";
            return;
        }
        ShowWork("Scanning library", "Looking for games, apps and existing artwork…");
        try { await OptimizerPanel.ScanLibraryAsync(overlay: false); }
        finally
        {
            HideWork();
            RefreshDashboard();
        }
    }

    private async Task DashboardOptimizeAsync()
    {
        if (!_client.IsConnected)
        {
            MessageBox.Show(this, "Connect to the Steam Deck first.", "Optimize");
            return;
        }
        if (OptimizerPanel.Count == 0)
        {
            ShowWork("Scanning library…", "Reading ROMs, Hydra games and apps on the Deck.");
            try { await OptimizerPanel.ScanLibraryAsync(overlay: false); }
            finally { HideWork(); }
            RefreshDashboard();
            if (OptimizerPanel.Count == 0)
            {
                MessageBox.Show(this, "No games found. Scan first.", "Optimize");
                return;
            }
        }
        MainTabs.SelectedIndex = TabOptimize;
        await OptimizerPanel.RunOptimizeInteractiveAsync();
        RefreshDashboard();
    }

    private void RefreshDashboard()
    {
        DashPanel.UpdateStats(new DashboardStats
        {
            Connected = _client.IsConnected,
            FileCount = _folderItems.Count,
            Folder = _cwd,
            AppCount = AppsPanel.Count,
            GameCount = Games.Count,
            ReviewCount = OptimizerPanel.ReviewCount,
            Covers = OptimizerPanel.Covers,
            OptimizeCount = OptimizerPanel.Count,
            InSteamCount = OptimizerPanel.InSteamCount,
            SelectedCount = OptimizerPanel.SelectedCount,
            LockedCount = OptimizerPanel.LockedCount,
            MissingArtworkCount = OptimizerPanel.MissingArtworkCount,
            StoreCount = _catalog.StoreGames.Count
        });
    }

    private void SetStatus(string text)
    {
        FooterText.Text = text;
        if (_workOpen)
            WorkDetail.Text = text;
    }

    private void ShowWork(string title, string detail)
    {
        _workOpen = true;
        WorkOverlay.Visibility = Visibility.Visible;
        WorkTitle.Text = title;
        WorkDetail.Text = detail;
        WorkBar.IsIndeterminate = true;
        FooterText.Text = title;
    }

    private void HideWork()
    {
        _workOpen = false;
        WorkOverlay.Visibility = Visibility.Collapsed;
    }

    private async Task RunBusy(string? status, Action work)
    {
        if (_busy)
        {
            MessageBox.Show(this, "Wait a moment, a task is already running.", AppBrand.ShortName);
            return;
        }
        _busy = true;
        if (status is not null) FooterText.Text = status;
        try
        {
            await Task.Run(work);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, AppBrand.ShortName);
        }
        finally
        {
            _busy = false;
        }
    }

    private static string DownloadsFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    private static T? FindParent<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private string? Prompt(string title, string label, string initial = "")
    {
        var box = new TextBox { Text = initial, Margin = new Thickness(12, 4, 12, 12) };
        var ok = new Button { Content = "OK", Width = 80, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", Width = 90, IsCancel = true };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(12),
            Children = { ok, cancel }
        };
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(12, 12, 12, 0) });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        var win = new Window
        {
            Title = title,
            Width = 420,
            Height = 170,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Content = panel,
            Background = Background
        };
        string? result = null;
        ok.Click += (_, _) => { result = box.Text; win.DialogResult = true; };
        return win.ShowDialog() == true ? result : null;
    }

    private void ClearGameSearch_Click(object sender, RoutedEventArgs e) => GameSearch.Text = "";

    private void UpdateGameActions()
    {
        var game = GameList.SelectedItem as GameEntry;
        GameFolder.IsEnabled = !string.IsNullOrEmpty(game?.RomPath);
        GameMods.IsEnabled = !string.IsNullOrEmpty(game?.ModPath);
        GameTextures.IsEnabled = !string.IsNullOrEmpty(game?.TexturePath);
        GameSaves.IsEnabled = !string.IsNullOrEmpty(game?.SavePath);
    }
}
