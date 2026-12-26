using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Sesame.Models;

namespace Sesame.Services.GameOptimizer;

public sealed class ArtworkSet
{
    public string Source { get; set; } = "";
    public int? GameId { get; set; }
    public string? GridUrl { get; set; }
    public string? WideUrl { get; set; }
    public string? HeroUrl { get; set; }
    public string? LogoUrl { get; set; }
    public string? IconUrl { get; set; }
    public byte[]? Grid { get; set; }
    public byte[]? Wide { get; set; }
    public byte[]? Hero { get; set; }
    public byte[]? Logo { get; set; }
    public byte[]? Icon { get; set; }
}

public static class ArtworkClient
{
    private const string Api = "https://www.steamgriddb.com/api/v2";
    private static readonly HttpClient Http = Create();


    /// <summary>
    /// Apps must search SteamGridDB by catalog title only — polluted SearchQuery
    /// (e.g. "Killer Instinct") was painting every Flatpak with the wrong cover.
    /// </summary>
    public static string ArtworkSearchQuery(OptimizerGame game)
    {
        if (game.ShortcutKind == ShortcutKind.App &&
            DeckApps.TryMatch(game.DisplayName, game.RomPath, game.LaunchOptions, out var app))
        {
            game.SearchQuery = app.Title;
            return app.Title;
        }

        var query = game.SearchQuery?.Trim();
        if (string.IsNullOrEmpty(query) || (game.IsRom &&
            query.Equals(game.DisplayName + " " + game.SystemName, StringComparison.OrdinalIgnoreCase)))
            return LibraryManager.SearchTitle(game.DisplayName);
        return query;
    }

