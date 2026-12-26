using Sesame.Models;
using Sesame.Services.GameOptimizer;
using Sesame.Services;
using Sesame.Services.Mii;

namespace Sesame.Tests;

public class WorkspaceTests
{
    [Theory]
    [InlineData("~/Games/../roms", "/home/deck/roms")]
    [InlineData("../../../../", "/")]
    [InlineData("../Save files/./", "/games/Save files")]
    [InlineData("/run//media/card", "/run/media/card")]
    public void NavigationResolvesHomeAndRelativePaths(string input, string expected) =>
        Assert.Equal(expected, FileWorkspace.Resolve(input, "/games/roms", "/home/deck"));

    [Fact]
    public void NewPathsStayInParentAndKeepConflicts()
    {
        foreach (var value in new[] { "", ".", "..", "foo/bar", "a\\b", "a\nb" })
            Assert.Throws<ArgumentException>(() => FileWorkspace.Child("/games", value));
        Assert.Equal("/games/A B", FileWorkspace.Child("/games", "A B"));
        Assert.Equal("file (3).sav", FileWorkspace.FreeName("file.sav", false, p => p is "file.sav" or "file (2).sav"));
        Assert.Equal("a.b (2)", FileWorkspace.FreeName("a.b", true, p => p == "a.b"));
    }

    [Fact]
    public void FileSearchCombinesAliasesRealNamesTypesAndVisibility()
    {
        RemoteItem[] items = [
            new() { Name = "Saves", IsDirectory = true },
            new() { Name = "0100123.sav", DisplayName = "Orbit", Size = 30 },
            new() { Name = ".backup.sav", Size = 400 },
            new() { Name = "Cover.png", Size = 80 },
            new() { Name = "Orbit.gba" }
        ];
        Assert.Same(items[1], Assert.Single(FileWorkspace.View(items, "orbit 010", 5, 0, false)));
        Assert.Same(items[4], Assert.Single(FileWorkspace.View(items, "", 2, 0, false)));
        Assert.Equal(new[] { items[0], items[3], items[1], items[4] }, FileWorkspace.View(items, null, 0, 2, false));
        Assert.Equal(2, FileWorkspace.View(items, "", 5, 0, true).Count);
        Assert.Contains("2 selected", FileWorkspace.Summary(5, 4, items.Take(2)));
    }

    [Fact]
    public void SettingsCoverAllSectionsAndMatchRelatedSearchTerms()
    {
        Assert.Equal(9, SettingsGuide.Find("").Count);
        Assert.Equal("Paths", Assert.Single(SettingsGuide.Find("SD roms")).Title);
        Assert.Equal("SteamGridDB", Assert.Single(SettingsGuide.Find("api KEY")).Title);
        Assert.True(SettingsGuide.ValidFolder(""));
        Assert.True(SettingsGuide.ValidFolder("/media/SD card/roms"));
        foreach (var invalid in new[] { "", "/", "//", "roms", "/roms/../etc", "C:\\games", "/a\nb" })
            Assert.False(SettingsGuide.ValidFolder(invalid, false));
    }

    [Fact]
    public async Task StoreDoesNotStartUnboundedSearchAtStartup()
    {
        var query = new StoreQuery(StoreGame.All, " a ", "All sources", "All", StoreSort.Popular);
        Assert.False(query.CanSearch);
        var results = new List<StorePageResult>();
        await new StoreBrowser(query).StartAsync(false, results.Add, CancellationToken.None);
        Assert.Empty(Assert.Single(results).Hits);
        Assert.False(results.Single().More);
    }

    [Fact]
    public void StoreKeepsVariantsAndEnrichesCopiesWithoutMutatingLibrary()
    {
        var game = new StoreGame { Name = "Orbit", System = "wii" };
        var catalog = new StoreGame { Name = "Orbit", System = "wii", GameBananaIds = [100] };
        var dutch = new StoreGame { Name = "Orbit", System = "wii", Variant = "NL" };
        var results = StoreBrowser.Games([catalog, dutch], [game]);
        Assert.Equal(3, results.Count);
        Assert.True(results[0].IsAll);
        Assert.NotSame(game, results[1]);
        Assert.Contains(100, results[1].GameBananaIds);
        Assert.Empty(game.GameBananaIds);
        Assert.True(results[2].IsTranslation);
    }

    [Theory]
    [InlineData("ROM-hack")]
    [InlineData("ROM hacks")]
    [InlineData("ROM-hacks")]
    public void StoreFiltersAndPlacementAgreeOnHackTypes(string kind)
    {
        var hit = new PackHit { Title = "Orbit", Author = "Blue", Source = "GameBanana", Kind = kind };
        var q = new StoreQuery(StoreGame.All, "blue ORBIT", "GameBanana", "ROM hacks", StoreSort.Title);
        Assert.True(q.LocalMatch(hit));
        Assert.False((q with { Source = "GBAtemp" }).Includes(hit));
        Assert.False((q with { Kind = "Mods" }).Includes(hit));
        Assert.False(PackPlacement.Supported("wii", null, hit));
    }

