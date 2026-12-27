using System.IO;
using System.Text.RegularExpressions;
using Sesame.Models;
using Sesame.Services;

namespace Sesame.Services.GameOptimizer;

public static class GameOptimizerService
{
    public static List<OptimizerGame> Scan(DeckClient client, AppCatalog catalog,
        IProgress<OptimizeProgress>? progress = null, IReadOnlyList<RomFileHit>? snapshot = null)
    {
        progress?.Report(new OptimizeProgress
        {
            Title = "Scanning ROMs",
            Detail = "Reading emulators and Steam index…",
            Indeterminate = true
        });
        var layout = EmulatorProbe.Probe(client);
        var steam = LoadSteamIndex(client);
        progress?.Report(new OptimizeProgress
        {
            Title = "Scanning ROMs",
            Detail = "Looking for ROM files…",
            Indeterminate = true
        });
        var files = snapshot ?? RomScan.ListFiles(client, catalog);
        progress?.Report(new OptimizeProgress
        {
            Title = "Scanning ROMs",
            Detail = "Grouping " + files.Count + " files…",
            Indeterminate = true
        });
        var games = new List<OptimizerGame>();

        var primaryFiles = RomScan.PickPrimary(files).ToList();
        if (primaryFiles.Count > 0)
            Report(progress, "Native recomps", "Checking cartridge and disc IDs on the Deck…", 0, indeterminate: true);
        var native = NativeRecomp.Probe(client, primaryFiles);
        foreach (var chosen in primaryFiles)
        {
            var id = native.GetValueOrDefault(chosen.FullPath, "");
            var system = chosen.SystemFolder == RomScan.Review && NativeRecomp.Catalog.TryGetValue(id, out var port)
                ? port.System : chosen.SystemFolder;
            var profile = SystemCatalog.FromFolder(system);
            var display = GameLibrary.LibraryTitle(chosen, catalog);
            var game = new OptimizerGame
            {
                OriginalTitle = display,
                DisplayName = display,
                FileName = chosen.FileName,
                RomPath = chosen.FullPath,
                RecompId = id,
                LocalCoverPath = chosen.CoverPath,
                FolderName = system,
                SystemId = system,
                SystemName = profile?.Name ?? "Needs review",
                Category = profile?.Category ?? "",
                Fps = profile?.Fps ?? 0,
                SearchQuery = LibraryManager.SearchTitle(display),
                IsRomHack = display.EndsWith("(ROM hack)", StringComparison.OrdinalIgnoreCase),
                IsTranslation = StoreGame.LooksLikeTranslation(display)
            };
            OptimizerPicks.Apply(game);
            if (profile == null)
            {
                game.Status = "Choose system";
                game.Note = "Choose the platform once. The file stays in its current folder.";
                game.Selected = false;
                games.Add(game);
                continue;
            }
            BindEmulator(game, profile, layout);
            var existing = SteamShortcuts.FindOwnedByRom(steam, chosen.FullPath)
                           ?? SteamShortcuts.FindByRom(steam, chosen.FullPath);
            if (existing is not null)
            {
                game.InSteam = SteamShortcuts.IsOwned(existing);
                game.SteamAppId = game.InSteam ? existing.AppId : 0;
                if (game.InSteam && game.HasRecomp)
                {
                    game.PreferNative ??= NativeRecomp.IsNative(existing);
                    game.NativeUpgrade = NativeRecomp.NeedsUpgrade(existing, game);
                }
                game.Status = !SteamShortcuts.IsOwned(existing)
                    ? "External shortcut"
                    : LaunchComposer.IsLegacyScript(existing.Exe, existing.LaunchOptions)
                        ? "Legacy shortcut"
                        : "In Steam";
            }
            else
                game.Status = game.Ready ? "New" : "No emulator";
            if (!game.UseRecomp && string.IsNullOrEmpty(game.Target))
                game.Note = "No launcher found for " + profile.Name;
            if (!game.Ready || (existing != null && NativeRecomp.IsNative(existing) && !game.HasRecomp))
                game.Selected = false;
            games.Add(game);
        }

        progress?.Report(new OptimizeProgress
        {
            Title = "Hydra and apps",
            Detail = "Looking for Hydra games and native apps…",
            Indeterminate = true
        });
        var extraProgress = progress is null
            ? null
            : new Progress<string>(detail => progress.Report(new OptimizeProgress
            {
                Title = "Hydra and apps",
                Detail = detail,
                Indeterminate = true
            }));
        foreach (var extra in ExtraShortcuts.Scan(client, steam, ExtraScanMode.All, extraProgress)
                     .Concat(OptimizerPicks.StandalonePorts()))
        {
            OptimizerPicks.Apply(extra);
            var existing = ResolveExistingShortcut(steam, extra);
            if (existing is not null)
            {
                extra.InSteam = SteamShortcuts.IsOwned(existing);
                if (extra.Generated != null) extra.NativeUpgrade = NativeRecomp.NeedsUpgrade(existing, extra);
                extra.SteamAppId = extra.InSteam ? existing.AppId : extra.SteamAppId;
                extra.Status = extra.InSteam ? "In Steam" : "External shortcut";
            }
            else if (string.IsNullOrEmpty(extra.Status) || extra.Status == "New")
                extra.Status = extra.IsManual ? "Manual" :
                    extra.LaunchChoices.Count > 1 ? "Multiple launches — pick one" : "New";
            if (!extra.Ready) extra.Selected = false;
            games.Add(extra);
        }

        LibraryManager.MarkDuplicates(games);
        SteamGridArt.AttachAll(client, games);
        return games
            .OrderBy(g => g.SystemName)
            .ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<OptimizerGame> ScanNativeApps(DeckClient client,
        IProgress<string>? progress = null)
    {
        progress?.Report("Reading Steam shortcuts…");
        var steam = LoadSteamIndex(client);
        var apps = ExtraShortcuts.Scan(client, steam, ExtraScanMode.Apps, progress)
            .Where(g => g.ShortcutKind == ShortcutKind.App)
            .ToList();
        foreach (var extra in apps)
        {
            OptimizerPicks.Apply(extra);
            var existing = ResolveExistingShortcut(steam, extra);
            if (existing is not null)
            {
                extra.InSteam = SteamShortcuts.IsOwned(existing);
                extra.SteamAppId = extra.InSteam ? existing.AppId : extra.SteamAppId;
                extra.Status = extra.InSteam ? "In Steam" : "In Steam (external)";
            }
            else if (string.IsNullOrEmpty(extra.Status) || extra.Status == "New")
                extra.Status = extra.IsManual ? "Manual" :
                    extra.LaunchChoices.Count > 1 ? "Multiple launches — pick one" : "New";
            if (!extra.Ready) extra.Selected = false;
        }

        SteamGridArt.AttachAll(client, apps);
        return apps;
    }

    private static SteamShortcut? ResolveExistingShortcut(IReadOnlyList<SteamShortcut> steam,
        OptimizerGame extra)
    {
        if (extra.ShortcutKind == ShortcutKind.App)
            return SteamShortcuts.FindOwnedApp(steam, extra) ?? SteamShortcuts.FindApp(steam, extra);
        if (extra.SteamAppId != 0)
        {
            var byId = steam.FirstOrDefault(s => s.AppId == extra.SteamAppId);
            if (byId is not null) return byId;
        }
        return SteamShortcuts.FindOwnedByRom(steam, extra.RomPath)
               ?? SteamShortcuts.FindByRom(steam, extra.RomPath);
    }

    public static async Task<OptimizeReport> ApplyAsync(DeckClient client, AppCatalog catalog,
        IReadOnlyList<OptimizerGame> games, IProgress<OptimizeProgress>? progress, CancellationToken ct)
    {
        var report = new OptimizeReport();
        var selected = games.Where(g => g.Selected && g.Ready).ToList();
        if (selected.Count == 0)
        {
            report.Summary = "No games selected.";
            return report;
        }

        var configs = SteamShortcuts.FindUserConfigs(client).Take(1).ToList();
        if (configs.Count == 0)
            throw new InvalidOperationException("No Steam user folder found on the Deck.");
        var primary = configs[0];
        var gridDir = DeckClient.Combine(primary, "grid");
        var profileKey = client.ActiveProfile;
        report.Skipped = games.Count - selected.Count;
        // Validate the source again even when the library came from cache. Never silently
        // replace an existing shortcut with an emulator when native setup failed.
        foreach (var game in selected.Where(g => g.UseRecomp).ToArray())
        {
            ct.ThrowIfCancellationRequested();
            if (profileKey != client.ActiveProfile || !client.IsConnected)
                throw new InvalidOperationException("Session changed. Sync cancelled.");
            Report(progress, "Installing native recomp", game.DisplayName + " · checking Linux build and ROM…",
                0, indeterminate: true);
            try
            {
                NativeRecomp.Install(client, game);
                game.Note = "Native build installed. Change graphics and controls in the game's settings.";
            }
            catch (Exception ex)
            {
                game.Status = "Failed";
                game.Note = "Native setup failed. " + ex.Message;
                report.Failed++;
                report.Errors.Add(game.DisplayName + ": " + game.Note);
                selected.Remove(game);
            }
        }
        if (selected.Count == 0)
        {
            report.Summary = $"Native setup failed for {report.Failed} title(s). Steam was not changed.";
            return report;
        }
        // Downloads are optional and can take minutes on large libraries. Do them
        // while Steam is still available, and never retry over HTTP during the write.
        if (LibraryPaths.Current.AutoCovers)
        {
            var completed = 0;
            var options = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct };
            await Parallel.ForEachAsync(selected, options, async (game, token) =>
            {
                try
                {
                    if (!OptimizerSettings.OverwriteArtwork && game.InSteam && game.GridBytes != null &&
                        game.ArtworkSource == "Steam") return;
                    await ArtworkClient.LoadCoverAsync(game, token);
                    if (game.GridBytes == null) return;
                    var art = ArtworkClient.FromSelection(game);
                    await ArtworkClient.EnsureExtraAssetsAsync(art, art.GameId, token);
                    await ArtworkClient.FillBytesAsync(art, token);
                    game.WideBytes = art.Wide;
                    game.HeroBytes = art.Hero;
                    game.LogoBytes = art.Logo;
                    game.IconBytes = art.Icon;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    game.Note = "Artwork lookup failed. Existing artwork kept.";
                }
                finally
                {
                    var n = Interlocked.Increment(ref completed);
                    Report(progress, "Preparing artwork", game.DisplayName, 4.0 * n / selected.Count, n, selected.Count);
                }
            });
        }
        ct.ThrowIfCancellationRequested();
        if (profileKey != client.ActiveProfile || !client.IsConnected)
            throw new InvalidOperationException("Session changed. Sync cancelled.");
        Report(progress, "Prepare Steam",
            "Steam must pause briefly so shortcut files can be written…", 5, indeterminate: true);

        var restoreGameMode = SteamSession.PrepareForWrite(client, SteamProgress(progress, 5));

        try
        {
        Report(progress, "Resolve emulators", "Pick the right launcher per system…", 10);

        var layout = EmulatorProbe.Probe(client);
        var wrapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in selected)
        {
            if (!game.IsRom || game.UseRecomp || game.SystemId == "ports") continue;
            var profile = SystemCatalog.FromFolder(game.FolderName)
                          ?? SystemCatalog.All.FirstOrDefault(p => p.Id == game.SystemId)
                          ?? SystemCatalog.Unknown(game.FolderName);
            if (profile is null) continue;
            BindEmulator(game, profile, layout);
            var cfg = LaunchConfigStore.ForSystem(profile.Id);
            if (LaunchComposer.NeedsWrapper(cfg) && wrapped.Add(game.SystemId))
            {
                Report(progress, "Write wrappers",
                    "Installing wrapper for " + profile.Name + "…", 12);
                EmulatorProbe.InstallWrapper(client, game.SystemId, game.CorePath);
            }
        }
        if (selected.Any(g => !g.UseRecomp && DolphinInput.IsBound(g)))
        {
            Report(progress, "Dolphin controls",
                "Configuring GameCube and Wii controls…", 13);
            DolphinInput.Ensure(client, selected.Any(g => !g.UseRecomp && g.SystemId == "wii" && DolphinInput.IsBound(g)),
                selected.Any(g => !g.UseRecomp && g.SystemId == "gc" && g.ManageGamepads && g.AutoGamepads));
        }
        selected = selected.Where(g => g.Ready).ToList();
        if (selected.Count == 0)
        {
            report.Summary = "No games with an emulator selected.";
            return report;
        }

        var shortcuts = SteamShortcuts.Load(client, primary);
        var written = new List<SteamShortcut>();
        client.EnsureDirectory(gridDir);

        var n = selected.Count;
        for (var i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            var game = selected[i];
            var pct = 12 + 75.0 * i / n;
            Report(progress, "Write shortcut", game.DisplayName, pct, i + 1, n);
            try
            {
                if (SteamCompat.IsManualLinuxCandidate(game)) SteamCompat.DetectManualPort(client, game);
                else RepairPcGameLaunch(game);
                if (!game.UseRecomp) EnsureExecutable(client, LaunchComposer.ExePath(game.Target));
                var shortcut = SteamShortcuts.Build(game, client.Home);
                SteamShortcuts.Upsert(shortcuts, shortcut, overwrite: OptimizerSettings.OverwriteShortcuts);
                // Upsert may keep a prior AppId so Proton/artwork stay linked.
                game.SteamAppId = shortcut.AppId;
                written.Add(shortcut);
                game.Note = string.IsNullOrWhiteSpace(game.Note) ? shortcut.Exe : game.Note;

                var profile = SystemCatalog.FromFolder(game.FolderName)
                    ?? SystemCatalog.All.FirstOrDefault(p => p.Id == game.SystemId)
                    ?? SystemCatalog.Unknown(game.FolderName);
                if (!OptimizerSettings.OverwriteArtwork && ArtworkAlreadyOnDeck(client, gridDir, game.SteamAppId))
                {
                    report.ArtworkKept++;
                    game.HasArtwork = true;
                    game.ArtworkSource = "Steam";
                }
                else if (game.GridBytes is { Length: > 0 })
                {
                    Report(progress, "Apply artwork", game.DisplayName,
                        12 + 75.0 * (i + 0.75) / n, i + 1, n);
                    var art = ArtworkClient.FromSelection(game);
                    var artWrite = WriteArtwork(client, gridDir, game, profile, art);
                    report.ArtworkWritten += artWrite.Written;
                    report.ArtworkKept += artWrite.Skipped;
                    game.HasArtwork = true;
                    game.CoverUrl = art.GridUrl;
                }
                else
                {
                    game.HasArtwork = false;
                    game.Note = "Shortcut only. Use Find covers to retry.";
                }

                if (game.HasArtwork)
                {
                    var icon = DeckClient.Combine(gridDir, game.SteamAppId + "_icon.png");
                    if (client.FileLength(icon) > 0) shortcuts.First(s => s.AppId == game.SteamAppId).Icon = icon;
                }

                if (!game.UseRecomp)
                {
                    SteamPerf.Apply(client, game.SteamAppId, game.Fps, game.Fps >= 60 ? 60 : game.Fps);
                    if (game.IsRom) SteamPerf.WriteRetroArchCfg(client, game);
                }
                game.InSteam = true;
                game.NativeUpgrade = false;
                game.Status = "In Steam";
                report.Applied++;
            }
            catch (Exception ex)
            {
                game.Status = "Failed";
                game.Note = ex.Message;
                report.Failed++;
                report.Errors.Add(game.DisplayName + ": " + ex.Message);
            }
        }

        var stripped = SteamShortcuts.RemoveLegacyFor(shortcuts, written);
        Report(progress, "Save shortcuts", "Writing Steam shortcuts to the Deck…", 90);
        foreach (var config in configs)
            SteamShortcuts.Save(client, config, shortcuts);
        OptimizerPicks.RememberAll(selected);
        try { SteamSelfShortcut.Ensure(client, primary); }
        catch { /* Game Mode SESAME tile is extra */ }
        shortcuts = SteamShortcuts.Load(client, primary);

        var leftover = shortcuts.Count(s => SteamShortcuts.IsOwned(s) &&
                                            LaunchComposer.IsLegacyScript(s.Exe, s.LaunchOptions) &&
                                            written.Any(w => SteamShortcuts.MentionsRom(s, w.RomPath) ||
                                                             string.Equals(s.AppName, w.AppName, StringComparison.OrdinalIgnoreCase)));
        if (leftover > 0)
            report.Errors.Add(leftover + " legacy shortcuts could not be replaced.");

        var writtenIds = written.Select(s => s.AppId).ToHashSet();
        var controls = selected.Where(g => writtenIds.Contains(g.SteamAppId)).ToList();
        var wii = controls.Where(g => !g.UseRecomp && g.SystemId == "wii" && DolphinInput.IsBound(g)).ToList();
        var automatic = controls.Where(g => g.ManageGamepads && g.AutoGamepads).ToList();
        if (wii.Count + automatic.Count > 0)
        {
            Report(progress, "Steam Input", "Setting gamepad support per shortcut…", 92);
            var error = SteamInputConfig.Apply(client, primary, automatic, wii);
            if (error != null) report.Errors.Add("Steam Input: " + error);
        }

        Report(progress, "Update collections", "Set Steam tabs…", 94);
        var inSteam = games.Where(g => g.InSteam && g.SteamAppId != 0).ToList();
        var collectionError = SteamCollections.Apply(client, configs, inSteam, shortcuts);
        if (!string.IsNullOrEmpty(collectionError))
            report.Errors.Add("Collections: " + collectionError);

        string? protonTool = null;
        var protonGames = written
            .Select(s =>
            {
                var g = selected.FirstOrDefault(x => x.SteamAppId == s.AppId) ??
                        selected.FirstOrDefault(x =>
                            string.Equals(x.DisplayName, s.AppName, StringComparison.OrdinalIgnoreCase));
                if (g is null) return null;
                g.SteamAppId = s.AppId;
                return g;
            })
            .Where(g => g is not null)
            .Cast<OptimizerGame>()
            .Where(SteamCompat.NeedsProton)
            .ToList();
        if (protonGames.Count > 0)
        {
            Report(progress, "UMU Proton", "Force UMU / Proton for Windows games…", 95);
            protonTool = SteamCompat.Apply(client, protonGames);
            if (string.IsNullOrEmpty(protonTool))
                report.Errors.Add("UMU/Proton could not be set — enable it once in Steam for a Hydra game, then re-Optimize.");
        }

        report.Summary = $"{report.Applied} synced" +
                         (selected.Any(g => !g.HasArtwork) ? $", {selected.Count(g => !g.HasArtwork)} without covers" : "") +
                         (report.Failed > 0 ? $", {report.Failed} failed" : "") +
                         (written.Any(NativeRecomp.IsNative) ? $", {written.Count(NativeRecomp.IsNative)} native" : "") +
                         (report.ArtworkKept > 0 ? $", {report.ArtworkKept} artwork files kept" : "") +
                         (stripped > 0 ? $", {stripped} legacy scripts replaced" : "") +
                         (string.IsNullOrEmpty(collectionError) ? "" : ", collections partly failed") +
                         (wii.Count > 0
                             ? ". Wii Joy-Con: L+R to pair · Left off + SL+SR for solo Wiimote. See the Optimize hint."
                             : "") +
                         (string.IsNullOrEmpty(protonTool) ? "" : $". Proton: {protonTool}") +
                         (restoreGameMode
                             ? " Returning to Game Mode."
                             : " Reopen Game Mode when ready.");

        return report;
        }
        finally
        {
            if (restoreGameMode)
            {
                Report(progress, "Restore Game Mode", "Starting Steam Game Mode again…", 98);
                SteamSession.RestoreGameMode(client, true, SteamProgress(progress, 98));
            }
            Report(progress, "Done", report.Summary, 100);
        }
    }

    private static void BindEmulator(OptimizerGame game, SystemProfile profile, EmulatorLayout layout) =>
        LaunchComposer.Bind(game, profile, layout);

    /// <summary>
    /// Hydra/Lutris paths often contain spaces; rebuild Target/StartDir from RomPath so
    /// Steam gets "/home/deck/Hydra/Black Jacket/game.exe" with StartDir = that folder.
    /// </summary>
    private static void RepairPcGameLaunch(OptimizerGame game)
    {
        if (game.ShortcutKind is not (ShortcutKind.Hydra or ShortcutKind.Game)) return;
        var exe = (game.RomPath ?? "").Trim().Trim('"').Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(exe) ||
            !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            exe = LaunchComposer.ExePath(game.Target);
        if (string.IsNullOrWhiteSpace(exe)) return;
        exe = exe.Trim().Trim('"').Replace('\\', '/');
        var start = DeckClient.Parent(exe);
        var steam = LaunchComposer.ForSteam(exe, start, "");
        game.RomPath = exe;
        game.Target = steam.Exe;
        game.StartDir = steam.StartDir;
        game.LaunchOptions = steam.LaunchOptions;
        game.FileName = Path.GetFileName(exe);
    }

    private static bool ArtworkAlreadyOnDeck(DeckClient client, string gridDir, uint appId)
    {
        if (appId == 0) return false;
        var id = appId.ToString();
        var hasPortrait = false;
        foreach (var name in new[] { id + "p.png", id + "_p.png", id + "p.jpg", id + "p.jpeg" })
        {
            try
            {
                if (client.FileLength(DeckClient.Combine(gridDir, name)) > 200)
                {
                    hasPortrait = true;
                    break;
                }
            }
            catch
            {
                /* try next */
            }
        }
        if (!hasPortrait) return false;
        // Missing hero is why Hydra capsules look blown-up — rewrite until hero exists.
        try
        {
            return client.FileLength(DeckClient.Combine(gridDir, id + "_hero.png")) > 200;
        }
        catch
        {
            return false;
        }
    }

    private static (int Written, int Skipped) WriteArtwork(DeckClient client, string gridDir, OptimizerGame game,
        SystemProfile profile, ArtworkSet? art)
    {
        var id = game.SteamAppId.ToString();
        // Portrait capsule must stay a vertical cover — never force a wide banner into it.
        // Unmasked platforms letterbox (contain) so titles are not cropped off.
        var portraitSrc = art?.Grid;
        var landscapeSrc = art?.Wide ?? art?.Hero ?? art?.Grid;
        byte[] portrait;
        byte[] landscape;
        if (!OptimizerSettings.UseMaskFor(profile.Id))
        {
            portrait = CoverMask.FitOnlyPublic(portraitSrc, CoverMask.PortraitWidth, CoverMask.PortraitHeight);
            landscape = CoverMask.FitOnlyPublic(landscapeSrc, CoverMask.LandscapeWidth, CoverMask.LandscapeHeight);
        }
        else
        {
            portrait = CoverMask.Portrait(portraitSrc, profile, game.IsRomHack, game.IsTranslation);
            landscape = CoverMask.Landscape(landscapeSrc, profile, game.IsRomHack, game.IsTranslation);
        }
        var files = new List<(string Path, byte[] Data)>
        {
            (DeckClient.Combine(gridDir, id + "p.png"), portrait),
            (DeckClient.Combine(gridDir, id + "_p.png"), portrait),
            (DeckClient.Combine(gridDir, id + ".png"), landscape)
        };
        if (art?.Hero is { Length: > 0 })
            files.Add((DeckClient.Combine(gridDir, id + "_hero.png"), art.Hero));
        else if (landscape is { Length: > 0 })
            // Steam zooms the capsule when hero is missing — reuse the fitted landscape.
            files.Add((DeckClient.Combine(gridDir, id + "_hero.png"), landscape));
        if (art?.Logo is { Length: > 0 })
            files.Add((DeckClient.Combine(gridDir, id + "_logo.png"), art.Logo));
        var icon = art?.Icon ?? portrait;
        if (icon is { Length: > 0 })
            files.Add((DeckClient.Combine(gridDir, id + "_icon.png"), icon));

        var hashes = OptimizerSettings.OverwriteArtwork
            ? RemoteHashes(client, files.Select(f => f.Path))
            : null;

        var written = 0;
        var skipped = 0;
        foreach (var (path, data) in files)
        {
            if (data is not { Length: > 0 }) continue;
            if (ArtworkUnchanged(client, path, data, hashes))
            {
                skipped++;
                continue;
            }
            client.WriteBytes(path, data);
            written++;
        }
        return (written, skipped);
    }

    private static bool ArtworkUnchanged(DeckClient client, string path, byte[] data,
        Dictionary<string, string>? hashes)
    {
        if (!OptimizerSettings.OverwriteArtwork)
            return client.FileLength(path) >= 0;

        if (hashes is not null &&
            hashes.TryGetValue(path, out var remote) &&
            string.Equals(remote, Sha256Hex(data), StringComparison.OrdinalIgnoreCase))
            return true;

        var size = client.FileLength(path);
        if (size < 0) return false;
        if (size != data.Length) return false;
        try
        {
            return client.ReadBytes(path).AsSpan().SequenceEqual(data);
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<string, string> RemoteHashes(DeckClient client, IEnumerable<string> paths)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var quoted = string.Join(" ", list.Select(DeckClient.ShQuote));
            var output = client.Execute("sha256sum -b " + quoted + " 2>/dev/null", 20);
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in output.Split('\n'))
            {
                var text = line.TrimEnd('\r').Trim();
                if (text.Length < 66) continue;
                var hash = text[..64].Trim();
                var rest = text[64..].Trim().TrimStart('*').Trim();
                if (hash.Length == 64 && rest.Length > 0)
                    map[rest] = hash;
            }
            return map;
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();

    private static List<SteamShortcut> LoadSteamIndex(DeckClient client)
    {
        var configs = SteamShortcuts.FindUserConfigs(client).Take(1).ToList();
        return configs.Count == 0 ? [] : SteamShortcuts.Load(client, configs[0]);
    }

    private static void Report(IProgress<OptimizeProgress>? progress, string title, string detail,
        double percent, int current = 0, int total = 0, bool indeterminate = false)
    {
        progress?.Report(new OptimizeProgress
        {
            Title = title,
            Detail = detail,
            Percent = percent,
            Current = current,
            Total = total,
            Indeterminate = indeterminate
        });
    }

    private static IProgress<string>? SteamProgress(IProgress<OptimizeProgress>? progress, double percent) =>
        progress is null ? null : new SteamProgressAdapter(progress, percent);

    private sealed class SteamProgressAdapter : IProgress<string>
    {
        private readonly IProgress<OptimizeProgress> _inner;
        private readonly double _percent;

        public SteamProgressAdapter(IProgress<OptimizeProgress> inner, double percent)
        {
            _inner = inner;
            _percent = percent;
        }

        public void Report(string value) =>
            _inner.Report(new OptimizeProgress
            {
                Title = "Prepare Steam",
                Detail = value,
                Percent = _percent,
                Indeterminate = true
            });
    }

    private static void EnsureExecutable(DeckClient client, string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        try
        {
            client.Execute("chmod +x " + DeckClient.ShQuote(target) + " 2>/dev/null || true", 8);
        }
        catch
        {
            /* launcher blijft zoals die is */
        }
    }

}