    public static async Task<ArtworkSet?> FindAsync(string title, SystemProfile system, CancellationToken ct,
        string? fileName = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        if (OptimizerSettings.HasSteamGridDb)
        {
            try
            {
                var art = await FromSteamGridDbAsync(title, system, ct);
                if (art?.GridUrl != null)
                {
                    art.Grid = await DownloadAsync(art.GridUrl, ct);
                    if (art.Grid != null) return art;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                // Use the keyless sources when SteamGridDB is unavailable.
            }
        }
        ct.ThrowIfCancellationRequested();
        var box = await FromLibretroAsync(title, system, ct, fileName);
        if (box != null) return box;
        var steam = await FromSteamStoreAsync(title, ct);
        if (steam != null) return steam;
        ct.ThrowIfCancellationRequested();
        return null;
    }

    // Only commit a new match once the image itself has arrived. A failed manual
    // search or a late background response must not erase a user's gallery picks.
    public static async Task<bool> LoadCoverAsync(OptimizerGame game, CancellationToken ct, bool replace = false,
        bool manual = false)
    {
        if (game.NeedsSystem || game.OptimizeLocked && game.GridBytes == null) return false;
        var query = ArtworkSearchQuery(game);
        var previousUrl = game.SelectedGridUrl;
        var previousGrid = game.GridBytes;
        var profile = SystemCatalog.FromFolder(game.SystemId) ?? SystemCatalog.Unknown(game.SystemId);
        if (!replace && previousGrid != null) return true;
        if (!manual && !LibraryPaths.Current.AutoCovers) return false;
        byte[]? grid = replace ? null : await DownloadAsync(previousUrl, ct);
        ArtworkSet? art = null;
        if (grid == null)
        {
            art = await FindAsync(query, profile, ct,
                game.IsRom && query == LibraryManager.SearchTitle(game.OriginalTitle ?? game.DisplayName) ? game.FileName : null);
            grid = art?.Grid;
        }
        ct.ThrowIfCancellationRequested();
        if (grid == null || previousUrl != game.SelectedGridUrl || previousGrid != game.GridBytes ||
            game.OptimizeLocked || query != ArtworkSearchQuery(game)) return false;
        if (art != null)
        {
            if (replace)
            {
                game.WideBytes = game.HeroBytes = game.LogoBytes = game.IconBytes = null;
                game.CoverWide = game.Hero = game.Logo = game.Icon = null;
                game.ArtworkChoices.Clear();
            }
            game.SteamGridDbId = art.GameId;
            game.SelectedGridUrl = art.GridUrl;
            game.SelectedWideUrl = replace ? art.WideUrl : game.SelectedWideUrl ?? art.WideUrl;
            game.SelectedHeroUrl = replace ? art.HeroUrl : game.SelectedHeroUrl ?? art.HeroUrl;
            game.SelectedLogoUrl = replace ? art.LogoUrl : game.SelectedLogoUrl ?? art.LogoUrl;
            game.SelectedIconUrl = replace ? art.IconUrl : game.SelectedIconUrl ?? art.IconUrl;
            game.ArtworkSource = art.Source;
        }
        game.GridBytes = grid;
        game.HasArtwork = true;
        return true;
    }

    public static async Task FillMissingAsync(IEnumerable<OptimizerGame> games, CancellationToken ct,
        Action<OptimizerGame> preview, Action<int, int> progress, bool manual = false)
    {
        var queue = new System.Collections.Concurrent.ConcurrentQueue<OptimizerGame>(games.Where(g => !g.NeedsSystem && !g.OptimizeLocked &&
            g.GridBytes == null && (manual || LibraryPaths.Current.AutoCovers)));
        var total = queue.Count;
        var done = 0;
        // Bounded concurrency without a task per library entry.
        async Task Worker()
        {
            while (!ct.IsCancellationRequested && queue.TryDequeue(out var game))
            {
                try
                {
                    if (await LoadCoverAsync(game, ct, manual: manual)) preview(game);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception) { game.Note = "Cover unavailable. Retry or change the search title."; }
                if (!ct.IsCancellationRequested) progress(Interlocked.Increment(ref done), total);
            }
        }
        await Task.WhenAll(Worker(), Worker(), Worker());
    }

    /// <summary>Official Steam store capsule art (library_600x900, hero, header, logo).</summary>
    public static async Task<List<ArtworkChoice>> ListSteamStoreAsync(int steamAppId, CancellationToken ct)
    {
        var list = new List<ArtworkChoice>();
        if (steamAppId <= 0) return list;
        foreach (var (kind, file, label) in SteamStoreAssets)
        {
            var url = SteamStoreAssetUrl(steamAppId, file);
            var bytes = await DownloadAsync(url, ct);
            if (bytes is null) continue;
            list.Add(new ArtworkChoice
            {
                Url = url,
                ThumbUrl = url,
                Kind = kind,
                Style = "official",
                Author = "Steam",
                Label = label + " · Steam store",
                Width = kind == "cover" ? 600 : kind == "hero" ? 1920 : kind == "wide" ? 460 : 0,
                Height = kind == "cover" ? 900 : kind == "hero" ? 620 : kind == "wide" ? 215 : 0
            });
        }
        return list;
    }

    public static async Task<int?> ResolveSteamStoreIdAsync(string title, int? steamGridDbId, CancellationToken ct)
    {
        if (steamGridDbId is int sgdb && OptimizerSettings.HasSteamGridDb)
        {
            var fromSgdb = await SteamIdFromSteamGridDbAsync(sgdb, ct);
            if (fromSgdb is not null) return fromSgdb;
        }
        return await SteamStoreSearchIdAsync(title, ct);
    }

    private static readonly (string Kind, string File, string Label)[] SteamStoreAssets =
    [
        ("cover", "library_600x900.jpg", "Cover"),
        ("wide", "header.jpg", "Wide"),
        ("hero", "library_hero.jpg", "Hero"),
        ("logo", "logo.png", "Logo"),
        ("icon", "capsule_231x87.jpg", "Icon")
    ];

    private static string SteamStoreAssetUrl(int steamAppId, string file) =>
        "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/" + steamAppId + "/" + file;

    private static async Task<ArtworkSet?> FromSteamStoreAsync(string title, CancellationToken ct)
    {
        var id = await SteamStoreSearchIdAsync(title, ct);
        if (id is null) return null;
        var cover = SteamStoreAssetUrl(id.Value, "library_600x900.jpg");
        var wide = SteamStoreAssetUrl(id.Value, "header.jpg");
        var hero = SteamStoreAssetUrl(id.Value, "library_hero.jpg");
        var logo = SteamStoreAssetUrl(id.Value, "logo.png");
        var coverBytes = await DownloadAsync(cover, ct);
        if (coverBytes is null)
        {
            // Older titles sometimes only have capsule art.
            cover = SteamStoreAssetUrl(id.Value, "library_600x900_2x.jpg");
            coverBytes = await DownloadAsync(cover, ct);
        }
        if (coverBytes is null) return null;
        return new ArtworkSet
        {
            Source = "Steam",
            GridUrl = cover,
            WideUrl = wide,
            HeroUrl = hero,
            LogoUrl = logo,
            IconUrl = cover,
            Grid = coverBytes
        };
    }

    private static async Task<int?> SteamStoreSearchIdAsync(string title, CancellationToken ct)
    {
        var clean = StoreGame.StripVariant(title)?.Trim();
        if (string.IsNullOrWhiteSpace(clean)) return null;
        try
        {
            var url = "https://store.steampowered.com/api/storesearch/?term=" +
                      Uri.EscapeDataString(clean) + "&l=english&cc=US";
            using var resp = await Http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array)
                return null;
            var want = MatchKey(clean);
            int? best = null;
            var bestScore = 0;
            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id))
                    continue;
                var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                var folded = MatchKey(name);
                var score = 0;
                if (want.Length > 0 && folded == want) score += 12;

