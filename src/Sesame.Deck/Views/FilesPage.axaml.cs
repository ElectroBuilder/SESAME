using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Sesame.Models;
using Sesame.Services;

namespace Sesame.Deck.Views;

public partial class FilesPage : UserControl
{
    private string _cwd = "/home/deck";
    private readonly Stack<string> _back = new();
    private int _generation;
    private IReadOnlyList<RemoteItem> _items = [];
    private static DeckClient Client => DeckSession.Current.Client;
    public event Action<string>? PathChanged;
    public string CurrentPath => _cwd;
    public int ItemCount => _items.Count;
    public bool Working { get; private set; }
    public Func<bool>? CanStartOperation { get; set; }
    private List<RemoteItem> Selected => FileList.SelectedItems?.OfType<RemoteItem>().ToList() ?? [];

    public FilesPage()
    {
        InitializeComponent();
        DragDrop.SetAllowDrop(FileList, true);
        FileList.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = !Working && Client.IsConnected && e.Data.Contains(DataFormats.Files)
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        FileList.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            e.Handled = true;
            var files = e.Data.GetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            var folder = _cwd;
            if (files is { Count: > 0 })
                await RunAsync("Copying…", () => { foreach (var path in files) FileWorkspace.Upload(Client, path, folder); });
        });
        FileKind.ItemsSource = FileWorkspace.Filters;
        FileOrder.ItemsSource = FileWorkspace.Orders;
        FileKind.SelectedIndex = FileOrder.SelectedIndex = 0;
        FileKind.SelectionChanged += (_, _) => FilterFiles();
        FileOrder.SelectionChanged += (_, _) => FilterFiles();
        FileHidden.Click += (_, _) => FilterFiles();
        FileSearch.TextChanged += (_, _) => FilterFiles();
        FileList.SelectionChanged += (_, _) => FileStats();
        KeyDown += (_, e) =>
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.F)
            {
                FileSearch.Focus();
                FileSearch.SelectAll();
                e.Handled = true;
            }
        };
        FileStats();
    }

    public void OnConnected()
    {
        Clear();
        _cwd = Client.Home;
        Navigate(_cwd, false);
        FileDownload.Content = Client.IsLocal ? "Copy to…" : "Download";
        FileUpload.Content = Client.IsLocal ? "Copy here…" : "Upload…";
    }

    public void Clear()
    {
        ++_generation;
        _back.Clear();
        _items = [];
        FileList.ItemsSource = null;
        PathBox.Text = FileSearch.Text = "";
        FileStats();
    }

    private void FilterFiles()
    {
        FileList.ItemsSource = FileWorkspace.View(_items, FileSearch.Text, FileKind.SelectedIndex,
            FileOrder.SelectedIndex, FileHidden.IsChecked == true);
        FileStats();
    }

    public event Action<List<RemoteItem>>? ScriptsRequested;
    private void RunScripts_Click(object? sender, RoutedEventArgs e) => ScriptsRequested?.Invoke(Selected);

    private void FileStats()
    {
        var selection = Selected;
        FileSummary.Text = FileWorkspace.Summary(ItemCount, FileList.ItemCount, selection) +
            (selection.Count == 0 ? "   ·   Ctrl+F to find   ·   Copies keep both versions" : "");
        FileRun.IsVisible = selection.Any(ShellWindow.IsDeckScript);
        FileBack.IsEnabled = _back.Count > 0;
        FileOpen.IsEnabled = FileDownload.IsEnabled = selection.Count > 0;
        FileDelete.IsEnabled = selection.Count > 0 && !selection.Any(f => f.IsLink);
        FileRename.IsEnabled = selection.Count == 1;
    }

    public void OpenPath(string path) => Navigate(path);
    private void Refresh_Click(object? sender, RoutedEventArgs e) => Navigate(_cwd, false);
    private void FileHome_Click(object? sender, RoutedEventArgs e) => Navigate(Client.Home);
    private void Up_Click(object? sender, RoutedEventArgs e) => Navigate(DeckClient.Parent(_cwd));
    private void Back_Click(object? sender, RoutedEventArgs e)
    {
        if (_back.TryPop(out var previous)) Navigate(previous, false);
    }
    private void Go_Click(object? sender, RoutedEventArgs e) => Navigate(PathBox.Text);
    private void PathBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Navigate(PathBox.Text);
    }
    private void FileSearch_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) FileSearch.Text = "";
        if (e.Key == Key.Enter && FileList.ItemCount > 0)
        {
            FileList.SelectedIndex = 0;
            FileList.Focus();
            FileList.ScrollIntoView(0);
        }
    }

    private void FileList_KeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.F2: Rename_Click(sender, e); break;
            case Key.F5: Refresh_Click(sender, e); break;
            case Key.Back: Back_Click(sender, e); break;
            case Key.Delete: Delete_Click(sender, e); break;
            case Key.Enter: Open_Click(sender, e); break;
            case Key.N when e.KeyModifiers.HasFlag(KeyModifiers.Control): NewFolder_Click(sender, e); break;
            case Key.S when e.KeyModifiers.HasFlag(KeyModifiers.Control): Download_Click(sender, e); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Open_Double(object? sender, TappedEventArgs e) => Open_Click(sender, e);
    private async void Open_Click(object? sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not RemoteItem item) return;
        if (item.IsDirectory) { Navigate(item.FullPath); return; }
        if (!Client.IsLocal && item.Size > LocalOpen.OpenLimitBytes) { Download_Click(sender, e); return; }
        await RunAsync("Opening " + item.Name, () =>
        {
            if (Client.IsLocal) LocalOpen.OpenLocalPath(item.FullPath);
            else LocalOpen.DownloadAndOpen(Client, item);
        }, false);
    }

    private async void NewFolder_Click(object? sender, RoutedEventArgs e) => await EditName(null);
    private async void Rename_Click(object? sender, RoutedEventArgs e)
    {
        if (Selected.Count == 1) await EditName(Selected[0]);
    }

    private async Task EditName(RemoteItem? item)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || !Client.IsConnected) return;
        var dialog = new AskWindow(item == null ? "New folder" : "Rename", "Name in " + _cwd, item?.Name);
        if (!await dialog.ShowDialog<bool>(owner) || string.IsNullOrWhiteSpace(dialog.Value) || dialog.Value == item?.Name) return;
        var folder = _cwd;
        await RunAsync("Saving…", () =>
        {
            var path = FileWorkspace.Child(folder, dialog.Value);
            if (item == null) Client.CreateDirectory(path);
            else Client.RenameNew(item.FullPath, path);
        });
    }

    private async void Delete_Click(object? sender, RoutedEventArgs e)
    {
        var items = Selected;
        if (items.Count == 0 || items.Any(i => i.IsLink) || TopLevel.GetTopLevel(this) is not Window owner) return;
        var label = items.Count == 1 ? items[0].Name : $"{items.Count} items";
        if (!await ConfirmWindow.Ask(owner, "Delete", $"Permanently delete {label} from {_cwd}? Folder contents will also be deleted.")) return;
        await RunAsync("Deleting…", () =>
        {
            foreach (var item in items) Client.Delete(item);
        });
    }

    private async void FileUpload_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || !Client.IsConnected) return;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = "Copy to " + _cwd + " · Keep both on conflicts", AllowMultiple = true });
        if (files.Count == 0) return;
        var paths = files.Select(f => f.TryGetLocalPath()).ToList();
        var directory = _cwd;
        await RunAsync("Copying…", () =>
        {
            foreach (var path in paths)
                FileWorkspace.Upload(Client, path ?? throw new IOException("Choose a local file."), directory);
        });
    }

    private async void Download_Click(object? sender, RoutedEventArgs e)
    {
        var items = Selected;
        if (items.Count == 0 || TopLevel.GetTopLevel(this) is not Window owner) return;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            { Title = "Copy to · Keep both on conflicts" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not string destination) return;
        await RunAsync("Copying…", () =>
        {
            foreach (var item in items) FileWorkspace.CopyTo(Client, item, destination);
        }, Client.IsLocal && destination == _cwd, $"Copied {items.Count} items to {destination}");
    }

    private async Task RunAsync(string title, Action action, bool refresh = true, string? done = null)
    {
        if (Working || !Client.IsConnected) return;
        if (CanStartOperation?.Invoke() == false) { FileSummary.Text = "Wait for the current task to finish."; return; }
        Working = true;
        IsEnabled = false;
        FileSummary.Text = title;
        try
        {
            await Task.Run(action);
            if (refresh) Navigate(_cwd, false);
            else FileSummary.Text = done ?? "Opened.";
        }
        catch (Exception ex) { FileSummary.Text = ex.Message; }
        finally { Working = false; IsEnabled = true; }
    }

    private async void Navigate(string? target, bool push = true)
    {
        if (!Client.IsConnected) return;
        var path = FileWorkspace.Resolve(target, _cwd, Client.Home);
        var gen = ++_generation;
        PathChanged?.Invoke("Opening " + path + "…");
        try
        {
            var items = await Task.Run(() =>
            {
                if (Client.IsLocal && !Directory.Exists(path)) throw new DirectoryNotFoundException(path);
                return Client.List(path);
            });
            if (gen != _generation) return;
            if (path != _cwd)
            {
                if (push) _back.Push(_cwd);
                FileSearch.Text = "";
                FileKind.SelectedIndex = 0;
            }
            _cwd = path;
            PathBox.Text = path;
            _items = items;
            FilterFiles();
            PathChanged?.Invoke(path);
        }
        catch (Exception ex)
        {
            if (gen != _generation) return;
            PathBox.Text = _cwd;
            FileSummary.Text = ex.Message;
            PathChanged?.Invoke("Could not open folder.");
        }
    }
}
