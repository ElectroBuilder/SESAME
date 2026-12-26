using System.IO;
using Sesame.Models;
using Sesame.Services;
#if WINDOWS
using Microsoft.Win32;

namespace Sesame;

public partial class MainWindow
{
    private Task<string[]> PickModsAsync()
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Choose mod files or a folder zip" };
        return Task.FromResult(dialog.ShowDialog(this) == true ? dialog.FileNames : Array.Empty<string>());
    }

    private Task<string?> EditTranslationsAsync(byte[] rom, string name)
    {
        var editor = new LanguagePatchWindow(rom, name) { Owner = this };
        return Task.FromResult(editor.ShowDialog() == true ? editor.OutputPath : null);
    }
#else
using Avalonia.Platform.Storage;

namespace Sesame.Deck.Views;

public partial class ShellWindow
{
    private async Task<string[]> PickModsAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = "Choose mod files or a folder zip", AllowMultiple = true });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray();
    }

    private Task<string?> EditTranslationsAsync(byte[] rom, string name) =>
        new LanguagePatchWindow(rom, name).ShowDialog<string?>(this);
#endif

    private bool ReadyForGameTask()
    {
        if (_client.IsConnected && !_busy && !_drainingStoreQueue && !OtherWork) return true;
        PackStatus = "Connect and wait for the current task to finish.";
        return false;
    }

    private async Task InstallModAsync(GameEntry? game)
    {
        if (!ReadyForGameTask()) return;
        if (game?.TitleId == null || !SwitchModLayout.ValidProgramId(game.TitleId) || !SwitchModLayout.IsSwitch(game.System))
        {
            await PackMessage("Install mod", "Select a Switch game with a Title ID.");
            return;
        }
        try
        {
            var files = await PickModsAsync();
            if (files.Length == 0) return;
            var dest = game.ModPath ?? DeckClient.Combine(_catalog.EdenMods, game.TitleId);
            if (!await ConfirmPack("Install mod", $"Install {files.Length} item(s) for {game.DisplayName} in\n{dest}?\n\nExisting folders will be kept.")) return;
            var count = 0;
            await PackWorkAsync("Installing mod…", () =>
            {
                foreach (var file in files)
                foreach (var job in SwitchModLayout.Prepare(file, game.TitleId, Path.GetFileNameWithoutExtension(file)))
                {
                    var remote = FileWorkspace.Child(dest, job.FolderName);
                    if (_client.Exists(remote)) throw new IOException("Folder already exists. Review it in Files first.\n" + remote);
                    _client.EnsureDirectory(remote);
                    _client.UploadContents(job.LocalFolder, remote, (pct, msg) => PackUI(() => PackStatus = $"{msg} ({pct:0}%)"));
                    count++;
                }
            });
            await ScanGamesLibraryAsync(false);
            PackStatus = $"{count} mods installed in {dest}";
        }
        catch (Exception ex) { await PackMessage("Install mod", ex.Message); }
    }

    private async Task ApplyPatchAsync(GameEntry? game)
    {
        if (!ReadyForGameTask()) return;
        if (game == null || string.IsNullOrWhiteSpace(game.RomPath))
        {
            await PackMessage("Apply patch", "Select a game with a ROM file.");
            return;
        }
        try
        {
            var patch = await PickPatchAsync();
            if (patch == null || !await ConfirmPack("Apply patch", PackStore.LegalHackNl +
                $"\n\nApply {Path.GetFileName(patch)} to a separate copy of {game.FileName}?")) return;
            await PackWorkAsync("Applying ROM hack…", () =>
            {
                var remote = new RomHackInstaller().InstallFromGame(game, patch, _client,
                    msg => PackUI(() => PackStatus = msg));
                PackUI(() => PackStatus = "ROM hack placed as " + Path.GetFileName(remote));
            });
            await ScanGamesLibraryAsync(false);
        }
        catch (Exception ex) { await PackMessage("Apply patch", ex.Message); }
    }

    private async Task TranslateDutchAsync(GameEntry? game)
    {
        if (!ReadyForGameTask()) return;
        if (game == null || string.IsNullOrWhiteSpace(game.RomPath) || !LanguagePatcher.Supports(game))
        {
            await PackMessage("Language patch", "Select an N64, NES or SNES game with a ROM file.");
            return;
        }
        if (!await ConfirmPack("To Dutch", $"Translate a copy of {game.FileName}?\n\n" +
            "SESAME extracts dialogue from your own dump and may send text to DeepL or Google for translation. " +
            "Review the results and build a separate ROM to keep the original.")) return;
        var temp = Path.Combine(Path.GetTempPath(), AppBrand.ShortName, "lang", Guid.NewGuid().ToString("N"));
        var local = Path.Combine(temp, Path.GetFileName(game.RomPath));
        try
        {
            byte[] rom = [];
            await PackWorkAsync("Fetching ROM…", () =>
            {
                Directory.CreateDirectory(temp);
                _client.DownloadFile(game.RomPath, local, msg => PackUI(() => PackStatus = msg));
                rom = LanguagePatcher.LoadRom(local, game.InnerFileName ?? game.DisplayName);
            });
            var output = await EditTranslationsAsync(rom, game.DisplayName);
            if (string.IsNullOrWhiteSpace(output)) return;
            await PackWorkAsync("Placing Dutch ROM on the Deck…", () =>
            {
                var folder = DeckClient.Parent(game.RomPath);
                var name = Path.GetFileName(output);
                var remote = DeckClient.Combine(folder, name);
                if (_client.Exists(remote) || string.Equals(remote, game.RomPath, StringComparison.OrdinalIgnoreCase))
                {
                    name = Path.GetFileNameWithoutExtension(name) + " " + DateTime.Now.ToString("HHmmss") + Path.GetExtension(name);
                    remote = DeckClient.Combine(folder, name);
                }
                _client.EnsureDirectory(folder);
                _client.UploadFileNew(output, folder, msg => PackUI(() => PackStatus = msg), name);
                RomHackLog.Remember(remote, game.DisplayName + " (NL)", game.FileName, "translation");
                PackUI(() => PackStatus = "Dutch ROM ready: " + name);
            });
            await ScanGamesLibraryAsync(false);
        }
        catch (Exception ex) { await PackMessage("Language patch", ex.Message); }
        finally
        {
            try { File.Delete(local); Directory.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