                if (score > bestScore)
                {
                    bestScore = score;
                    best = id;
                }
            }
            return bestScore >= 5 ? best : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<int?> SteamIdFromSteamGridDbAsync(int gameId, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, Api + "/games/id/" + gameId);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", OptimizerSettings.SteamGridDbKey);
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("data", out var data)) return null;
            if (data.TryGetProperty("external_store_ids", out var stores) &&
                stores.ValueKind == JsonValueKind.Object)
            {
                if (TryReadSteamId(stores, out var id)) return id;
            }
            if (data.TryGetProperty("platforms", out var platforms) &&
                platforms.ValueKind == JsonValueKind.Object &&
                TryReadSteamId(platforms, out var platformId))
                return platformId;
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryReadSteamId(JsonElement obj, out int id)
    {
        id = 0;
        foreach (var name in new[] { "steam", "Steam", "STEAM" })
        {
            if (!obj.TryGetProperty(name, out var el)) continue;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out id))
                return id > 0;
            if (el.ValueKind == JsonValueKind.String &&
                int.TryParse(el.GetString(), out id) && id > 0)
                return true;
        }
        return false;
    }

    public static async Task<List<ArtworkChoice>> ListGridsAsync(int gameId, CancellationToken ct) =>
        await ListKindAsync("grids", gameId, ct);

    public static async Task<List<ArtworkChoice>> ListAllAsync(int gameId, CancellationToken ct)
    {
        var list = new List<ArtworkChoice>();
        list.AddRange(await ListKindAsync("grids", gameId, ct));
        list.AddRange(await ListKindAsync("heroes", gameId, ct));
        list.AddRange(await ListKindAsync("logos", gameId, ct));
        list.AddRange(await ListKindAsync("icons", gameId, ct));
        return list;
    }

    public static async Task EnsureExtraAssetsAsync(ArtworkSet art, int? gameId, CancellationToken ct)
    {
        if (gameId is null || !OptimizerSettings.HasSteamGridDb) return;
        art.WideUrl ??= await FirstAssetAsync(
            $"grids/game/{gameId}?dimensions=920x430,460x215&nsfw=false&types=static", ct);
        art.HeroUrl ??= await FirstAssetAsync($"heroes/game/{gameId}?nsfw=false", ct);
        art.LogoUrl ??= await FirstAssetAsync($"logos/game/{gameId}?nsfw=false&types=static", ct);
        art.IconUrl ??= await FirstAssetAsync($"icons/game/{gameId}?nsfw=false", ct);
    }

    private static async Task<List<ArtworkChoice>> ListKindAsync(string endpoint, int gameId, CancellationToken ct)
    {
        var list = new List<ArtworkChoice>();
        var data = await ReadArrayAsync($"{endpoint}/game/{gameId}?nsfw=false&types=static", ct)
                   ?? (endpoint == "icons" ? await ReadArrayAsync($"{endpoint}/game/{gameId}?nsfw=false", ct) : null);
        if (data is null) return list;
        foreach (var item in data.Value.EnumerateArray())
        {
            var url = item.TryGetProperty("url", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(url)) continue;
            var w = item.TryGetProperty("width", out var we) && we.TryGetInt32(out var wi) ? wi : 0;
            var h = item.TryGetProperty("height", out var he) && he.TryGetInt32(out var hi) ? hi : 0;
            var style = item.TryGetProperty("style", out var st) ? st.GetString() ?? "" : "";
            var author = ReadAuthor(item);
            var thumb = item.TryGetProperty("thumb", out var th) ? th.GetString() : url;
            var kind = endpoint switch
            {
                "heroes" => "hero",
                "logos" => "logo",
                "icons" => "icon",
                _ => h >= w && w > 0 ? "cover" : "wide"
            };
            var title = kind switch
            {
                "hero" => "Hero",
                "logo" => "Logo",
                "icon" => "Icon",
                "wide" => "Wide",
                _ => "Cover"
            };
            list.Add(new ArtworkChoice
            {
                Url = url,
                ThumbUrl = thumb ?? url,
                Width = w,
                Height = h,
                Kind = kind,
                Author = author,
                Style = style,
                Label = string.Join(" · ", new[] { title, style, author }.Where(s => !string.IsNullOrWhiteSpace(s)))
            });
        }
        return list;
    }

    public static async Task<int?> FindGameIdAsync(string title, SystemProfile system, CancellationToken ct) =>
        await SearchGameIdAsync(title, system, ct);

    public static async Task<(bool ok, string message)> ValidateKeyAsync(string key, CancellationToken ct)
    {
        var cleaned = OptimizerSettings.CleanKey(key);
        if (cleaned.Length < 16)
            return (false, "Paste the API key from steamgriddb.com/profile/preferences/api (not SGDBoop).");
        using var req = new HttpRequestMessage(HttpMethod.Get, Api + "/search/autocomplete/Mario");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleaned);
        req.Headers.Accept.ParseAdd("application/json");
        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (resp.IsSuccessStatusCode)
            return (true, "SteamGridDB key works. Covers, heroes and logos will be fetched with it.");
        if ((int)resp.StatusCode is 401 or 403)
            return (false, "This key is rejected. Create a new one at steamgriddb.com/profile/preferences/api.");
        return (false, "SteamGridDB gaf HTTP " + (int)resp.StatusCode + ". " + Truncate(body));
    }

    internal static ArtworkSet FromSelection(OptimizerGame game) => new()
    {
        Source = game.ArtworkSource, GameId = game.SteamGridDbId, GridUrl = game.SelectedGridUrl,
        WideUrl = game.SelectedWideUrl, HeroUrl = game.SelectedHeroUrl,
        LogoUrl = game.SelectedLogoUrl, IconUrl = game.SelectedIconUrl,
        Grid = game.GridBytes, Wide = game.WideBytes, Hero = game.HeroBytes,
        Logo = game.LogoBytes, Icon = game.IconBytes
    };

    public static async Task FillBytesAsync(ArtworkSet art, CancellationToken ct)
    {
        art.Grid ??= await DownloadAsync(art.GridUrl, ct);
        art.Wide ??= await DownloadAsync(art.WideUrl, ct);
        art.Hero ??= await DownloadAsync(art.HeroUrl, ct);
        art.Logo ??= await DownloadAsync(art.LogoUrl, ct);
        art.Icon ??= await DownloadAsync(art.IconUrl, ct) ?? art.Grid;
    }

    private static async Task<ArtworkSet?> FromSteamGridDbAsync(string title, SystemProfile system, CancellationToken ct)
    {
        var gameId = await SearchGameIdAsync(title, system, ct);
        if (gameId is null) return null;

        var grid = await FirstAssetAsync($"grids/game/{gameId}?dimensions=600x900,342x482&nsfw=false&types=static", ct)
                   ?? await FirstAssetAsync($"grids/game/{gameId}?nsfw=false&types=static", ct);
        // A library preview needs only the portrait. Resolve the other URLs
        // lazily for the selected game or when preparing a Steam write.
        return grid == null ? null : new ArtworkSet
        {
            Source = "SteamGridDB", GameId = gameId, GridUrl = grid
        };
    }

    private static async Task<int?> SearchGameIdAsync(string title, SystemProfile system, CancellationToken ct)
    {
        var clean = StoreGame.StripVariant(title);
        var terms = system.Id is "hydra" or "app" or "lutris" or "game"
            ? new[] { clean, title, StoreGame.FoldTitle(clean) }
            : new[]
            {
                clean,
                title,
                clean + " " + system.Name,
                StoreGame.FoldTitle(clean)
            };

        foreach (var term in terms.Where(t => !string.IsNullOrWhiteSpace(t))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var data = await SearchAsync(term, ct);
            if (data is null || data.Value.GetArrayLength() == 0) continue;
            var id = PickGameId(data.Value, clean, system);
            if (id is not null) return id;
        }

        return null;
    }

    private static async Task<JsonElement?> SearchAsync(string term, CancellationToken ct)
    {
        var url = Api + "/search/autocomplete/" + Uri.EscapeDataString(term.Trim());
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", OptimizerSettings.SteamGridDbKey);
        req.Headers.Accept.ParseAdd("application/json");
        using var resp = await Http.SendAsync(req, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        if ((int)resp.StatusCode is 401 or 403)
            throw new HttpRequestException("Check the SteamGridDB key in Settings.");
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement.Clone();
        if (root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.False)
        {
            return null;
        }
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return null;
        return data.Clone();
    }

    internal static string MatchKey(string title)
    {
        var value = title.Replace("®", "").Replace("™", "").Replace("&", " and ");
        value = System.Text.RegularExpressions.Regex.Replace(value.ToLowerInvariant(), @"^the\s+|,\s*the$", "");
        return string.Concat(value.Normalize(System.Text.NormalizationForm.FormD).Where(char.IsLetterOrDigit));
    }

    internal static int? PickGameId(JsonElement data, string title, SystemProfile system)
    {
        var want = MatchKey(title);
        if (want.Length == 0) return null;
        JsonElement? best = null;
        var bestScore = 0;
        foreach (var item in data.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            var types = item.TryGetProperty("types", out var t) ? t.ToString() : "";
            var folded = MatchKey(name);
            if (folded != want) continue;
            var score = 12;
            if (types.Contains(system.Name, StringComparison.OrdinalIgnoreCase) ||
                types.Contains(system.Id, StringComparison.OrdinalIgnoreCase) ||
                types.Contains(system.Category, StringComparison.OrdinalIgnoreCase))
                score += 3;
            if (item.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True)
                score += 2;
            if (item.TryGetProperty("release_date", out _))
                score += 1;
            if (score > bestScore)
            {
                bestScore = score;
                best = item;
            }
        }
        if (best is null) return null;
        if (!best.Value.TryGetProperty("id", out var id)) return null;
        return id.TryGetInt32(out var nId) ? nId : null;
    }

    private static async Task<JsonElement?> ReadArrayAsync(string path, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Api + "/" + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", OptimizerSettings.SteamGridDbKey);
        req.Headers.Accept.ParseAdd("application/json");
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return null;
        return data.Clone();
    }

    private static async Task<string?> FirstAssetAsync(string path, CancellationToken ct)
    {
        var data = await ReadArrayAsync(path, ct);
        if (data is null || data.Value.GetArrayLength() == 0) return null;
        foreach (var item in data.Value.EnumerateArray())
        {
            if (item.TryGetProperty("url", out var url) && url.GetString() is { Length: > 8 } href)
                return href;
            if (item.TryGetProperty("thumb", out var thumb) && thumb.GetString() is { Length: > 8 } th)
                return th;
        }
        return null;
    }

    private static async Task<ArtworkSet?> FromLibretroAsync(string title, SystemProfile system, CancellationToken ct, string? fileName)
    {
        if (string.IsNullOrWhiteSpace(system.LibretroThumbs)) return null;
        var original = Path.GetFileNameWithoutExtension(fileName ?? "");
        var repo = system.LibretroThumbs.Replace(' ', '_');
        var catalogue = await LibretroCovers.GetAsync(Http, repo, ct);
        var match = catalogue?.Find(title, original);
        if (catalogue != null && match == null) return null;
        // A public API rate limit should still allow direct requests for common names.
        string[] names = match != null ? [match] :
            [original.Contains('(') ? original + ".png" : "", title + ".png", title + " (USA).png",
             title + " (Europe).png", title + " (World).png"];
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(name)) continue;
            var file = Uri.EscapeDataString(name.Trim());
            var box = $"https://raw.githubusercontent.com/libretro-thumbnails/{repo}/master/Named_Boxarts/{file}";
            var bytes = await DownloadAsync(box, ct);
            if (bytes is { Length: > 800 })
            {
                return new ArtworkSet
                {
                    Source = "Libretro",
                    GridUrl = box,
                    Grid = bytes
                };
            }
        }
        return null;
    }

    public static Task<byte[]?> DownloadAsync(string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url)) return Task.FromResult<byte[]?>(null);
        return ArtworkCache.GetOrFetchAsync(url, token => FetchAsync(url, token), ct);
    }

    private static async Task<byte[]?> FetchAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Referrer = new Uri("https://www.steamgriddb.com/");
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            using var image = CoverMask.Decode(bytes);
            return image != null ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadAuthor(JsonElement item)
    {
        if (!item.TryGetProperty("author", out var author)) return "";
        if (author.ValueKind == JsonValueKind.String)
            return author.GetString()?.Trim() ?? "";
        if (author.ValueKind == JsonValueKind.Object &&
            author.TryGetProperty("name", out var name))
            return name.GetString()?.Trim() ?? "";
        return "";
    }

    private static string Truncate(string text) =>
        string.IsNullOrWhiteSpace(text) ? "" : text.Length <= 180 ? text : text[..180] + "…";

    private static HttpClient Create()
    {
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
        {
            MaxResponseContentBufferSize = 24 * 1024 * 1024,
            Timeout = TimeSpan.FromSeconds(12)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) SESAME-GameOptimizer/1.0");
        return http;
    }
}
