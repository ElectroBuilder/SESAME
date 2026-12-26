using Sesame.Models;

namespace Sesame.Services.GameOptimizer;

public static class ArtworkGallery
{
    public static SystemProfile Profile(OptimizerGame game) =>
        SystemCatalog.FromFolder(game.FolderName) ??
        SystemCatalog.Extra.FirstOrDefault(p => p.Id.Equals(game.SystemId, StringComparison.OrdinalIgnoreCase)) ??
        SystemCatalog.All.FirstOrDefault(p => p.Id == game.SystemId) ??
        SystemCatalog.Unknown(game.FolderName);

    public static async Task<List<ArtworkChoice>> SearchAsync(OptimizerGame game, CancellationToken token)
    {
        var query = ArtworkClient.ArtworkSearchQuery(game);
        var choices = new List<ArtworkChoice>();
        var steamId = await ArtworkClient.ResolveSteamStoreIdAsync(query, game.SteamGridDbId, token);
        if (steamId is int sid)
            choices.AddRange(await ArtworkClient.ListSteamStoreAsync(sid, token));
        if (OptimizerSettings.HasSteamGridDb)
        {
            var id = game.SteamGridDbId ?? await ArtworkClient.FindGameIdAsync(query, Profile(game), token);
            if (id is int sgdb)
            {
                choices.AddRange(await ArtworkClient.ListAllAsync(sgdb, token));
                token.ThrowIfCancellationRequested();
                if (query == ArtworkClient.ArtworkSearchQuery(game)) game.SteamGridDbId = sgdb;
            }
        }
        token.ThrowIfCancellationRequested();
        if (query != ArtworkClient.ArtworkSearchQuery(game)) return [];
        return choices.DistinctBy(c => (c.Kind, c.Url)).Take(100).ToList();
    }

    // Download the full set before changing any picks. A failed image leaves the current set intact.
    public static async Task<bool> ApplyAsync(OptimizerGame game, IEnumerable<ArtworkChoice> choices,
        Func<bool> isCurrent, CancellationToken token)
    {
        var downloaded = new List<(ArtworkChoice Choice, byte[] Bytes)>();
        foreach (var choice in choices)
        {
            if (game.OptimizeLocked || !isCurrent()) return false;
            var bytes = await ArtworkClient.DownloadAsync(choice.Url, token);
            if (bytes is not { Length: > 0 }) return false;
            downloaded.Add((choice, bytes));
        }
        token.ThrowIfCancellationRequested();
        if (game.OptimizeLocked || !isCurrent() || downloaded.Count == 0) return false;
        foreach (var (choice, bytes) in downloaded)
            SetPiece(game, choice, bytes);
        return true;
    }

    public static void SetPiece(OptimizerGame game, ArtworkChoice choice, byte[] bytes)
    {
        if (game.OptimizeLocked || bytes.Length == 0) return;
        switch (choice.Kind)
        {
            case "hero": game.SelectedHeroUrl = choice.Url; game.HeroBytes = bytes; break;
            case "logo": game.SelectedLogoUrl = choice.Url; game.LogoBytes = bytes; break;
            case "icon": game.SelectedIconUrl = choice.Url; game.IconBytes = bytes; break;
            case "wide": game.SelectedWideUrl = choice.Url; game.WideBytes = bytes; break;
            case "cover": game.SelectedGridUrl = choice.Url; game.GridBytes = bytes; break;
            default: return;
        }
        game.HasArtwork = game.GridBytes is { Length: > 0 } || game.WideBytes is { Length: > 0 };
        game.ArtworkSource = "Gallery";
    }
}
