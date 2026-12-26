using Sesame.Services.GameOptimizer;

namespace Sesame.Services;

public sealed record ImportFile(string Source, string Destination, bool IsGame);

/// <summary>Plan a mixed import without changing either filesystem.</summary>
public static class LibraryImport
{
    public static IReadOnlyList<ImportFile> Plan(IEnumerable<string> paths, string romsRoot, bool local = false)
    {
        if (LibraryPaths.ParseScanFolders(romsRoot).Count != 1)
            throw new InvalidOperationException("Set a main ROM folder in Settings → Paths first.");
        var inbox = DeckClient.Combine(romsRoot, "Inbox");
        var files = new List<ImportFile>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReparsePoint
        };
        foreach (var item in paths.OrderByDescending(Directory.Exists))
        {
            var root = Path.GetFullPath(item);
            var parent = Path.GetDirectoryName(root);
            if (string.IsNullOrEmpty(parent)) continue;
            var sources = Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", options) : ExpandFile(root);
            foreach (var source in sources)
            {
                if (!File.Exists(source) || !seen.Add(source)) continue;
                if (local && source.StartsWith(Path.TrimEndingDirectorySeparator(romsRoot) + "/", StringComparison.Ordinal))
                    continue;
                var relative = Path.GetRelativePath(parent, source).Replace('\\', '/');
                if (relative.Split('/').Any(s => s.StartsWith('.') || RomScan.SkipDirectory(s))) continue;
                var ext = Path.GetExtension(source).ToLowerInvariant();
                var game = SystemCatalog.Candidates(source).Count > 0 && RomNameCleaner.IsRomFile(Path.GetFileName(source));
                if (ext == ".md")
                {
                    using var stream = File.OpenRead(source);
                    stream.Position = 256;
                    var signature = new byte[4];
                    game = stream.ReadAtLeast(signature, 4, false) == 4 && signature.AsSpan().SequenceEqual("SEGA"u8);
                }
                if (!game && ext is not (".png" or ".jpg" or ".jpeg" or ".sub" or ".wav" or ".raw" or ".sbi")) continue;
                files.Add(new ImportFile(source, DeckClient.Combine(inbox, relative), game));
            }
        }

        // Bring matching images and disc companions only. Avoid copying personal media
        // or other files from a mixed source folder.
        var games = files.Where(f => f.IsGame).ToList();
        var stems = games.Select(g => Path.ChangeExtension(g.Source, null)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tracks = games.SelectMany(g => SiblingTracks(g.Source)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return files.Where(file =>
        {
            if (file.IsGame) return true;
            var stem = Path.ChangeExtension(file.Source, null);
            if (stems.Contains(stem)) return true;
            if (stem.EndsWith("-cover", StringComparison.OrdinalIgnoreCase) && stems.Contains(stem[..^6])) return true;
            return tracks.Contains(file.Source);
        }).ToList();
    }

    // Only expand explicitly named tracks next to the dropped file. Never follow
    // absolute paths, links or directory traversal from a playlist.
    private static IEnumerable<string> SiblingTracks(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".cue" or ".gdi" or ".m3u") || new FileInfo(path).Length > 131072) yield break;
        foreach (var name in RomScan.ManifestTargets(ext, File.ReadAllText(path)))
        {
            if (name.Length == 0 || name.StartsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.Contains('/') || name.Contains('\\') || name.Contains(':')) continue;
            var suffix = Path.GetExtension(name).ToLowerInvariant();
            if (suffix is not (".bin" or ".img" or ".iso" or ".wav" or ".raw" or ".cue" or ".gdi" or
                ".chd" or ".ccd" or ".cso" or ".pbp")) continue;
            var track = Path.Combine(Path.GetDirectoryName(path)!, name);
            if (IsRegular(track)) yield return track;
        }
    }

    private static bool IsRegular(string path) => File.Exists(path) &&
        (File.GetAttributes(path) & (FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReparsePoint)) == 0;

    private static IEnumerable<string> ExpandFile(string path)
    {
        if (!File.Exists(path)) yield break;
        yield return path;
        if (SystemCatalog.Candidates(path).Count == 0) yield break;
        var stem = Path.ChangeExtension(path, null);
        foreach (var suffix in new[] { ".png", ".jpg", ".jpeg", "-cover.png", "-cover.jpg", ".sbi", ".sub" })
            if (IsRegular(stem + suffix)) yield return stem + suffix;
        foreach (var track in SiblingTracks(path))
        {
            yield return track;
            if (Path.GetExtension(path).Equals(".m3u", StringComparison.OrdinalIgnoreCase))
                foreach (var file in SiblingTracks(track)) yield return file;
        }
    }
}
