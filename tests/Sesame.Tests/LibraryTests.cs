using System.Text.Json;
using Sesame.Models;
using Sesame.Services;
using Sesame.Services.GameOptimizer;
using SkiaSharp;

namespace Sesame.Tests;

public class LibraryTests
{
    private static ScanFile FileRow(string path, string? manifest = null, params string[] entries) => new()
    {
        Path = path, Folder = DeckClient.Parent(path), Name = Path.GetFileName(path),
        Manifest = manifest, Entries = entries.Length == 0 ? null : entries
    };

    [Fact]
    public void MixedFilesUseTheirOwnSystemWithoutRelocation()
    {
        var games = RomScan.ResolveFiles([
            FileRow("/roms/One.nes"),
            FileRow("/roms/Some folder/More/Wrong/N64/Two.gba"),
            FileRow("/roms/Some folder/PlayStation 2/Extra/Three.iso"),
            FileRow("/roms/Four [PSP].iso"),
            FileRow("/roms/notes.doc"), FileRow("/roms/README.md"), FileRow("/roms/cover.png"),
            FileRow("/roms/One.nes")
        ]);
        Assert.Equal(4, games.Count);
        Assert.Equal("nes", games.Single(g => g.FileName == "One.nes").SystemFolder);
        Assert.Equal("gba", games.Single(g => g.FileName == "Two.gba").SystemFolder);
        Assert.Equal("ps2", games.Single(g => g.FileName == "Three.iso").SystemFolder);
        Assert.Equal("psp", games.Single(g => g.FileName == "Four [PSP].iso").SystemFolder);
        Assert.Contains(games, g => g.FullPath == "/roms/Some folder/More/Wrong/N64/Two.gba");
    }

    [Fact]
    public void ZipMetadataResolvesBothTitleAndPlatform()
    {
        var games = RomScan.ResolveFiles([
            FileRow("/roms/0001.zip", null, "docs/readme.txt", "folder/Deep_Sky (Europe) (En,Fr,De).sfc"),
            FileRow("/roms/patch.zip", null, "docs/readme.txt", "patch.ips")
        ]);
        var game = Assert.Single(games);
        Assert.Equal("snes", game.SystemFolder);
        Assert.Equal("Deep Sky", GameLibrary.LibraryTitle(game, new AppCatalog()));
    }

    [Fact]
    public void UncertainImagesNeedReviewUntilExplicitChoice()
    {
        var image = FileRow("/inbox/Classic.iso");
        Assert.Null(SystemCatalog.FromExtension(image.Name));
        Assert.Equal(RomScan.Review, RomScan.ResolveFiles([image]).Single().SystemFolder);
        Assert.Equal(RomScan.Review, RomScan.ResolveFiles([image], _ => "nes").Single().SystemFolder);
        Assert.Equal("ps2", RomScan.ResolveFiles([image], _ => "ps2").Single().SystemFolder);
        image.Header = new string('0', 56) + "c2339f3d";
        Assert.Equal("gc", RomScan.ResolveFiles([image]).Single().SystemFolder);
        var unknown = new OptimizerGame { SystemId = RomScan.Review, Target = "arbitrary", Selected = true };
        Assert.False(unknown.Selected);
        Assert.False(unknown.Ready);
        Assert.True(unknown.NeedsReview);
    }

    [Fact]
    public void PlaylistSuppressesOnlyReferencedDiscsAndTracks()
    {
        var games = RomScan.ResolveFiles([
            FileRow("/mix/psx/Book.m3u", "# M3U\r\n./A.cue\nDiscs/B.chd"),
            FileRow("/mix/psx/A.cue", "FILE \"A (Track 01).bin\" BINARY\n  TRACK 01 MODE1/2352"),
            FileRow("/mix/psx/A (Track 01).bin"), FileRow("/mix/psx/Discs/B.chd"),
            FileRow("/mix/psx/Other.iso"), FileRow("/mix/psx/Other (Track 01).bin"),
            FileRow("/mix/psx/More.chd"), FileRow("/mix/psx/Game.cue", "FILE \"Game.bin\" BINARY"),
            FileRow("/mix/psx/Game.bin")
        ]);
        Assert.Equal(new[] { "Book.m3u", "Game.cue", "More.chd", "Other (Track 01).bin", "Other.iso" },
            games.Select(g => g.FileName));
    }

