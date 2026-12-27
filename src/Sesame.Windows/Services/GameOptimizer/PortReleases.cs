using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Sesame.Models;

namespace Sesame.Services.GameOptimizer;

/// <summary>A frozen user selection. No command, executable path or arbitrary URL can be supplied by a listing.</summary>
public sealed record PortProfile(string Repo, string Tag, string Asset, string Sha256, string Title, string Console,
    string BaseId = "", string? PreviousTag = null)
{
    [JsonIgnore] public bool LocalOnly => Repo == "josiahg2502-glitch/NewSuperPaperBros";
    [JsonIgnore] public bool LegacyLinux => Repo is "OpenDriver2/REDRIVER2" or "ecruells/resident-evil-pc-decomp";
    [JsonIgnore]
    public string Folder => BaseId.Length != 0 ? BaseId : "port" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Repo.ToLowerInvariant())))[..20].ToLowerInvariant();
    [JsonIgnore] public string StandalonePath => "sesame://port/" + Folder;
    [JsonIgnore] public string Label => $"{Repo} · {Tag} · {Asset}";
    [JsonIgnore] public bool IsValid => PortReleases.Valid(this);

    internal static OptimizerGame Standalone(PortProfile profile) => new()
    {
        Generated = profile, PreferNative = true, RomPath = profile.StandalonePath,
        SystemId = "ports", FolderName = "ports", SystemName = "Linux ports", Category = "Native",
        FileName = profile.Asset, OriginalTitle = profile.Title, DisplayName = profile.Title,
        SearchQuery = profile.Title, Selected = true, Status = "Native port"
    };

    public static void Choose(OptimizerGame game, PortProfile profile)
    {
        if (!game.CanSelect || !game.IsRom || !profile.IsValid)
            throw new InvalidOperationException("Choose an unlocked game and a valid Linux profile.");
        if (profile.BaseId != "" && game.RecompId != profile.BaseId)
            throw new InvalidOperationException("This release requires a matching dump.");
        game.Generated = profile;
        game.PreferNative = true;
        game.Selected = true;
    }
}

