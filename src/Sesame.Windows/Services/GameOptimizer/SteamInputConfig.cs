using System.Globalization;
using System.Text.Json;
using Sesame.Models;

namespace Sesame.Services.GameOptimizer;

public static class SteamInputConfig
{
    internal static Dictionary<string, string> Modes(IEnumerable<OptimizerGame> automatic,
        IEnumerable<OptimizerGame> wii)
    {
        var modes = new Dictionary<string, string>();
        // Steam's per-shortcut apps keys are signed. Only the Wii motion path
        // needs raw access to the Joy-Cons instead of gamepad emulation.
        foreach (var game in automatic.Concat(wii))
            if (game.SteamAppId != 0)
                modes[unchecked((int)game.SteamAppId).ToString(CultureInfo.InvariantCulture)] =
                    game.SystemId == "wii" && !game.UseRecomp ? "0" : "2";
        return modes;
    }

    internal static string? Apply(DeckClient client, string config, IEnumerable<OptimizerGame> automatic,
        IEnumerable<OptimizerGame> wii)
    {
        var modes = Modes(automatic, wii);
        if (modes.Count == 0) return null;
        var path = DeckClient.Combine(config, "localconfig.vdf");
        try
        {
            var args = new[] { NativeRecomp.Resource("steam-input.py"), path, JsonSerializer.Serialize(modes) };
            var result = client.Execute("python3 -c " + string.Join(" ", args.Select(DeckClient.ShQuote)), 45).Trim();
            if (result == "SESAME-INPUT-OK") return null;
            return result.Length > 0 ? result : "Could not update localconfig.vdf. Check Controller Settings in Steam.";
        }
        catch (Exception ex) { return ex.Message; }
    }
}
