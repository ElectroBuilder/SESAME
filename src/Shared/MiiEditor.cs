using System.IO;
using System.ComponentModel;
using System.Collections.ObjectModel;
#if WINDOWS
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Threading;
#else
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Brush = Avalonia.Media.IBrush;
using ImageSource = Avalonia.Media.IImage;
using FrameworkElement = Avalonia.Controls.Control;
#endif
using Sesame.Services;
using Sesame.Services.Mii;

namespace Sesame;

public sealed class MiiChoice : INotifyPropertyChanged
{
    public MiiChoice(int id, string name, Brush swatch, string glyph)
    {
        Id = id;
        Name = name;
        Swatch = swatch;
        Glyph = glyph;
    }

    public int Id { get; }
    public string Name { get; }
    public Brush Swatch { get; }
    public string Glyph { get; }

    private ImageSource? _thumbnail;
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class MiiCard : INotifyPropertyChanged
{
    public MiiCard(MiiSlot slot) => Slot = slot;
    public MiiSlot Slot { get; private set; }
    public int SlotIndex => Slot.Slot;
    public string Name => Slot.Name;
    public string Id => Slot.Id;
    private ImageSource? _image;
    public ImageSource? Image
    {
        get => _image;
        set { _image = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Image))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    public void UpdateSlot(MiiSlot slot)
    {
        Slot = slot;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SlotIndex)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Id)));
    }
}

public partial class MiiView : UserControl
{
    private DeckClient? _client;
    private MiiService? _service;
    private MiiTargetState? _state;
    private MiiTargetState? _liveState;
    private readonly MiiHistory _history = new();
    private bool _invalidEdit;
    private readonly DispatcherTimer _thumbnailTimer = new() { Interval = TimeSpan.FromMilliseconds(380) };
    private readonly MiiOperationLock _operationLock = new();
    private readonly FflRenderer _fflRenderer = new();
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _cardRenderCts;
    private CancellationTokenSource? _choiceRenderCts;
    private int _previewGeneration;
    private int _cardRenderGeneration;
    private int _choiceRenderGeneration;
    private bool _updatingPaths;
    private bool _suppressEditorEvents;
    private DispatcherOperation? _pendingEditorChange;
    private int _editorChangeGeneration;
    private int? _selectedSlot;
    private readonly Random _random = new();
    private readonly ObservableCollection<MiiCard> _miiCards = [];
    private readonly Dictionary<MiiTargetKind, string> _selectedPaths = [];

    public MiiView()
    {
        InitializeComponent();
        _operationLock.StateChanged += busy => BusyChanged?.Invoke(busy);
        PartsBox.ItemsSource = PartPanels.Children.Cast<FrameworkElement>().Select(x => x.Tag).ToList();
        PartsBox.SelectedIndex = 0;
        TargetBox.SelectedIndex = 0;
        _thumbnailTimer.Tick += (_, _) => { _thumbnailTimer.Stop(); StartChoiceThumbnails(); };
        Unloaded += (_, _) => { _thumbnailTimer.Stop(); _choiceRenderCts?.Cancel(); };
        ShowUnavailable("Connect to a Steam Deck to inspect Miis.");
        Loaded += (_, _) =>
        {
            RenderCurrentPreview();
            StartChoiceThumbnails();
        };
        InitPlatform();
    }

    public void ShutDown()
    {
        OnDisconnected();
        _thumbnailTimer.Stop();
        _fflRenderer.Dispose();
    }

    public bool HasDraft
    {
        get
        {
            FlushPendingEditorChange();
            return _state?.IsDraft == true || _invalidEdit;
        }
    }

    public bool IsWorking => _operationLock.IsActive;
    public event Action<string>? StatusChanged;
    public event Action<bool>? BusyChanged;
    public Func<bool>? CanStartOperation { get; set; }

    public void Attach(DeckClient client)
    {
        _client = client;
        _service = new MiiService(client);
    }

    public void OnConnected()
    {
        // Switching tabs calls OnConnected again. Do not reload the live file
        // while the editor contains a draft: that would discard the user's
        // changes and make the whole editor appear to blink/reset.
        if (_state != null || _history.CanRedo) return;
        _ = RefreshAsync();
    }

    public void OnDisconnected()
    {
        _previewGeneration++;
        _cardRenderGeneration++;
        _choiceRenderGeneration++;
        _previewCts?.Cancel();
        _cardRenderCts?.Cancel();
        _choiceRenderCts?.Cancel();
        _pendingEditorChange?.Abort();
        _pendingEditorChange = null;
        _history.Clear();
        _selectedPaths.Clear();
        _state = null;
        _invalidEdit = false;
        _liveState = null;
        _selectedSlot = null;
        SetPreview(null);
        MiiList.ItemsSource = null;
        BackupBox.ItemsSource = null;
        DatabasePathBox.ItemsSource = null;
        ShowUnavailable("Not connected.");
    }

    private MiiTargetKind SelectedKind =>
        TargetBox.SelectedItem is ComboBoxItem { Tag: string value } &&
        Enum.TryParse<MiiTargetKind>(value, out var kind) ? kind : MiiTargetKind.Wii;

    private async Task RefreshAsync(bool force = false)
    {
        if (IsWorking || _service is null || _client is not { IsConnected: true }) return;
        if (!force && _state?.IsDraft == true)
        {
            StatusChanged?.Invoke("Save or discard the current Mii draft before refreshing.");
            return;
        }
        var kind = SelectedKind;
        var profile = _client.ActiveProfile;
        if (profile is null) return;
        _selectedPaths.TryGetValue(kind, out var selectedPath);
        // Freeze the host and requested path before awaiting. Probing then runs while the whole
        // panel and app-wide disconnect/close mutations are blocked by the operation lock.
        var frozen = new MiiOperationSnapshot(kind, selectedPath ?? "automatic path detection",
            profile.Id, profile.Host, "Detecting exact known database paths…", PathApproved: false);
        await RunExclusiveAsync(frozen, async () =>
        {
            var resolution = await Task.Run(() => _service.Resolve(kind, selectedPath));
            var snapshot = resolution.Target;
            var loaded = await Task.Run(() => _service.Load(snapshot));
            var backups = await Task.Run(() => _service.Inventory(loaded.Target));
            var preferredSlot = _state?.Target.Kind == kind ? _selectedSlot : null;
            _history.Clear();
            _invalidEdit = false;
            _state = _liveState = loaded;
            UnknownProcessBox.IsChecked = false;
            if (resolution.Target.PathApproved && resolution.Exists)
                _selectedPaths[kind] = resolution.Target.TargetPath;
            SelectLoadedSlot(loaded, preferredSlot);
            _ = RenderMiiCardsAsync(loaded);
            BackupBox.ItemsSource = backups;
            BackupBox.SelectedIndex = backups.Count > 0 ? 0 : -1;
            _updatingPaths = true;
            try
            {
                DatabasePathBox.ItemsSource = resolution.ValidCandidates;
                DatabasePathBox.SelectedItem = resolution.ValidCandidates.FirstOrDefault(x =>
                    string.Equals(x.Path, loaded.Target.TargetPath, StringComparison.Ordinal));
                ShowControl(DatabasePathBox, resolution.ValidCandidates.Count > 1 ||
                                             (!resolution.Target.PathApproved && resolution.ValidCandidates.Count > 0));
                DatabasePathBox.IsEnabled = IsShown(DatabasePathBox);
            }
            finally { _updatingPaths = false; }
            CapabilityText.Text = loaded.Capability switch
            {
                MiiCapability.WriteVerified => "Capability: Write verified",
                MiiCapability.ReadOnlyVerified => "Capability: Read-only verified",
                _ => "Capability: Unavailable"
            };
            IntegrityText.Text = loaded.Integrity;
            PathText.Text = loaded.Target.Host + " · " + loaded.Target.TargetPath +
                            (string.IsNullOrWhiteSpace(loaded.Target.PathStatus) ? "" : "\n" + loaded.Target.PathStatus);
            ApplyCapabilities();
            StatusChanged?.Invoke($"Mii: {loaded.Slots.Count} record(s), {loaded.Capability}");
        });
    }

