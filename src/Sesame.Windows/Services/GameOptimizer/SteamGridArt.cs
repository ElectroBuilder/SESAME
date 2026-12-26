using Sesame.Models;

namespace Sesame.Services.GameOptimizer;

/// <summary>
/// Reads artwork already written to Steam's grid folder on the Deck.
/// </summary>
public static class SteamGridArt
{
    public static void AttachAll(DeckClient client, IEnumerable<OptimizerGame> games)
    {
        // List the grid once. Probing four possible names per missing cover costs
        // four round trips per title over SSH.
        var grid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (SteamShortcuts.FindUserConfigs(client).FirstOrDefault() is { } config)
                foreach (var file in client.List(DeckClient.Combine(config, "grid")))
                    if (!file.IsDirectory && file.Size is > 200 and <= 24000000)
                        grid[file.Name] = file.FullPath;
        }
        catch { /* No Steam library yet. Local artwork still works. */ }

        foreach (var game in games)
        {
            if (game.NeedsSystem || game.GridBytes != null) continue;
            try
            {
                var cached = ArtworkCache.ReadLocal(game.SelectedGridUrl);
                if (TrySetCover(game, cached, game.ArtworkSource)) continue;
                if (game.SteamAppId != 0 && TrySteamCover(client, grid, game)) continue;
                if (game.LocalCoverPath is { Length: > 0 } cover && client.FileLength(cover) is > 0 and <= 24000000)
                    TrySetCover(game, client.ReadBytes(cover), "Local");
            }
            catch { /* An unreadable cover must not hide the rest of the library. */ }
        }
    }

    private static bool TrySteamCover(DeckClient client, Dictionary<string, string> grid, OptimizerGame game)
    {
        foreach (var suffix in new[] { "p.png", "_p.png", "p.jpg", "p.jpeg" })
            if (grid.TryGetValue(game.SteamAppId + suffix, out var path) &&
                TrySetCover(game, client.ReadBytes(path), "Steam")) return true;
        return false;
    }

    private static bool TrySetCover(OptimizerGame game, byte[]? bytes, string source)
    {
        if (bytes == null) return false;
        using var image = CoverMask.Decode(bytes);
        if (image == null) return false;
        game.GridBytes = bytes;
        game.HasArtwork = true;
        game.ArtworkSource = source;
        return true;
    }
}
