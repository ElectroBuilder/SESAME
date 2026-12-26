using System.IO;
using System.Text.RegularExpressions;
using Sesame.Models;

namespace Sesame.Services.GameOptimizer;

public static class RomNameCleaner
{
    private static readonly Regex TitleId = new(@"0[1-9A-Fa-f][0-9A-Fa-f]{14}", RegexOptions.Compiled);
    private static readonly Regex Metadata = new(
        @"^(?:(?:USA|US|U|EUR|Europe|Japan|JPN|J|World|W|UK|Australia|France|Germany|Spain|Italy|Korea|China|Canada|Brazil|Netherlands|Asia|En|Fr|De|Es|Ja|It)(?:\s*,\s*\w+)*|[a-z]{2}(?:\s*,\s*[a-z]{2})+|Rev(?:ision)?\s*[\da-z]+|v\s*\d+(?:\.\d+)*|Unl|Proto|Beta|Sample|Demo|Disc\s*\d+(?:\s+of\s+\d+)?|Disk\s*\d+|!|[bhtf]\d+|t[+-].*|[A-F0-9]{8}|(?:no-?intro|redump|goodset|tosec|trurip).*|BASE|RomFS)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> SkipExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".xml", ".json", ".md", ".nfo", ".jpg", ".jpeg", ".png", ".gif", ".webp",
        ".mp4", ".mkv", ".avi", ".srm", ".sav", ".state", ".auto", ".cht", ".bak", ".cfg",
        ".ini", ".log", ".dsv", ".mcr", ".eep", ".fla", ".mpk", ".sra", ".sbi", ".pnach",
        ".html", ".htm", ".pdf", ".url", ".desktop", ".exe", ".sh", ".bat", ".cmd",
        ".appimage", ".so", ".dll", ".py", ".ps1", ".doc", ".rtf", ".diz", ".sfv",
        ".md5", ".sha1", ".sha256", ".torrent"
    };

    private static readonly HashSet<string> SkipNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "metadata.txt", "systeminfo.txt", "gamelist.xml", ".gitkeep", "downloaded_media",
        "readme", "license", "licence", "copying", "changelog", "authors", "credits",
        "notes", "todo", "dolphin", "pcsx2", "pcsx2-qt", "duckstation", "retroarch",
        "ppsspp", "cemu", "ryujinx", "yuzu", "eden", "citron", "xemu", "flycast",
        "mame", "rpcs3", "vita3k", "azahar", "lime3ds", "citra", "drastic", "primehack",
        "emulationstation", "es-de", "emudeck", "steamrommanager", "srm"
    };

    private static readonly string[] SkipNamePrefixes =
        ["readme", "license", "licence", "copying", "changelog"];

    public static bool IsRomFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.StartsWith('.')) return false;
        var name = Path.GetFileName(fileName);
        if (SkipNames.Contains(name)) return false;
        var stem = Path.GetFileNameWithoutExtension(name);
        if (SkipNames.Contains(stem)) return false;
        if (SkipNamePrefixes.Any(p => stem.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            return false;
        var ext = Path.GetExtension(name);
        if (ext.Length == 0) return false;
        return !SkipExt.Contains(ext);
    }

    public static bool IsRomFile(string fileName, SystemProfile? profile)
    {
        if (!IsRomFile(fileName)) return false;
        if (profile is null || profile.Extensions.Count == 0) return true;
        return profile.Extensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase);
    }

    public static int Rank(string ext) => ext.ToLowerInvariant() switch
    {
        ".m3u" => 0,
        ".cue" => 1,
        ".chd" => 2,
        ".rvz" => 3,
        ".gcz" => 4,
        ".iso" => 5,
        ".wbfs" => 6,
        ".nsp" or ".xci" => 7,
        ".cso" or ".pbp" => 8,
        ".zip" or ".7z" => 20,
        ".bin" or ".img" => 40,
        _ => 10
    };

    public static string Clean(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        stem = TitleId.Replace(stem, "");
        stem = Regex.Replace(stem, @"^\s*\d{4,5}\s*[-_]\s*", "");
        stem = Regex.Replace(stem, @"[\[(]([^\[\]()]*?)[\])]", m =>
        {
            var tag = m.Groups[1].Value.Trim();
            if (tag.Length == 0 || Metadata.IsMatch(tag) || SystemCatalog.FromFolder(tag) != null)
                return " ";
            if (StoreGame.LooksLikeTranslation(m.Value)) return " (NL)";
            return " " + tag;
        });
        stem = Regex.Replace(stem, @"(?:^|\s)[A-Za-z]{2}(?:\s*,\s*[A-Za-z]{2})+\s*$", "");
        stem = Regex.Replace(stem.Replace('_', ' ').Replace('.', ' '), @"\s+", " ").Trim(' ', '-');
        stem = Regex.Replace(stem, @"^(.+), (The|An|A)(?= - |$)", "$2 $1", RegexOptions.IgnoreCase);
        return stem;
    }
}
