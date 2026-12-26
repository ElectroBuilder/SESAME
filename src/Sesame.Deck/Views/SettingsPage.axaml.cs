using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Sesame;
using Sesame.Services;
using Sesame.Services.GameOptimizer;

namespace Sesame.Deck.Views;

public partial class SettingsPage : UserControl
{
    private bool _loading;
    private AppRelease? _release;

    public SettingsPage()
    {
        InitializeComponent();
        BindAll();
        InitGuide();
    }

    public void BindAll()
    {
        _loading = true;
        DarkThemeBox.IsChecked = DeckTheme.Current == DeckTheme.Dark;
        LightThemeBox.IsChecked = DeckTheme.Current == DeckTheme.Light;
        TabsPlatformBox.IsChecked = OptimizerSettings.SteamTabScheme == SteamTabScheme.Platform;
        TabsBrandBox.IsChecked = OptimizerSettings.SteamTabScheme == SteamTabScheme.Brand;
        TabsEmulationBox.IsChecked = OptimizerSettings.SteamTabScheme == SteamTabScheme.Emulation;
        MasksMasterBox.IsChecked = OptimizerSettings.UseMasks;
        MaskList.ItemsSource = OptimizerSettings.MaskOptions();
        KeyBox.Text = "";
        KeyStatus.Text = OptimizerSettings.HasSteamGridDb
            ? "A key is stored securely. Type something only to replace it."
            : "Steam and Libretro are available without a key.";
        DataIntro.Text =
            "Everything lives in " + AppDataPaths.Root +
            ", readable only for this user. SSH and API keys are stored in secrets/ and never go in JSON. The library cache is per Steam Deck: a scan reads this machine live (ROMs, Hydra, apps).";
        BindLibrary();
        Launchers.Reload();
        UpdateVersion.Text = "Installed: " + AppVersion.Label;
        InstallUpdateBtn.IsEnabled = false;
        _loading = false;
    }

    public bool CommitLaunchers()
    {
        try { Launchers.Commit(); return true; }
        catch (Exception ex) { LibraryStatus.Text = ex.Message; return false; }
    }

    private void BindLibrary()
    {
        var paths = LibraryPaths.Current;
        RomsRootBox.Text = paths.RomsRoot;
        ExtraFoldersBox.Text = string.Join(Environment.NewLine, paths.ScanFolders);
        AutoScanBox.IsChecked = paths.AutoScan;
        AutoCoversBox.IsChecked = paths.AutoCovers;
        HydraRootBox.Text = paths.HydraRoot;
        LutrisRootBox.Text = paths.LutrisRoot;
        OtherGamesBox.Text = paths.OtherGamesRoot;
        UseEdenBox.IsChecked = paths.UseEden;
        UseYuzuBox.IsChecked = paths.UseYuzu;
        UseRyujinxBox.IsChecked = paths.UseRyujinx;
        UseCitronBox.IsChecked = paths.UseCitron;
        BindEmulatorPaths("dolphin", DolphinUserBox, DolphinTexturesBox, DolphinModsBox, DolphinSavesBox,
            DolphinUserEffective, DolphinTexturesEffective, DolphinModsEffective, DolphinSavesEffective);
        BindEmulatorPaths("duckstation", DuckStationUserBox, DuckStationTexturesBox, DuckStationModsBox, DuckStationSavesBox,
            DuckStationUserEffective, DuckStationTexturesEffective, DuckStationModsEffective, DuckStationSavesEffective);
        BindEmulatorPaths("pcsx2", Pcsx2UserBox, Pcsx2TexturesBox, Pcsx2ModsBox, Pcsx2SavesBox,
            Pcsx2UserEffective, Pcsx2TexturesEffective, Pcsx2ModsEffective, Pcsx2SavesEffective);
        BindSwitchPaths();
        _savedPaths = PathState();
    }

    private static void BindEmulatorPaths(
        string emulator,
        TextBox userBox, TextBox texturesBox, TextBox modsBox, TextBox savesBox,
        TextBlock userEffective, TextBlock texturesEffective, TextBlock modsEffective, TextBlock savesEffective)
    {
        LibraryPaths.Current.EmulatorOverrides.TryGetValue(emulator, out var overrides);
        userBox.Text = overrides?.UserRoot ?? "";
        texturesBox.Text = overrides?.TexturesRoot ?? "";
        modsBox.Text = overrides?.ModsRoot ?? "";
        savesBox.Text = overrides?.SavesRoot ?? "";
        BindEffectivePaths(emulator, userEffective, texturesEffective, modsEffective, savesEffective);
    }

