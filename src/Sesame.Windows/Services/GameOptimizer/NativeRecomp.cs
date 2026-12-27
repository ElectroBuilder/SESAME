using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sesame.Models;

namespace Sesame.Services.GameOptimizer;

/// <summary>Fixed game adapters and explicitly selected, digest-pinned Linux release profiles.</summary>
public static class NativeRecomp
{
    internal sealed record Recipe(string Title, string Region, string Repo, string Tag, string Sha256,
        string System = "n64", int Players = 0, string Controls = "", int Revision = 1)
    {
        public string InstallFolder => Revision > 1 ? $"{Sha256[..16]}-r{Revision}" : Sha256[..16];
    }

    internal static string Resource(string name)
    {
        using var stream = typeof(NativeRecomp).Assembly.GetManifestResourceStream("Sesame." + name)
            ?? throw new InvalidOperationException($"Missing {name} resource.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    public static string ControllerMappings => Resource("linux-gamecontrollers.txt");

    internal static string PadScript()
    {
        // Keep the entire SSH command below the Linux per-argument size limit.
        using var buffer = new MemoryStream();
        using (var zip = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
            zip.Write(Encoding.UTF8.GetBytes(ControllerMappings));
        return Resource("sesame-pads.py").Replace("MAPPINGS = ''",
            $"MAPPINGS = '{Convert.ToBase64String(buffer.ToArray())}'");
    }

    private static readonly Dictionary<string, JsonElement> Profiles = new[] { "recomps.json", "native-ports.json" }
        .SelectMany(file => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Resource(file))!)
        .ToDictionary();
    internal static readonly IReadOnlyDictionary<string, Recipe> Catalog =
        JsonSerializer.Deserialize<Dictionary<string, Recipe>>(JsonSerializer.Serialize(Profiles), new JsonSerializerOptions
            { PropertyNameCaseInsensitive = true })!;

    internal static Recipe? Match(OptimizerGame game)
    {
        if (!game.IsRom) return null;
        if (game.Generated is { IsValid: true } p)
        {
            if (p.BaseId.Length > 0)
                return game.RecompId == p.BaseId && Catalog.TryGetValue(p.BaseId, out var adapter) && adapter.System == game.SystemId
                    ? adapter with { Tag = p.Tag, Sha256 = p.Sha256, Revision = 1 } : null;
            return new Recipe(p.Title, p.Console, p.Repo, p.Tag, p.Sha256, "generated", 0,
                "Generated profile. The port may ask for game files on first launch.");
        }
        return Catalog.TryGetValue(game.RecompId, out var port) && game.SystemId == port.System ? port : null;
    }

    internal static bool NeedsUpgrade(SteamShortcut shortcut, OptimizerGame game) =>
        IsNative(shortcut) && Match(game) is { } recipe &&
        !shortcut.Exe.Contains("/" + recipe.InstallFolder + "/sesame-recomp", StringComparison.Ordinal);

    public static string Description(OptimizerGame game)
    {
        if (SteamCompat.IsManualLinuxCandidate(game))
            return "Local game · SESAME checks Linux executables on sync. The game manages its own data and player slots.";
        if (!game.IsRom) return "";
        if (Match(game) is { } recipe)
            return $"{recipe.Title} ({recipe.Region}) · {recipe.Repo} {recipe.Tag}\n" +
                   (game.Generated?.LegacyLinux == true ? "Linux x86 · " : "Linux x64 · ") +
                   (recipe.System == "n64" ? "Vulkan · Auto resolution · " : "Keep original dump · ") +
                   (recipe.Players == 0 ? "" : recipe.Players == 1 ? "1 local player. " : $"Up to {recipe.Players} local players. ") +
                   recipe.Controls + (game.NativeUpgrade ? "\nSync to switch to this packaged version." : "") +
                   (PortReleases.Updated(recipe.Repo, recipe.Tag) is { } next ? $"\nUpdate available · {next.Tag}. Choose it in Recomps." :
                    RecompDirectory.Update(recipe.Repo) is { } newer && newer != recipe.Tag ? $"\nUpstream {newer} found. Linux package unconfirmed." : "");
        if (game.RecompId.StartsWith('!') && Catalog.TryGetValue(game.RecompId[1..], out var other))
            return $"Native version needs an unmodified {other.Region} dump of {other.Title}. This file does not match.";
        if (RecompDirectory.Suggest(game) is { } pick)
            return "Title match only · " + pick.Label + "\nSelect native to install this port. It may ask for your files on first launch.";
        return game.RecompId == "?" ? "Native check unavailable. Rescan with Python 3 on the Deck."
            : RecompDirectory.Candidate(game) is { } project
                ? $"Possible project · {project.Project} ({project.Stage}). No verified install for this file. See Recomps."
                : game.SystemId == "n64" ? "No native match. Use an unmodified .z64, .v64, .n64 or single-ROM ZIP for a supported game." : "";
    }

    public static string CheckGamepads(DeckClient client, OptimizerGame game)
    {
        var recipe = game.UseRecomp ? Match(game) : null;
        var args = new[] { PadScript(), "--probe", recipe == null ? game.SystemId : game.RecompId,
            (recipe?.Players ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture) };
        var output = client.Execute("python3 -c " + string.Join(" ", args.Select(DeckClient.ShQuote)), 15);
        var line = output.Split('\n').LastOrDefault(s => s.StartsWith("SESAME:", StringComparison.Ordinal));
        return line == null ? "Cannot check the Deck's controllers." : JsonSerializer.Deserialize<string>(line[7..]) ?? "";
    }

    public static string SyncNotice(IReadOnlyCollection<OptimizerGame> selected)
    {
        var count = selected.Count(g => g.UseRecomp);
        var pads = selected.Count(g => g.ManageGamepads && g.AutoGamepads);
        var releases = selected.Where(g => g.UseRecomp && g.Generated != null)
            .Select(g => $"{g.Generated!.Repo} {g.Generated.Tag}" + (g.Generated.LocalOnly ? " (local file)" : "")).Distinct().ToList();
        return (count > 0
            ? $"\n\nNative builds selected: {count}. SESAME uses project releases from GitHub or your local packages. " +
              "ROMs stay local. Native saves are separate from emulator saves."
            : "") + (releases.Count > 0 ? "\nThird-party Linux packages. Trust these publishers before launching:\n" +
                string.Join("\n", releases.Take(6)) + (releases.Count > 6 ? $"\n+ {releases.Count - 6} more" : "") : "") +
            (pads > 0 ? $"\nShortcuts with automatic Steam Input: {pads}." : "");
    }

    internal static bool IsNative(SteamShortcut shortcut) =>
        shortcut.Exe.EndsWith("/sesame-recomp\"", StringComparison.Ordinal) ||
        shortcut.Exe.EndsWith("/sesame-recomp", StringComparison.Ordinal);

    // Keep a stable library identity across release updates, re-sync and a switch back
    // to the emulator. Never put a user-controlled ROM path on the native shell command line.
    internal static string Marker(string path) => "--rom-id=" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.Replace('\\', '/'))));

    internal static (string Exe, string StartDir, string LaunchOptions) Launch(OptimizerGame game, string home)
    {
        var recipe = Match(game) ?? throw new InvalidOperationException("No matching native release.");
        var folder = DeckClient.Combine(home, $".local/share/sesame/recomp/{game.Generated?.Folder ?? game.RecompId}/{recipe.InstallFolder}");
        return LaunchComposer.ForSteam(SteamCrc.Quote(folder + "/sesame-recomp"), folder,
            Marker(game.RomPath) + (game.AutoGamepads ? "" : " --manual"));
    }

    internal static Dictionary<string, string> Probe(DeckClient client, IEnumerable<RomFileHit> files)
    {
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        var all = files.ToList();
        foreach (var system in Catalog.Values.Select(p => p.System).Distinct())
        {
            var profiles = Profiles.Where(p => Catalog[p.Key].System == system).ToDictionary();
            var paths = all.Where(f => f.SystemFolder == system ||
                (system is "xbox" or "x360" && f.SystemFolder == RomScan.Review &&
                 f.FullPath.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) && !results.ContainsKey(f.FullPath)));
            foreach (var batch in paths.Select(f => f.FullPath).Chunk(system == "nds" ? 8 : 48))
            {
                try
                {
                    var ids = Run<string[]>(client, 90, "scan", profiles, batch);
                    if (ids.Length != batch.Length) throw new InvalidDataException("Incomplete native scan.");
                    for (var i = 0; i < batch.Length; i++)
                        if (ids[i].Length > 0) results[batch[i]] = ids[i];
                }
                catch
                {
                    foreach (var path in batch) results[path] = "?";
                }
            }
        }
        return results;
    }

    internal static void Install(DeckClient client, OptimizerGame game)
    {
        if (!game.UseRecomp) throw new InvalidOperationException("Select a supported native release.");
        var key = game.Generated?.Folder ?? game.RecompId;
        var profile = new Dictionary<string, JsonElement>();
        if (game.Generated is { } p)
        {
            PortReleases.Verify(p).GetAwaiter().GetResult();
            profile[key] = JsonSerializer.SerializeToElement(new
            {
                generated = true, repo = p.Repo, tag = p.Tag, asset = p.Asset, sha256 = p.Sha256,
                adapter = p.BaseId == "" ? (JsonElement?)null : Profiles[p.BaseId]
            });
        }
        else profile[key] = Profiles[key];
        var result = Run<string>(client, game.Generated != null ? 1200 : 480, "install", profile, key, game.RomPath, PadScript());
        if (result != "installed") throw new InvalidOperationException(result);
    }

    private static T Run<T>(DeckClient client, int timeout, string action, Dictionary<string, JsonElement> profiles,
        params string[] args)
    {
        var script = Resource("recomp.py");
        if (action == "install") script = script.Replace("# SESAME_PORT_INSTALLER", Resource("port-install.py"));
        var argv = new[] { script, action, JsonSerializer.Serialize(profiles) }.Concat(args);
        var output = client.Execute("python3 -c " + string.Join(" ", argv.Select(DeckClient.ShQuote)), timeout);
        var line = output.Split('\n').LastOrDefault(s => s.StartsWith("SESAME:", StringComparison.Ordinal));
        if (line != null && JsonSerializer.Deserialize<T>(line[7..]) is { } result) return result;
        throw new InvalidOperationException("Native setup did not finish. Check Python 3 and the Deck connection.");
    }
}
