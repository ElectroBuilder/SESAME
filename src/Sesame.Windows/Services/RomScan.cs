using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.IO;
using System.Text.RegularExpressions;
using Sesame.Models;
using Sesame.Services.GameOptimizer;

namespace Sesame.Services;

public sealed class RomSystemFolder
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string Path { get; init; } = "";
    public string SystemId { get; init; } = "";
}

public sealed class RomFileHit
{
    public string SystemFolder { get; init; } = "";
    public string SystemLabel { get; init; } = "";
    public string FileName { get; init; } = "";
    public string FullPath { get; init; } = "";
    public string? LocalTitle { get; init; }
    public string? CoverPath { get; init; }
    public string? InnerFileName { get; init; }
}

internal sealed class ScanFile
{
    public string Path { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Title { get; set; }
    public string? Cover { get; set; }
    public string[]? Entries { get; set; }
    public string? Header { get; set; }
    public string? Manifest { get; set; }
}

public static class RomScan
{
    public const string Review = "review";
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "downloaded_media", "media", "images", "videos", "screenshots", "manuals", "mods",
        "covers", "boxart", "fanart", "marquees", "cache", "sys", "bios", "keys", "cheats",
        "codes", "saves", "savestates", "textures", "nand", "updates", "dlc", "firmware",
        "node_modules", "compatdata", "shadercache", "steamapps"
    };

    internal static bool SkipDirectory(string name) => SkipDirs.Contains(name);

    private static readonly HashSet<string> Extensions = SystemCatalog.All.SelectMany(p => p.Extensions)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<RomSystemFolder> Systems { get; private set; } = [];

    public static IReadOnlyList<RomFileHit> ListFiles(DeckClient client, AppCatalog catalog)
    {
        var roots = RomRoots(catalog).ToList();
        List<ScanFile> rows;
        try
        {
            using var reader = new StreamReader(typeof(RomScan).Assembly.GetManifestResourceStream("Sesame.rom-scan.py")!);
            var args = new[] { reader.ReadToEnd().Replace("\r\n", "\n"), string.Join(",", SkipDirs),
                string.Join(",", Extensions) }.Concat(roots);
            var output = client.Execute("python3 -c " + string.Join(" ", args.Select(DeckClient.ShQuote)), 90);
            rows = ParseOutput(output);
        }
        catch
        {
            rows = WalkSftp(client, roots);
        }

        var paths = LibraryPaths.Current;
        var hits = ResolveFiles(rows, path => paths.SystemChoices.GetValueOrDefault(LibraryPaths.ChoiceKey(client, path)));
        Systems = hits.Select(f => (f.SystemFolder, Path: DeckClient.Parent(f.FullPath)))
            .Where(x => SystemCatalog.FromFolder(x.Path)?.Id == x.SystemFolder)
            .Distinct().Select(x => new RomSystemFolder
            {
                Key = x.SystemFolder, SystemId = x.SystemFolder, Path = x.Path, Label = SidebarName(x.SystemFolder)
            }).OrderBy(x => x.Label).ToList();
        return hits;
    }