    [Fact]
    public void StoreSortsAndFiltersByLocalState()
    {
        var a = new PackHit { Title = "Zulu", Kind = "Sound" };
        var b = new PackHit { Title = "Alpha" };
        Assert.Same(b, StoreBrowser.Sorted([a, b], StoreSort.Title).First());
        Assert.False(StoreBrowser.Status(a, 2));
        Assert.True(new StoreQuery(StoreGame.All, "", "All sources", "Mods", StoreSort.Title).Includes(a));
        a.SetInstalled("/games/pack");
        Assert.True(StoreBrowser.Status(a, 1));
        Assert.True(StoreBrowser.Status(a, 2));
        Assert.False(StoreBrowser.Status(a, 3));
        Assert.Same(a, StoreBrowser.Sorted([a, b], StoreSort.Title).First());
    }

    [Theory]
    [InlineData("Save")]
    [InlineData("Saves")]
    public void SaveDirectoriesAreNeverTreatedAsIsolatedMods(string kind)
    {
        var record = new ModRecord { Kind = kind, OwnershipKind = PackOwnershipKind.IsolatedDirectory };
        Assert.Equal(PackOwnershipKind.Unknown, ModLibrary.EffectiveOwnership(record));
        record.OwnershipKind = PackOwnershipKind.ExactFiles;
        Assert.Equal(PackOwnershipKind.ExactFiles, ModLibrary.EffectiveOwnership(record));
    }

    [Fact]
    public void RemovingADownloadNeverDeletesAnExternalPatch()
    {
        var original = Path.GetTempFileName();
        try
        {
            var hit = new PackHit { Title = "Patch " + Guid.NewGuid().ToString("N"), Kind = "ROM-hack" };
            hit.SetDownloaded(original);
            new ModLibrary().DeleteLocalFiles(hit);
            Assert.True(File.Exists(original));
        }
        finally { File.Delete(original); }
    }

    [Theory]
    [InlineData("cover")]
    [InlineData("wide")]
    [InlineData("hero")]
    [InlineData("logo")]
    [InlineData("icon")]
    public void GalleryStoresOneChoiceAtATimeAndHonoursLocks(string kind)
    {
        var game = new OptimizerGame();
        var choice = new ArtworkChoice { Kind = kind, Url = "fixture" };
        byte[] image = [1, 2, 3];
        ArtworkGallery.SetPiece(game, choice, image);
        game.OptimizeLocked = true;
        ArtworkGallery.SetPiece(game, new ArtworkChoice { Kind = kind, Url = "later" }, [4]);
        var urls = new[] { game.SelectedGridUrl, game.SelectedWideUrl, game.SelectedHeroUrl, game.SelectedLogoUrl, game.SelectedIconUrl };
        var results = new[] { game.GridBytes, game.WideBytes, game.HeroBytes, game.LogoBytes, game.IconBytes };
        Assert.Equal("fixture", Assert.Single(urls.OfType<string>()));
        Assert.Same(image, Assert.Single(results.OfType<byte[]>()));
        Assert.Equal(kind is "cover" or "wide", game.HasArtwork);
    }

    [Fact]
    public void OnlyVerifiedSwitchGameCanReceiveMods()
    {
        var mod = new PackHit { Kind = "Mod" };
        Assert.False(PackPlacement.Supported("switch", null, mod));
        Assert.False(PackPlacement.Supported("switch", "01../invalidpath", mod));
        Assert.True(PackPlacement.Supported("switch", "0100000012345678", mod));
        Assert.False(PackPlacement.Supported("switch", "0100000012345678", new PackHit { Kind = "Save" }));
    }