    [Fact]
    public void AlternateFormatsPreserveDiscsVersionsAndDifferentFolders()
    {
        var files = new[] { "PS2/Book (Disc 1).iso", "PS2/Book (Disc 1).chd", "PS2/Book (Disc 2).iso",
            "PS2/Book (NL).iso", "PS2/extra/Book (Disc 1).iso", "PS2/Book 2.iso" };
        var hits = RomScan.PickPrimary(RomScan.ResolveFiles(files.Select(f => FileRow("/roms/" + f)))).ToList();
        Assert.Equal(5, hits.Count);
        Assert.Contains(hits, g => g.FileName.EndsWith(".chd"));
        var catalog = new AppCatalog();
        Assert.Contains(hits, g => GameLibrary.LibraryTitle(g, catalog) == "Book (Disc 2)");
        Assert.Contains(hits, g => GameLibrary.LibraryTitle(g, catalog) == "Book (NL)");
    }

    [Theory]
    [InlineData("0042 - Planet, The (USA) (Rev 1) [!].sfc", "The Planet")]
    [InlineData("Moon_Quest [0100123456789ABC][v65536][BASE].nsp", "Moon Quest")]
    [InlineData("Deep.Space.2 (En,Fr,De,Es,It,Nl) (World).gb", "Deep Space 2")]
    [InlineData("Deep.Space.3 (Final Edition).gb", "Deep Space 3 Final Edition")]
    [InlineData("Run! (NL).gba", "Run! (NL)")]
    [InlineData("Arcade (USA, Europe) [PS2].iso", "Arcade")]
    public void CleanTitlePreservesMeaningfulVariants(string input, string expected) =>
        Assert.Equal(expected, RomNameCleaner.Clean(input));

    [Fact]
    public void ArtworkDoesNotChooseASequelOrAnUnrelatedVerifiedHit()
    {
        using var data = JsonDocument.Parse("""
            [{"id":1,"name":"Orbit 2","verified":true,"types":["SNES"]},
             {"id":2,"name":"Interstellar","verified":true,"release_date":2022,"types":["SNES"]},
             {"id":3,"name":"Orbit™"}]
            """);
        var profile = SystemCatalog.FromFolder("snes")!;
        Assert.Equal(3, ArtworkClient.PickGameId(data.RootElement, "Orbit", profile));
        Assert.Null(ArtworkClient.PickGameId(data.RootElement, "Orbit 3", profile));
        var game = new OptimizerGame { DisplayName = "Orbit", SystemName = "SNES", SearchQuery = "Orbit SNES" };
        Assert.Equal("Orbit", ArtworkClient.ArtworkSearchQuery(game));
        game.SearchQuery = "My saved query";
        Assert.Equal(game.SearchQuery, ArtworkClient.ArtworkSearchQuery(game));
    }

    [Fact]
    public async Task OfflineCoverLookupPreservesExistingImages()
    {
        var paths = LibraryPaths.Current;
        var before = paths.AutoCovers;
        try
        {
            paths.AutoCovers = false;
            var game = new OptimizerGame { GridBytes = [1, 2, 3], SelectedGridUrl = "chosen", HasArtwork = true };
            Assert.True(await ArtworkClient.LoadCoverAsync(game, CancellationToken.None));
            Assert.False(await ArtworkClient.LoadCoverAsync(new OptimizerGame(), CancellationToken.None));
            Assert.Equal("chosen", game.SelectedGridUrl);
            Assert.Equal(new byte[] { 1, 2, 3 }, game.GridBytes);
        }
        finally { paths.AutoCovers = before; }
    }

    [Fact]
    public void SteamMasksRenderCorrectSizeAndDoNotStack()
    {
        var system = SystemCatalog.FromFolder("gba")!;
        using var source = new SKBitmap(300, 450);
        source.Erase(SKColors.Coral);
        var first = CoverMask.Portrait(CoverMask.Png(source), system, translation: true);
        using var second = CoverMask.Decode(CoverMask.Portrait(first, system, translation: true));
        Assert.NotNull(second);
        Assert.Equal(600, second.Width);
        Assert.Equal(900, second.Height);
        Assert.Equal(SKColors.Coral, second.GetPixel(300, 145));
        Assert.Equal(SKColors.Coral, second.GetPixel(300, 760));
        Assert.Null(CoverMask.Decode([1, 2, 3]));
    }

    [Fact]
    public void FiltersAndDuplicateHandlingFavorExistingSteamEntry()
    {
        var first = new OptimizerGame { SystemId = "gba", DisplayName = "Run", RomPath = "/card/Run.gba", Target = "emulator" };
        var other = new OptimizerGame { SystemId = "gba", DisplayName = "Run", RomPath = "/home/Run.gba", InSteam = true, Target = "emulator" };
        LibraryManager.MarkDuplicates([first, other]);
        Assert.True(first.Duplicate);
        Assert.False(first.Selected);
        Assert.True(LibraryManager.Matches(first, 1, null, "run card"));
        Assert.False(LibraryManager.Matches(first, 3, null, ""));
        Assert.True(LibraryManager.Matches(other, 4, "All systems", "run"));
        other.OptimizeLocked = true;
        Assert.False(other.Ready);
        Assert.False(other.Selected);
    }

