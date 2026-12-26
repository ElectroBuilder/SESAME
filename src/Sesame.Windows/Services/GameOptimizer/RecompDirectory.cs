using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sesame.Models;

namespace Sesame.Services.GameOptimizer;

/// <summary>Public discovery metadata only. Never provides executables, commands or hashes to the installer.</summary>
public static class RecompDirectory
{
    public const string Credit = "https://portedgames.com/recompiled-games/";
    private const string Source = "https://raw.githubusercontent.com/wangxiaoxiang5599/recompiled-games-list/main/data/recompiled-games.json";
    private const string GitHub = "https://github.com/";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { MaxResponseContentBufferSize = 3_000_000, Timeout = TimeSpan.FromSeconds(8) };
    private static readonly SemaphoreSlim RefreshLock = new(1, 1);
    private static string Cache => AppDataPaths.Combine("recomp-directory.json");
    private static string Offline => AppDataPaths.Combine("recomp-offline");
    private static volatile Snapshot? _current;
    private static Snapshot Current => _current ??= Load();
    private static readonly DateTimeOffset Epoch = DateTimeOffset.MinValue;
    public static bool AutoCheck => !File.Exists(Offline);
    public static void SetAutoCheck(bool enabled)
    {
        if (enabled) File.Delete(Offline);
        else File.WriteAllText(Offline, "Daily recomp checks disabled");
    }

    public sealed record Entry(string Id, string Game, string Console, string Project, string? Url, string Method,
        string Stage, string[] Platforms, string Added)
    {
        internal string? Repo => Url != null && Regex.IsMatch(Url, @"\Ahttps://github\.com/[A-Za-z0-9._-]+/[A-Za-z0-9._-]+/?\z")
            ? Url[GitHub.Length..].TrimEnd('/') : null;
    }

    public sealed record Row(string Title, string Details, string? Link, bool IsNew, bool HasUpdate, bool Ready, bool Linux)
    {
        public override string ToString() => Title;
    }

    private sealed record Snapshot(Entry[] Entries, Dictionary<string, string> Releases, string[] Changed,
        DateTimeOffset Checked, DateTimeOffset Attempt, int Unavailable)
    {
        private Dictionary<string, Entry>? _index;
        internal Entry? Find(string key) => (_index ??= Entries.GroupBy(e => IndexKey(e.Console, e.Game))
            .ToDictionary(g => g.Key, g => g.First())).GetValueOrDefault(key);
    }

