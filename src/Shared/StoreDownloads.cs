using System.Diagnostics;
using System.IO;
using Sesame.Models;
using Sesame.Services;
#if WINDOWS
using System.Windows;

namespace Sesame;

public partial class StoreView
{
    private PackStore DownloadProvider => _store;
#else
using Avalonia.Interactivity;

namespace Sesame.Deck.Views;

public partial class StorePage
{
    private PackStore DownloadProvider => _provider;
#endif
    private readonly Dictionary<string, IReadOnlyList<string>> _installedFolders = new(StringComparer.OrdinalIgnoreCase);

    public void RefreshLocalState(IReadOnlyDictionary<string, IReadOnlyList<string>>? installedByTitleId = null)
    {
        if (installedByTitleId is not null)
        {
            _installedFolders.Clear();
            foreach (var (id, folders) in installedByTitleId)
                _installedFolders[id] = folders;
        }
        ApplyLocalState();
    }

    private void ApplyLocalState()
    {
        foreach (var hit in _hits)
        {
            if (hit.IsBusy || hit.IsQueued) continue;
            if (TargetResolver is not null)
                hit.TargetPath = TargetResolver(hit);
            _mods.Apply(hit);
        }

        var game = SelectedStoreGame;
        var titleId = game.TitleId;
        if (!string.IsNullOrEmpty(titleId) && _installedFolders.TryGetValue(titleId, out var folders))
            _mods.MarkInstalledFolders(_hits, titleId, folders);
        else if (game.IsAll)
        {
            foreach (var (id, found) in _installedFolders)
                _mods.MarkInstalledFolders(_hits, id, found);
        }
        ApplyViewFilter();
    }

    private CancellationTokenSource? _download;
    public bool Working => _download != null;
    public Func<bool>? CanStartDownload { get; set; }

    private static string InstallCaption(PackHit? hit) => hit switch
    {
        { IsQueued: true } => "Queued",
        { IsBusy: true } => "Working…",
        { IsInstalled: true } => "Reinstall…",
        { IsRomHack: true } => "Apply patch…",
        { IsDownloaded: true } => "Install…",
        _ => "Download & install"
    };

    private bool CanToggle(PackHit? hit) =>
        hit is { IsInstalled: true, IsBusy: false, IsQueued: false } &&
        ModLibrary.EffectiveOwnership(_mods.Find(hit)) == PackOwnershipKind.IsolatedDirectory;

    private void RefreshDownloads(PackHit? hit)
    {
        DownloadButton.Content = Working ? "Cancel" : hit?.IsDownloaded == true ? "Downloaded" : "Download";
        DownloadButton.IsEnabled = Working || hit is { CanDownload: true, IsDownloaded: false, IsQueued: false, IsBusy: false };
#if WINDOWS
        FileButton.Visibility = hit?.IsDownloaded == true ? Visibility.Visible : Visibility.Collapsed;
#else
        FileButton.IsVisible = hit?.IsDownloaded == true;
#endif
    }

    private void ShowFile_Click(object? sender, RoutedEventArgs e)
    {
        if (ResultList.SelectedItem is PackHit hit && hit.LocalFile is string file && File.Exists(file))
            Open(Path.GetDirectoryName(file)!);
    }

    private void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { HintText.Text = ex.Message; }
    }

    private async void Download_Click(object? sender, RoutedEventArgs e)
    {
        if (_download != null) { _download.Cancel(); return; }
        if (Working || ResultList.SelectedItem is not PackHit { IsBusy: false, IsQueued: false, IsDownloaded: false, CanDownload: true } hit) return;
        if (CanStartDownload?.Invoke() == false)
        {
            HintText.Text = "Wait for the current transfer to finish.";
            return;
        }
        var game = SelectedStoreGame.Clone();
        using var token = _download = new CancellationTokenSource();
        RefreshActions();
        try
        {
            hit.SetWork("Preparing download…", 0, true);
            IProgress<(double Percent, string Message, bool Unknown)> progress = new Progress<(double Percent, string Message, bool Unknown)>(value =>
            {
                if (_download != token || token.IsCancellationRequested) return;
                hit.SetWork(value.Message, value.Percent, value.Unknown);
                HintText.Text = value.Message;
            });
            var file = await DownloadProvider.DownloadAsync(hit, _mods.CacheDir(hit), token.Token,
                (pct, text, unknown) => progress.Report((pct, text, unknown)));
            _mods.RecordDownload(hit, file, game, game.TitleId);
            hit.SetDownloaded(file);
            ShowRows();
            HintText.Text = "Downloaded " + hit.Title;
        }
        catch (OperationCanceledException) { hit.ClearWork(); HintText.Text = "Download cancelled."; }
        catch (Exception ex) { hit.SetFailed(ex.Message); HintText.Text = ex.Message; }
        finally { _download = null; RefreshActions(); }
    }
}
