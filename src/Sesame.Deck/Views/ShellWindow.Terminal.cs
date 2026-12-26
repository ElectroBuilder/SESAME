using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Sesame.Models;
using Sesame.Services;

namespace Sesame.Deck.Views;

public partial class ShellWindow
{
    private readonly TerminalDisplay _term = new();

    private void InitializeTerminal()
    {
        _client.ShellOutput += ShellOutput;
        FilesPanel.ScriptsRequested += RunScripts;
        TermBox.AddHandler(KeyDownEvent, TerminalKey, RoutingStrategies.Tunnel);
        TermBox.AddHandler(TextInputEvent, TerminalText, RoutingStrategies.Tunnel);
        TermBox.SizeChanged += (_, e) =>
        {
            if (_client.HasShell && e.NewSize.Width > 0)
                _client.ResizeShell((uint)Math.Max(20, e.NewSize.Width / 8), (uint)Math.Max(5, e.NewSize.Height / 17));
        };
        try
        {
            if (!_gameMode && File.ReadAllText(AppDataPaths.Combine("terminal.txt")).Trim() == "visible")
                ShowTerminal(true, focus: false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ShellOutput(string text) => Dispatcher.UIThread.Post(() =>
    {
        _term.Write(text);
        if (TermPanel.IsVisible) DisplayTerminal();
    });

    private void DisplayTerminal()
    {
        TermBox.Text = _term.Text;
        TermBox.CaretIndex = TermBox.Text?.Length ?? 0;
    }

    private void ShowTerminal(bool show, bool focus = true)
    {
        TermPanel.IsVisible = show;
        TermToggleBtn.Content = show ? "Hide terminal" : "Terminal";
        if (show)
        {
            DisplayTerminal();
            if (focus) TermBox.Focus();
        }
        if (_gameMode || !focus) return;
        try { File.WriteAllText(AppDataPaths.Combine("terminal.txt"), show ? "visible" : "hidden"); }
        catch (Exception ex) { SetStatus(ex.Message); }
    }

    private async void TerminalKey(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (ctrl && (e.Key == Key.A || (e.Key == Key.C && TermBox.SelectionStart != TermBox.SelectionEnd))) return;
        if (ctrl && !alt && e.Key == Key.V)
        {
            e.Handled = true;
            var profile = _client.ActiveProfile;
            try
            {
                if (Clipboard != null && await Clipboard.GetTextAsync() is string content &&
                    profile != null && _client.ActiveProfile == profile)
                    _client.SendShell(ToLinuxInput(content));
            }
            catch (Exception ex) { SetStatus(ex.Message); }
            return;
        }
        if (MapTerminalKey(e.Key, ctrl, alt) is not string seq) return;
        _client.SendShell(seq);
        e.Handled = true;
    }

    private void TerminalText(object? sender, TextInputEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text)) return;
        _client.SendShell(ToLinuxInput(e.Text));
        e.Handled = true;
    }

    private void ClearTerminal() { _term.Clear(); DisplayTerminal(); }
    private void TermToggle_Click(object? sender, RoutedEventArgs e) => ShowTerminal(!TermPanel.IsVisible);
    private void TermClear_Click(object? sender, RoutedEventArgs e) => ClearTerminal();
    private void TermInterrupt_Click(object? sender, RoutedEventArgs e) => _client.SendShell("\u0003");

    private async void TermScript_Click(object? sender, RoutedEventArgs e)
    {
        if (!_client.HasShell || Mutating) { SetStatus("Connect and wait for current work to finish."); return; }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Run a script on the Steam Deck",
            FileTypeFilter = [new FilePickerFileType("Scripts") { Patterns = ["*.sh","*.bash","*.py","*.ps1","*.zsh","*.fish"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not string path) return;
        await RunScriptFileAsync(path);
    }

    private async void RunScripts(List<RemoteItem> files)
    {
        var scripts = files.Where(IsDeckScript).ToList();
        if (scripts.Count == 0 || !_client.HasShell || Mutating) return;
        if (!await ConfirmPack("Run scripts", "Run on this Deck?\n" + string.Join("\n", scripts.Select(f => f.FullPath)))) return;
        ShowTerminal(true);
        foreach (var script in scripts)
            _client.SendShell("cd " + DeckClient.ShQuote(DeckClient.Parent(script.FullPath)) + " && " +
                ScriptCommand(DeckClient.ShQuote(script.FullPath), Path.GetExtension(script.Name)) + "\r");
    }
}