    private static string IndexKey(string system, string name) => system.ToLowerInvariant() + "/" +
        string.Concat(name.Normalize(NormalizationForm.FormD).Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static string ConsoleName(string id) => id switch
    {
        "gc" => "GameCube", "x360" => "Xbox 360", "xbox" => "Xbox", "wiiu" => "Wii U",
        "nds" => "DS", "3ds" => "3DS", _ => id.ToUpperInvariant()
    };

    internal static Entry? Candidate(OptimizerGame game)
    {
        if (!game.IsRom || game.HasRecomp || string.IsNullOrEmpty(game.SystemId)) return null;
        return Current.Find(IndexKey(ConsoleName(game.SystemId), LibraryManager.SearchTitle(game.DisplayName)));
    }

    public static bool HasUpdate(OptimizerGame game) => NativeRecomp.Match(game) is { } r &&
        (game.NativeUpgrade || Update(r.Repo) != null);

    internal static string? Update(string repo) => Current.Releases.GetValueOrDefault(repo);
    public static string ButtonText
    {
        get
        {
            var n = Current.Changed.Length + Current.Releases.Count;
            return n > 0 ? $"Recomps ({n})" : "Recomps";
        }
    }
    public static string Status
    {
        get
        {
            var s = Current;
            var age = s.Checked == Epoch ? "Offline list" : $"List checked {s.Checked.LocalDateTime:g}";
            var failed = s.Unavailable > 0 ? $" · {s.Unavailable} checks unavailable, kept prior data" : "";
            return $"{age} · {s.Entries.Length} projects · {s.Changed.Length} new/changed · {s.Releases.Count} newer releases{failed}";
        }
    }

    public static readonly string[] Filters = ["All projects", "Install profiles", "New / changed", "New releases", "Linux listed"];

    public static List<Row> Browse(string? query, int filter)
    {
        var entries = Current;
        var rows = new List<Row>();
        var recipes = NativeRecomp.Catalog.Values.ToLookup(r => r.Repo, StringComparer.OrdinalIgnoreCase);
        foreach (var recipe in NativeRecomp.Catalog.Values)
        {
            var update = entries.Releases.GetValueOrDefault(recipe.Repo);
            rows.Add(new Row($"{ConsoleName(recipe.System)}  ·  {recipe.Title}  ·  {recipe.Tag}" +
                (update != null ? $"  →  {update}" : ""),
                $"Linux x64  ·  {recipe.Repo}\nScan a matching dump ({recipe.Region}) and sync from the library. {recipe.Controls}" +
                (update != null ? $"\nUpstream {update} found. Only {recipe.Tag} is verified for installation." : ""),
                GitHub + recipe.Repo + "/releases", false, update != null, true, true));
        }
        foreach (var item in entries.Entries)
        {
            bool changed = entries.Changed.Contains(item.Id);
            if (!changed && item.Repo != null && recipes.Contains(item.Repo)) continue;
            var platforms = string.Join(", ", item.Platforms);
            var link = item.Repo == null || item.Stage is "Offline" or "Taken down" ? null : GitHub + item.Repo;
            rows.Add(new Row($"{item.Console}  ·  {item.Game}  ·  {item.Stage}" + (changed ? "  ·  New / changed" : ""),
                $"{item.Project}  ·  {item.Method}  ·  {platforms}\nDirectory only. Linux tags can include Wine or source builds. Controller support unverified.",
                link, changed, false, false, item.Platforms.Contains("Linux")));
        }
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return rows.Where(r => filter switch
        {
            1 => r.Ready, 2 => r.IsNew, 3 => r.HasUpdate, 4 => r.Linux, _ => true
        }).Where(r => words.All(word => (r.Title + " " + r.Details).Contains(word, StringComparison.OrdinalIgnoreCase)))
          .OrderByDescending(r => r.HasUpdate).ThenByDescending(r => r.Ready).ThenByDescending(r => r.IsNew)
          .ThenBy(r => r.Title).ToList();
    }

    internal static Entry[] Parse(string json)
    {
        var entries = JsonSerializer.Deserialize<Entry[]>(json, Json) ?? throw new InvalidDataException();
        static bool Text(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length < 180 && !s.Any(char.IsControl);
        if (entries.Length is < 1 or > 10000 || entries.Any(e => e == null || !Text(e.Id) || !Text(e.Game)
            || !Text(e.Console) || !Text(e.Project) || !Text(e.Method) || !Text(e.Stage) || !Text(e.Added)
            || e.Platforms == null || e.Platforms.Length > 40 || !e.Platforms.All(Text))
            || entries.DistinctBy(e => e.Id).Count() != entries.Length)
            throw new InvalidDataException("Invalid project listing.");
        return entries;
    }

    private static Snapshot Load()
    {
        try
        {
            if (File.Exists(Cache) && new FileInfo(Cache).Length <= 4_000_000 &&
                JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(Cache), Json) is
                { Entries.Length: > 0, Releases: not null, Changed: not null } saved)
            {
                Parse(JsonSerializer.Serialize(saved.Entries, Json));
                return saved;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
        return new(Parse(NativeRecomp.Resource("recomp-directory.json")), [], [], Epoch, Epoch, 0);
    }

    internal static string[] Changes(Entry[] old, Entry[] next)
    {
        var prior = old.ToDictionary(e => e.Id);
        return next.Where(e => !prior.TryGetValue(e.Id, out var p) || e.Stage != p.Stage ||
            e.Url != p.Url || !e.Platforms.ToHashSet().SetEquals(p.Platforms)).Select(e => e.Id).ToArray();
    }

    internal static bool Newer(string? tag, string pinned)
    {
        static Version? ParseTag(string? t) => t is { Length: <= 48 } &&
            Regex.Match(t, @"\A(?:launcher-)?v?(\d+\.\d+(?:\.\d+){0,2})\z") is { Success: true } match &&
            Version.TryParse(match.Groups[1].Value, out var v) ? v : null;
        return ParseTag(tag) is { } a && ParseTag(pinned) is { } b && a > b;
    }

    internal static string ReleaseTag(string repo, Uri? location)
    {
        var prefix = GitHub + repo + "/releases/tag/";
        if (location is not { IsAbsoluteUri: true } ||
            !location.AbsoluteUri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("No release for this repository.");
        var tag = location.AbsoluteUri[prefix.Length..];
        if (!Regex.IsMatch(tag, @"\A(?:launcher-)?v?\d+\.\d+(?:\.\d+){0,2}\z"))
            throw new InvalidDataException("Unsupported release version.");
        return tag;
    }

    public static async Task RefreshAsync(bool force = false)
    {
        if (!force && !AutoCheck) return;
        await RefreshLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var s = Current;
            var now = DateTimeOffset.UtcNow;
            if (!force && now - s.Attempt < TimeSpan.FromHours(s.Unavailable > 0 ? 6 : 24)) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            var token = timeout.Token;
            using var slots = new SemaphoreSlim(3);
            async Task<string> Fetch(string? repo)
            {
                await slots.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    using var request = repo == null ? new HttpRequestMessage(HttpMethod.Get, Source)
                        : new HttpRequestMessage(HttpMethod.Head, GitHub + repo + "/releases/latest");
                    request.Headers.UserAgent.ParseAdd("SESAME-Deck/1.0");
                    using var response = await Http.SendAsync(request, token).ConfigureAwait(false);
                    if (repo != null && (int)response.StatusCode is 301 or 302 or 307 or 308)
                        return ReleaseTag(repo, response.Headers.Location);
                    response.EnsureSuccessStatusCode();
                    if (repo != null) throw new InvalidDataException("Missing release redirect.");
                    return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                }
                finally { slots.Release(); }
            }
            // Always check the same embedded repository list, regardless of the user's ROMs.
            async Task<(string Repo, string? Tag, bool Failed)> Latest(NativeRecomp.Recipe r)
            {
                try
                {
                    var tag = await Fetch(r.Repo).ConfigureAwait(false);
                    return (r.Repo, Newer(tag, r.Tag) ? tag : null, false);
                }
                catch (Exception) { return (r.Repo, s.Releases.GetValueOrDefault(r.Repo), true); }
            }

            var feed = Fetch(null);
            var checks = Task.WhenAll(NativeRecomp.Catalog.Values.DistinctBy(r => r.Repo).Select(Latest));
            var next = s with { Attempt = now, Unavailable = 0 };
            try
            {
                var entries = Parse(await feed.ConfigureAwait(false));
                if (entries.Length < s.Entries.Length / 2) throw new InvalidDataException();
                var changed = Changes(s.Entries, entries);
                next = next with { Entries = entries, Checked = now, Changed = changed };
            }
            catch (Exception) { next = next with { Unavailable = 1 }; }
            var updates = await checks.ConfigureAwait(false);
            next = next with
            {
                Releases = updates.Where(u => u.Tag != null).ToDictionary(u => u.Repo, u => u.Tag!),
                Unavailable = next.Unavailable + updates.Count(u => u.Failed)
            };
            _current = next;
            var tmp = Cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(next, Json));
                File.Move(tmp, Cache, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        finally { RefreshLock.Release(); }
    }
}
