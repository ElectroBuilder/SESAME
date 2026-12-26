using System.Text.RegularExpressions;
using Sesame.Models;

namespace Sesame.Services.GameOptimizer;

public static class LibraryManager
{
    public static readonly string[] Filters =
        ["All titles", "Needs review", "Missing covers", "Ready to add", "In Steam", "Selected", "Locked", "Native recomps",
            "Recomp projects", "Recomp updates"];

    public static string SearchTitle(string display) =>
        Regex.Replace(StoreGame.StripVariant(display), @"\s*\((Disc \d+|ROM hack)\)$", "", RegexOptions.IgnoreCase).Trim();

    public static bool Matches(OptimizerGame game, int filter, string? system, string? search)
    {
        if (!string.IsNullOrEmpty(system) && system != "All systems" && system != game.SystemName) return false;
        var include = filter switch
        {
            1 => game.NeedsReview,
            2 => !game.HasArtwork && !game.NeedsSystem && !game.OptimizeLocked,
            3 => game.Ready && !game.InSteam && !game.Duplicate,
            4 => game.InSteam,
            5 => game.Selected,
            6 => game.OptimizeLocked,
            7 => game.HasRecomp,
            8 => game.HasRecomp || RecompDirectory.Candidate(game) != null,
            9 => RecompDirectory.HasUpdate(game),
            _ => true
        };
        if (!include || string.IsNullOrWhiteSpace(search)) return include;
        var text = $"{game.DisplayName} {game.FileName} {game.SystemName} {game.KindText} {game.TagsText} {game.RomPath} {game.EmulatorName}";
        return ContainsWords(text + " " + game.Target + (game.HasRecomp ? " native recomp " + NativeRecomp.Match(game)!.Title : ""), search);
    }

    public static bool Matches(GameEntry game, string? search)
    {
        if (string.IsNullOrWhiteSpace(search)) return true;
        var text = $"{game.DisplayName} {game.FileNameText} {game.System} {game.KindText} {game.TagsText} {game.TitleId} {game.RomPath} {game.SaveAccountName}";
        return ContainsWords(text, search);
    }

    private static bool ContainsWords(string text, string search)
    {
        return search.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    public static void MarkDuplicates(IEnumerable<OptimizerGame> games)
    {
        foreach (var game in games.Where(g => g.Status == "External shortcut"))
        {
            game.Selected = false;
            game.Duplicate = true;
            game.Note = "Another tool already added this title. Select it only if you want a separate SESAME shortcut.";
        }
        foreach (var group in games.Where(g => g.IsRom && !g.NeedsSystem)
                     .GroupBy(g => (g.SystemId, ArtworkClient.MatchKey(g.DisplayName))))
        {
            var ranked = group.OrderByDescending(g => g.InSteam).ThenByDescending(g => g.Status == "External shortcut").ThenByDescending(g => g.Ready)
                .ThenBy(g => RomNameCleaner.Rank(Path.GetExtension(g.FileName)))
                .ThenBy(g => g.RomPath, StringComparer.Ordinal);
            foreach (var copy in ranked.Skip(1))
            {
                copy.Duplicate = true;
                copy.Selected = false;
                copy.Note = "Another file has the same title on this system. Check the path before adding both.";
            }
        }
    }

    public static void SetSystem(DeckClient client, OptimizerGame game, SystemProfile? system)
    {
        if (!client.IsConnected || !game.IsRom || game.OptimizeLocked) return;
        var path = LibraryPaths.ChoiceKey(client, game.RomPath);
        var choices = LibraryPaths.Current.SystemChoices;
        if (system == null) choices.Remove(path);
        else if (SystemCatalog.Candidates(game.FileName).Contains(system)) choices[path] = system.Id;
        else throw new ArgumentException("This format does not support that system.");
        LibraryPaths.Save(syncLaunchers: false);
    }

    public static string Summary(IEnumerable<OptimizerGame> games, int visible)
    {
        var items = games as ICollection<OptimizerGame> ?? games.ToList();
        return $"{visible} of {items.Count} shown   ·   {items.Count(g => g.Selected && g.Ready)} selected   ·   " +
               $"{items.Count(g => g.NeedsReview)} to review   ·   " +
               $"{items.Count(g => !g.HasArtwork && !g.NeedsSystem && !g.OptimizeLocked)} missing covers";
    }
}
