using System.IO;
using Sesame.Models;
using Sesame.Services;
#if WINDOWS
using System.Windows.Input;

namespace Sesame;

public partial class MainWindow
#else
using Avalonia.Input;

namespace Sesame.Deck.Views;

public partial class ShellWindow
#endif
{
    private async Task RunScriptFileAsync(string path)
    {
        if (!_client.HasShell || _busy || OtherWork || _drainingStoreQueue) return;
        var profile = _client.ActiveProfile;
        if (!await ConfirmPack("Run script", $"Run {Path.GetFileName(path)} on {profile?.Name}?")) return;
        if (!_client.HasShell || _client.ActiveProfile != profile) return;
        try
        {
            var name = "sesame-" + Guid.NewGuid().ToString("N") + Path.GetExtension(path);
            await PackWorkAsync("Copying script…", () => _client.UploadFileNew(path, "/tmp", null, name));
            if (!_client.HasShell || _client.ActiveProfile != profile) return;
#if WINDOWS
            ApplyTerminalVisible(true);
            TermBox.Focus();
#else
            ShowTerminal(true);
#endif
            _client.SendShell(ScriptCommand(DeckClient.ShQuote("/tmp/" + name), Path.GetExtension(name)) + "\r");
            PackStatus = "Script started in terminal";
        }
        catch (Exception ex) { await PackMessage("Terminal", ex.Message); }
    }

    internal static bool IsDeckScript(RemoteItem item)
    {
        if (item.IsDirectory) return false;
        return Path.GetExtension(item.Name).ToLowerInvariant() is
            ".sh" or ".bash" or ".zsh" or ".fish" or ".py" or ".ps1";
    }

    private static string ScriptCommand(string quotedPath, string? extension)
    {
        return extension?.ToLowerInvariant() switch
        {
            ".py" => "python3 " + quotedPath,
            ".fish" => "fish " + quotedPath,
            ".zsh" => "zsh " + quotedPath,
            ".ps1" => "(command -v pwsh >/dev/null && pwsh -NoLogo -File " + quotedPath +
                      ") || (command -v powershell >/dev/null && powershell -File " + quotedPath +
                      ") || echo 'PowerShell (pwsh) staat niet op de Deck.'",
            _ => "bash " + quotedPath
        };
    }

    private static string ToLinuxInput(string text) => text.Replace("\r\n", "\r").Replace('\n', '\r');

    private static string? MapTerminalKey(Key key, bool ctrl, bool alt)
    {
        if (alt) return null;
        if (ctrl)
        {
            return key switch
            {
                Key.C => "\u0003",
                Key.D => "\u0004",
                Key.Z => "\u001a",
                Key.L => "\u000c",
                Key.U => "\u0015",
                Key.W => "\u0017",
                Key.R => "\u0012",
                Key.A => "\u0001",
                Key.E => "\u0005",
                Key.K => "\u000b",
                Key.H => "\u0008",
                _ when key is >= Key.A and <= Key.Z =>
                    ((char)(key - Key.A + 1)).ToString(),
                _ => null
            };
        }

        return key switch
        {
            Key.Return or Key.Enter => "\r",
            Key.Back => "\u007f",
            Key.Tab => "\t",
            Key.Escape => "\u001b",
            Key.Up => "\u001b[A",
            Key.Down => "\u001b[B",
            Key.Right => "\u001b[C",
            Key.Left => "\u001b[D",
            Key.Home => "\u001b[H",
            Key.End => "\u001b[F",
            Key.Delete => "\u001b[3~",
            Key.Insert => "\u001b[2~",
            Key.PageUp => "\u001b[5~",
            Key.PageDown => "\u001b[6~",
            _ => null
        };
    }
}