    internal static List<ScanFile> ParseOutput(string output)
    {
        var files = new List<ScanFile>();
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            if (line == "SESAME-END") return files;
            if (line.StartsWith('{') && JsonSerializer.Deserialize<ScanFile>(line) is { } row)
                files.Add(row);
        }
        throw new InvalidDataException("Incomplete ROM scan.");
    }

    public static string DisplayCode(string folder)
    {
        var profile = SystemCatalog.FromFolder(folder);
        if (profile is null)
            return string.IsNullOrWhiteSpace(folder) ? "?" : folder.ToUpperInvariant();
        return profile.Id switch
        {
            "ps1" => "PSX",
            "gc" => "GC",
            "genesis" => "GENESIS",
            "switch" => "SWITCH",
            _ => profile.Id.ToUpperInvariant()
        };
    }

    public static string SidebarName(string folder)
    {
        var profile = SystemCatalog.FromFolder(folder);
        if (profile is not null) return profile.Name;
        if (string.IsNullOrWhiteSpace(folder)) return folder;
        return folder.Length <= 5 ? folder.ToUpperInvariant() : char.ToUpper(folder[0]) + folder[1..];
    }

    private static IEnumerable<string> RomRoots(AppCatalog catalog)
    {
        // LibraryPaths.Load performs the one-time LaunchConfig migration. Once loaded, only the
        // selected root is authoritative; silently scanning old defaults makes Paths misleading.
        return new[] { LibraryPaths.Current.RomsRoot }.Concat(LibraryPaths.Current.ScanFolders)
            .Where(r => !string.IsNullOrWhiteSpace(r) && !IsPcGameLibrary("", r)).Distinct(StringComparer.Ordinal);
    }

    internal static IReadOnlyList<string> ConfiguredRootsForTests(AppCatalog catalog) =>
        RomRoots(catalog).ToList();

    private static bool IsPcGameLibrary(string key, string path)
    {
        if (key.Equals("hydra", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("lutris", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("other", StringComparison.OrdinalIgnoreCase))
            return true;

        var norm = (path ?? "").Trim().Replace('\\', '/').TrimEnd('/');
        if (norm.Length == 0) return false;
        if (SamePath(norm, LibraryPaths.Current.HydraRoot) ||
            SamePath(norm, LibraryPaths.Current.LutrisRoot) ||
            SamePath(norm, LibraryPaths.Current.OtherGamesRoot))
            return true;

        foreach (var known in new[]
                 {
                     "/home/deck/Hydra", "/home/deck/hydra", "/home/deck/Games/Hydra",
                     "/home/deck/Games/Lutris", "/home/deck/Games/Other"
                 })
        {
            if (SamePath(norm, known)) return true;
        }

        return false;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(
            (a ?? "").Trim().Replace('\\', '/').TrimEnd('/'),
            (b ?? "").Trim().Replace('\\', '/').TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);

    private static List<ScanFile> WalkSftp(DeckClient client, IEnumerable<string> roots)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<ScanFile>();
        foreach (var root in roots)
            if (client.Exists(root)) Visit(root, 0);
        return files;

        void Visit(string folder, int depth)
        {
            if (depth > 24 || !seen.Add(folder)) return;
            var items = client.List(folder);
            var images = items.Where(i => !i.IsDirectory && Path.GetExtension(i.Name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png")
                .ToLookup(i => i.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (item.Name.StartsWith('.')) continue;
                if (item.IsDirectory)
                {
                    if (!SkipDirs.Contains(item.Name)) Visit(item.FullPath, depth + 1);
                    continue;
                }
                var ext = Path.GetExtension(item.Name).ToLowerInvariant();
                if (!Extensions.Contains(ext)) continue;
                var file = new ScanFile { Name = item.Name, Folder = folder, Path = item.FullPath };
                var stem = Path.GetFileNameWithoutExtension(item.Name);
                file.Cover = new[] { ".png", ".jpg", ".jpeg", "-cover.png", "-cover.jpg" }
                    .SelectMany(suffix => images[stem + suffix]).FirstOrDefault()?.FullPath;
                try
                {
                    if (ext is ".zip")
                        file.Entries = client.ReadStream(item.FullPath, stream =>
                        {
                            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                            return archive.Entries.Take(512).Where(e => e.Name.Length > 0 &&
                                !e.FullName.StartsWith("__MACOSX/")).Select(e => e.FullName).ToArray();
                        });
                    else if (ext is ".iso" or ".bin" or ".md" or ".rvz" or ".wia")
                        file.Header = client.ReadStream(item.FullPath, stream =>
                        {
                            var bytes = new byte[320];
                            return Convert.ToHexString(bytes, 0, stream.ReadAtLeast(bytes, 320, false));
                        });
                    else if (ext is ".m3u" or ".cue" or ".gdi" && client.FileLength(item.FullPath) is >= 0 and <= 131072)
                        file.Manifest = Encoding.UTF8.GetString(client.ReadBytes(item.FullPath)).TrimStart('\uFEFF');
                }
                catch { /* Optional metadata. Keep unreadable images available for review. */ }
                files.Add(file);
            }
        }
    }

    internal static IReadOnlyList<RomFileHit> ResolveFiles(IEnumerable<ScanFile> files,
        Func<string, string?>? choice = null)
    {
        var rows = files.DistinctBy(f => f.Path).OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        var byPath = rows.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var references = new Dictionary<string, List<ScanFile>>();
        var companions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in rows.Where(r => !string.IsNullOrEmpty(r.Manifest)))
        {
            var ext = Path.GetExtension(file.Name).ToLowerInvariant();
            foreach (var target in ManifestTargets(ext, file.Manifest!))
            {
                var path = ResolveReference(file.Path, target);
                if (!byPath.TryGetValue(path, out var track)) continue;
                var trackExt = Path.GetExtension(track.Name).ToLowerInvariant();
                if (trackExt is not (".bin" or ".img" or ".iso" or ".chd" or ".cue" or ".ccd" or ".cso")) continue;
                if (ext != ".m3u" && trackExt is not (".bin" or ".img" or ".iso")) continue;
                if (!references.TryGetValue(file.Path, out var refs)) references[file.Path] = refs = [];
                refs.Add(track);
                companions.Add(path);
            }
        }

        var hits = new List<RomFileHit>();
        foreach (var row in rows)
        {
            if (companions.Contains(row.Path)) continue;
            var ext = Path.GetExtension(row.Name).ToLowerInvariant();
            if (ext != ".md" && !RomNameCleaner.IsRomFile(row.Name)) continue;
            var options = SystemCatalog.Candidates(row.Name);
            if (options.Count == 0) continue;
            var folder = row.Folder.Split('/').Reverse().Select(SystemCatalog.FromFolder)
                .FirstOrDefault(p => p != null && options.Contains(p));
            var evidence = HeaderSystem(row.Header, ext);
            if (ext == ".md" && evidence == null && folder == null) continue;
            if (ext is ".bin" or ".img" && byPath.ContainsKey(Path.ChangeExtension(row.Path, ".cue"))) continue;
            string? inner = null;
            if (row.Entries != null)
            {
                var playable = row.Entries.Where(n => SystemCatalog.Candidates(n).Any(options.Contains)).ToArray();
                if (playable.Length == 0 && folder == null) continue;
                var systems = playable.SelectMany(SystemCatalog.Candidates).Where(options.Contains).Distinct().ToList();
                if (systems.Count == 1 && folder?.Id != "arcade") evidence = systems[0].Id;
                if (folder?.Id != "arcade" && playable.Length == 1)
                    inner = Path.GetFileName(playable[0].Replace('\\', '/'));
            }
            if (references.TryGetValue(row.Path, out var tracks) && ext == ".m3u")
            {
                var shared = options.Where(p => tracks.All(t => SystemCatalog.Candidates(t.Name).Contains(p))).ToList();
                if (shared.Count == 1) evidence = shared[0].Id;
            }
            var tag = Regex.Matches(row.Name, @"[\[(]([^\])]+)[\])]").Select(m => SystemCatalog.FromFolder(m.Groups[1].Value))
                .FirstOrDefault(p => p != null && options.Contains(p));
            var selected = choice?.Invoke(row.Path);
            var system = options.FirstOrDefault(p => p.Id == selected)
                ?? options.FirstOrDefault(p => p.Id == evidence) ?? tag ?? folder
                ?? (options.Count == 1 ? options[0] : null);
            hits.Add(new RomFileHit
            {
                SystemFolder = system?.Id ?? Review,
                SystemLabel = system == null ? "Needs review" : DisplayCode(system.Id),
                FileName = row.Name, FullPath = row.Path, InnerFileName = inner, CoverPath = row.Cover, LocalTitle = row.Title
            });
        }
        return hits;
    }

    internal static IEnumerable<string> ManifestTargets(string ext, string manifest)
    {
        foreach (var line in manifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith('#')) continue;
            var target = ext switch
            {
                ".cue" => Regex.Match(line, @"^FILE\s+(.+)\s+\S+$", RegexOptions.IgnoreCase).Groups[1].Value,
                ".gdi" => Regex.Match(line, @"^\d+\s+\d+\s+\d+\s+\d+\s+(.+)\s+\d+$").Groups[1].Value,
                ".m3u" => line,
                _ => ""
            };
            if (target.Length > 0) yield return target.Trim('"');
        }
    }

    private static string ResolveReference(string manifest, string target)
    {
        var parts = new List<string>();
        var path = target.StartsWith('/') ? target : DeckClient.Parent(manifest) + "/" + target;
        foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            }
            else parts.Add(part);
        }
        return "/" + string.Join("/", parts);
    }

    private static string? HeaderSystem(string? header, string ext)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var data = Convert.FromHexString(header);
        if (ext == ".iso" && data.Length >= 32)
        {
            if (data.AsSpan(24, 4).SequenceEqual(new byte[] { 0x5D, 0x1C, 0x9E, 0xA3 })) return "wii";
            if (data.AsSpan(28, 4).SequenceEqual(new byte[] { 0xC2, 0x33, 0x9F, 0x3D })) return "gc";
            if (data.AsSpan().StartsWith("SEGA SEGASATURN"u8)) return "saturn";
        }
        if (ext is ".rvz" or ".wia" && data.Length >= 76 &&
            (data.AsSpan().StartsWith("RVZ"u8) || data.AsSpan().StartsWith("WIA"u8)))
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(72)) switch
            {
                1 => "gc", 2 => "wii", _ => null
            };
        if (ext is ".md" or ".bin" && data.Length >= 260 && data.AsSpan(256, 4).SequenceEqual("SEGA"u8))
            return "genesis";
        return null;
    }

    // Only collapse alternate formats of the same stem in the same folder. Preserve
    // editions, disc numbers, user patches and identically named games on other systems.
    public static IEnumerable<RomFileHit> PickPrimary(IEnumerable<RomFileHit> files) =>
        files.GroupBy(f => f.SystemFolder == Review || RomHackLog.TryGet(f.FullPath, out _)
                ? (f.SystemFolder, f.FullPath)
                : (f.SystemFolder, Path.ChangeExtension(f.FullPath, null)))
            .Select(g => g.OrderBy(f => RomNameCleaner.Rank(Path.GetExtension(f.FileName)))
                .ThenBy(f => f.FullPath, StringComparer.Ordinal).First());
}