public static class PortReleases
{
    internal sealed record Asset(string Name, string Sha256);
    internal sealed record Release(string Repo, string Tag, Asset[] Assets);
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static readonly Dictionary<string, Release> Seed = JsonSerializer.Deserialize<Dictionary<string, Release>>(
        NativeRecomp.Resource("recomp-releases.json"), Options)!;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { MaxResponseContentBufferSize = 3_000_000, Timeout = TimeSpan.FromSeconds(10) };
    private static string Cache => AppDataPaths.Combine("generated-ports.json");
    private static readonly object Gate = new();
    private static readonly Dictionary<string, PortProfile> Changes = Load();
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "dbz-burst-limit-recompiled", "xrevive-midnight-club-3",
        "otavix-gow-ascension", "gowc-pc", "fefw-recomp", "darkwatch-darker-edition"
    };

    private static Dictionary<string, PortProfile> Load()
    {
        try
        {
            if (File.Exists(Cache) && new FileInfo(Cache).Length <= 4_000_000)
                return JsonSerializer.Deserialize<Dictionary<string, PortProfile>>(File.ReadAllText(Cache), Options) ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return [];
    }

    private static bool SafePart(string? text) => text is { Length: > 0 and <= 180 } &&
        Regex.IsMatch(text, @"\A[A-Za-z0-9][A-Za-z0-9_.+-]*\z") && !text.Contains("..");
    private static bool SafeRepo(string? repo) => repo?.Split('/') is [var org, var project] && SafePart(org) && SafePart(project);
    internal static bool Valid(PortProfile p) => SafeRepo(p.Repo) && SafePart(p.Tag) && SafePart(p.Asset) &&
        p.Sha256?.Length == 64 && p.Sha256.All(char.IsAsciiHexDigitLower) &&
        p.Title is { Length: > 0 and <= 180 } && !p.Title.Any(char.IsControl) &&
        p.Console is { Length: > 0 and <= 180 } && !p.Console.Any(char.IsControl) &&
        (p.BaseId == "" || p.BaseId != null && NativeRecomp.Catalog.TryGetValue(p.BaseId, out var r) && p.Repo == r.Repo) &&
        Score(p.Repo, p.Asset) > 0;

    // Prefer SteamOS builds, then AppImages and portable archives. Do not select an arbitrary
    // file if two alternatives score equally. An ELF check still runs after extraction.
    internal static int Score(string repo, string name)
    {
        if (!SafePart(name)) return 0;
        var n = name.ToLowerInvariant();
        if (repo == "ecruells/resident-evil-pc-decomp" && Regex.IsMatch(n, @"^residentevil-[\d.]+-linux-x86\.tar\.gz$"))
            return 15;
        if (repo == "elmasas/lcs-recomp" && name == "lcs-recomp-f1371f6858ab077c6c3ad8214705c9b4f2efc10e.tar.gz" ||
            repo == "AmarilloNL/ssx-recomp" && name == "ssx-linux-installer.sh" ||
            repo == "literalynn/BurnoutDominatorReversed" && name == "BurnoutDominator.py" ||
            repo == "AsobiCodes/rac-rs" && Regex.IsMatch(n, @"^rac-rs-[\d.]+\.zip$")) return 70;
        if (Regex.IsMatch(n, @"(?:^|[-_.])(?:arm|win[-_.]|mac[-_.])|arm64|aarch|powerpc|ppc|riscv|i[3-6]86|x86(?![_-]64)|win32|win64|windows|macos|darwin|osx|freebsd|android|\.app\.|proton|wine|source|debug|symbols|server|docker|upscaler|firmware|soundtrack|music|texture|mods?[-_.]|migrator|editor|translator|appimage\.tar|toolchain|llvm|host-objects|[-_.]dev[-_.]")) return 0;
        var deck = Regex.IsMatch(n, "steam[-_.]?(deck|os)");
        if (n.Contains("flatpak"))
            return n.EndsWith(".zip") && repo is "hedge-dev/UnleashedRecomp" or "sonicnext-dev/MarathonRecomp" ? 5 : 0;
        var type = n.EndsWith(".appimage") ? 50 : n.EndsWith(".tar.gz") || n.EndsWith(".tgz") ? 40
            : n.EndsWith(".tar.xz") ? 35 : n.EndsWith(".zip") ? 30 : n.EndsWith(".tar.bz2") ? 25
            : n.EndsWith("-linux") ? 12 : 0;
        if (type == 0 || !deck && type != 50 && !n.Contains("linux") && !n.Contains("ubuntu")) return 0;
        return type + (deck ? 100 : 0) + (Regex.IsMatch(n, "x86[_-]64|amd64|x64") ? 4 : 0)
            + (n.Contains("launcher") ? 2 : 0) - (Regex.IsMatch(n, @"[-_.](compat|noavx2|standalone)[-_.]") ? 1 : 0);
    }

    internal static PortProfile? Generate(string game, string console, Release release)
    {
        if (!SafeRepo(release.Repo) || !SafePart(release.Tag)) return null;
        var ranked = release.Assets.Select(a => (File: a, Score: Score(release.Repo, a.Name)))
            .Where(a => a.Score > 0).OrderByDescending(a => a.Score).ToArray();
        if (ranked.Length == 0 || ranked.Length > 1 && ranked[0].Score == ranked[1].Score) return null;
        var file = ranked[0].File;
        var profile = new PortProfile(release.Repo, release.Tag, file.Name, file.Sha256, game, console);
        return Valid(profile) ? profile : null;
    }

    internal static string? Project(RecompDirectory.Entry e)
    {
        if (e.Stage is "Offline" or "Taken down" || Excluded.Contains(e.Id)) return null;
        // A few projects use a separate official launcher, or have changed GitHub org.
        if (Seed.TryGetValue(e.Id, out var embedded) && SafeRepo(embedded.Repo)) return embedded.Repo;
        return SafeRepo(e.Repo) ? e.Repo : null;
    }

    internal static PortProfile? Find(RecompDirectory.Entry entry)
    {
        if (Project(entry) is not { } repo) return null;
        Seed.TryGetValue(entry.Id, out var release);
        lock (Gate)
        {
            if (Changes.TryGetValue(repo, out var candidate) && candidate is { BaseId: "" } && Valid(candidate) &&
                candidate.Repo == repo && (release == null || !RecompDirectory.Newer(release.Tag, candidate.Tag)))
                return candidate with { Title = entry.Game, Console = entry.Console };
        }
        return release == null ? null : Generate(entry.Game, entry.Console, release);
    }

    internal static PortProfile? Updated(string repo, string tag)
    {
        lock (Gate)
        {
            if (Changes.TryGetValue(repo, out var p) && p != null && p.Repo == repo && Valid(p) &&
                (RecompDirectory.Newer(p.Tag, tag) || p.PreviousTag == tag && p.Tag != tag)) return p;
        }
        return null;
    }

    internal static bool IsNewRelease(RecompDirectory.Entry e, PortProfile profile) =>
        profile.PreviousTag != null || Seed.TryGetValue(e.Id, out var baseline) && profile.Tag != baseline.Tag;

    internal static int UpdateCount()
    {
        lock (Gate)
            return Changes.Values.Count(p => p is { PreviousTag: not null } && p.PreviousTag != p.Tag &&
                !NativeRecomp.Catalog.Values.Any(r => r.Repo == p.Repo) && Valid(p));
    }

    internal static Release ParseRelease(string repo, string tag, string html)
    {
        if (!SafeRepo(repo) || !SafePart(tag) || html.Length > 3_000_000) throw new InvalidDataException("Invalid release.");
        var prefix = "/" + repo + "/releases/download/" + tag + "/";
        var files = new List<Asset>();
        foreach (var fragment in html.Split("<li ", StringSplitOptions.None).Skip(1))
        {
            var end = fragment.IndexOf("</li>", StringComparison.OrdinalIgnoreCase);
            if (end < 0) continue;
            var item = fragment[..end];
            var link = Regex.Match(item, "href=\"([^\"]{1,600})\"");
            if (!link.Success || !link.Groups[1].Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var name = link.Groups[1].Value[prefix.Length..];
            var hash = Regex.Match(item, @"sha256:([a-f0-9]{64})\b");
            if (SafePart(name)) files.Add(new(name, hash.Groups[1].Value));
        }
        return new(repo, tag, files.ToArray());
    }

    internal static Release ParseApi(string repo, string tag, string json)
    {
        if (!SafeRepo(repo) || !SafePart(tag) || json.Length > 3_000_000) throw new InvalidDataException("Invalid release.");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("tag_name").GetString() != tag || root.GetProperty("draft").GetBoolean())
            throw new InvalidDataException("Unexpected release tag.");
        var files = new List<Asset>();
        var prefix = $"https://github.com/{repo}/releases/download/{tag}/";
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString();
            var url = asset.GetProperty("browser_download_url").GetString();
            if (!SafePart(name) || !string.Equals(url, prefix + name, StringComparison.OrdinalIgnoreCase)) continue;
            var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
            files.Add(new(name!, digest?.StartsWith("sha256:", StringComparison.Ordinal) == true ? digest[7..] : ""));
        }
        return new(repo, tag, files.ToArray());
    }

    private static async Task<Release> ReadAssets(string repo, string tag, CancellationToken token)
    {
        try
        {
            var page = await Fetch(repo, tag, token).ConfigureAwait(false);
            var parsed = ParseRelease(repo, tag, page);
            if (parsed.Assets.Any(a => a.Sha256.Length == 64)) return parsed;
        }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { }
        // Fall back to the public API when the release page format changes.
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{repo}/releases/tags/{tag}");
        request.Headers.UserAgent.ParseAdd("SESAME-Deck/1.0");
        using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return ParseApi(repo, tag, await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
    }

    private static async Task<string> Fetch(string repo, string? tag, CancellationToken token)
    {
        if (!SafeRepo(repo) || tag != null && !SafePart(tag)) throw new InvalidDataException("Invalid release URL.");
        var prefix = $"https://github.com/{repo}/releases/";
        using var request = tag == null ? new HttpRequestMessage(HttpMethod.Head, prefix + "latest")
            : new HttpRequestMessage(HttpMethod.Get, prefix + "expanded_assets/" + tag);
        request.Headers.UserAgent.ParseAdd("SESAME-Deck/1.0");
        using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
        if (tag != null)
        {
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
        var target = response.Headers.Location?.ToString();
        if (target != null && target.StartsWith(prefix + "tag/", StringComparison.OrdinalIgnoreCase)
            && SafePart(target[(prefix.Length + 4)..])) return target[(prefix.Length + 4)..];
        throw new InvalidDataException("No stable GitHub release found.");
    }

    internal static async Task<PortProfile?> Discover(string repo, string game, string console, string? tag,
        CancellationToken token = default)
    {
        tag ??= await Fetch(repo, null, token).ConfigureAwait(false);
        lock (Gate)
        {
            if (Changes.TryGetValue(repo, out var saved) && saved != null && saved.Repo == repo &&
                saved.Tag == tag && saved.IsValid) return saved;
        }
        var embedded = Seed.Values.FirstOrDefault(r => r.Repo == repo);
        if (embedded != null && (tag == embedded.Tag || RecompDirectory.Newer(embedded.Tag, tag)) &&
            Generate(game, console, embedded) is { } known) return known;
        var next = Generate(game, console, await ReadAssets(repo, tag, token).ConfigureAwait(false));
        if (next != null)
        {
            lock (Gate)
            {
                if (Changes.TryGetValue(repo, out var old) && old != null && old.Repo == repo && Valid(old) &&
                    (RecompDirectory.Newer(old.Tag, next.Tag) || old.Tag == next.Tag && old.Sha256 != next.Sha256))
                    throw new InvalidDataException("Changed or older release. Kept the previous profile.");
                next = next with { PreviousTag = old is { IsValid: true } && old.Repo == repo ? old.Tag : embedded?.Tag };
                Changes[repo] = next;
            }
        }
        return next;
    }

    internal static void Save()
    {
        lock (Gate)
        {
            var temp = Cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(Changes, Options));
                File.Move(temp, Cache, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // Only the embedded snapshot is trusted offline for a first install. For every other
    // candidate confirm the exact tag, filename and digest with the publisher, not the cache.
    internal static async Task Verify(PortProfile p)
    {
        if (!Valid(p)) throw new InvalidDataException("Invalid Linux release profile.");
        if (Seed.Values.Any(r => r.Repo == p.Repo && r.Tag == p.Tag &&
            r.Assets.Any(a => a.Name == p.Asset && a.Sha256 == p.Sha256))) return;
        var release = await ReadAssets(p.Repo, p.Tag, default).ConfigureAwait(false);
        if (!release.Assets.Any(a => a.Name == p.Asset && a.Sha256 == p.Sha256))
            throw new InvalidDataException("GitHub no longer confirms this package and digest. Check releases again.");
    }
}
