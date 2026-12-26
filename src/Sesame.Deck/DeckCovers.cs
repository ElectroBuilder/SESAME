using Avalonia.Media.Imaging;
using Sesame.Models;
using Sesame.Services;
using Sesame.Services.GameOptimizer;

namespace Sesame.Deck;

public static class DeckCovers
{
    public static void ApplyBytes(OptimizerGame game)
    {
        if (game.GridBytes is not { Length: > 0 } bytes) return;
        try
        {
            using var ms = new MemoryStream(bytes);
            if (game.Cover is Bitmap old) old.Dispose();
            game.Cover = Bitmap.DecodeToWidth(ms, 264);
            game.HasArtwork = true;
        }
        catch
        {
            game.HasArtwork = false;
        }
    }
}
