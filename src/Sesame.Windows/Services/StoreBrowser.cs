using Sesame.Models;

namespace Sesame.Services;

public sealed record StoreQuery(StoreGame Game, string Text, string Source, string Kind, StoreSort Sort)
{
    public bool CanSearch => !Game.IsAll || Text.Trim().Length >= 2;
    public string Key => StoreResultCache.Key(Game, Text.Trim(), Kind, Source, Sort.Tag);

    public bool Includes(PackHit hit) =>
        (Source == "All sources" || Source.Equals(hit.Source, StringComparison.OrdinalIgnoreCase)) &&
        (Kind == "All" || Kind.Replace("ROM hacks", "ROM-hacks") == hit.Section ||
         Kind == "Mods" && hit.Section == "Sounds");

    public bool LocalMatch(PackHit hit) => Includes(hit) &&
        Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
            $"{hit.Title} {hit.GameLabel} {hit.Author} {hit.Source} {hit.Summary}".Contains(word, StringComparison.OrdinalIgnoreCase));
}

public sealed record StorePageResult(IReadOnlyList<PackHit> Hits, string Message, bool More);

public sealed class StoreBrowser
{
    private readonly PackStore _provider = new();
    private readonly List<PackHit> _live = [];
    private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);
    private int _pages;
    public StoreQuery Query { get; }
    public StoreBrowser(StoreQuery query) => Query = query;

    public static bool SameGame(StoreGame a, StoreGame b) => a.IsAll ? b.IsAll : !b.IsAll &&
        (a.SameIdentity(b) || (a.SameVariant(b) && a.MatchesSystem(b.System)
            && a.MatchesTitle(StoreGame.StripVariant(b.Name)) && b.MatchesTitle(StoreGame.StripVariant(a.Name))));

    public static List<StoreGame> Games(IEnumerable<StoreGame> catalog, IEnumerable<StoreGame>? library)
    {
        var list = new List<StoreGame> { StoreGame.All };
        var groups = new Dictionary<(string, string), StoreGame>();
        foreach (var game in (library ?? []).Where(g => !g.IsAll).OrderBy(g => g.Name).Concat(catalog.Where(g => !g.IsAll)))
        {
            var key = (StoreGame.FoldSystem(game.System), StoreGame.FoldTitle(game.Name) + "|" + game.Variant);
            if (groups.TryGetValue(key, out var existing) && SameGame(existing, game)) existing.MergeFrom(game);
            else { groups[key] = game.Clone(); list.Add(groups[key]); }
        }
        return list;
    }

    public static IEnumerable<StoreGame> FindGames(IEnumerable<StoreGame> games, string? text)
    {
        var words = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return games.Where(g => !g.IsAll && words.All(word =>
            g.Label.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            g.Aliases.Any(a => a.Contains(word, StringComparison.OrdinalIgnoreCase))));
    }

    public static bool Status(PackHit hit, int filter) => filter switch
    {
        1 => hit.IsDownloaded || hit.IsInstalled,
        2 => hit.IsInstalled,
        3 => hit.IsQueued || hit.IsBusy,
        _ => true
    };

    public static bool Recent(PackHit hit) => hit.IsDownloaded || hit.IsInstalled ||
        hit.IsBusy || hit.IsQueued || (hit.UpdatedUtc ?? hit.AddedUtc) >= DateTime.UtcNow.AddDays(-7);

    public static IEnumerable<PackHit> Sorted(IEnumerable<PackHit> hits, StoreSort sort)
    {
        var pinned = hits.OrderByDescending(h => h.PinRank);
        if (sort.UsesApi && !sort.ThisWeek) return pinned.ThenBy(h => h.SearchRank);
        return (sort.Tag switch
        {
            "size" => pinned.ThenByDescending(h => h.Size),
            "author" => pinned.ThenBy(h => h.Author),
            "status" => pinned.ThenBy(h => h.StatusText),
            "likes-week" => pinned.ThenByDescending(h => h.LikeCount),
            _ => pinned
        }).ThenBy(h => h.Title);
    }

    public async Task StartAsync(bool refresh, Action<StorePageResult> show, CancellationToken ct)
    {
        if (!Query.CanSearch)
        {
            show(new([], "Choose a game or enter at least two characters to search online.", false));
            return;
        }
        var cached = StoreResultCache.TryLoad(Query.Key);
        if (cached is { Hits.Count: > 0 })
        {
            var saved = cached.Hits.Select(StoreResultCache.ToHit).Where(Query.Includes).ToList();
            var fresh = !refresh && cached.IsFresh(TimeSpan.FromHours(12));
            if (saved.Count > 0)
            {
                show(new(saved, fresh ? "Saved results" : "Saved results · refreshing…", false));
                if (fresh) return;
            }
        }
        var first = await _provider.SearchAsync(Query.Text, Query.Source, Query.Kind, Query.Game.Clone(), Query.Sort, ct);
        ct.ThrowIfCancellationRequested();
        if (first.Count == 0 && !_provider.HasMore && cached is { Hits.Count: > 0 })
        {
            show(new(cached.Hits.Select(StoreResultCache.ToHit).Where(Query.Includes).ToList(),
                "No live results · showing the last saved results", false));
            return;
        }
        Add(first);
        await LoadAsync(show, ct);
    }

    public Task MoreAsync(Action<StorePageResult> show, CancellationToken ct) => LoadAsync(show, ct, true);

    private async Task LoadAsync(Action<StorePageResult> show, CancellationToken ct, bool more = false)
    {
        var initial = more ? _live.Count : 0;
        // A provider can return an empty page after filtering by game. Look
        // ahead a few pages without blocking the UI on an unbounded request.
        for (var i = 0; i < 3 && _provider.HasMore && _live.Count == initial; i++)
        {
            var next = await _provider.SearchMoreAsync(ct);
            ct.ThrowIfCancellationRequested();
            Add(next);
        }
        ct.ThrowIfCancellationRequested();
        var hasMore = _provider.HasMore && _pages < 100;
        if (_live.Count > 0) StoreResultCache.Save(Query.Key, _live, hasMore, Query.Game.IdentityText);
        show(new(_live.ToList(), _live.Count == 0 ? "No matches on these pages." : "Online results", hasMore));
    }

    private void Add(IEnumerable<PackHit> hits)
    {
        _pages++;
        foreach (var hit in hits.Where(Query.Includes))
            if (_keys.Add(StoreResultCache.HitKey(hit))) _live.Add(hit);
    }
}

