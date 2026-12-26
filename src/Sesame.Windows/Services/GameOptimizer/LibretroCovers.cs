using System.Collections.Concurrent;
using System.Text.Json;

namespace Sesame.Services.GameOptimizer;

/// <summary>One catalogue per console, shared by all cover workers. Only the chosen image is requested.</summary>
internal sealed class LibretroCovers
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<LibretroCovers?>>> Catalogues = new();
    private const string Prefix = "Named_Boxarts/";
    private readonly Dictionary<string, List<string>> _byTitle = new(StringComparer.Ordinal);

    internal LibretroCovers(IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            if (!file.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || file.Contains('/') || file.Contains('\\')) continue;
            var key = ArtworkClient.MatchKey(RomNameCleaner.Clean(file));
            if (key.Length == 0) continue;
            if (!_byTitle.TryGetValue(key, out var variants)) _byTitle[key] = variants = [];
            variants.Add(file);
        }
    }

    internal string? Find(string title, string original)
    {
        if (!_byTitle.TryGetValue(ArtworkClient.MatchKey(title), out var files)) return null;
        var regions = new[] { "World", "USA", "Europe", "Japan", "Australia", "Germany", "France", "Netherlands" };
        var requested = regions.FirstOrDefault(region => original.Contains("(" + region, StringComparison.OrdinalIgnoreCase));
        return files.OrderByDescending(file => file.Equals(original + ".png", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(file => requested != null && file.Contains("(" + requested, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(file => file.Contains("(World"))
            .ThenByDescending(file => file.Contains("(USA"))
            .ThenByDescending(file => file.Contains("(Europe"))
            .ThenBy(file => file.Length)
            .ThenBy(file => file, StringComparer.Ordinal).First();
    }

    internal static async Task<LibretroCovers?> GetAsync(HttpClient client, string repo, CancellationToken ct)
    {
        var entry = Catalogues.GetOrAdd(repo, key => new Lazy<Task<LibretroCovers?>>(
            () => Task.Run(() => LoadAsync(client, key))));
        return await entry.Value.WaitAsync(ct);
    }

    private static async Task<LibretroCovers?> LoadAsync(HttpClient client, string repo)
    {
        string[]? files = null;
        var path = Path.Combine(AppDataPaths.CacheDir("art-cache"), "libretro-" + repo + ".json");
        try
        {
            if (File.Exists(path))
            {
                files = JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(path));
                if (files is { Length: > 0 } && File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-7))
                    return new LibretroCovers(files);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        try
        {
            var url = $"https://api.github.com/repos/libretro-thumbnails/{repo}/git/trees/master?recursive=1";
            using var response = await client.GetAsync(url);
            response.EnsureSuccessStatusCode();
            using var data = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            if (data.RootElement.TryGetProperty("tree", out var tree) && tree.ValueKind == JsonValueKind.Array)
            {
                var names = tree.EnumerateArray().Select(e => e.GetProperty("path").GetString())
                    .Where(s => s != null && s.StartsWith(Prefix, StringComparison.Ordinal) && s.EndsWith(".png"))
                    .Select(s => s![Prefix.Length..]).ToArray();
                if (names.Length > 0)
                {
                    files = names;
                    await File.WriteAllTextAsync(path, JsonSerializer.Serialize(files));
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or
                                   IOException or UnauthorizedAccessException or KeyNotFoundException)
        {
            // Keep the last working catalogue during outages or rate limits.
        }
        return files is { Length: > 0 } ? new LibretroCovers(files) : null;
    }
}
