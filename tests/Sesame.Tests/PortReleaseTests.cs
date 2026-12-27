using Sesame.Models;
using Sesame.Services.GameOptimizer;
using System.Text.Json;

namespace Sesame.Tests;

public class PortReleaseTests
{
    const string Repo = "example/software";
    static readonly string Hash = new('a', 64);
    static PortProfile? Generate(params string[] names) =>
        PortReleases.Generate("Example", "PS2", new(Repo, "v1.0", names.Select(n => new PortReleases.Asset(n, Hash)).ToArray()));

    [Fact]
    public void PrefersDeckAndFailsClosedWhenAmbiguous()
    {
        Assert.Equal("Demo-Steam_Deck.tar.gz", Generate("Demo.AppImage", "Demo-Steam_Deck.tar.gz", "Demo-linux.zip")?.Asset);
        Assert.Equal("Demo.AppImage", Generate("Demo.AppImage", "Demo-arm64.AppImage", "Demo-linux.zip")?.Asset);
        Assert.Null(Generate("Foo-linux.zip", "Bar-linux.zip"));
        Assert.Null(Generate("Demo-Windows.zip", "Demo-linux-server.zip", "source-linux.tar.gz", "Demo-linux-arm.tar.gz",
            "x86-Linux.zip", "linux-Win-amd64.zip", "Demo-linux.sh", "mod-linux-ppc.tar.gz", "Demo-linux.tar.zst"));
        Assert.Equal("farm-linux.zip", Generate("farm-linux.zip", "farm-editor-linux.zip")?.Asset);
    }

    [Fact]
    public void ChecksPublisherAndBindsDigestToTheRightFile()
    {
        var prefix = "/example/software/releases/download/v1.0/";
        var html = $"<li class=\"asset\"><a href=\"{prefix}Demo.AppImage\">Demo</a></li>" +
                   $"<li class=\"asset\"><a href=\"{prefix}Demo-linux.zip\">zip</a>sha256:{Hash}</li>" +
                   $"<li class=\"asset\"><a href=\"/other/fork/releases/download/v1.0/Game.AppImage\"></a>sha256:{Hash}</li>";
        var r = PortReleases.ParseRelease(Repo, "v1.0", html);
        Assert.Equal(2, r.Assets.Length);
        Assert.Null(PortReleases.Generate("Demo", "PS2", r));
        Assert.Empty(PortReleases.ParseRelease(Repo, "v2.0", html).Assets);
        Assert.Equal(Hash, PortReleases.Generate("Demo", "PS2", r with { Assets = [r.Assets[1]] })?.Sha256);
    }

    [Fact]
    public void ApiFallbackOnlyAcceptsTaggedAssetsFromTheSameProject()
    {
        var url = "https://github.com/example/software/releases/download/v1.0/Demo.AppImage";
        string Json(bool draft, string path) => JsonSerializer.Serialize(new
        {
            tag_name = "v1.0", draft, assets = new[] { new { name = "Demo.AppImage", browser_download_url = path, digest = "sha256:" + Hash } }
        });
        var result = PortReleases.ParseApi(Repo, "v1.0", Json(false, url));
        Assert.Equal(Hash, Assert.Single(result.Assets).Sha256);
        Assert.Empty(PortReleases.ParseApi(Repo, "v1.0", Json(false, url.Replace("example", "other"))).Assets);
        Assert.Throws<InvalidDataException>(() => PortReleases.ParseApi(Repo, "v1.0", Json(true, url)));
        Assert.Throws<InvalidDataException>(() => PortReleases.ParseApi(Repo, "v1.1", Json(false, url)));
    }

    [Fact]
    public void CachedPicksCannotProvideCommandOrInstallPath()
    {
        var p = Generate("Demo.AppImage")!;
        Assert.True(p.IsValid);
        Assert.False((p with { Repo = "example/../x" }).IsValid);
        Assert.False((p with { Title = "bad\nname" }).IsValid);
        Assert.False((p with { Tag = "v2?test" }).IsValid);
        Assert.False((p with { Asset = "../../Bad.AppImage" }).IsValid);
        Assert.False((p with { Sha256 = new string('z', 64) }).IsValid);
        Assert.False((p with { BaseId = "skate3" }).IsValid);
        var json = JsonSerializer.Serialize(p);
        Assert.DoesNotContain("Folder", json);
        Assert.Equal(p, JsonSerializer.Deserialize<PortProfile>(json));
    }

