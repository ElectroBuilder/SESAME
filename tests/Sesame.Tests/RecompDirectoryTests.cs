using Sesame.Models;
using Sesame.Services;
using Sesame.Services.GameOptimizer;

namespace Sesame.Tests;

public class RecompDirectoryTests
{
    [Fact]
    public void EmbeddedListIncludesOtherConsolesAndKeepsNamesSeparateFromInstalls()
    {
        var entries = RecompDirectory.Parse(NativeRecomp.Resource("recomp-directory.json"));
        Assert.True(entries.Length >= 490);
        Assert.Contains(entries, e => e.Console == "PS2");
        Assert.Contains(entries, e => e.Console == "Xbox 360");
        Assert.Contains(entries, e => e.Console == "Switch");
        var game = new OptimizerGame { DisplayName = "Skate 3", SystemId = "x360", RomPath = "/test.iso" };
        Assert.False(game.HasRecomp);
        Assert.False(game.Ready);
        Assert.True(LibraryManager.Matches(game, 8, "", null));
        Assert.False(LibraryManager.Matches(game, 7, "", null));
        var profiles = RecompDirectory.Browse("", 1);
        Assert.Equal(NativeRecomp.Catalog.Count, profiles.Count(r => r.Adapter != ""));
        Assert.True(profiles.Count(row => row.Profile is { IsValid: true }) >= 210);
        Assert.All(profiles, row => Assert.StartsWith("https://github.com/", row.Link));
    }

    [Fact]
    public void MetadataChangesStayInformationalAndCannotInjectAnExecutable()
    {
        var entry = new RecompDirectory.Entry("a", "Game", "PS2", "Test", "file:///untrusted", "Port",
            "Early", ["Windows"], "2026-12-01");
        Assert.Null(entry.Repo);
        Assert.Null((entry with { Url = "https://github.com/repo/name/../../cmd" }).Repo);
        Assert.Empty(RecompDirectory.Changes([entry], [entry]));
        Assert.Equal(["a", "b"], RecompDirectory.Changes([entry],
            [entry with { Platforms = ["Linux"] }, entry with { Id = "b" }]));
        Assert.Throws<InvalidDataException>(() => RecompDirectory.Parse("[]"));
        Assert.Throws<InvalidDataException>(() => RecompDirectory.Parse("[{}]"));
    }

    [Theory]
    [InlineData("v1.10.0", "v1.9.9", true)]
    [InlineData("launcher-v0.1.34", "launcher-v0.1.33", true)]
    [InlineData("v0.1.5", "0.1.5", false)]
    [InlineData("v0.1.6-rc.3", "0.1.5", false)]
    [InlineData("latest", "0.1.5", false)]
    public void DetectsNewStableVersions(string next, string current, bool expected) =>
        Assert.Equal(expected, RecompDirectory.Newer(next, current));

    [Theory]
    [InlineData("gc", "luigi", "file.rvz")]
    [InlineData("x360", "skate3", "file.iso")]
    [InlineData("xbox", "openshao", "file.xiso")]
    [InlineData("3ds", "uprising", "file.cci")]
    [InlineData("nds", "ie1", "file.nds")]
    public void NativeTilesAcrossPlatforms(string system, string id, string name)
    {
        var game = new OptimizerGame { RecompId = id, SystemId = system, RomPath = "/card/" + name };
        Assert.Contains(SystemCatalog.Candidates(name), c => c.Id == system);
        if (system == "gc") DolphinInput.Bind(game);
        Assert.True(game.Ready && game.UseRecomp && game.ManageGamepads);
        var tile = SteamShortcuts.Build(game);
        Assert.Contains("/recomp/" + id + "/", tile.Exe);
        Assert.False(SteamCompat.NeedsProton(game));
        Assert.DoesNotContain("dolphin", tile.LaunchOptions);
        Assert.False(NativeRecomp.NeedsUpgrade(tile, game));
        tile.Exe = "/old/sesame-recomp";
        Assert.True(NativeRecomp.NeedsUpgrade(tile, game));
        game.SystemId = "n64";
        Assert.False(game.UseRecomp);
    }

