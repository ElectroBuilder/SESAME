using Sesame.Models;
using Sesame.Services.GameOptimizer;

namespace Sesame.Services;

public static class FileWorkspace
{
    public static readonly string[] Filters = ["All items", "Folders", "Games", "Archives", "Images", "Saves", "Other"];
    public static readonly string[] Orders = ["Name", "Newest", "Largest", "Type"];

    public static string Kind(RemoteItem item)
    {
        if (item.IsDirectory) return "Folders";
        var ext = Path.GetExtension(item.Name).ToLowerInvariant();
        return ext switch
        {
            ".zip" or ".rar" or ".7z" or ".gz" or ".tar" or ".xz" => "Archives",
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" => "Images",
            ".sav" or ".srm" or ".state" or ".gci" or ".dsv" or ".mcr" or ".ps2" => "Saves",
            _ when SystemCatalog.Candidates(item.Name).Count > 0 && RomNameCleaner.IsRomFile(item.Name) => "Games",
            _ => "Other"
        };
    }

    public static List<RemoteItem> View(IEnumerable<RemoteItem> items, string? text, int filter, int order, bool hidden)
    {
        var words = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var matches = items.Where(i => (hidden || !i.Name.StartsWith('.')) &&
            (filter <= 0 || filter >= Filters.Length || Kind(i) == Filters[filter]) &&
            words.All(w => i.Label.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                i.Name.Contains(w, StringComparison.OrdinalIgnoreCase)));
        var sorted = matches.OrderByDescending(i => i.IsDirectory);
        sorted = order switch
        {
            1 => sorted.ThenByDescending(i => i.LastWrite),
            2 => sorted.ThenByDescending(i => i.Size),
            3 => sorted.ThenBy(i => Path.GetExtension(i.Name), StringComparer.OrdinalIgnoreCase),
            _ => sorted
        };
        return sorted.ThenBy(i => i.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string Summary(int total, int visible, IEnumerable<RemoteItem> selected)
    {
        var list = selected.ToList();
        var summary = $"{visible} of {total} items";
        if (list.Count == 0) return summary;
        var size = list.Where(i => !i.IsDirectory).Sum(i => i.Size);
        return $"{summary}   ·   {list.Count} selected" + (size > 0 ? $"   ·   {RemoteItem.FormatSize(size)} in files" : "");
    }

    public static string Resolve(string? input, string current, string home)
    {
        var value = input?.Trim() ?? "";
        var absolute = value is "" or "~" ? home : value.StartsWith("~/") ? DeckClient.Combine(home, value[2..])
            : value.StartsWith('/') ? value : DeckClient.Combine(current, value);
        var segments = new List<string>();
        foreach (var segment in absolute.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
            }
            else segments.Add(segment);
        }
        return "/" + string.Join('/', segments);
    }

    public static string Child(string directory, string? name)
    {
        var leaf = name?.Trim();
        if (string.IsNullOrEmpty(leaf) || leaf is "." or ".." || leaf.Contains('/') || leaf.Contains('\\') ||
            leaf.Any(char.IsControl)) throw new ArgumentException("Enter a single file or folder name without a path.");
        return DeckClient.Combine(directory, leaf);
    }

    public static string FreeName(string path, bool directory, Func<string, bool> exists)
    {
        var ext = directory ? "" : Path.GetExtension(path);
        var stem = path[..(path.Length - ext.Length)];
        var candidate = path;
        for (int n = 2; exists(candidate); n++)
            candidate = $"{stem} ({n}){ext}";
        return candidate;
    }

    public static void CheckDestination(string source, string destination)
    {
        // Resolve links in parent components too, e.g. ~/roms pointing to an SD card.
        static string PhysicalPath(string path)
        {
            var full = Path.GetFullPath(path);
            var current = Path.GetPathRoot(full)!;
            foreach (var name in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                var folder = new DirectoryInfo(Path.Combine(current, name));
                current = folder.LinkTarget == null ? folder.FullName :
                    folder.ResolveLinkTarget(true)?.FullName ?? throw new IOException("Cannot resolve folder link.");
            }
            return Path.EndsInDirectorySeparator(current) ? current : current + Path.DirectorySeparatorChar;
        }

        if (PhysicalPath(destination).StartsWith(PhysicalPath(source),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new IOException("Choose a destination outside the selected folder.");
    }

    public static string CopyTo(DeckClient client, RemoteItem item, string destination, Action<string>? progress = null)
    {
        if (item.IsLink) throw new IOException("Open the link's original folder to copy its contents.");
        var folder = Path.GetFullPath(destination);
        if (client.IsLocal && item.IsDirectory) CheckDestination(item.FullPath, folder);
        Directory.CreateDirectory(folder);
        if (item.Name is "." or ".." || item.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException("The destination does not support this file name.");
        var file = FreeName(Path.Combine(folder, item.Name), item.IsDirectory, p => File.Exists(p) || Directory.Exists(p));
        if (item.IsDirectory)
        {
            Directory.CreateDirectory(file);
            foreach (var entry in client.List(item.FullPath).Where(f => !f.IsLink))
                CopyTo(client, entry, file, progress);
        }
        else
        {
            var temp = Path.Combine(folder, ".sesame-" + Guid.NewGuid().ToString("N") + ".part");
            try
            {
                client.DownloadFile(item.FullPath, temp, progress);
                if (new FileInfo(temp).Length != item.Size)
                    throw new IOException("Transfer incomplete or file changed. Refresh and retry.");
                File.Move(temp, file, overwrite: false);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        return file;
    }

    public static void Upload(DeckClient client, string path, string destination, Action<string>? progress = null)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Choose the original file or folder instead of a link.");
        var directory = Directory.Exists(path);
        var target = FreeName(Child(destination, Path.GetFileName(Path.TrimEndingDirectorySeparator(path))), directory, client.Exists);
        if (client.IsLocal && directory) CheckDestination(path, target);
        progress?.Invoke("Copying " + Path.GetFileName(target));
        if (!directory) { client.ImportGameFile(path, target); return; }
        client.EnsureDirectory(target);
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            if (!File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint)) Upload(client, entry, target, progress);
    }
}
