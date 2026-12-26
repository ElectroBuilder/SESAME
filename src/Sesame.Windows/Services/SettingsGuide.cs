namespace Sesame.Services;

public sealed record SettingsSection(string Title, string Keywords)
{
    public override string ToString() => Title;
}

public static class SettingsGuide
{
    public static readonly SettingsSection[] Sections =
    [
        new("General", "theme dark light appearance steam tabs collection group desktop mode"),
        new("Paths", "library folders roms scan auto automatic online covers sd card hydra lutris other games import sources"),
        new("Switch", "eden citron yuzu ryujinx profiles saves mods"),
        new("Disc folders", "dolphin duckstation pcsx2 wii gc playstation paths user textures mods saves"),
        new("Emulators", "launch rules flatpak tools folders core retroarch target options controls joycon"),
        new("Covers", "artwork logo masks category overlays defaults platform"),
        new("SteamGridDB", "cover online art key api secret"),
        new("Data", "cache privacy profiles files storage clear search passwords ssh"),
        new("Updates", "version release install download")
    ];

    public static List<SettingsSection> Find(string? query)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return Sections.Where(s => words.All(word =>
            (s.Title + " " + s.Keywords).Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    public static bool ValidFolder(string? value, bool optional = true)
    {
        var path = value?.Trim() ?? "";
        if (path.Length == 0) return optional;
        return path.StartsWith('/') && path.TrimEnd('/').Length > 1 && !path.Contains('\\') &&
            !path.Any(char.IsControl) && !path.Split('/').Any(s => s is "." or "..");
    }

    public static List<string> Discover(DeckClient client)
    {
        if (!client.IsConnected) return [];
        var bases = new List<string> { client.Home };
        foreach (var root in new[] { "/run/media/deck", "/run/media" })
        {
            try
            {
                bases.AddRange(client.List(root).Where(d => d.IsDirectory && !d.Name.StartsWith('.')).Select(d => d.FullPath));
            }
            catch { /* Removable media is optional. */ }
        }
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in bases.Distinct())
        foreach (var name in new[] { "Emulation/roms", "roms", "ROMs", "RetroDeck/roms", "retrodeck/roms" })
        {
            var path = DeckClient.Combine(folder, name);
            if (client.Exists(path)) result.Add(path);
        }
        return result.Order().ToList();
    }
}
