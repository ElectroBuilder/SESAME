using Sesame.Models;
using Sesame.Services.GameOptimizer;

namespace Sesame.Tests;

public class NativeRecompTests
{
    private static OptimizerGame Game() => new()
    {
        SystemId = "n64", FolderName = "n64", DisplayName = "Test",
        RomPath = "/mnt/SD/It's mine $(echo demo).z64", RecompId = "sm64"
    };

    [Fact]
    public void EmbeddedCatalogAndScriptsArePresent()
    {
        Assert.True(NativeRecomp.Catalog.Count >= 11);
        foreach (var (id, game) in NativeRecomp.Catalog)
        {
            Assert.Matches("^[a-z0-9]+$", id);
            Assert.Matches("^[0-9a-f]{64}$", game.Sha256);
            Assert.Matches("^[A-Za-z0-9_-]+/[A-Za-z0-9_-]+$", game.Repo);
        }
        foreach (var name in new[] { "recomp.py", "sesame-pads.py", "steam-input.py" })
            Assert.DoesNotContain("\r", NativeRecomp.Resource(name));
    }

    [Fact]
    public void MatchedGameRequiresNoEmulatorOrProton()
    {
        var game = Game();
        Assert.True(game.Ready);
        Assert.True(LibraryManager.Matches(game, 7, "All systems", "native mario"));
        Assert.Contains("GitHub", NativeRecomp.SyncNotice([game]));
        var tile = SteamShortcuts.Build(game);
        Assert.Contains("/home/deck/.local/share/sesame/recomp/sm64/", tile.Exe);
        Assert.EndsWith("/sesame-recomp\"", tile.Exe);
        Assert.Matches("^--rom-id=[0-9A-F]{64}$", tile.LaunchOptions);
        Assert.False(SteamCompat.NeedsProton(game));
        Assert.False(SteamShortcuts.MentionsRom(tile, game.RomPath + ".backup"));
        Assert.True(SteamShortcuts.MentionsRom(tile, game.RomPath));
        Assert.Empty(game.Target);
        game.PreferNative = false;
        Assert.False(game.Ready);
        Assert.True(game.HasRecomp);
        game.OptimizeLocked = true;
        game.PreferNative = true;
        Assert.False(game.Ready);
        Assert.False(game.Selected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("!sf64")]
    [InlineData("?")]
    [InlineData("../../x")]
    public void UnsupportedOrUnverifiedRomDoesNotActivateNative(string id)
    {
        var game = Game();
        game.RecompId = id;
        game.PreferNative = true;
        Assert.False(game.HasRecomp);
        Assert.False(game.Ready);
        Assert.False(LibraryManager.Matches(game, 7, null, null));
        game.Target = "\"/usr/bin/flatpak\"";
        Assert.True(game.Ready);
        Assert.DoesNotContain("GitHub", NativeRecomp.SyncNotice([game]));
    }

    [Fact]
    public void EmulatorAndNativeShareOwnedShortcutButLeaveForeignShortcutsAlone()
    {
        var game = Game();
        game.Target = "\"/usr/bin/flatpak\"";
        game.StartDir = "\"/usr/bin/\"";
        game.LaunchOptions = $"run org.libretro.RetroArch \"{game.RomPath}\"";
        game.IsRetroArch = true;
        game.LaunchLocked = true;
        Assert.False(game.UseRecomp);
        var emulator = SteamShortcuts.Build(game);
        var foreign = new SteamShortcut { AppId = 123, Exe = emulator.Exe, LaunchOptions = emulator.LaunchOptions };
        var library = new List<SteamShortcut> { foreign, emulator };
        var id = emulator.AppId;
        game.PreferNative = true;
        game.AutoGamepads = false;
        SteamShortcuts.Upsert(library, SteamShortcuts.Build(game), overwrite: false);
        var tile = SteamShortcuts.FindOwnedByRom(library, game.RomPath)!;
        Assert.Equal(2, library.Count);
        Assert.Equal(id, tile.AppId);
        Assert.True(NativeRecomp.IsNative(tile));
        Assert.EndsWith("--manual", tile.LaunchOptions);
        Assert.False(NativeRecomp.IsNative(foreign));
        tile.RomPath = ""; // Steam does not persist this in-memory field.
        game.PreferNative = false;
        SteamShortcuts.Upsert(library, SteamShortcuts.Build(game), overwrite: true);
        Assert.Equal(2, library.Count);
        Assert.Equal(id, tile.AppId);
        Assert.Equal(foreign.LaunchOptions, tile.LaunchOptions);
        Assert.False(NativeRecomp.IsNative(tile));
    }

    [Fact]
    public void SteamInputUsesSignedIdsAndExplicitDolphinPlatformInMixedFolders()
    {
        var gc = new OptimizerGame { SystemId = "gc", SteamAppId = 0x80000001, RomPath = "/mixed/book.iso" };
        var wii = new OptimizerGame { SystemId = "wii", SteamAppId = 0x80000002, RomPath = "/mixed/movie.iso" };
        DolphinInput.Bind(gc);
        DolphinInput.Bind(wii);
        Assert.StartsWith("--gc ", gc.LaunchOptions);
        Assert.StartsWith("--wii ", wii.LaunchOptions);
        Assert.True(gc.ManageGamepads);
        Assert.False(wii.ManageGamepads);
        var native = Game();
        native.SteamAppId = uint.MaxValue;
        var retro = new OptimizerGame { IsRetroArch = true, SteamAppId = 99 };
        Assert.True(retro.ManageGamepads);
        var modes = SteamInputConfig.Modes([gc, native, retro], [wii]);
        Assert.Equal("2", modes["-2147483647"]);
        Assert.Equal("0", modes["-2147483646"]);
        Assert.Equal("2", modes["-1"]);
        Assert.Equal("2", modes["99"]);
        gc.AutoGamepads = false;
        DolphinInput.Bind(gc);
        Assert.StartsWith("--gc-manual ", gc.LaunchOptions);
    }
}