    private static void BindEffectivePaths(
        string emulator, TextBlock user, TextBlock textures, TextBlock mods, TextBlock saves)
    {
        user.Text = "Currently effective: " + EmulatorPaths.UserRoot(emulator);
        textures.Text = "Currently effective: " + EmulatorPaths.TexturesRoot(emulator);
        mods.Text = "Currently effective: " + EmulatorPaths.ModsRoot(emulator);
        saves.Text = "Currently effective: " + EmulatorPaths.SavesRoot(emulator);
    }

    private void BindSwitchPaths()
    {
        var paths = LibraryPaths.Current;
        var rows = paths.EnabledSwitchIds.Select(id =>
        {
            var profile = paths.SwitchProfiles(id);
            var lines = new List<string>
            {
                SwitchName(id),
                "Mods: " + EmulatorPaths.ModsRoot(id),
                "Saves: " + EmulatorPaths.SavesRoot(id)
            };
            if (!string.IsNullOrWhiteSpace(profile))
                lines.Add("Profiles: " + profile);
            return string.Join(Environment.NewLine, lines);
        });
        SwitchPathsText.Text = string.Join(Environment.NewLine + Environment.NewLine, rows);
    }

    private static string SwitchName(string id) => id switch
    {
        "eden" => "Eden",
        "yuzu" => "Yuzu",
        "ryujinx" => "Ryujinx",
        "citron" => "Citron",
        _ => id
    };