    [Fact]
    public void UnrecognizedTexturesAreStagedAwayFromActiveFolders()
    {
        var folder = Directory.CreateTempSubdirectory("sesame-test-");
        try
        {
            var file = Path.Combine(folder.FullName, "unknown.png");
            File.WriteAllBytes(file, [1, 2, 3]);
            var game = new StoreGame { Name = "Orbit", System = "wii" };
            var hit = new PackHit { Kind = "Texture pack", Title = "Orbit" };
            var plan = PackPlacement.Prepare(hit, game, new AppCatalog(), file);
            Assert.Equal(PackActivationState.Staged, plan.State);
            Assert.Contains("_incoming", plan.Destination);
            Assert.StartsWith(plan.Destination + "/", Assert.Single(plan.Files).RemotePath);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(MiiTargetKind.Wii)]
    [InlineData(MiiTargetKind.Eden)]
    public void MiiUndoIncludesBodyRemovalAndSelectionButNeverChangesLiveData(MiiTargetKind kind)
    {
        using var client = new DeckClient();
        var service = new MiiService(client);
        var bytes = kind == MiiTargetKind.Wii ? MiiFormatWii.CreateEmptyDatabase() : MiiFormatSwitch.CreateEmptyDatabase();
        var original = bytes.ToArray();
        var live = new MiiTargetState(new MiiOperationSnapshot(kind, "/test", "id", "host"),
            MiiCapability.ReadOnlyVerified, "ok", bytes, "fixture", []);
        var history = new MiiHistory();
        var added = history.Change(live, null, service.AddBasicDraft(live, "Mii 1"));
        Assert.Equal("Mii 2", MiiHistory.NextName(added.Slots));
        var slot = Assert.Single(added.Slots).Slot;
        var body = service.GetAppearance(added, slot);
        body.Height = 89;
        body.Build = 45;
        var changed = history.Change(added, slot, service.UpdateAppearanceDraft(added, slot, body));
        var deleted = history.Change(changed, slot, service.RemoveDraft(changed, slot));
        Assert.Empty(deleted.Slots);
        var undo = history.Move(deleted, null, false);
        Assert.Equal(slot, undo.Slot);
        Assert.Equal(89, service.GetAppearance(undo.State, slot).Height);
        Assert.Same(deleted, history.Move(undo.State, slot, true).State);
        var restored = history.Move(deleted, null, false).State;
        var renamed = history.Change(restored, slot, service.RenameDraft(restored, slot, "Another"));
        Assert.False(history.CanRedo);
        Assert.Throws<InvalidOperationException>(() => history.Change(renamed, slot, renamed with { SourceSha256 = "new" }));
        Assert.Equal(original, live.Database);
        Assert.False(live.IsDraft);
    }

    [Fact]
    public void FoldersCannotBeCopiedIntoThemselves()
    {
        var path = Path.Combine(Path.GetTempPath(), "Orbit");
        Assert.Throws<IOException>(() => FileWorkspace.CheckDestination(path, path));
        Assert.Throws<IOException>(() => FileWorkspace.CheckDestination(path, Path.Combine(path, "child")));
        FileWorkspace.CheckDestination(path, path + " copy");
    }

    [Fact]
    public void BrowseUsesTitleSystemAliasAndLaunchPath()
    {
        var game = new StoreGame { Name = "Orbit", System = "wii", Aliases = ["Star"] };
        Assert.Same(game, Assert.Single(StoreBrowser.FindGames([StoreGame.All, game], "STAR wii")));
        Assert.True(LibraryManager.Matches(new GameEntry { DisplayName = "Orbit", System = "wii", TitleId = "ABC" }, "abc WII"));
        Assert.True(LibraryManager.Matches(new OptimizerGame { DisplayName = "Reader", Target = "/bin/flatpak" }, 0, null, "FLAT reader"));
    }

    private sealed class DownloadFixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            HttpContent content = request.RequestUri!.AbsolutePath switch
            {
                "/html" => new StringContent("<html>error</html>", System.Text.Encoding.UTF8, "text/html"),
                "/empty" => new ByteArrayContent([]),
                _ => new ByteArrayContent([1, 2, 3])
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        }
    }

    [Fact]
    public async Task StoreDownloadKeepsOriginalAndCleansUpCancelledOrInvalidFiles()
    {
        var folder = Directory.CreateTempSubdirectory("sesame-download-");
        try
        {
            using var client = new HttpClient(new DownloadFixture());
            var store = new PackStore(client);
            PackHit Hit(string part) => new() { DownloadUrl = "https://example.invalid/" + part, FileName = "sample.zip" };
            var original = Path.Combine(folder.FullName, "sample.zip");
            File.WriteAllText(original, "original");
            var downloaded = await store.DownloadAsync(Hit("file"), folder.FullName);
            Assert.Equal("sample (2).zip", Path.GetFileName(downloaded));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(downloaded));
            foreach (var part in new[] { "html", "empty" })
                await Assert.ThrowsAsync<InvalidDataException>(() => store.DownloadAsync(Hit(part), folder.FullName));
            using var cancel = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.DownloadAsync(Hit("abort"), folder.FullName, cancel.Token, (_, _, _) => cancel.Cancel()));
            Assert.Equal("original", File.ReadAllText(original));
            Assert.Equal(2, folder.GetFiles().Length);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(MiiTargetKind.Wii)]
    [InlineData(MiiTargetKind.Eden)]
    public void EveryProportionControlRoundTripsAtBothLimits(MiiTargetKind kind)
    {
        using var client = new DeckClient();
        var service = new MiiService(client);
        var bytes = kind == MiiTargetKind.Wii ? MiiFormatWii.CreateEmptyDatabase() : MiiFormatSwitch.CreateEmptyDatabase();
        var live = new MiiTargetState(new MiiOperationSnapshot(kind, "/test", "id", "host"),
            MiiCapability.ReadOnlyVerified, "ok", bytes, "fixture", []);
        var state = service.AddBasicDraft(live, "Orbit");
        var slot = Assert.Single(state.Slots).Slot;
        var fields = MiiAdjustment.For(kind).ToList();
        Assert.True(fields.Count >= 20);
        foreach (var max in new[] { false, true })
        {
            var appearance = service.GetAppearance(state, slot);
            foreach (var field in fields) field.Write(appearance, max ? field.Maximum : field.Minimum);
            var edited = service.UpdateAppearanceDraft(state, slot, appearance);
            var result = service.GetAppearance(edited, slot);
            foreach (var field in fields) Assert.Equal(field.Read(appearance), field.Read(result));
        }
    }
}
