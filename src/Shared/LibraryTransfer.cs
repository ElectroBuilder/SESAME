using System.IO;
using Sesame.Services;
using Sesame.Services.GameOptimizer;
#if WINDOWS
using Microsoft.Win32;

namespace Sesame;

public partial class MainWindow
{
    private Task RefreshImportedAsync() => OptimizerPanel.RefreshAfterImportAsync();

    private async void PickGames()
    {
        var dialog = new OpenFileDialog { Title = "Add games to library", Multiselect = true };
        if (dialog.ShowDialog(this) == true) await ImportLibraryAsync(dialog.FileNames);
    }
#else
using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace Sesame.Deck.Views;

public partial class ShellWindow
{
    private Task RefreshImportedAsync() => ArtPanel.ScanLibraryAsync(false);

    private async void PickGames()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = "Add games to library", AllowMultiple = true });
        if (files.Count > 0) await ImportLibraryAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray());
    }

    private void LibraryDrag(object? sender, DragEventArgs e)
    {
        if (MainTabs.SelectedIndex is not (TabDash or TabOptimize)) return;
        e.DragEffects = !Mutating && e.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void LibraryDrop(object? sender, DragEventArgs e)
    {
        if (MainTabs.SelectedIndex is not (TabDash or TabOptimize) || Mutating) return;
        e.Handled = true;
        var paths = e.Data.GetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths is { Length: > 0 }) await ImportLibraryAsync(paths);
    }
#endif

    private async Task ImportLibraryAsync(string[] paths)
    {
        if (!_client.IsConnected || _busy || OtherWork || _drainingStoreQueue || _workOpen)
        {
            PackStatus = "Connect and wait for the current task before importing.";
            return;
        }
        var profile = _client.ActiveProfile;
        var root = LibraryPaths.Current.RomsRoot;
        _busy = true;
        try
        {
            ShowWork("Checking files", "Looking for games, disc files and matching covers…");
            var files = await Task.Run(() => LibraryImport.Plan(paths, root, local: _client.IsLocal));
            HideWork();
            if (files.Count == 0)
            {
                await PackMessage("Add to library", "No new games found outside the main library. Use Scan for files already in your ROM folder.");
                return;
            }
            var count = files.Count(f => f.IsGame);
            if (!await ConfirmPack("Add to library", $"Copy {count} game files and {files.Count - count} companion files to " +
                $"{root}/Inbox on {profile?.Name}?\n\nFolders stay together. Existing files are skipped. " +
                "SESAME scans the result before you choose what to sync to Steam.")) return;
            var transferred = 0;
            ShowWork("Adding to library", "Preparing transfer…");
            var progress = new Progress<string>(text => ShowWork("Adding to library", text));
            await Task.Run(() =>
            {
                for (var i = 0; i < files.Count; i++)
                {
                    if (_client.ActiveProfile != profile) throw new IOException("Session changed. Transfer stopped.");
                    var file = files[i];
                    ((IProgress<string>)progress).Report($"{i + 1} of {files.Count} · {Path.GetFileName(file.Source)}");
                    if (_client.Exists(file.Destination)) continue;
                    _client.ImportGameFile(file.Source, file.Destination);
                    transferred++;
                }
            });
            MainTabs.SelectedIndex = TabOptimize;
            ShowWork("Refreshing library", "Checking new titles…");
            await RefreshImportedAsync();
            PackStatus = $"Copied {transferred} files · {files.Count - transferred} already present.";
        }
        catch (Exception ex) { await PackMessage("Add to library", ex.Message); }
        finally { HideWork(); _busy = false; }
    }
}
