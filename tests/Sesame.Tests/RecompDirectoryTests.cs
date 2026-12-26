using Sesame.Models;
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
        Assert.Equal(NativeRecomp.Catalog.Count, profiles.Count);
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
    public void DeckPadMappingsFitInsideRemoteCommand()
    {
        Assert.True(NativeRecomp.ControllerMappings.Split('\n').Count(l => l.Contains("platform:Linux,")) >= 750);
        Assert.DoesNotContain("MAPPINGS = ''", NativeRecomp.PadScript());
        Assert.True(NativeRecomp.PadScript().Length + NativeRecomp.Resource("recomp.py").Length < 90000);
    }
}