    [Fact]
    public void StandaloneUpdatePreservesSteamReferenceAndControllerChoice()
    {
        var p = Generate("Demo.AppImage")!;
        var entry = new RecompDirectory.Row("", "", null, false, false, true, true) { Profile = p };
        var g = RecompDirectory.Queue(entry, null);
        Assert.True(g.UseRecomp && g.Ready && g.ManageGamepads && g.Selected);
        Assert.False(SteamCompat.NeedsProton(g));
        var old = SteamShortcuts.Build(g);
        Assert.Contains(p.Folder, old.Exe);
        Assert.Contains(NativeRecomp.Marker(p.StandalonePath), old.LaunchOptions);
        var next = p with { Tag = "v1.1", Sha256 = new string('b', 64) };
        g.AutoGamepads = false;
        Assert.Same(g, RecompDirectory.Queue(entry with { Profile = next }, g));
        Assert.True(NativeRecomp.NeedsUpgrade(old, g));
        var changed = SteamShortcuts.Build(g);
        Assert.Contains(NativeRecomp.Marker(p.StandalonePath), changed.LaunchOptions);
        Assert.Contains("--manual", changed.LaunchOptions);
        Assert.NotEqual(old.Exe, changed.Exe);
        Assert.False(NativeRecomp.NeedsUpgrade(changed, g));
        var shortcuts = new List<SteamShortcut> { old };
        var id = old.AppId;
        SteamShortcuts.Upsert(shortcuts, changed, overwrite: false);
        Assert.Equal(id, Assert.Single(shortcuts).AppId);
        Assert.Equal(id, changed.AppId);
        Assert.Equal(changed.Exe, old.Exe);
    }

    [Fact]
    public void SourceChoiceHonorsSystemAndLocks()
    {
        var p = Generate("Demo.AppImage")!;
        var row = new RecompDirectory.Row("", "", null, false, false, true, true) { Profile = p };
        var ok = new OptimizerGame { SystemId = "ps2", RomPath = "/test/demo.iso" };
        var other = new OptimizerGame { SystemId = "x360", RomPath = "/test/other.iso" };
        var locked = new OptimizerGame { SystemId = "ps2", OptimizeLocked = true, RomPath = "/test/locked.iso" };
        Assert.Same(ok, Assert.Single(RecompDirectory.Sources(row, [ok, other, locked])));
        Assert.Throws<InvalidOperationException>(() => RecompDirectory.Queue(row, other));
        Assert.Throws<InvalidOperationException>(() => RecompDirectory.Queue(row, locked));
        Assert.False(ok.UseRecomp);
        Assert.Same(ok, RecompDirectory.Queue(row, ok));
        Assert.True(ok.UseRecomp);
        Assert.Equal("/test/demo.iso", ok.RomPath);
    }

    [Fact]
    public void GeneratedAdapterUpdatesStillRequireMatchingDump()
    {
        var row = RecompDirectory.Browse("", 1).First(r => r.Adapter == "luigi");
        var p = new PortProfile(NativeRecomp.Catalog["luigi"].Repo, "v8.0", "Game-linux.zip", Hash, "Test", "GameCube", "luigi");
        row = row with { Profile = p };
        Assert.Throws<InvalidOperationException>(() => RecompDirectory.Queue(row, null));
        var g = new OptimizerGame { RecompId = "luigi", SystemId = "gc", RomPath = "/test.iso" };
        RecompDirectory.Queue(row, g);
        Assert.Equal("v8.0", NativeRecomp.Match(g)!.Tag);
        g.RecompId = "!luigi";
        Assert.Null(NativeRecomp.Match(g));
    }
}