    private async void Refresh_Click(object? sender, RoutedEventArgs e) => await RefreshAsync();
    private async void TargetBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_state?.IsDraft == true) return;
        _history.Clear();
        _state = _liveState = null;
        _selectedSlot = null;
        _invalidEdit = false;
        MiiList.ItemsSource = null;
        BackupBox.ItemsSource = null;
        UnknownProcessBox.IsChecked = false;
        ConfigureAppearanceControls(SelectedKind);
        ShowUnavailable("Choose a database or connect to a Deck.");
        if (IsLoaded && _client is { IsConnected: true })
        {
            _updatingPaths = true;
            try { DatabasePathBox.ItemsSource = null; ShowControl(DatabasePathBox, false); }
            finally { _updatingPaths = false; }
            await RefreshAsync();
        }
    }

    private async void DatabasePathBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingPaths || _state?.IsDraft == true || DatabasePathBox.SelectedItem is not MiiPathCandidate candidate) return;
        _selectedPaths[SelectedKind] = candidate.Path;
        _state = _liveState = null;
        _selectedSlot = null;
        _history.Clear();
        MiiList.ItemsSource = null;
        BackupBox.ItemsSource = null;
        ShowUnavailable("Opening database…");
        if (IsLoaded && _client is { IsConnected: true }) await RefreshAsync();
    }

    private void MiiList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressEditorEvents) return;
        // A user can click another Mii before the deferred gallery event has
        // run. Commit the old controls against the old slot first, otherwise
        // loading the new card would legitimately discard that last change.
        FlushPendingEditorChange();
        if (MiiList.SelectedItem == null)
        {
            _selectedSlot = null;
            _suppressEditorEvents = true;
            try { NameBox.Clear(); }
            finally { _suppressEditorEvents = false; }
        }
        if (_service is not null && _state is not null && MiiList.SelectedItem is MiiCard card)
        {
            var selected = _state.Slots.FirstOrDefault(x => x.Slot == card.SlotIndex) ?? card.Slot;
            _selectedSlot = selected.Slot;
            try { LoadAppearance(_service.GetAppearance(_state, selected.Slot)); }
            catch (Exception ex) { StatusChanged?.Invoke("Could not load Mii appearance: " + ex.Message); }
        }
        ApplyCapabilities();
    }

    private MiiSlot? SelectedMii =>
        _selectedSlot is { } slot && _state?.Slots.FirstOrDefault(x => x.Slot == slot) is { } current
            ? current
            : MiiList.SelectedItem is MiiCard card ? card.Slot : null;

    private void EditorValueChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_suppressEditorEvents) ScheduleEditorChange();
    }

    private void EditorTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_suppressEditorEvents) ScheduleEditorChange();
    }

    private void GenderChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: not true }) return;
        if (_suppressEditorEvents || HairGallery is null) return;
        var currentHair = SelectedNumber(HairGallery);
        _suppressEditorEvents = true;
        try
        {
            HairGallery.ItemsSource = HairChoices(SelectedKind, FemaleRadio.IsChecked == true);
            SelectChoice(HairGallery, currentHair);
        }
        finally { _suppressEditorEvents = false; }
        ScheduleEditorChange();
    }

    private void ScheduleEditorChange()
    {
        if (_suppressEditorEvents || !IsLoaded) return;
        // A catalogue render is deliberately cancellable. Previewing the
        // user's current choice always gets priority over rendering hundreds
        // of thumbnails, keeping the editor responsive.
        _choiceRenderCts?.Cancel();
        var generation = ++_editorChangeGeneration;
        _pendingEditorChange?.Abort();
        _pendingEditorChange = Defer(() =>
        {
            _pendingEditorChange = null;
            if (_suppressEditorEvents || generation != _editorChangeGeneration) return;
            // Let the UI finish the selection/radio transition first. Reading the
            // controls synchronously from SelectionChanged used to commit a
            // half-updated editor and the next event then restored the old Mii.
            UpdatePreview();
        });
    }

    private void FlushPendingEditorChange()
    {
        if (_pendingEditorChange is null) return;
        _pendingEditorChange.Abort();
        _pendingEditorChange = null;
        if (!_suppressEditorEvents) UpdatePreview();
    }

    private void BackupBox_SelectionChanged(object? sender, SelectionChangedEventArgs e) => ApplyCapabilities();

    private void PreviousPart_Click(object? sender, RoutedEventArgs e) =>
        PartsBox.SelectedIndex = (PartsBox.SelectedIndex + PartsBox.Items.Count - 1) % PartsBox.Items.Count;
    private void NextPart_Click(object? sender, RoutedEventArgs e) =>
        PartsBox.SelectedIndex = (PartsBox.SelectedIndex + 1) % PartsBox.Items.Count;

    private void Part_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (PartPanels == null) return;
        for (var i = 0; i < PartPanels.Children.Count; i++)
            ShowControl(PartPanels.Children[i], i == PartsBox.SelectedIndex);
        StartChoiceThumbnails();
    }

    private void ShapeChanged(object? sender, RoutedEventArgs e)
    {
        if (IsLoaded && !_suppressEditorEvents) ScheduleEditorChange();
    }

    private void MiiQuery_Changed(object? sender, TextChangedEventArgs e) => SearchMiis();

    private void SearchMiis()
    {
        if (_suppressEditorEvents || MiiList?.ItemsSource == null) return;
        FlushPendingEditorChange();
        var query = (MiiQuery.Text ?? "").Trim();
        FilterCards(query);
        if (MiiList.SelectedItem == null && MiiList.Items.Count > 0) MiiList.SelectedIndex = 0;
        ApplyCapabilities();
    }

    private void Undo_Click(object? sender, RoutedEventArgs e) => MoveHistory(false);
    private void Redo_Click(object? sender, RoutedEventArgs e) => MoveHistory(true);

    private void MoveHistory(bool redo)
    {
        FlushPendingEditorChange();
        if (_state == null) return;
        var (state, slot) = _history.Move(_state, _selectedSlot, redo);
        _state = state;
        _invalidEdit = false;
        SelectLoadedSlot(state, slot);
        _ = RenderMiiCardsAsync(state);
        ApplyCapabilities();
    }

    private void SetDraft(MiiTargetState next)
    {
        _state = _history.Change(_state!, _selectedSlot, next);
        _invalidEdit = false;
        ApplyCapabilities();
    }

    private void Duplicate_Click(object? sender, RoutedEventArgs e) => AddMii(true);
    private void Create_Click(object? sender, RoutedEventArgs e) => AddMii(false);
    private async void AddMii(bool duplicate)
    {
        FlushPendingEditorChange();
        if (_service == null || _state is not { CanExport: true }) return;
        try
        {
            var name = MiiHistory.NextName(_state.Slots);
            if (duplicate && SelectedMii is { } current)
            {
                var copy = _service.GetAppearance(_state, current.Slot);
                copy.Name = name;
                SetDraft(_service.AddBasicDraft(_state, copy));
            }
            else SetDraft(_service.AddBasicDraft(_state, name));
            SelectSlot(_state.Slots.Last().Slot);
            _ = RenderMiiCardsAsync(_state);
            NameBox.Focus();
            NameBox.SelectAll();
        }
        catch (Exception ex) { await TellAsync("New Mii", ex.Message); }
    }

    private void Randomize_Click(object? sender, RoutedEventArgs e)
    {
        _suppressEditorEvents = true;
        try
        {
            MaleRadio.IsChecked = _random.Next(2) == 0;
            FemaleRadio.IsChecked = !MaleRadio.IsChecked;
            HairGallery.ItemsSource = HairChoices(SelectedKind, FemaleRadio.IsChecked == true);
            SetRandom(HairGallery);
            SetRandom(HairColorGallery);
            SetRandom(EyeColorGallery);
            SetRandom(FaceColorGallery);
            SetRandom(EyebrowColorGallery);
            SetRandom(MouthColorGallery);
            SetRandom(BeardColorGallery);
            SetRandom(GlassesColorGallery);
            SetRandom(FavoriteColorGallery);
            SetRandom(FaceGallery);
            SetRandom(EyeGallery);
            SetRandom(EyebrowGallery);
            SetRandom(NoseGallery);
            SetRandom(MouthGallery);
            SetRandom(BeardGallery);
            SetRandom(GlassesGallery);
            SetRandom(MoleGallery);
        }
        finally { _suppressEditorEvents = false; }
        UpdatePreview();
        StartChoiceThumbnails();
    }

    private void SetRandom(ListBox gallery)
    {
        if (gallery.Items.Count > 0) gallery.SelectedIndex = _random.Next(gallery.Items.Count);
    }

    private void ChoiceGallery_PreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is ListBox gallery && MoveChoice(gallery, e.Key)) e.Handled = true;
    }

    private static bool MoveChoice(ListBox gallery, Key key)
    {
        if (gallery.Items.Count == 0) return false;
        var columns = int.TryParse(gallery.Tag?.ToString(), out var value) ? value : 4;
        var index = gallery.SelectedIndex < 0 ? 0 : gallery.SelectedIndex;
        var next = key switch
        {
            Key.Left => index - 1,
            Key.Right => index + 1,
            Key.Up => index - columns,
            Key.Down => index + columns,
            Key.Home => 0,
            Key.End => gallery.Items.Count - 1,
            _ => index
        };
        if (next == index && key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)) return false;
        if (next < 0) next = gallery.Items.Count - 1;
        if (next >= gallery.Items.Count) next = 0;
        gallery.SelectedIndex = next;
        gallery.ScrollIntoView(gallery.SelectedItem!);
        return true;
    }

    private async void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (_service is null || _state is null || SelectedMii is not { } selected) return;
        if (!await AskAsync("Remove Mii",
                $"Remove '{selected.Name}' from the draft? Live NAND is unchanged until you save."))
            return;
        try
        {
            _pendingEditorChange?.Abort();
            _pendingEditorChange = null;
            SetDraft(_service.RemoveDraft(_state, selected.Slot));
            var nextSlot = _state.Slots.FirstOrDefault()?.Slot;
            _suppressEditorEvents = true;
            try
            {
                BindMiiCards(_state);
                _selectedSlot = nextSlot;
                MiiList.SelectedIndex = nextSlot is { } value
                    ? _miiCards.IndexOf(_miiCards.First(card => card.SlotIndex == value))
                    : -1;
                if (nextSlot is null)
                {
                    NameBox.Clear();
                    SetPreview(null);
                }
            }
            finally { _suppressEditorEvents = false; }
            if (nextSlot is { } slot)
            {
                LoadAppearance(_service.GetAppearance(_state, slot));
                _ = RenderMiiCardsAsync(_state);
            }
            ApplyCapabilities();
            StatusChanged?.Invoke("Mii removed from the draft. Choose Save to emulator when ready.");
        }
        catch (Exception ex) { await TellAsync("Remove Mii", ex.Message); }
    }

    private async void Backup_Click(object? sender, RoutedEventArgs e)
    {
        if (_service is null || _state is null || _state.Capability == MiiCapability.Unavailable) return;
        var state = _state;
        var snapshot = state.Target;
        await RunExclusiveAsync(snapshot, async () =>
        {
            var backup = await Task.Run(() => _service.BackupNow(state));
            StatusChanged?.Invoke("Verified Mii backup created: " + backup.Directory);
            await ReloadBackupsAsync(snapshot);
        });
    }

    private static byte[] ReadRecord(Stream stream)
    {
        var bytes = new byte[Math.Max(MiiFormatWii.RecordSize, MiiFormatSwitch.RecordSize) + 1];
        var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if (length >= bytes.Length) throw new InvalidDataException("Choose a single Mii record.");
        return bytes[..length];
    }

    private async void Export_Click(object? sender, RoutedEventArgs e)
    {
        FlushPendingEditorChange();
        if (_service is null || _state is null || SelectedMii is not { } selected) return;
        try
        {
            var name = AppDataPaths.SafeFileName(selected.Name) + $"-{selected.Slot}.mii";
            if (await SaveFileAsync("Export exact Mii record", name, _service.ExportRecord(_state, selected.Slot)))
                StatusChanged?.Invoke("Mii record exported without conversion.");
        }
        catch (Exception ex) { await TellAsync("Mii export", ex.Message); }
    }

    private async void ExportDatabase_Click(object? sender, RoutedEventArgs e)
    {
        FlushPendingEditorChange();
        if (_service is null || _state is null) return;
        try
        {
            var name = _state.Target.Kind == MiiTargetKind.Wii ? "RFL_DB.dat" : "MiiDatabase.dat";
            if (await SaveFileAsync("Export exact Mii database", name, _service.ExportDatabase(_state)))
                StatusChanged?.Invoke("Exact Mii database exported without conversion.");
        }
        catch (Exception ex) { await TellAsync("Mii export", ex.Message); }
    }

    private async void Restore_Click(object? sender, RoutedEventArgs e)
    {
        if (_service is null || BackupBox.SelectedItem is not MiiBackup backup) return;
        var snapshot = _state?.Target ?? _service.Capture(SelectedKind);
        if (!string.Equals(snapshot.HostId, backup.Manifest.HostId, StringComparison.Ordinal) ||
            !string.Equals(snapshot.TargetPath, backup.Manifest.TargetPath, StringComparison.Ordinal))
        {
            await TellAsync("Mii restore", "This backup does not belong to the selected host and path.");
            return;
        }
        bool liveMissing;
        try { liveMissing = _client is not null && !_client.Exists(snapshot.TargetPath); }
        catch (Exception ex)
        {
            await TellAsync("Mii restore", "Could not verify the current live target: " + ex.Message);
            return;
        }
        var warning = "Restore this verified backup?\n\nHost: " + backup.Manifest.Host + " (" + backup.Manifest.HostId + ")\n" +
                      "Path: " + backup.Manifest.TargetPath + "\nHash: " + backup.Manifest.BackupSha256 +
                      (liveMissing ? "\n\nThe live target is missing, so no pre-restore backup can be made." :
                          "\n\nThe current live bytes will first be backed up locally and beside the NAND file.");
        if (!await AskAsync("Mii restore", warning)) return;

        var allowUnknownProcessCheck = UnknownProcessBox.IsChecked == true;
        var committed = await RunExclusiveAsync(snapshot, async () =>
        {
            var result = await Task.Run(() => _service.Restore(snapshot, backup, allowUnknownProcessCheck));
            StatusChanged?.Invoke(result.ReconciledAfterTransportFailure
                ? "Restore committed and reconciled after a transport failure."
                : "Restore committed and verified.");
        });
        if (committed && _client is { IsConnected: true }) await RefreshAsync(force: true);
    }

    private async void Import_Click(object? sender, RoutedEventArgs e)
    {
        if (_service is null || _state is null || _state.Capability == MiiCapability.Unavailable) return;
        try
        {
            var current = _state;
            var bytes = await PickRecordAsync();
            if (bytes is null || current != _state) return;
            SetDraft(_service.ImportDraft(current, bytes));
            SelectSlot(_state.Slots.Last().Slot);
            _ = RenderMiiCardsAsync(_state);
            StatusChanged?.Invoke("Record imported into offline draft. Live NAND is unchanged.");
            ApplyCapabilities();
        }
        catch (Exception ex) { await TellAsync("Mii editor", ex.Message); }
    }

    private async void Save_Click(object? sender, RoutedEventArgs e)
    {
        FlushPendingEditorChange();
        if (_invalidEdit || _service is null || _state is not { IsDraft: true } state) return;
        var warning = "Save this Mii draft to the emulator?\n\n" +
                      "Host: " + state.Target.Host + " (" + state.Target.HostId + ")\nPath: " + state.Target.TargetPath +
                      "\n\nSESAME creates and verifies a local and remote backup before saving. The emulator must be closed. " +
                      "This remains experimental until this emulator path is manually certified.";
        if (!await AskAsync("Save Mii to emulator", warning)) return;
        const bool acknowledged = true;
        if (!state.CanExperimentalPush(acknowledged)) return;
        var allowUnknown = UnknownProcessBox.IsChecked == true;
        var committed = await RunExclusiveAsync(state.Target, async () =>
        {
            var result = await Task.Run(() => _service.PushDatabase(state, allowUnknown, acknowledged));
            StatusChanged?.Invoke(result.ReconciledAfterTransportFailure
                ? "Mii saved and reconciled after a transport failure."
                : "Mii saved to the emulator and verified.");
        });
        if (committed && _client is { IsConnected: true }) await RefreshAsync(force: true);
    }

    private async void Discard_Click(object? sender, RoutedEventArgs e)
    {
        if (_state is not { IsDraft: true } && !_invalidEdit) return;
        if (!await AskAsync("Mii editor", "Discard the offline Mii draft? Live NAND is unchanged.")) return;
        _history.Clear();
        _invalidEdit = false;
        _state = _liveState;
        if (_state is not null)
        {
            var slot = _state.Slots.FirstOrDefault()?.Slot;
            _suppressEditorEvents = true;
            try
            {
                BindMiiCards(_state);
                _selectedSlot = slot;
                MiiList.SelectedItem = _miiCards.FirstOrDefault(x => x.SlotIndex == slot);
            }
            finally { _suppressEditorEvents = false; }
            if (slot is { } selectedSlot && _service is not null)
                LoadAppearance(_service.GetAppearance(_state, selectedSlot));
            IntegrityText.Text = _state.Integrity;
            ApplyCapabilities();
        }
    }

    private async Task ReloadBackupsAsync(MiiOperationSnapshot snapshot)
    {
        if (_service is null) return;
        var backups = await Task.Run(() => _service.Inventory(snapshot));
        BackupBox.ItemsSource = backups;
        BackupBox.SelectedIndex = backups.Count > 0 ? 0 : -1;
        ApplyCapabilities();
    }

    private readonly List<(MiiAdjustment Field, Slider Slider)> _adjustments = [];

    private void ConfigureAppearanceControls(MiiTargetKind kind)
    {
        _suppressEditorEvents = true;
        try
        {
            ConfigureAdjustments(kind);
            HairGallery.ItemsSource = HairChoices(kind, female: false);
            var commonColors = kind == MiiTargetKind.Wii ? 8 : 100;
            HairColorGallery.ItemsSource = ColourChoices(kind, commonColors, hair: true);
            EyeColorGallery.ItemsSource = ColourChoices(kind, kind == MiiTargetKind.Wii ? 6 : 100, hair: false);
            FaceColorGallery.ItemsSource = ColourChoices(kind, kind == MiiTargetKind.Wii ? 6 : 10, hair: false, skin: true);
            EyebrowColorGallery.ItemsSource = ColourChoices(kind, commonColors, hair: true);
            MouthColorGallery.ItemsSource = ColourChoices(kind, kind == MiiTargetKind.Wii ? 3 : 100, hair: false);
            BeardColorGallery.ItemsSource = ColourChoices(kind, commonColors, hair: true);
            GlassesColorGallery.ItemsSource = ColourChoices(kind, kind == MiiTargetKind.Wii ? 6 : 100, hair: false);
            FavoriteColorGallery.ItemsSource = FavoriteChoices();
            FaceGallery.ItemsSource = PartChoices(kind, "Face", kind == MiiTargetKind.Wii ? 8 : 12);
            EyeGallery.ItemsSource = PartChoices(kind, "Eye", kind == MiiTargetKind.Wii ? 48 : 60);
            // Eden's CoreData validator accepts eyebrow styles 0..23. The
            // old 32-item gallery exposed eight values that could never be
            // committed, which looked exactly like a selection reset.
            EyebrowGallery.ItemsSource = PartChoices(kind, "Brow", 24);
            NoseGallery.ItemsSource = PartChoices(kind, "Nose", kind == MiiTargetKind.Wii ? 12 : 18);
            MouthGallery.ItemsSource = PartChoices(kind, "Mouth", kind == MiiTargetKind.Wii ? 24 : 36);
            BeardGallery.ItemsSource = PartChoices(kind, "Beard", kind == MiiTargetKind.Wii ? 4 : 6);
            GlassesGallery.ItemsSource = PartChoices(kind, "Glasses", kind == MiiTargetKind.Wii ? 9 : 20);
            MoleGallery.ItemsSource = PartChoices(kind, "Mole", kind == MiiTargetKind.Wii ? 2 : 2);
            MaleRadio.IsChecked = true;
            FemaleRadio.IsChecked = false;
            HairGallery.SelectedIndex = 0;
            foreach (var gallery in AllGalleries()) gallery.SelectedIndex = 0;
        }
        finally { _suppressEditorEvents = false; }
        // Changing the target rebuilds the controls before the new database is
        // loaded. Never serialize those temporary defaults into the previous
        // emulator's draft.
        if (_state is null || _state.Target.Kind == kind) UpdatePreview();
    }

    private MiiAppearance EditorAppearance()
    {
        var result = new MiiAppearance(NameBox.Text ?? "", FemaleRadio.IsChecked == true,
            SelectedNumber(FavoriteColorGallery), SelectedNumber(HairGallery),
            SelectedNumber(HairColorGallery), SelectedNumber(EyeColorGallery))
        {
            HasAdvancedParts = true, HairFlip = HairFlipBox.IsChecked == true ? 1 : 0,
            FaceType = SelectedNumber(FaceGallery), FaceColor = SelectedNumber(FaceColorGallery),
            EyeType = SelectedNumber(EyeGallery), NoseType = SelectedNumber(NoseGallery),
            EyebrowType = SelectedNumber(EyebrowGallery), EyebrowColor = SelectedNumber(EyebrowColorGallery),
            MouthType = SelectedNumber(MouthGallery), MouthColor = SelectedNumber(MouthColorGallery),
            BeardType = SelectedNumber(BeardGallery), BeardColor = SelectedNumber(BeardColorGallery),
            GlassesType = SelectedNumber(GlassesGallery), GlassesColor = SelectedNumber(GlassesColorGallery),
            MoleType = SelectedNumber(MoleGallery)
        };
        foreach (var (field, slider) in _adjustments) field.Write(result, (int)slider.Value);
        return result;
    }

    private static int SelectedNumber(ListBox control) => control.SelectedItem is MiiChoice choice ? choice.Id : 0;

    private void LoadAppearance(MiiAppearance appearance)
    {
        _suppressEditorEvents = true;
        try
        {
            _invalidEdit = false;
            foreach (var (field, slider) in _adjustments) slider.Value = field.Read(appearance);
            HairFlipBox.IsChecked = appearance.HairFlip != 0;
            NameBox.Text = appearance.Name;
            FemaleRadio.IsChecked = appearance.IsFemale;
            MaleRadio.IsChecked = !appearance.IsFemale;
            HairGallery.ItemsSource = HairChoices(SelectedKind, appearance.IsFemale);
            SelectChoice(HairGallery, appearance.HairStyle);
            SelectChoice(HairColorGallery, appearance.HairColor);
            SelectChoice(EyeColorGallery, appearance.EyeColor);
            SelectChoice(FavoriteColorGallery, appearance.FavoriteColor);
            SelectChoice(FaceGallery, appearance.FaceType);
            SelectChoice(FaceColorGallery, appearance.FaceColor);
            SelectChoice(EyeGallery, appearance.EyeType);
            SelectChoice(EyebrowGallery, appearance.EyebrowType);
            SelectChoice(NoseGallery, appearance.NoseType);
            SelectChoice(MouthGallery, appearance.MouthType);
            SelectChoice(BeardGallery, appearance.BeardType);
            SelectChoice(GlassesGallery, appearance.GlassesType);
            SelectChoice(MoleGallery, appearance.MoleType);
            SelectChoice(EyebrowColorGallery, appearance.EyebrowColor);
            SelectChoice(MouthColorGallery, appearance.MouthColor);
            SelectChoice(BeardColorGallery, appearance.BeardColor);
            SelectChoice(GlassesColorGallery, appearance.GlassesColor);
        }
        finally { _suppressEditorEvents = false; }
        // Loading an existing Mii is not an edit. Render it without creating a
        // draft in the service; drafts are created only by actual editor input.
        RenderCurrentPreview();
        StartChoiceThumbnails();
    }

    private static void SelectChoice(ListBox box, int id)
    {
        if (box.Items.Count == 0) return;
        var choice = box.Items.OfType<MiiChoice>().FirstOrDefault(x => x.Id == id);
        if (choice == null)
        {
            // Preserve a valid imported part outside the curated gallery when editing another field.
            choice = new MiiChoice(id, $"Imported {id}", Brushes.Transparent, "");
            box.ItemsSource = box.Items.OfType<MiiChoice>().Append(choice).ToArray();
        }
        box.SelectedItem = choice;
    }

    private void StartChoiceThumbnails()
    {
        _choiceRenderCts?.Cancel();
        if (!IsLoaded || HairGallery is null || SelectedMii == null) return;
        _choiceRenderCts?.Dispose();
        var cts = _choiceRenderCts = new CancellationTokenSource();
        var generation = ++_choiceRenderGeneration;
        _ = RenderChoiceThumbnailsAsync(SelectedKind, EditorAppearance(), generation, cts.Token);
    }

    private async Task RenderChoiceThumbnailsAsync(MiiTargetKind kind, MiiAppearance baseAppearance,
        int generation, CancellationToken cancellationToken)
    {
        // Every selectable part gets its own real FFL thumbnail. This keeps
        // the catalogue honest: labels and colour swatches are only metadata,
        // never a replacement for the part being previewed.
        var galleries = new[]
        {
            (Gallery: HairGallery, Part: "HairStyle"),
            (Gallery: FavoriteColorGallery, Part: "FavoriteColor"),
            (Gallery: BeardColorGallery, Part: "BeardColor"),
            (Gallery: MouthColorGallery, Part: "MouthColor"),
            (Gallery: GlassesColorGallery, Part: "GlassesColor"),
            (Gallery: EyebrowColorGallery, Part: "EyebrowColor"),
            (Gallery: FaceGallery, Part: "FaceType"),
            (Gallery: HairColorGallery, Part: "HairColor"),
            (Gallery: EyeColorGallery, Part: "EyeColor"),
            (Gallery: FaceColorGallery, Part: "FaceColor"),
            (Gallery: EyeGallery, Part: "EyeType"),
            (Gallery: EyebrowGallery, Part: "EyebrowType"),
            (Gallery: NoseGallery, Part: "NoseType"),
            (Gallery: MouthGallery, Part: "MouthType"),
            (Gallery: BeardGallery, Part: "BeardType"),
            (Gallery: GlassesGallery, Part: "GlassesType"),
            (Gallery: MoleGallery, Part: "MoleType")
        };
        try
        {
            // Alternate rows so the colour choices are available before the full style set finishes.
            var choices = galleries.Where(g => IsActiveGallery(g.Gallery))
                .SelectMany(g => g.Gallery.Items.OfType<MiiChoice>()
                    .Select((choice, index) => (g.Part, Choice: choice, Row: Math.Abs(index / 4 - Math.Max(0, g.Gallery.SelectedIndex) / 4))))
                .OrderBy(x => x.Row).ToList();
            foreach (var (part, choice, _) in choices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = WithChoice(baseAppearance, part, choice.Id);
                var record = await BuildPreviewRecordAsync(kind, candidate, cancellationToken);
                var image = await _fflRenderer.RenderAsync(record, cancellationToken, resolution: 96);
                if (image is null) return;
                if (generation != _choiceRenderGeneration || cancellationToken.IsCancellationRequested) return;
                choice.Thumbnail = part is "HairStyle" or "HairColor" or "FavoriteColor" ? image : CropFace(image);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusChanged?.Invoke("Mii previews unavailable. " + ex.Message); }
    }

    private async Task<byte[]> BuildPreviewRecordAsync(MiiTargetKind kind, MiiAppearance appearance,
        CancellationToken cancellationToken)
    {
        var service = _service;
        var state = _state;
        var selected = SelectedMii;
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (service is not null && state is { CanExport: true } && selected is not null)
            {
                var previewState = service.UpdateAppearanceDraft(state, selected.Slot, appearance);
                return service.ExportRecord(previewState, selected.Slot);
            }
            return CreatePreviewRecord(kind, appearance);
        }, cancellationToken);
    }

    private static MiiAppearance WithChoice(MiiAppearance source, string part, int value)
    {
        var result = source.Clone();
        switch (part)
        {
            case "FaceType": result.FaceType = value; break;
            case "EyebrowColor": result.EyebrowColor = value; break;
            case "GlassesColor": result.GlassesColor = value; break;
            case "MouthColor": result.MouthColor = value; break;
            case "BeardColor": result.BeardColor = value; break;
            case "FavoriteColor": result.FavoriteColor = value; break;
            case "HairStyle": result.HairStyle = value; break;
            case "HairColor": result.HairColor = value; break;
            case "EyeColor": result.EyeColor = value; break;
            case "EyeType": result.EyeType = value; break;
            case "FaceColor": result.FaceColor = value; break;
            case "EyebrowType": result.EyebrowType = value; break;
            case "NoseType": result.NoseType = value; break;
            case "MouthType": result.MouthType = value; break;
            case "BeardType": result.BeardType = value; break;
            case "GlassesType": result.GlassesType = value; break;
            case "MoleType": result.MoleType = value; break;
        }
        return result;
    }

    private void UpdatePreview()
    {
        // Both frameworks raise Checked/SelectionChanged while InitializeComponent is still
        // materialising the editor. Do not read sibling controls until the full
        // visual tree exists; otherwise startup fails before the main window opens.
        if (!IsLoaded || SelectedMii is null || AvatarPreview is null || NameBox is null || MaleRadio is null || FemaleRadio is null ||
            HairGallery is null || HairColorGallery is null || EyeColorGallery is null || FavoriteColorGallery is null)
            return;
        var appearance = EditorAppearance();
        CommitEditorDraft(appearance);
        _thumbnailTimer.Stop();
        _thumbnailTimer.Start();
        RequestRealPreview(appearance);
    }

    private void RenderCurrentPreview()
    {
        if (!IsLoaded || SelectedMii is null || AvatarPreview is null || NameBox is null || MaleRadio is null || FemaleRadio is null ||
            HairGallery is null || HairColorGallery is null || EyeColorGallery is null || FavoriteColorGallery is null)
            return;
        var appearance = EditorAppearance();
        RequestRealPreview(appearance);
    }

    private void CommitEditorDraft(MiiAppearance appearance)
    {
        if (_suppressEditorEvents || _service is null || _state is not { CanExport: true } state ||
            SelectedMii is not { } selected)
        {
            return;
        }

        try
        {
            SetDraft(_service.UpdateAppearanceDraft(state, selected.Slot, appearance));
            if (_miiCards.FirstOrDefault(x => x.SlotIndex == selected.Slot) is { } card &&
                _state.Slots.FirstOrDefault(x => x.Slot == selected.Slot) is { } updatedSlot)
            {
                card.UpdateSlot(updatedSlot);
                _ = RenderMiiCardsAsync(_state, card);
            }
        }
        catch (Exception ex)
        {
            _invalidEdit = true;
            ApplyCapabilities();
            DraftStatus.Text = ex.Message;
            StatusChanged?.Invoke("Mii draft unchanged. " + ex.Message);
        }
    }

    private void RequestRealPreview(MiiAppearance appearance)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        var cts = _previewCts = new CancellationTokenSource();
        var generation = ++_previewGeneration;
        _ = RenderRealPreviewAsync(appearance, generation, cts.Token);
    }

    private async Task RenderRealPreviewAsync(MiiAppearance appearance, int generation,
        CancellationToken cancellationToken)
    {
        var kind = SelectedKind;
        var state = _state;
        var selected = SelectedMii;
        byte[] record;
        try
        {
            if (_service is not null && state is { CanExport: true })
            {
                if (selected is not null)
                {
                    var previewState = _service.UpdateAppearanceDraft(state, selected.Slot, appearance);
                    record = _service.ExportRecord(previewState, selected.Slot);
                }
                else
                {
                    var previewState = _service.AddBasicDraft(state, appearance);
                    record = _service.ExportRecord(previewState, previewState.Slots.Last().Slot);
                }
            }
            else
            {
                // A real preview should also work before a database exists.
                // The editor remains read-only in that state, but FFL can
                // still render a valid basic record for the selected platform.
                record = CreatePreviewRecord(kind, appearance);
            }
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("FFL preview unavailable: " + ex.Message);
            return;
        }

        try
        {
            await Task.Delay(120, cancellationToken);
            var image = await _fflRenderer.RenderAsync(record, cancellationToken);
            if (image is null || cancellationToken.IsCancellationRequested || generation != _previewGeneration)
            {
                if (!cancellationToken.IsCancellationRequested && generation == _previewGeneration)
                {
                    SetPreview(null);
                    StatusChanged?.Invoke(_fflRenderer.LastError ?? "Mii preview unavailable.");
                }
                return;
            }
            SetPreview(image);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("FFL preview unavailable: " + ex.Message);
        }
    }

    private static byte[] CreatePreviewRecord(MiiTargetKind kind, MiiAppearance appearance)
    {
        var name = string.IsNullOrWhiteSpace(appearance.Name) ? "Mii" : appearance.Name;
        if (kind == MiiTargetKind.Wii)
        {
            var format = new MiiFormatWii();
            var database = format.Insert(MiiFormatWii.CreateEmptyDatabase(), format.CreateBasicRecord(name));
            return format.ExportRecord(format.UpdateAppearance(database, 0, appearance), 0);
        }

        var switchFormat = new MiiFormatSwitch();
        var switchDatabase = switchFormat.Insert(MiiFormatSwitch.CreateEmptyDatabase(),
            switchFormat.CreateBasicRecord(name));
        return switchFormat.ExportRecord(switchFormat.UpdateAppearance(switchDatabase, 0, appearance), 0);
    }

    private static IReadOnlyList<MiiChoice> HairChoices(MiiTargetKind kind, bool female)
    {
        var max = kind == MiiTargetKind.Wii ? 72 : 132;
        var names = female
            ? new[] { "Bob", "Side sweep", "Parted", "Curls", "Long", "Ponytail" }
            : new[] { "Classic", "Side sweep", "Parted", "Short", "Curls", "Spiky" };
        return Enumerable.Range(0, max).Select(i => new MiiChoice(i,
            $"{names[i % names.Length]} {i / names.Length + 1}",
            new SolidColorBrush(Color.FromRgb(64, 46, 39)), names[i % names.Length][0].ToString())).ToArray();
    }

    private IEnumerable<ListBox> AllGalleries() =>
    [
        HairGallery, HairColorGallery, EyeColorGallery, FaceColorGallery, EyebrowColorGallery,
        MouthColorGallery, BeardColorGallery, GlassesColorGallery, FavoriteColorGallery,
        FaceGallery, EyeGallery, EyebrowGallery, NoseGallery, MouthGallery, BeardGallery,
        GlassesGallery, MoleGallery
    ];

    private static IReadOnlyList<MiiChoice> PartChoices(MiiTargetKind kind, string label, int count) =>
        Enumerable.Range(0, count).Select(i => new MiiChoice(i, $"{label} {i + 1}",
            new SolidColorBrush(PartPalette(i, label)), $"{i + 1:00}")).ToArray();

    private static IReadOnlyList<MiiChoice> ColourChoices(MiiTargetKind kind, int count, bool hair, bool skin = false)
    {
        var palette = skin
            ? new[] { "Porcelain", "Fair", "Peach", "Warm", "Tan", "Brown", "Deep", "Custom" }
            : hair
            ? new[] { "Black", "Brown", "Auburn", "Blonde", "White", "Gray", "Red", "Blue" }
            : new[] { "Brown", "Dark brown", "Blue", "Green", "Violet", "Black" };
        return Enumerable.Range(0, count).Select(i => new MiiChoice(i,
            i < palette.Length ? palette[i] : $"Colour {i + 1}",
            new SolidColorBrush(skin ? SkinPalette(i) : hair ? HairPalette(i) : EyePalette(i)), "")).ToArray();
    }

    private static Color PartPalette(int i, string label)
    {
        var palettes = new[]
        {
            Color.FromRgb(54, 84, 105), Color.FromRgb(91, 74, 126), Color.FromRgb(65, 128, 116),
            Color.FromRgb(133, 91, 68), Color.FromRgb(99, 111, 128), Color.FromRgb(128, 79, 101)
        };
        return palettes[(Math.Abs(i) + label.Length) % palettes.Length];
    }

    private static IReadOnlyList<MiiChoice> FavoriteChoices() =>
        new[] { "Blue", "Red", "Green", "Yellow", "Purple", "Orange", "Turquoise", "Pink", "Indigo", "Brown", "Lime", "Gray" }
            .Select((name, i) => new MiiChoice(i, name, new SolidColorBrush(FavoritePalette(i)), "")).ToArray();

    private static Color HairPalette(int i) => new[]
    {
        Color.FromRgb(40,29,24), Color.FromRgb(92,55,35), Color.FromRgb(173,111,57), Color.FromRgb(224,178,87),
        Color.FromRgb(220,220,220), Color.FromRgb(137,137,145), Color.FromRgb(194,69,62), Color.FromRgb(56,77,125)
    }[Math.Abs(i) % 8];

    private static Color EyePalette(int i) => new[]
    {
        Color.FromRgb(36,28,24), Color.FromRgb(73,48,32), Color.FromRgb(63,107,151),
        Color.FromRgb(74,133,82), Color.FromRgb(111,71,126), Color.FromRgb(45,45,52)
    }[Math.Abs(i) % 6];

    private static Color SkinPalette(int i) => new[]
    {
        Color.FromRgb(255, 229, 196), Color.FromRgb(248, 204, 163), Color.FromRgb(232, 174, 126),
        Color.FromRgb(198, 135, 92), Color.FromRgb(150, 91, 61), Color.FromRgb(103, 61, 46),
        Color.FromRgb(74, 45, 38), Color.FromRgb(224, 157, 116)
    }[Math.Abs(i) % 8];

    private static Color FavoritePalette(int i) => new[]
    {
        Color.FromRgb(77,145,205), Color.FromRgb(220,76,76), Color.FromRgb(92,175,105), Color.FromRgb(235,180,59),
        Color.FromRgb(157,102,194), Color.FromRgb(238,130,63), Color.FromRgb(47,166,164), Color.FromRgb(230,102,153),
        Color.FromRgb(92,107,192), Color.FromRgb(118,92,67), Color.FromRgb(101,172,87), Color.FromRgb(90,90,98)
    }[Math.Abs(i) % 12];

    private void BindMiiCards(MiiTargetState state)
    {
        _cardRenderCts?.Cancel();
        MiiQuery.Clear();
        MiiList.ItemsSource = null;
        _miiCards.Clear();
        foreach (var slot in state.Slots) _miiCards.Add(new MiiCard(slot));
        MiiList.ItemsSource = _miiCards;
    }

    private async Task RenderMiiCardsAsync(MiiTargetState state, MiiCard? priority = null)
    {
        if (_service is not { } service || !state.CanExport) return;
        _cardRenderCts?.Cancel();
        _cardRenderCts?.Dispose();
        var cts = _cardRenderCts = new CancellationTokenSource();
        var generation = ++_cardRenderGeneration;
        var cards = _miiCards.Where(c => priority is null || c == priority || c.Image is null)
            .OrderByDescending(c => c == priority).ToArray();
        var token = cts.Token;
        try
        {
            foreach (var card in cards)
            {
                token.ThrowIfCancellationRequested();
                var record = await Task.Run(() => service.ExportRecord(state, card.SlotIndex), token);
                var image = await _fflRenderer.RenderAsync(record, token, resolution: 112);
                if (image is not null && generation == _cardRenderGeneration && !cts.IsCancellationRequested)
                    card.Image = image;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusChanged?.Invoke("Mii thumbnails unavailable: " + ex.Message); }
    }

    private void SelectSlot(int slot)
    {
        if (_state is null) return;
        _suppressEditorEvents = true;
        try
        {
            BindMiiCards(_state);
            _selectedSlot = slot;
            MiiList.SelectedItem = _miiCards.FirstOrDefault(x => x.SlotIndex == slot);
        }
        finally { _suppressEditorEvents = false; }
        if (_service is not null && _state.Slots.Any(x => x.Slot == slot))
            LoadAppearance(_service.GetAppearance(_state, slot));
        ApplyCapabilities();
    }

    private void SelectLoadedSlot(MiiTargetState state, int? preferredSlot)
    {
        var slot = preferredSlot is { } preferred && state.Slots.Any(x => x.Slot == preferred)
            ? preferred
            : state.Slots.FirstOrDefault()?.Slot;
        _suppressEditorEvents = true;
        try
        {
            BindMiiCards(state);
            _selectedSlot = slot;
            MiiList.SelectedIndex = slot is { } value
                ? _miiCards.IndexOf(_miiCards.First(card => card.SlotIndex == value))
                : -1;
        }
        finally { _suppressEditorEvents = false; }
        if (slot is { } selectedSlot && _service is not null)
            LoadAppearance(_service.GetAppearance(state, selectedSlot));
        else
        {
            _suppressEditorEvents = true;
            NameBox.Clear();
            SetPreview(null);
            _suppressEditorEvents = false;
        }
        ApplyCapabilities();
    }

    private async Task<bool> RunExclusiveAsync(MiiOperationSnapshot snapshot, Func<Task> operation)
    {
        if (CanStartOperation?.Invoke() == false)
        {
            await TellAsync("Mii operation", "Wait until the current SESAME mutation has finished.");
            return false;
        }
        if (!_operationLock.TryBegin()) return false;
        Root.IsEnabled = false;
        try
        {
            StatusChanged?.Invoke("Mii operation on " + snapshot.HostId + " · " + snapshot.TargetPath);
            await operation();
            return true;
        }
        catch (MiiTransactionException ex)
        {
            var title = ex.Outcome == MiiTransactionOutcome.Indeterminate
                ? "Mii outcome indeterminate"
                : "Mii operation not committed";
            await TellAsync(title, ex.Message +
                (string.IsNullOrWhiteSpace(ex.BackupDirectory) ? "" : "\n\nBackup: " + ex.BackupDirectory));
        }
        catch (Exception ex)
        {
            await TellAsync("Mii operation", ex.Message);
        }
        finally
        {
            Root.IsEnabled = true;
            _operationLock.End();
            ApplyCapabilities();
        }
        return false;
    }

    private void ApplyCapabilities()
    {
        var valid = _state is { Capability: not MiiCapability.Unavailable };
        BackupBtn.IsEnabled = valid;
        DatabasePathBox.IsEnabled = IsShown(DatabasePathBox) && !IsWorking;
        ExportBtn.IsEnabled = valid && SelectedMii is not null;
        ExportDatabaseBtn.IsEnabled = valid;
        CreateBtn.IsEnabled = valid;
        DeleteBtn.IsEnabled = valid && SelectedMii is not null;
        var hasSelection = valid && SelectedMii is not null;
        PartPanels.IsEnabled = MaleRadio.IsEnabled = FemaleRadio.IsEnabled =
            RandomizeBtn.IsEnabled = NameBox.IsEnabled = hasSelection;
        ShowControl(AvatarPreview, hasSelection);
        var draft = _state?.IsDraft == true || _invalidEdit;
        TargetBox.IsEnabled = !draft;
        RefreshBtn.IsEnabled = !draft && _client?.IsConnected == true;
        DatabasePathBox.IsEnabled &= !draft;
        DuplicateBtn.IsEnabled = valid && SelectedMii is not null;
        UndoBtn.IsEnabled = _history.Count > 0;
        RedoBtn.IsEnabled = _history.CanRedo;
        MiiCount.Text = $"Miis   ·   {MiiList.Items.Count} of {_state?.Slots.Count ?? 0}";
        DraftStatus.Text = !valid ? IntegrityText.Text : draft ? "Unsaved draft · changes stay local" :
            "Ready · edits go to a local draft";
        ImportBtn.IsEnabled = valid;
        DiscardBtn.IsEnabled = draft;
        SaveBtn.IsEnabled = !_invalidEdit && _state is { IsDraft: true, Capability: not MiiCapability.Unavailable };
        RestoreBtn.IsEnabled = !draft && BackupBox.SelectedItem is MiiBackup;
    }

    private void ShowUnavailable(string text)
    {
        CapabilityText.Text = "Capability: Unavailable";
        IntegrityText.Text = text;
        PathText.Text = "";
        ApplyCapabilities();
    }
}