    [Fact]
    public void ExternalShortcutsWithIdenticalPathsAndIdsAreNeverClaimed()
    {
        var original = new SteamShortcut { AppName = "Orbit", AppId = 42, Exe = "/home/deck/Hydra/Orbit/game.exe" };
        var list = new List<SteamShortcut> { original };
        var added = new SteamShortcut { AppName = original.AppName, Exe = original.Exe, AppId = 42,
            RomPath = original.Exe, ShortcutPath = SteamShortcuts.OwnerTag };
        SteamShortcuts.Upsert(list, added, true);
        Assert.Equal(2, list.Count);
        Assert.False(SteamShortcuts.IsOwned(original));
        Assert.NotEqual(added.AppId, original.AppId);
        Assert.Equal("Orbit", original.AppName);
        SteamShortcuts.Upsert(list, added, true);
        Assert.Equal(2, list.Count);
    }

    [Fact]
    public void ExtraSourcesAreDeduplicatedAndDoNotBecomeInstallFolders()
    {
        var paths = LibraryPaths.Current;
        var old = paths.ScanFolders;
        try
        {
            paths.ScanFolders = LibraryPaths.ParseScanFolders("/card/Collection/\n/card/Collection\n/\n../no\nrelative\n" + paths.HydraRoot);
            Assert.Equal(new[] { paths.RomsRoot, "/card/Collection" }, RomScan.ConfiguredRootsForTests(new AppCatalog()));
            Assert.DoesNotContain("/card/Collection", paths.FolderPaths());
        }
        finally { paths.ScanFolders = old; }
    }

    [Fact]
    public void IncompleteWalkerCannotMasqueradeAsEmptyLibrary()
    {
        Assert.Throws<InvalidDataException>(() => RomScan.ParseOutput(""));
        Assert.Empty(RomScan.ParseOutput("SESAME-END\n"));
    }

    [Fact]
    public void ExistingMetadataOverridesObscureFilenames()
    {
        var row = FileRow("/roms/a12.z64");
        row.Title = "The Valley";
        row.Cover = "/roms/images/valley.png";
        var file = Assert.Single(RomScan.ResolveFiles([row]));
        Assert.Equal("The Valley", GameLibrary.LibraryTitle(file, new AppCatalog()));
        Assert.Equal(row.Cover, file.CoverPath);
        Assert.Equal("a12.z64", file.FileName);
    }

    [Fact]
    public void ArtworkMatchingRetainsInternationalTitles()
    {
        Assert.Equal("星空", ArtworkClient.MatchKey("星空"));
        Assert.NotEqual(ArtworkClient.MatchKey("星空"), ArtworkClient.MatchKey("夜空"));
        Assert.Equal(ArtworkClient.MatchKey("The Café"), ArtworkClient.MatchKey("Cafe"));
    }

