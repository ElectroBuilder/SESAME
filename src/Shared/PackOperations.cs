using System.IO;
using Sesame.Models;
using Sesame.Services;
using Sesame.Services.GameOptimizer;
#if WINDOWS
using System.Windows;
using Microsoft.Win32;

namespace Sesame;

public partial class MainWindow
{
    private bool OtherWork => StorePanel.Working || _miiPanel?.IsWorking == true;
    private string PackStatus { set => FooterText.Text = value; }
    private void PackUI(Action action) => Dispatcher.Invoke(action);
    private Task PackMessage(string title, string message)
    {
        MessageBox.Show(this, message, title);
        return Task.CompletedTask;
    }

    private Task<bool> ConfirmPack(string title, string message) =>
        Task.FromResult(MessageBox.Show(this, message, title, MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);

    private Task<string?> PickPatchAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose patch (no ROM)",
            Filter = "Patches|*.bps;*.ips;*.ups;*.zip|All files|*.*"
        };
        return Task.FromResult(dialog.ShowDialog(this) == true ? dialog.FileName : null);
    }
#else
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Sesame.Deck.Views;

public partial class ShellWindow
{
    private bool _busy;
    private bool OtherWork => FilesPanel.Working || StorePanel.Working || _miis?.IsWorking == true;
    private DeckClient _client => _session.Client;
    private GameLibrary _library => _session.Library;
    private AppCatalog _catalog => _session.Catalog;
    private readonly PackStore _store = new();
    private IReadOnlyList<GameEntry> Games => GamesPanel.Items;
    private string PackStatus { set => SetStatus(value); }
    private void PackUI(Action action) => Dispatcher.UIThread.Invoke(action);
    private Task PackMessage(string title, string message) => ConfirmWindow.Inform(this, title, message);
    private Task<bool> ConfirmPack(string title, string message) => ConfirmWindow.Ask(this, title, message);
    private Task ScanGamesLibraryAsync(bool overlay) => GamesPanel.ScanAsync(overlay);