    private void Theme_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        DeckTheme.Apply(LightThemeBox.IsChecked == true ? DeckTheme.Light : DeckTheme.Dark);
    }

    private void SteamTabs_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (TabsBrandBox.IsChecked == true)
            OptimizerSettings.SteamTabScheme = SteamTabScheme.Brand;
        else if (TabsEmulationBox.IsChecked == true)
            OptimizerSettings.SteamTabScheme = SteamTabScheme.Emulation;
        else
            OptimizerSettings.SteamTabScheme = SteamTabScheme.Platform;
        OptimizerSettings.Save();
    }

    private void MasksMaster_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        OptimizerSettings.UseMasks = MasksMasterBox.IsChecked == true;
        OptimizerSettings.Save();
    }

    private void MasksDefault_Click(object? sender, RoutedEventArgs e)
    {
        OptimizerSettings.ResetMaskDefaults();
        MaskList.ItemsSource = OptimizerSettings.MaskOptions();
    }

    private void MasksAllOn_Click(object? sender, RoutedEventArgs e) => SetAllMasks(true);

    private void MasksAllOff_Click(object? sender, RoutedEventArgs e) => SetAllMasks(false);

    private void SetAllMasks(bool enabled)
    {
        foreach (var row in OptimizerSettings.MaskOptions())
            OptimizerSettings.SetPlatformMask(row.Id, enabled, persist: false);
        OptimizerSettings.Save();
        MaskList.ItemsSource = OptimizerSettings.MaskOptions();
    }

    private async void ClearCaches_Click(object? sender, RoutedEventArgs e)
    {
        var owner = Owner();
        if (owner is null) return;
        if (!await ConfirmWindow.Ask(owner, "Clear caches",
                "Clear downloaded covers, store thumbnails and the library cache?\n\nSSH and API keys and your cover picks stay."))
            return;
        var n = AppDataPaths.ClearCaches();
        CacheStatus.Text = n == 0
            ? "No cache files found."
            : n + " cache files removed. On the next scan SESAME reads the Deck again.";
    }

    private async void SaveKey_Click(object? sender, RoutedEventArgs e)
    {
        var typed = KeyBox.Text?.Trim() ?? "";
        if (typed.Contains('•', StringComparison.Ordinal) || string.IsNullOrWhiteSpace(typed))
        {
            KeyStatus.Text = OptimizerSettings.HasSteamGridDb
                ? "Type a new key to replace the stored secret."
                : "Paste a SteamGridDB key first.";
            return;
        }

        OptimizerSettings.SaveKey(typed);
        KeyBox.Text = "";
        KeyStatus.Text = "Checking SteamGridDB key…";
        try
        {
            var (ok, message) = await ArtworkClient.ValidateKeyAsync(OptimizerSettings.SteamGridDbKey, CancellationToken.None);
            KeyStatus.Text = message;
        }
        catch (Exception ex)
        {
            KeyStatus.Text = ex.Message;
        }
    }

    private async void ClearKey_Click(object? sender, RoutedEventArgs e)
    {
        var owner = Owner();
        if (owner is null) return;
        if (!OptimizerSettings.HasSteamGridDb && string.IsNullOrWhiteSpace(KeyBox.Text))
            return;
        if (!await ConfirmWindow.Ask(owner, "Settings", "Remove the saved SteamGridDB key?"))
            return;
        OptimizerSettings.ClearKey();
        KeyBox.Text = "";
        KeyStatus.Text = "Steam and Libretro are available without a key.";
    }

    private void OpenKeyLink_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://www.steamgriddb.com/profile/preferences/api")
            {
                UseShellExecute = true
            });
        }
        catch { /* browser is optional */ }
    }

    private string _savedPaths = "";
    private DeckClient _client => DeckSession.Current.Client;
    private TextBox[] PathFields => [RomsRootBox, HydraRootBox, LutrisRootBox, OtherGamesBox,
        DolphinUserBox, DolphinTexturesBox, DolphinModsBox, DolphinSavesBox,
        DuckStationUserBox, DuckStationTexturesBox, DuckStationModsBox, DuckStationSavesBox,
        Pcsx2UserBox, Pcsx2TexturesBox, Pcsx2ModsBox, Pcsx2SavesBox];

    private string PathState() => System.Text.Json.JsonSerializer.Serialize(new
    {
        Paths = PathFields.Select(b => b.Text), Extra = ExtraFoldersBox.Text,
        Scan = AutoScanBox.IsChecked, Covers = AutoCoversBox.IsChecked,
        Eden = UseEdenBox.IsChecked, Yuzu = UseYuzuBox.IsChecked, Ryujinx = UseRyujinxBox.IsChecked, Citron = UseCitronBox.IsChecked
    });

    private void InitGuide()
    {

        SettingQuery.TextChanged += (_, _) => FilterSections();
        SettingNav.SelectionChanged += (_, _) => ShowSection();
        FilterSections();
        DetectButton.IsEnabled = _client?.IsConnected == true;
    }

    private void FilterSections()
    {
        var sections = SettingsGuide.Find(SettingQuery.Text);
        SettingNav.ItemsSource = sections;
        SettingNav.SelectedIndex = sections.Count == 0 ? -1 : 0;
        ShowSection();
    }

    private void ShowSection()
    {
        var section = SettingNav.SelectedItem as SettingsSection;
        SettingTitle.Text = section?.Title ?? "No match. Try “paths”, “key” or “Steam”.";
        var index = section == null ? -1 : Array.IndexOf(SettingsGuide.Sections, section);
        for (var i = 0; i < SettingPanels.Children.Count; i++)
            SettingPanels.Children[i].IsVisible = i == index;
    }

    private void Revert_Click(object? sender, RoutedEventArgs e)
    {
        BindLibrary();
        LibraryStatus.Text = "Restored saved paths and automation options.";
    }

    private void DefaultPaths_Click(object? sender, RoutedEventArgs e)
    {
        var defaults = new LibraryPaths();
        RomsRootBox.Text = defaults.RomsRoot;
        HydraRootBox.Text = defaults.HydraRoot;
        LutrisRootBox.Text = defaults.LutrisRoot;
        OtherGamesBox.Text = defaults.OtherGamesRoot;
        LibraryStatus.Text = "Default main folders restored. Extra scan folders are unchanged.";
    }

    private async void DetectFolders_Click(object? sender, RoutedEventArgs e)
    {
        if (_client is not { IsConnected: true } client) return;
        DetectButton.IsEnabled = false;
        LibraryStatus.Text = "Checking internal storage and mounted cards…";
        try
        {
            var found = await Task.Run(() => SettingsGuide.Discover(client));
            var existing = LibraryPaths.ParseScanFolders(ExtraFoldersBox.Text);
            var added = found.Except(existing).Where(p => p != RomsRootBox.Text?.TrimEnd('/')).ToList();
            if (added.Count > 0)
                ExtraFoldersBox.Text = string.Join(Environment.NewLine, new[] { ExtraFoldersBox.Text?.Trim() }
                    .Concat(added).Where(x => !string.IsNullOrWhiteSpace(x)));
            LibraryStatus.Text = added.Count == 0 ? "No additional ROM folders found." :
                $"{added.Count} extra folders found. Check the list or choose Revert paths.";
        }
        catch (Exception ex) { LibraryStatus.Text = ex.Message; }
        finally { DetectButton.IsEnabled = true; }
    }

    private void SaveLibrary_Click(object? sender, RoutedEventArgs e) => SavePaths();

    public bool SaveOnClose() => _savedPaths == PathState() || SavePaths();

    private bool ShowInvalid(TextBox box, int panel, string message)
    {
        SettingQuery.Text = "";
        FilterSections();
        SettingNav.SelectedItem = SettingsGuide.Sections[panel];
        LibraryStatus.Text = message;
        box.Focus();
        box.SelectAll();
        return false;
    }

    private bool SavePaths()
    {
        var fields = PathFields;
        for (var i = 0; i < fields.Length; i++)
            if (!SettingsGuide.ValidFolder(fields[i].Text, optional: i >= 4))
                return ShowInvalid(fields[i], i >= 4 ? 3 : 1, "Enter an absolute Deck folder such as /home/deck/Games. Use Revert paths to cancel.");
        if ((ExtraFoldersBox.Text ?? "").Split('\n').Any(line => !SettingsGuide.ValidFolder(line)))
            return ShowInvalid(ExtraFoldersBox, 1, "Use one absolute Deck folder per line. Use Revert paths to cancel.");
        if (!(UseEdenBox.IsChecked == true || UseYuzuBox.IsChecked == true || UseRyujinxBox.IsChecked == true || UseCitronBox.IsChecked == true))
        {
            SettingQuery.Text = "";
            FilterSections();
            SettingNav.SelectedItem = SettingsGuide.Sections[2];
            LibraryStatus.Text = "Choose a Switch emulator for the default mod and save paths, or revert paths.";
            return false;
        }
        try
        {
            LibraryPaths.Current.ScanFolders = LibraryPaths.ParseScanFolders(ExtraFoldersBox.Text);
            LibraryPaths.Current.AutoScan = AutoScanBox.IsChecked == true;
            LibraryPaths.Current.AutoCovers = AutoCoversBox.IsChecked == true;
            LibraryPaths.Current.RomsRoot = RomsRootBox.Text?.Trim() ?? "";
            LibraryPaths.Current.HydraRoot = HydraRootBox.Text?.Trim() ?? "";
            LibraryPaths.Current.LutrisRoot = LutrisRootBox.Text?.Trim() ?? "";
            LibraryPaths.Current.OtherGamesRoot = OtherGamesBox.Text?.Trim() ?? "";
            LibraryPaths.Current.UseEden = UseEdenBox.IsChecked == true;
            LibraryPaths.Current.UseYuzu = UseYuzuBox.IsChecked == true;
            LibraryPaths.Current.UseRyujinx = UseRyujinxBox.IsChecked == true;
            LibraryPaths.Current.UseCitron = UseCitronBox.IsChecked == true;
            SaveEmulatorOverrides("dolphin", DolphinUserBox, DolphinTexturesBox, DolphinModsBox, DolphinSavesBox);
            SaveEmulatorOverrides("duckstation", DuckStationUserBox, DuckStationTexturesBox, DuckStationModsBox, DuckStationSavesBox);
            SaveEmulatorOverrides("pcsx2", Pcsx2UserBox, Pcsx2TexturesBox, Pcsx2ModsBox, Pcsx2SavesBox);
            LibraryPaths.Save();
            BindLibrary();
            Launchers.RefreshRoot();
            LibraryStatus.Text = "Saved. The library refreshes when you close settings.";
            return true;
        }
        catch (Exception ex) { LibraryStatus.Text = ex.Message; return false; }
    }

    private static void SaveEmulatorOverrides(
        string emulator, TextBox userBox, TextBox texturesBox, TextBox modsBox, TextBox savesBox)
    {
        var user = Draft(userBox);
        var textures = Draft(texturesBox);
        var mods = Draft(modsBox);
        var saves = Draft(savesBox);
        if (user is null && textures is null && mods is null && saves is null)
        {
            EmulatorPaths.ResetOverrides(emulator);
            return;
        }

        var overrides = EmulatorPaths.Overrides(emulator);
        overrides.UserRoot = user;
        overrides.TexturesRoot = textures;
        overrides.ModsRoot = mods;
        overrides.SavesRoot = saves;
    }

    private static string? Draft(TextBox box) =>
        string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();

    private void ResetDolphinPaths_Click(object? sender, RoutedEventArgs e) =>
        ResetEmulatorDraft("dolphin", DolphinUserBox, DolphinTexturesBox, DolphinModsBox, DolphinSavesBox,
            DolphinUserEffective, DolphinTexturesEffective, DolphinModsEffective, DolphinSavesEffective);

    private void ResetDuckStationPaths_Click(object? sender, RoutedEventArgs e) =>
        ResetEmulatorDraft("duckstation", DuckStationUserBox, DuckStationTexturesBox, DuckStationModsBox, DuckStationSavesBox,
            DuckStationUserEffective, DuckStationTexturesEffective, DuckStationModsEffective, DuckStationSavesEffective);

    private void ResetPcsx2Paths_Click(object? sender, RoutedEventArgs e) =>
        ResetEmulatorDraft("pcsx2", Pcsx2UserBox, Pcsx2TexturesBox, Pcsx2ModsBox, Pcsx2SavesBox,
            Pcsx2UserEffective, Pcsx2TexturesEffective, Pcsx2ModsEffective, Pcsx2SavesEffective);

    private void ResetEmulatorDraft(
        string emulator,
        TextBox userBox, TextBox texturesBox, TextBox modsBox, TextBox savesBox,
        TextBlock userEffective, TextBlock texturesEffective, TextBlock modsEffective, TextBlock savesEffective)
    {
        userBox.Clear();
        texturesBox.Clear();
        modsBox.Clear();
        savesBox.Clear();

        var dictionary = LibraryPaths.Current.EmulatorOverrides;
        var hadOverride = dictionary.TryGetValue(emulator, out var previous);
        EmulatorPaths.ResetOverrides(emulator);
        try
        {
            BindEffectivePaths(emulator, userEffective, texturesEffective, modsEffective, savesEffective);
        }
        finally
        {
            if (hadOverride)
                dictionary[emulator] = previous!;
        }

        LibraryStatus.Text = SwitchName(emulator) + " overrides are reset in the editor. Choose Save paths to apply.";
    }

    private async void CheckUpdate_Click(object? sender, RoutedEventArgs e)
    {
        UpdateStatus.Text = "Checking GitHub…";
        InstallUpdateBtn.IsEnabled = false;
        try
        {
            _release = await AppUpdate.CheckAsync();
            if (_release is null)
            {
                UpdateStatus.Text = "No versioned GitHub release found yet.";
                return;
            }

            UpdateVersion.Text = "Installed: " + AppVersion.Label + "   Latest: v" + _release.Version;
            UpdateNotes.Text = _release.Notes;
            if (_release.IsNewer)
            {
                InstallUpdateBtn.IsEnabled = true;
                UpdateStatus.Text = "SESAME " + _release.Version + " is ready to install.";
            }
            else
                UpdateStatus.Text = "You already have the latest version.";
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = ex.Message;
        }
    }

    public Func<bool>? CanUpdate { get; set; }

    private async void InstallUpdate_Click(object? sender, RoutedEventArgs e)
    {
        if (_release is not { IsNewer: true }) return;
        if (CanUpdate?.Invoke() == false)
        {
            UpdateStatus.Text = "Finish active tasks and save or discard any Mii draft before restarting.";
            return;
        }
        var owner = Owner();
        if (owner is not null &&
            !await ConfirmWindow.Ask(owner, "Update SESAME",
                "Download SESAME " + _release.Version + " from GitHub, replace this install and restart?"))
            return;
        InstallUpdateBtn.IsEnabled = false;
        var progress = new Progress<string>(text => UpdateStatus.Text = text);
        try
        {
            await AppUpdate.ApplyAsync(_release, progress);
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = ex.Message;
            InstallUpdateBtn.IsEnabled = true;
        }
    }

    private void Desktop_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DeckSession.Current.Connected)
                DeckSession.Current.Client.Execute("steamos-session-select plasma", 15);
            KeyStatus.Text = "SteamOS is switching to Desktop Mode…";
        }
        catch (Exception ex)
        {
            KeyStatus.Text = ex.Message;
        }
    }

    private void Close_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window window)
            window.Close();
    }

    private Window? Owner() => TopLevel.GetTopLevel(this) as Window;
}