    [Fact]
    public void RevisedProfileUpgradesTheShortcutEvenWhenTheArchiveIsUnchanged()
    {
        var game = new OptimizerGame { RecompId = "luigi", SystemId = "gc", RomPath = "/test.iso" };
        var tile = SteamShortcuts.Build(game);
        var hash = NativeRecomp.Catalog["luigi"].Sha256[..16];
        Assert.Contains($"/{hash}-r2/sesame-recomp", tile.Exe);
        Assert.False(NativeRecomp.NeedsUpgrade(tile, game));
        tile.Exe = tile.Exe.Replace("-r2/", "/");
        Assert.True(NativeRecomp.NeedsUpgrade(tile, game));
        Assert.Equal(NativeRecomp.Catalog["skate3"].Sha256[..16], NativeRecomp.Catalog["skate3"].InstallFolder);
    }

    [Fact]
    public void LatestRequiresSameProjectAndStableVersion()
    {
        const string repo = "sample/release";
        const string github = "https://github.com/sample/release/releases/tag/";
        Assert.Equal("v1.2.3", RecompDirectory.ReleaseTag(repo, new Uri(github + "v1.2.3")));
        Assert.Throws<InvalidDataException>(() => RecompDirectory.ReleaseTag(repo, null));
        Assert.Throws<InvalidDataException>(() => RecompDirectory.ReleaseTag("unrelated/name", new Uri(github + "v1.2.3")));
        Assert.Throws<InvalidDataException>(() => RecompDirectory.ReleaseTag(repo, new Uri(github + "v1.2.3?asset=bad")));
    }

    [Fact]
    public void ManualLinuxBuildKeepsItsOwnPathAndDoesNotGetForcedIntoProton()
    {
        const string path = "/home/deck/My Ports/Example";
        var game = ManualShortcutStore.ToGame(new ManualShortcut
            { Kind = "Game", Name = "Example", Exe = path, AddedByUser = true });
        Assert.Equal(path, LaunchComposer.ExePath(game.Target));
        Assert.True(game.ManageGamepads);
        game.VerifiedLinuxExecutable = path;
        Assert.False(SteamCompat.NeedsProton(game));
        game.Target = "/games/different.exe";
        Assert.True(SteamCompat.NeedsProton(game));
        Assert.False(game.ManageGamepads);
    }

    [Theory]
    [InlineData("ps1", true)]
    [InlineData("ps2", true)]
    [InlineData("ps3", true)]
    [InlineData("psp", true)]
    [InlineData("xbox", true)]
    [InlineData("dc", true)]
    [InlineData("saturn", true)]
    [InlineData("wii", false)]
    [InlineData("unknown", false)]
    public void GamepadManagementRespectsTheEmulatorAndLockedLaunches(string system, bool managesPads)
    {
        var game = new OptimizerGame { SystemId = system, RomPath = "/test.iso" };
        Assert.False(game.ManageGamepads);
        game.Target = "/usr/bin/emulator";
        Assert.Equal(managesPads, game.ManageGamepads);
        game.IsRetroArch = true;
        Assert.Equal(system != "wii", game.ManageGamepads);
        game.LaunchLocked = true;
        Assert.False(game.ManageGamepads);
    }

    [Fact]
    public void DeckPadMappingsFitInsideRemoteCommand()
    {
        Assert.True(NativeRecomp.ControllerMappings.Split('\n').Count(l => l.Contains("platform:Linux,")) >= 750);
        Assert.DoesNotContain("MAPPINGS = ''", NativeRecomp.PadScript());
        var script = NativeRecomp.Resource("recomp.py").Replace("# SESAME_PORT_INSTALLER", NativeRecomp.Resource("port-install.py"));
        var args = DeckClient.ShQuote(script) + DeckClient.ShQuote(NativeRecomp.PadScript());
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(args) < 115_000);
    }
}