    [Fact]
    public void ImportKeepsRelativePathsAndOnlyMatchingImages()
    {
        var root = Directory.CreateTempSubdirectory("sesame-test-");
        try
        {
            var folder = root.CreateSubdirectory("Games");
            var child = folder.CreateSubdirectory("More");
            foreach (var name in new[] { "Book.nes", "Book.jpg", "Personal.jpg", "Notes.md", "Start.exe" })
                File.WriteAllText(Path.Combine(folder.FullName, name), "data");
            var childFile = Path.Combine(child.FullName, "Book.gba");
            File.WriteAllText(childFile, "data");
            var plan = LibraryImport.Plan([folder.FullName, childFile], "/collection");
            Assert.Equal(3, plan.Count);
            Assert.Equal(2, plan.Count(x => x.IsGame));
            Assert.Contains(plan, f => f.Destination == "/collection/Inbox/Games/More/Book.gba");
            Assert.Contains(plan, f => f.Destination == "/collection/Inbox/Games/Book.jpg");
            Assert.True(File.Exists(childFile));
            Assert.Throws<InvalidOperationException>(() => LibraryImport.Plan([folder.FullName], "/"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void SingleDropIncludesMatchingCoverAndReferencedTracks()
    {
        var root = Directory.CreateTempSubdirectory("sesame-test-");
        try
        {
            var dir = root.CreateSubdirectory("games").FullName;
            File.WriteAllText(Path.Combine(root.FullName, "private.bin"), "local");
            var list = Path.Combine(dir, "Story.m3u");
            File.WriteAllText(list, "Disc 1.cue\n../private.bin\n");
            File.WriteAllText(Path.Combine(dir, "Disc 1.cue"), "FILE \"Data.bin\" BINARY\nFILE \"Music.wav\" WAVE");
            foreach (var name in new[] { "Story-cover.jpg", "Data.bin", "Music.wav", "Track002.wav", "Holiday.png" })
                File.WriteAllText(Path.Combine(dir, name), "data");
            var files = LibraryImport.Plan([list], "/roms");
            Assert.Equal(new[] { "Data.bin", "Disc 1.cue", "Music.wav", "Story-cover.jpg", "Story.m3u" },
                files.Select(f => Path.GetFileName(f.Source)).Order(StringComparer.Ordinal));
            Assert.DoesNotContain(LibraryImport.Plan([dir], "/roms"), f => f.Source.EndsWith("Track002.wav"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void ResolvingALaunchChoiceUpdatesTheSelectionControl()
    {
        var game = new OptimizerGame { Target = "/bin/play", LaunchChoices = [new(), new()] };
        Assert.False(game.CanInclude);
        var changed = new List<string?>();
        game.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        game.ChosenLaunch = "first";
        Assert.True(game.CanInclude);
        Assert.Contains(nameof(OptimizerGame.CanInclude), changed);
    }

    [Fact]
    public void ExternalEntriesAreOptInAndDoNotMatchBySubstring()
    {
        var existing = new SteamShortcut { LaunchOptions = "--rom=\"/games/Story.nes.bak\"" };
        Assert.False(SteamShortcuts.MentionsRom(existing, "/games/Story.nes"));
        Assert.True(SteamShortcuts.MentionsRom(existing, "/games/Story.nes.bak"));
        var game = new OptimizerGame { DisplayName = "Story", Target = "/bin/run", Status = "External shortcut" };
        LibraryManager.MarkDuplicates([game]);
        Assert.True(game.NeedsReview);
        Assert.False(game.Selected);
        Assert.True(game.CanInclude);
    }

    [Fact]
    public void PcGameAndRomWithSameTitleRemainSeparateAndKeepCustomTags()
    {
        var rom = new SteamShortcut { AppName = "Orbit", AppId = 41, Exe = "/bin/emulator",
            LaunchOptions = "\"/roms/Orbit.nes\"", ShortcutPath = SteamShortcuts.OwnerTag };
        rom.Tags.Add("Favourites");
        var list = new List<SteamShortcut> { rom };
        var pc = new SteamShortcut { AppName = "Orbit", AppId = 42, Exe = "/home/deck/Hydra/Orbit/game.exe",
            RomPath = "/home/deck/Hydra/Orbit/game.exe", ShortcutPath = SteamShortcuts.OwnerTag };
        SteamShortcuts.Upsert(list, pc, true);
        Assert.Equal(2, list.Count);
        var update = new SteamShortcut { RomPath = "/roms/Orbit.nes", AppName = "Changed", Exe = rom.Exe,
            LaunchOptions = rom.LaunchOptions, ShortcutPath = SteamShortcuts.OwnerTag };
        update.Tags.Add("NES");
        SteamShortcuts.Upsert(list, update, false);
        Assert.Equal(2, list.Count);
        Assert.Equal("Orbit", rom.AppName);
        Assert.Contains("Favourites", rom.Tags);
    }

    [Fact]
    public void LibretroIndexFindsRevisionsWithoutGuessingSequels()
    {
        var catalogue = new LibretroCovers(["Orbit 2 (World).png", "Orbit (Japan).png", "Orbit (World) (Rev 1).png",
            "Orbit (Europe) (En,Fr,De).png", "Lost Moon, The (USA).png", "../Personal.png"]);
        Assert.Equal("Orbit (World) (Rev 1).png", catalogue.Find("orbit", "Orbit"));
        Assert.Equal("Orbit (Japan).png", catalogue.Find("Orbit", "Orbit (Japan)"));
        Assert.Equal("Orbit (Europe) (En,Fr,De).png", catalogue.Find("Orbit", "Orbit (Europe)"));
        Assert.Equal("Lost Moon, The (USA).png", catalogue.Find("The Lost Moon", ""));
        Assert.Null(catalogue.Find("Orbit 3", ""));
        Assert.Null(catalogue.Find("Personal", ""));
    }

    [Fact]
    public void SquareBoxArtKeepsBothEdgesWhenMasked()
    {
        using var source = new SKBitmap(300, 300);
        using var canvas = new SKCanvas(source);
        canvas.Clear(SKColors.Coral);
        using var brush = new SKPaint { Color = SKColors.Cyan };
        canvas.DrawRect(0, 0, 10, 300, brush);
        canvas.DrawRect(290, 0, 10, 300, brush);
        using var portrait = CoverMask.Decode(CoverMask.Portrait(CoverMask.Png(source), SystemCatalog.FromFolder("gb")!));
        Assert.NotNull(portrait);
        Assert.Equal(SKColors.Cyan, portrait.GetPixel(5, 450));
        Assert.Equal(SKColors.Cyan, portrait.GetPixel(590, 450));
    }
}