/// <summary>One search session per open store. A later selection supersedes all callbacks from the previous one.</summary>
public sealed class StoreWorkspace
{
    private CancellationTokenSource? _pending;
    private StoreBrowser? _browser;
    private StorePageResult _result = new([], "", false);
    public ModLibrary Mods { get; } = new();
    public bool Searching { get; private set; }
    public bool HasMore => _result.More && !Searching;
    public string Message { get; private set; } = "";
    public string CurrentText => _browser?.Query.Text ?? "";
    public CancellationToken Token => _pending?.Token ?? CancellationToken.None;
    public event Action? Changed;
    public event Action? ResultsChanged;

    public StoreWorkspace() => Mods.Load();

    public IEnumerable<PackHit> Rows()
    {
        if (_browser == null) return [];
        var query = _browser.Query;
        var local = Mods.ForGame(query.Game).Select(Mods.ToHit).Where(query.LocalMatch);
        var rows = _result.Hits.Concat(local).DistinctBy(StoreResultCache.HitKey, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var row in rows) Mods.Apply(row);
        return rows;
    }

    public void Stop()
    {
        _pending?.Cancel();
        _result = _result with { More = false };
        Searching = false;
        Message = "Search stopped.";
        Changed?.Invoke();
    }

    public Task StartAsync(StoreQuery query, bool refresh = false)
    {
        _pending?.Cancel();
        _pending = new CancellationTokenSource();
        _browser = new StoreBrowser(query);
        _result = new([], "", false);
        ResultsChanged?.Invoke();
        return RunAsync(_browser, false, refresh);
    }

    public Task MoreAsync() => _browser == null || !HasMore ? Task.CompletedTask : RunAsync(_browser, true, false);

    private async Task RunAsync(StoreBrowser browser, bool more, bool refresh)
    {
        var ct = Token;
        if (ct.IsCancellationRequested) return;
        Searching = true;
        Message = "Searching…";
        Changed?.Invoke();
        void Show(StorePageResult result)
        {
            if (ct.IsCancellationRequested) return;
            _result = result;
            Message = result.Message;
            ResultsChanged?.Invoke();
        }
        try
        {
            if (more) await browser.MoreAsync(Show, ct);
            else await browser.StartAsync(refresh, Show, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Message = "Search failed. " + ex.Message; }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                Searching = false;
                Changed?.Invoke();
            }
        }
    }
}