    private async Task<string?> PickPatchAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose patch (no ROM)",
            FileTypeFilter = [new FilePickerFileType("Patches") { Patterns = ["*.bps", "*.ips", "*.ups", "*.zip"] }]
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }
#endif
    private readonly List<(PackHit Hit, StoreGame Game)> _storeQueue = new();
    private bool _drainingStoreQueue;

    // Report failure to the caller. A failed transfer must never commit a successful receipt.
    private async Task PackWorkAsync(string status, Action work)
    {
        if (_busy || OtherWork) throw new InvalidOperationException("Wait for the current task to finish.");
        _busy = true;
        PackStatus = status;
        try { await Task.Run(work); }
        finally { _busy = false; }
    }

    private async void EnqueueStoreInstall(PackHit hit)
    {
        if (hit.IsBusy || hit.IsQueued) return;
        if (!_client.IsConnected)
        {
            await PackMessage("Store", "Connect to the Steam Deck first.");
            return;
        }

        var game = StorePanel.SelectedStoreGame.Clone();
        var destination = PreviewPackPath(hit);
        var profile = _client.ActiveProfile;
        var action = hit.IsRomHack ? "Apply ROM patch" : hit.IsInstalled ? "Reinstall pack" : "Install pack";
        var detail = hit.IsRomHack
            ? PackStore.LegalHackNl + "\nThe original ROM is kept. The patch is applied to a separate copy."
            : hit.IsInstalled ? "This will replace the installed files owned by this pack."
            : "Existing files owned by other packs will be kept.";
        if (!await ConfirmPack(action, $"{game.Label}\n{hit.Title}\n{destination}\n\n{detail}\nContinue?")) return;
        if (!_client.IsConnected || _client.ActiveProfile != profile || hit.IsBusy || hit.IsQueued)
        {
            PackStatus = "Session or selection changed. Select the pack again.";
            return;
        }
        _storeQueue.Add((hit, game));
        RefreshStoreQueue();
        PackStatus = _storeQueue.Count == 1
            ? "Queued: " + hit.Title
            : "Queued: " + _storeQueue.Count + " mods";
        _ = DrainStoreQueueAsync();
    }

    private void RefreshStoreQueue()
    {
        for (var i = 0; i < _storeQueue.Count; i++)
            _storeQueue[i].Hit.SetQueued(i + 1);
    }

    private async Task DrainStoreQueueAsync()
    {
        if (_drainingStoreQueue) return;
        _drainingStoreQueue = true;
        try
        {
            while (_storeQueue.Count > 0)
            {
                while (_busy || OtherWork)
                    await Task.Delay(200);
                var (hit, game) = _storeQueue[0];
                _storeQueue.RemoveAt(0);
                RefreshStoreQueue();
                hit.SetWork("Preparing…", 0, true);
                StorePanel.RefreshActions();
                try { await InstallPackAsync(hit, game, scanAfter: _storeQueue.Count == 0); }
                catch (Exception ex)
                {
                    hit.SetFailed(ex.Message);
                    await PackMessage("Store", ex.Message);
                }
                finally
                {
                    if (hit.IsBusy || hit.IsQueued) hit.ClearWork();
                    StorePanel.RefreshActions();
                }
            }
        }
        finally
        {
            _drainingStoreQueue = false;
        }
    }

    private async Task InstallPackAsync(PackHit hit, StoreGame storeGame, bool scanAfter = true)
    {
        if (!_client.IsConnected)
        {
            await PackMessage("Store", "Connect to the Steam Deck first.");
            return;
        }

        var system = ResolveSystem(storeGame, hit);
        if (string.IsNullOrWhiteSpace(hit.Platform))
            hit.Platform = system;
        if (string.IsNullOrWhiteSpace(hit.OriginalGame))
            hit.OriginalGame = hit.GameName;

        if (hit.IsRomHack)
        {
            await InstallRomHackAsync(hit, storeGame, hit.LocalFile);
            return;
        }

        if (PackStore.IsCartRomSystem(system) && hit.Section is not ("Saves" or "Texture packs"))
        {
            await InstallCartPackAsync(hit, storeGame, system, scanAfter);
            return;
        }

        PackRoutePlan route;
        string dest;
        try
        {
            route = PlanPackRoute(hit, storeGame);
            if (route.State == PackActivationState.Unsupported)
                throw new InvalidOperationException(route.Message);
            dest = route.Destination;
        }
        catch (Exception ex)
        {
            hit.SetFailed(ex.Message);
            await PackMessage("Store", ex.Message);
            return;
        }

        var titleId = ResolveTitleId(storeGame, hit);
        var localDir = StorePanel.Mods.CacheDir(hit);
        var existing = StorePanel.Mods.Find(hit)?.LocalFile;

        try
        {
            await PackWorkAsync("Downloading pack…", () =>
            {
                void Report(double pct, string msg, bool unknown = false) =>
                    PackUI(() =>
                    {
                        hit.SetWork(msg, pct, unknown);
                        PackStatus = msg;
                    });

                try
                {
                    string file;
                    if (!string.IsNullOrWhiteSpace(existing) && File.Exists(existing) &&
                        new FileInfo(existing).Length > 0)
                    {
                        file = existing;
                        Report(12, "Using local file…");
                    }
                    else
                    {
                        file = _store.DownloadAsync(hit, localDir, default, (pct, msg, unk) =>
                            Report(Math.Min(70, pct * 0.7), msg, unk)).GetAwaiter().GetResult();
                        PackUI(() =>
                        {
                            StorePanel.Mods.RecordDownload(hit, file, storeGame, titleId);
                            hit.SetDownloaded(file);
                        });
                    }

                    Report(72, "Preparing…", true);
                    var install = PlanInstall(hit, file, route, system, titleId);
                    var jobs = install.Jobs;
                    if (jobs.Count == 0)
                        throw new InvalidOperationException("No files to install.");

                    var receipt = UploadPackJobs(hit, install, system,
                        (pct, msg) => Report(72 + pct * 0.28, msg));
                    var folder = jobs.Count == 1 ? jobs[0].FolderName : null;
                    PackUI(() =>
                    {
                        StorePanel.Mods.RecordInstall(hit, receipt.RemotePath, storeGame, titleId, file, folder,
                            install.Route.State, receipt.OwnershipKind, receipt.OwnedFiles);
                        if (install.Route.State == PackActivationState.Staged)
                            hit.SetStaged(receipt.RemotePath, "Staged (not active): " + install.Route.Message, file);
                        else hit.SetInstalled(receipt.RemotePath, file);
                        hit.TargetPath = receipt.RemotePath;
                    });
                }
                catch (Exception ex)
                {
                    PackUI(() => hit.SetFailed(ex.Message));
                    throw;
                }
            });
            PackStatus = hit.IsInstalled
                ? $"{hit.Kind} installed in {hit.RemotePath ?? dest}"
                : $"{hit.Kind} staged (not active) in {hit.RemotePath ?? dest}";
            if (scanAfter)
                await ScanGamesLibraryAsync(overlay: false);
        }
        catch (Exception ex)
        {
            await PackMessage("Store", ex.Message);
        }
    }

    private async Task InstallCartPackAsync(PackHit hit, StoreGame storeGame, string system, bool scanAfter)
    {
        var localDir = StorePanel.Mods.CacheDir(hit);
        var existing = StorePanel.Mods.Find(hit)?.LocalFile;
        try
        {
            var file = "";
            await PackWorkAsync("Downloading pack…", () =>
            {
                void Report(double pct, string msg, bool unknown = false) =>
                    PackUI(() =>
                    {
                        hit.SetWork(msg, pct, unknown);
                        PackStatus = msg;
                    });

                if (!string.IsNullOrWhiteSpace(existing) && File.Exists(existing) &&
                    new FileInfo(existing).Length > 0)
                {
                    file = existing;
                    Report(20, "Using local file…");
                    return;
                }

                file = _store.DownloadAsync(hit, localDir, default, (pct, msg, unk) =>
                    Report(Math.Min(70, pct * 0.7), msg, unk)).GetAwaiter().GetResult();
                PackUI(() =>
                {
                    StorePanel.Mods.RecordDownload(hit, file, storeGame, null);
                    hit.SetDownloaded(file);
                });
            });
            if (string.IsNullOrEmpty(file) || !File.Exists(file))
                throw new InvalidOperationException("Download failed.");

            if (PackStore.FindPatchFile(file) is not null)
            {
                if (!hit.IsRomHack)
                {
                    if (!await ConfirmPack("ROM hack", PackStore.LegalHackNl + Environment.NewLine + Environment.NewLine +
                        "This is a ROM patch (.bps/.ips/.ups). The original stays; a copy is made with the patch applied."))
                    {
                        hit.ClearWork();
                        return;
                    }
                    hit.Kind = "ROM-hack";
                    var roms = _catalog.RomFolderFor(system);
                    if (!string.IsNullOrEmpty(roms))
                        hit.TargetPath = roms;
                }
                await InstallRomHackAsync(hit, storeGame, file);
                return;
            }

            PackRoutePlan route;
            string dest;
            try
            {
                route = PlanPackRoute(hit, storeGame);
                if (route.State == PackActivationState.Unsupported)
                    throw new InvalidOperationException(route.Message);
                dest = route.Destination;
            }
            catch (Exception ex)
            {
                hit.SetFailed(ex.Message);
                await PackMessage("Store", ex.Message);
                return;
            }

            await PackWorkAsync("Installing pack…", () =>
            {
                void Report(double pct, string msg, bool unknown = false) =>
                    PackUI(() =>
                    {
                        hit.SetWork(msg, pct, unknown);
                        PackStatus = msg;
                    });

                Report(72, "Preparing…", true);
                var install = PlanInstall(hit, file, route, system, null);
                var jobs = install.Jobs;
                if (jobs.Count == 0)
                    throw new InvalidOperationException("No files to install.");
                var receipt = UploadPackJobs(hit, install, system,
                    (pct, msg) => Report(72 + pct * 0.28, msg));
                PackUI(() =>
                {
                    StorePanel.Mods.RecordInstall(hit, receipt.RemotePath, storeGame, null, file, null,
                        install.Route.State, receipt.OwnershipKind, receipt.OwnedFiles);
                    if (install.Route.State == PackActivationState.Staged)
                        hit.SetStaged(receipt.RemotePath, "Staged (not active): " + install.Route.Message, file);
                    else hit.SetInstalled(receipt.RemotePath, file);
                    hit.TargetPath = receipt.RemotePath;
                });
            });
            PackStatus = hit.IsInstalled
                ? $"{hit.Kind} installed in {hit.RemotePath ?? dest}"
                : $"{hit.Kind} staged (not active) in {hit.RemotePath ?? dest}";
            if (scanAfter)
                await ScanGamesLibraryAsync(overlay: false);
        }
        catch (Exception ex)
        {
            hit.SetFailed(ex.Message);
            await PackMessage("Store", ex.Message);
        }
    }

    private async Task TogglePackAsync(PackHit hit, bool enabled)
    {
        if (!_client.IsConnected)
        {
            await PackMessage("Store", "Connect to the Steam Deck first.");
            return;
        }
        if (hit.IsBusy || hit.IsQueued)
        {
            await PackMessage("Store", "This mod is queued or currently installing.");
            return;
        }

        var record = StorePanel.Mods.Find(hit);
        var ownership = ModLibrary.EffectiveOwnership(record);
        if (ownership != PackOwnershipKind.IsolatedDirectory)
        {
            await PackMessage("Store", "This pack cannot be toggled safely because it installs files in a shared emulator folder.");
            return;
        }

        try
        {
            EnsureIsolatedOwnershipExclusive(record!, NormalizeRemote(hit.RemotePath ?? record!.RemotePath ?? ""));
            string? next = null;
            await PackWorkAsync(enabled ? "Enabling…" : "Disabling…", () =>
            {
                var current = ResolveInstalledModPath(hit)
                              ?? throw new InvalidOperationException("No installed folder found.");
                var leaf = Path.GetFileName(current.TrimEnd('/'));
                var newName = enabled
                    ? SwitchModFolders.EnabledName(leaf)
                    : SwitchModFolders.DisabledName(leaf);
                next = SwitchModFolders.Sibling(current, newName);
                if (!string.Equals(current, next, StringComparison.OrdinalIgnoreCase))
                {
                    if (_client.Exists(next))
                        throw new InvalidOperationException("Target folder already exists: " + newName);
                    _client.Rename(current, next);
                }
            });
            if (string.IsNullOrWhiteSpace(next)) return;
            StorePanel.Mods.RecordToggle(hit, next, enabled);
            hit.SetEnabled(enabled);
            hit.SetInstalled(next, hit.LocalFile);
            PackStatus = enabled
                ? hit.Title + " enabled"
                : hit.Title + " disabled";
        }
        catch (Exception ex)
        {
            await PackMessage("Store", ex.Message);
        }
    }

    private async Task DeletePackAsync(PackHit hit)
    {
        if (hit.IsBusy)
        {
            await PackMessage("Store", "Wait until the install finishes before deleting this mod.");
            return;
        }

        if (hit.IsQueued)
        {
            _storeQueue.RemoveAll(job => ReferenceEquals(job.Hit, hit));
            hit.ClearWork();
            RefreshStoreQueue();
        }

        var record = StorePanel.Mods.Find(hit);
        var remote = hit.IsInstalled || record?.HasInstall == true;
        var ownership = ModLibrary.EffectiveOwnership(record);
        if (remote && ownership == PackOwnershipKind.Unknown)
        {
            await PackMessage("Delete mod", "SESAME cannot prove which remote files belong only to this pack. Nothing was deleted. " +
                "Remove it manually after checking the emulator folder.");
            return;
        }
        var question = remote
            ? $"Delete '{hit.Title}' from the Deck and from the library?"
            : $"Delete the local download of '{hit.Title}'?";
        if (!await ConfirmPack("Delete mod", question))
            return;

        try
        {
            if (remote)
            {
                if (!_client.IsConnected)
                {
                    await PackMessage("Store", "Connect to the Steam Deck first to delete the installed folder.");
                    return;
                }

                await PackWorkAsync("Deleting mod…", () =>
                {
                    if (ownership == PackOwnershipKind.IsolatedDirectory)
                    {
                        DeleteIsolatedDirectory(record ??
                            throw new InvalidOperationException("The pack ownership record is missing."), hit);
                        return;
                    }

                    DeleteExactlyOwnedFiles(record ??
                        throw new InvalidOperationException("The pack ownership record is missing."));
                });
            }

            StorePanel.Mods.DeleteLocalFiles(hit);
            StorePanel.Mods.Remove(hit);
            hit.ClearLocal();
            PackStatus = hit.Title + " deleted";
            if (remote)
                await ScanGamesLibraryAsync(overlay: false);
        }
        catch (Exception ex)
        {
            await PackMessage("Store", ex.Message);
        }
    }

    private string? ResolveInstalledModPath(PackHit hit)
    {
        var path = hit.RemotePath;
        if (string.IsNullOrWhiteSpace(path)) return null;
        var leaf = Path.GetFileName(path.TrimEnd('/').Replace('\\', '/'));
        if (!LooksLikeProgramId(leaf))
            return _client.Exists(path) ? path : null;

        var rec = StorePanel.Mods.Find(hit);
        var folder = !string.IsNullOrWhiteSpace(rec?.ModFolderName)
            ? rec!.ModFolderName
            : SwitchModLayout.FolderName(hit.Title);
        var enabled = DeckClient.Combine(path, SwitchModFolders.EnabledName(folder));
        var disabled = DeckClient.Combine(path, SwitchModFolders.DisabledName(folder));
        if (_client.Exists(enabled)) return enabled;
        if (_client.Exists(disabled)) return disabled;
        return null;
    }

    private static bool LooksLikeProgramId(string name) =>
        SwitchModLayout.ValidProgramId(name);

    private readonly record struct PackInstallJob(string LocalPath, string RemoteDir, bool IsDirectory, string? FolderName);
    private sealed record PackInstallPlan(PackRoutePlan Route, List<PackInstallJob> Jobs);
    private sealed record PackUploadReceipt(string RemotePath, PackOwnershipKind OwnershipKind,
        IReadOnlyList<string> OwnedFiles);

    private PackInstallPlan PlanInstall(PackHit hit, string file, PackRoutePlan route, string system, string? titleId)
    {
        if (SwitchModLayout.IsSwitch(system) && hit.Section != "Saves")
        {
            if (titleId == null || !SwitchModLayout.ValidProgramId(titleId))
                throw new InvalidOperationException(
                    "Switch mods must live in load/<Title ID>/<modname>. Pick a Switch game with a Title ID.");
            var jobs = SwitchModLayout.Prepare(file, titleId, hit.Title)
                .Select(job => new PackInstallJob(
                    job.LocalFolder,
                    DeckClient.Combine(route.Destination, job.FolderName),
                    true,
                    job.FolderName))
                .ToList();
            return new PackInstallPlan(route, jobs);
        }

        var prepared = PackStore.PrepareUploadFolder(file, unwrapSingleRoot: hit.Section == "Saves");
        if (DiscPackRouting.IsDiscSystem(system))
            route = DiscPackRouting.ValidatePreparedLayout(route, prepared, hit.Title);
        prepared = route.PreparedPayload ?? prepared;
        var destRoot = route.Destination;
        if (Directory.Exists(prepared))
            return new PackInstallPlan(route, [new PackInstallJob(prepared, destRoot, true, null)]);
        return new PackInstallPlan(route, [new PackInstallJob(prepared, destRoot, false, null)]);
    }

    private void DeleteIsolatedDirectory(ModRecord record, PackHit hit)
    {
        var path = NormalizeRemote(ResolveInstalledModPath(hit) ?? "");
        if (path.Length == 0 || path == "/")
            throw new InvalidOperationException("The isolated pack directory is unsafe; nothing was deleted.");
        EnsureIsolatedOwnershipExclusive(record, path);
        _client.DeletePath(path);
    }

    private void EnsureIsolatedOwnershipExclusive(ModRecord record, string path)
    {
        if (path.Length == 0 || path == "/")
            throw new InvalidOperationException("The isolated pack directory is unsafe.");
        foreach (var other in StorePanel.Mods.Items.Where(other => !ReferenceEquals(other, record)))
        {
            var ownership = ModLibrary.EffectiveOwnership(other);
            if (ownership == PackOwnershipKind.IsolatedDirectory && !string.IsNullOrWhiteSpace(other.RemotePath))
            {
                var otherRoot = NormalizeRemote(other.RemotePath!);
                if (IsSameOrNested(path, otherRoot) || IsSameOrNested(otherRoot, path))
                    throw new InvalidOperationException("Another pack overlaps this directory; nothing was deleted.");
            }
            if (ownership == PackOwnershipKind.ExactFiles &&
                (other.OwnedRemoteFiles ?? []).Select(NormalizeRemote).Any(file => IsSameOrNested(file, path)))
                throw new InvalidOperationException("Another pack owns files in this directory; nothing was deleted.");
        }
    }

    private void DeleteExactlyOwnedFiles(ModRecord record)
    {
        var files = (record.OwnedRemoteFiles ?? []).Select(NormalizeRemote)
            .Where(path => path.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (files.Count == 0)
            throw new InvalidOperationException("No exact remote file manifest is available; nothing was deleted.");
        var root = NormalizeRemote(record.RemotePath ?? "");
        if (root.Length == 0 || root == "/")
            throw new InvalidOperationException("The recorded ownership root is unsafe; nothing was deleted.");
        if (files.Any(path => path == "/" || !path.StartsWith('/') ||
                              (!path.Equals(root, StringComparison.Ordinal) && !IsSameOrNested(path, root))))
            throw new InvalidOperationException("The remote file manifest escapes its ownership root; nothing was deleted.");

        var shared = StorePanel.Mods.Items.Where(other => !ReferenceEquals(other, record))
            .Where(other => ModLibrary.EffectiveOwnership(other) == PackOwnershipKind.ExactFiles)
            .SelectMany(other => other.OwnedRemoteFiles ?? [])
            .Select(NormalizeRemote).ToHashSet(StringComparer.Ordinal);
        if (files.Any(shared.Contains))
            throw new InvalidOperationException("Another pack also claims one of these files; nothing was deleted.");

        foreach (var path in files.OrderByDescending(path => path.Length))
            _client.DeletePath(path, directory: false);
    }

    private PackUploadReceipt UploadPackJobs(PackHit hit, PackInstallPlan install, string system,
        Action<double, string> progress)
    {
        foreach (var job in install.Jobs)
            ValidateRemoteInstallRoot(job.RemoteDir);
        var isolated = hit.Section != "Saves" && install.Jobs.Count == 1 &&
                       (SwitchModLayout.IsSwitch(system) || install.Route.State == PackActivationState.Staged ||
                        (StoreGame.FoldSystem(system) is "wii" or "gc" &&
                         install.Route.State == PackActivationState.Active &&
                         install.Route.Capability == DiscPackCapability.Mod));
        if (isolated)
        {
            var job = install.Jobs[0];
            PrepareIsolatedDestination(hit, job.RemoteDir);
            _client.EnsureDirectory(job.RemoteDir);
            if (job.IsDirectory)
                _client.UploadContents(job.LocalPath, job.RemoteDir, progress);
            else
                _client.UploadFile(job.LocalPath, job.RemoteDir, msg => progress(90, msg));
            return new PackUploadReceipt(job.RemoteDir, PackOwnershipKind.IsolatedDirectory, []);
        }

        var uploads = PackOwnershipPlanner.Build(install.Jobs
            .Select(job => new PackPayloadSource(job.LocalPath, job.RemoteDir, job.IsDirectory)).ToList());
        if (uploads.Count == 0)
            throw new InvalidOperationException("The pack contains no files to install.");

        var current = StorePanel.Mods.Find(hit);
        var currentOwned = ModLibrary.EffectiveOwnership(current) == PackOwnershipKind.ExactFiles
            ? (current!.OwnedRemoteFiles ?? []).Select(NormalizeRemote).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var otherOwned = StorePanel.Mods.Items
            .Where(record => !ReferenceEquals(record, current) &&
                             ModLibrary.EffectiveOwnership(record) == PackOwnershipKind.ExactFiles)
            .SelectMany(record => record.OwnedRemoteFiles ?? [])
            .Select(NormalizeRemote)
            .ToHashSet(StringComparer.Ordinal);
        var otherIsolatedRoots = StorePanel.Mods.Items
            .Where(record => !ReferenceEquals(record, current) &&
                             ModLibrary.EffectiveOwnership(record) == PackOwnershipKind.IsolatedDirectory &&
                             !string.IsNullOrWhiteSpace(record.RemotePath))
            .Select(record => NormalizeRemote(record.RemotePath!))
            .ToList();
        var newlyCreated = new List<string>();
        try
        {
            for (var i = 0; i < uploads.Count; i++)
            {
                var upload = uploads[i];
                if (otherOwned.Contains(upload.RemotePath))
                    throw new IOException("Another SESAME pack owns this target file: " + upload.RemotePath);
                if (otherIsolatedRoots.Any(root => IsSameOrNested(upload.RemotePath, root)))
                    throw new IOException("Another SESAME pack owns the target directory: " + upload.RemotePath);
                _client.EnsureDirectory(upload.RemoteDir);
                progress(i * 100.0 / uploads.Count, "Installing " + upload.RemoteName);
                if (currentOwned.Contains(upload.RemotePath))
                    _client.UploadFile(upload.LocalPath, upload.RemoteDir, null, upload.RemoteName);
                else
                {
                    _client.UploadFileNew(upload.LocalPath, upload.RemoteDir, null, upload.RemoteName);
                    newlyCreated.Add(upload.RemotePath);
                }
            }
        }
        catch
        {
            foreach (var path in newlyCreated.AsEnumerable().Reverse())
            {
                try { _client.DeletePath(path, directory: false); } catch { /* best-effort rollback */ }
            }
            throw;
        }

        currentOwned.UnionWith(uploads.Select(upload => upload.RemotePath));
        progress(100, "Installed");
        return new PackUploadReceipt(install.Route.Destination, PackOwnershipKind.ExactFiles,
            currentOwned.OrderBy(path => path, StringComparer.Ordinal).ToList());
    }

    private void PrepareIsolatedDestination(PackHit hit, string destination)
    {
        var normalized = NormalizeRemote(destination);
        var current = StorePanel.Mods.Find(hit);
        var ownsCurrent = current is not null &&
                          ModLibrary.EffectiveOwnership(current) == PackOwnershipKind.IsolatedDirectory &&
                          NormalizeRemote(current.RemotePath ?? "") == normalized;
        foreach (var record in StorePanel.Mods.Items.Where(record => !ReferenceEquals(record, current)))
        {
            var ownership = ModLibrary.EffectiveOwnership(record);
            if (ownership == PackOwnershipKind.IsolatedDirectory && !string.IsNullOrWhiteSpace(record.RemotePath))
            {
                var other = NormalizeRemote(record.RemotePath);
                if (IsSameOrNested(normalized, other) || IsSameOrNested(other, normalized))
                    throw new IOException("Another SESAME pack owns this destination: " + destination);
            }
            if (ownership == PackOwnershipKind.ExactFiles &&
                (record.OwnedRemoteFiles ?? []).Select(NormalizeRemote)
                .Any(path => IsSameOrNested(path, normalized)))
                throw new IOException("Another SESAME pack owns files inside this destination: " + destination);
        }

        if (!_client.Exists(destination)) return;
        if (!ownsCurrent)
            throw new IOException("The destination already exists and ownership cannot be proven: " + destination);
        _client.DeletePath(destination);
    }

    private static bool IsSameOrNested(string candidate, string root) =>
        candidate.Equals(root, StringComparison.Ordinal) ||
        candidate.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal);

    private static void ValidateRemoteInstallRoot(string path)
    {
        var normalized = NormalizeRemote(path);
        if (normalized.Length == 0 || normalized == "/" || !normalized.StartsWith('/') ||
            normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(part => part == ".."))
            throw new InvalidOperationException("The configured emulator destination is not a safe absolute path: " + path);
    }

    private static string NormalizeRemote(string path) =>
        (path ?? "").Trim().Replace('\\', '/').TrimEnd('/');

    private string? PreviewPackPath(PackHit hit)
    {
        try
        {
            var storeGame = StorePanel.SelectedStoreGame;
            var route = PlanPackRoute(hit, storeGame);
            if (route.State == PackActivationState.Unsupported) return null;
            var dest = route.Destination;
            var system = ResolveSystem(storeGame, hit);
            if (string.IsNullOrEmpty(system))
                system = MatchLibraryGame(storeGame, hit)?.System ?? "";
            if (hit.IsRomHack)
                return dest;
            if (SwitchModLayout.IsSwitch(system) && hit.Section != "Saves")
                return DeckClient.Combine(dest, SwitchModLayout.FolderName(hit.Title));
            return dest;
        }
        catch
        {
            return null;
        }
    }

    private async Task InstallRomHackAsync(PackHit hit, StoreGame storeGame, string? existingPatch = null)
    {
        var temp = StorePanel.Mods.CacheDir(hit);
        try
        {
            if (string.IsNullOrWhiteSpace(hit.Platform))
                hit.Platform = ResolveSystem(storeGame, hit);
            if (string.IsNullOrWhiteSpace(hit.OriginalGame))
                hit.OriginalGame = hit.GameName;
            if (string.IsNullOrWhiteSpace(hit.RequiredRomName))
                hit.RequiredRomName = hit.OriginalGame;
            hit.Kind = "ROM-hack";
            var roms = _catalog.RomFolderFor(hit.Platform);
            if (!string.IsNullOrEmpty(roms))
                hit.TargetPath = roms;

            string? patch = existingPatch;
            if (!string.IsNullOrWhiteSpace(patch) && File.Exists(patch))
            {
                // al gedownload
            }
            else
            try
            {
                await PackWorkAsync("Downloading patch…", () =>
                {
                    patch = _store.DownloadAsync(hit, temp, default, (pct, msg, unk) =>
                        PackUI(() =>
                        {
                            hit.SetWork(msg, pct, unk);
                            PackStatus = msg;
                        })).GetAwaiter().GetResult();
                });
            }
            catch (Exception ex)
            {
                if (!await ConfirmPack("ROM hack", ex.Message + Environment.NewLine + Environment.NewLine +
                    "Do you want to pick a downloaded patch yourself (.bps/.ips/.ups or zip)?")) return;
                patch = await PickPatchAsync();
            }

            if (string.IsNullOrEmpty(patch)) return;
            var lib = MatchLibraryGame(storeGame, hit);
            await PackWorkAsync("Installing ROM hack…", () =>
            {
                var installer = new RomHackInstaller();
                var remote = lib is not null && !string.IsNullOrWhiteSpace(lib.RomPath)
                    ? installer.InstallFromGame(lib, patch, _client,
                        msg => PackUI(() =>
                        {
                            hit.SetWork(msg, 90, true);
                            PackStatus = msg;
                        }))
                    : installer.Install(hit, patch, _client, _catalog,
                        msg => PackUI(() =>
                        {
                            hit.SetWork(msg, 90, true);
                            PackStatus = msg;
                        }));
                PackUI(() =>
                {
                    StorePanel.Mods.RecordInstall(hit, remote, storeGame, null, patch, null,
                        PackActivationState.Active, PackOwnershipKind.ExactFiles, [remote]);
                    hit.SetInstalled(remote, patch);
                    hit.TargetPath = remote;
                    PackStatus = "ROM hack placed as " + Path.GetFileName(remote);
                });
            });
            await ScanGamesLibraryAsync(overlay: false);
        }
        catch (Exception ex)
        {
            hit.SetFailed(ex.Message);
            await PackMessage("ROM hack", ex.Message);
        }
    }

    private PackRoutePlan PlanPackRoute(PackHit hit, StoreGame storeGame)
    {
        var game = MatchLibraryGame(storeGame, hit);
        var system = ResolveSystem(storeGame, hit);
        if (!hit.IsRomHack && DiscPackRouting.IsDiscSystem(system))
        {
            var gameId = DiscPackRouting.ResolveGameId(system, game, storeGame, hit, _catalog);
            hit.GameId = gameId;
            return DiscPackRouting.Plan(hit, system, gameId);
        }
        return new PackRoutePlan(StoreGame.FoldSystem(system), LegacyPackDestination(hit, storeGame),
            PackActivationState.Active, "Pack will be installed in an active emulator path.");
    }

    private string LegacyPackDestination(PackHit hit, StoreGame storeGame)
    {
        var game = MatchLibraryGame(storeGame, hit);
        var system = ResolveSystem(storeGame, hit);
        var titleId = ResolveTitleId(storeGame, hit);
        var name = !string.IsNullOrWhiteSpace(hit.GameName) ? hit.GameName
            : !string.IsNullOrWhiteSpace(storeGame.Name) && !storeGame.IsAll ? storeGame.Name
            : game?.DisplayName ?? "";

        if (hit.IsRomHack)
        {
            var roms = _catalog.RomFolderFor(system);
            if (!string.IsNullOrEmpty(roms))
                return roms;
        }

        if (hit.Section == "Saves")
        {
            var path = game?.SavePath ?? GameLibrary.SavePathFor(system, titleId, _library.Eden.Primary, _catalog);
            return path ?? throw new InvalidOperationException(
                "No save folder known. Connect to the Deck and pick a game with a Title ID or RetroArch path.");
        }

        if (hit.Section == "Texture packs" || PackStore.IsCartRomSystem(system))
        {
            var path = game?.TexturePath ?? GameLibrary.TexturePathFor(name, system, titleId, _catalog);
            if (!string.IsNullOrEmpty(path))
                return path;
            var key = PackStore.FoldRomFolderKey(system);
            if (_catalog.TextureRoots.TryGetValue(key, out var root) && !string.IsNullOrEmpty(root))
                return AppCatalog.RelocateKnownPath(root);
            if (PackStore.IsCartRomSystem(system))
                throw new InvalidOperationException(
                    "No mod folder known for " + system +
                    ". ROM patches (.bps/.ips/.ups) are written as a new ROM in the ROM folder.");
            throw new InvalidOperationException("No texture folder known for this game.");
        }

        if (SwitchModLayout.IsSwitch(system) && !string.IsNullOrEmpty(titleId))
            return DeckClient.Combine(_catalog.EdenMods, titleId);
        if (!string.IsNullOrEmpty(game?.ModPath) &&
            (string.IsNullOrEmpty(titleId) ||
             game.ModPath.EndsWith(titleId, StringComparison.OrdinalIgnoreCase)))
            return game.ModPath;
        if (SwitchModLayout.IsSwitch(system) && !string.IsNullOrEmpty(titleId))
            return DeckClient.Combine(_catalog.EdenMods, titleId);
        throw new InvalidOperationException(
            SwitchModLayout.IsSwitch(system)
                ? "No mod folder known. In the Store pick a Switch game with a Program ID."
                : "No mod folder known for " + (string.IsNullOrWhiteSpace(system) ? "this game" : system) + ".");
    }

    private string? ResolveTitleId(StoreGame storeGame, PackHit hit)
    {
        var system = ResolveSystem(storeGame, hit);
        if (!SwitchModLayout.IsSwitch(system))
            return null;

        var lib = MatchLibraryGame(storeGame, hit);
        if (lib != null && SwitchModLayout.ValidProgramId(lib.TitleId))
            return lib.TitleId;
        if (!storeGame.IsAll && SwitchModLayout.IsSwitch(storeGame.System) &&
            SwitchModLayout.ValidProgramId(storeGame.TitleId))
            return storeGame.TitleId;
        var catalog = _catalog.StoreGames.FirstOrDefault(g =>
            SwitchModLayout.ValidProgramId(g.TitleId) &&
            (g.SameIdentity(storeGame) || (!storeGame.IsAll && g.MatchesTitle(storeGame.Name))));
        return catalog?.TitleId;
    }

    private string ResolveSystem(StoreGame storeGame, PackHit hit) =>
        PackStore.ResolveSystem(hit, _catalog, storeGame);

    private GameEntry? MatchLibraryGame(StoreGame storeGame, PackHit hit)
    {
        var games = Games.ToList();
        if (!storeGame.IsAll)
        {
            var exact = games.FirstOrDefault(g => g.Identity.SameIdentity(storeGame));
            if (exact is not null) return exact;
        }

        var matches = new List<GameEntry>();
        if (hit.SourceGameId is int gid)
        {
            var catalog = _catalog.StoreGames.FirstOrDefault(g => g.GameBananaIds.Contains(gid));
            if (catalog is not null)
            {
                matches.AddRange(games.Where(g =>
                    catalog.MatchesTitle(StoreGame.StripVariant(g.DisplayName)) &&
                    catalog.MatchesSystem(g.System)));
            }
        }

        if (matches.Count == 0 && !string.IsNullOrWhiteSpace(hit.GameName))
        {
            matches.AddRange(games.Where(g =>
                g.Identity.MatchesTitle(hit.GameName) &&
                (string.IsNullOrWhiteSpace(hit.Platform) ||
                 string.Equals(g.System, hit.Platform, StringComparison.OrdinalIgnoreCase) ||
                 StoreGame.FoldSystem(g.System) == StoreGame.FoldSystem(hit.Platform))));
        }

        if (matches.Count == 0 && !storeGame.IsAll)
        {
            if (!string.IsNullOrEmpty(storeGame.TitleId))
            {
                matches.AddRange(games.Where(g =>
                    string.Equals(g.TitleId, storeGame.TitleId, StringComparison.OrdinalIgnoreCase)));
            }

            if (matches.Count == 0)
            {
                matches.AddRange(games.Where(g =>
                    storeGame.MatchesTitle(StoreGame.StripVariant(g.DisplayName)) &&
                    (string.IsNullOrEmpty(storeGame.System) ||
                     string.Equals(g.System, storeGame.System, StringComparison.OrdinalIgnoreCase))));
            }
        }

        if (!storeGame.IsAll && storeGame.IsTranslation)
            return PreferRom(matches.Where(g => g.IsTranslation));
        if (!storeGame.IsAll)
            return PreferRom(matches.Where(g => !g.IsTranslation));
        return PreferRom(matches);
    }

    private static GameEntry? PreferRom(IEnumerable<GameEntry> games)
    {
        var list = games.ToList();
        return list.FirstOrDefault(g => !g.IsTranslation && !g.IsRomHack)
               ?? list.FirstOrDefault(g => !g.IsTranslation)
               ?? list.FirstOrDefault();
    }
}
