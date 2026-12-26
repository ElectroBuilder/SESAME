using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Sesame.Services;
using Sesame.Services.N64;

namespace Sesame.Deck.Views;

public partial class LanguagePatchWindow : Window
{
    private readonly byte[] _rom = [];
    private List<BkTextLine> _lines = [];
    private CancellationTokenSource? _work;
    private bool _busy;
    private bool _closed;
    private static readonly FilePickerFileType Excel = new("Excel workbook") { Patterns = ["*.xlsx"] };
    private static readonly FilePickerFileType Csv = new("CSV") { Patterns = ["*.csv"] };

    public LanguagePatchWindow()
    {
        InitializeComponent();
        Kind.ItemsSource = new[] { "All texts", "Dialogue only", "Quiz only", "ROM text only", "Changed" };
        Kind.SelectedIndex = 0;
        Kind.SelectionChanged += (_, _) => Filter();
        Query.TextChanged += (_, _) => Filter();
        Closed += (_, _) => { _closed = true; _work?.Cancel(); };
    }

    public LanguagePatchWindow(byte[] rom, string name) : this()
    {
        _rom = rom;
        GameName.Text = name + " → Nederlands";
        Opened += async (_, _) => await LoadAsync();
    }

    private void Filter()
    {
        var query = Query.Text?.Trim() ?? "";
        Lines.ItemsSource = _lines.Where(line => (Kind.SelectedIndex switch
        {
            1 => line.Kind is BkTextKind.Dialog or BkTextKind.Raw,
            2 => line.Kind is BkTextKind.Quiz or BkTextKind.Grunty,
            3 => line.Kind == BkTextKind.Raw,
            4 => line.Changed,
            _ => true
        }) && (query.Length == 0 || line.Original.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            line.Translation.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            line.Speaker.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
        Count.Text = $"{_lines.Count} lines   ·   {_lines.Count(DutchTranslator.IsPending)} pending   ·   {_lines.Count(l => !l.Fits)} too long";
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Pages.IsEnabled = !busy;
        Stop.IsEnabled = _work != null;
        Offline.IsEnabled = Online.IsEnabled = BuildButton.IsEnabled = !busy && _lines.Count > 0;
    }

    private async Task LoadAsync()
    {
        SetBusy(true);
        try
        {
            TranslateSettings.Load();
            UpdateProvider();
            _lines = await Task.Run(() => LanguagePatcher.Extract(_rom, msg =>
                Dispatcher.UIThread.Post(() => Status.Text = msg)));
            if (_closed) return;
            foreach (var line in _lines)
                line.PropertyChanged += (_, e) =>
                {
                    if (_busy || e.PropertyName != nameof(BkTextLine.Translation)) return;
                    line.UserEdited = true;
                    DutchTranslator.Remember(line.Original, line.Translation, userEdit: true, max: line.MaxChars);
                    Count.Text = $"{_lines.Count} lines   ·   {_lines.Count(l => !l.Fits)} too long";
                };
            if (_lines.Count > 0) await TranslateAsync(true);
            else Status.Text = "No English dialogue found in this dump.";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { SetBusy(false); }
    }

    private async Task TranslateAsync(bool online)
    {
        using var cts = _work = new CancellationTokenSource();
        SetBusy(true);
        try
        {
            await DutchTranslator.TranslateAsync(_lines, p => Dispatcher.UIThread.Post(() =>
            {
                if (_work != cts) return;
                Progress.Maximum = Math.Max(1, p.Total);
                Progress.Value = p.Done;
                Status.Text = $"{p.Message}   ·   {p.FromCache} from cache";
            }), cts.Token, useCache: true, tryOnline: online);
            Status.Text = "Review the translations before building the ROM.";
        }
        catch (OperationCanceledException) { Status.Text = "Translation stopped. Completed lines are kept."; }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            _work = null;
            SetBusy(false);
            Filter();
            Phrases.ItemsSource = DutchIdioms.Scan(_lines);
        }
    }

    private async void Build_Click(object? sender, RoutedEventArgs e)
    {
        var tooLong = _lines.Count(line => !line.Fits);
        if (tooLong > 0 && !await ConfirmWindow.Ask(this, "Build ROM",
            $"{tooLong} lines exceed their available space. Shorten them automatically?")) return;
        SetBusy(true);
        try
        {
            var snapshot = _lines.ToList();
            Progress.Maximum = 100;
            var result = await Task.Run(() =>
            {
                DutchTranslator.RememberMany(snapshot);
                return LanguagePatcher.Build(_rom, snapshot, p => Dispatcher.UIThread.Post(() =>
                {
                    Progress.Value = p.Percent;
                    Status.Text = p.Message;
                }));
            });
            if (_closed) return;
            var name = GameName.Text!.Split(" → ")[0];
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, ' ');
            var saved = await RomOutput.SaveAsync(result.Rom, name.Trim() + " (NL)" + CartRom.Extension(result.Rom), null);
            Progress.Value = 100;
            Status.Text = result.Summary + " " + saved.Message;
            if (!_closed && (result.Errors == 0 || await ConfirmWindow.Ask(this, "Build ROM",
                $"{result.Errors} errors. {result.LastError}\nSaved locally in {saved.Path}.\nAlso add this copy to the Deck?")))
                Close(saved.Path);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { SetBusy(false); }
    }

    private async void Export_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                { Title = "Export texts", SuggestedFileName = "Translation.xlsx", FileTypeChoices = [Excel, Csv] });
            if (file?.TryGetLocalPath() is not string path) return;
            TranslationSheet.Export(path, _lines);
            Status.Text = "Exported to " + path;
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async void Import_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                { Title = "Import texts", FileTypeFilter = [Excel, Csv] });
            if (files.FirstOrDefault()?.TryGetLocalPath() is not string path) return;
            Status.Text = $"Imported {TranslationSheet.Import(path, _lines)} lines.";
            Phrases.ItemsSource = DutchIdioms.Scan(_lines);
            Filter();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void UpdateProvider()
    {
        DeepLKey.Clear();
        Provider.Text = TranslateSettings.HasDeepL ? "DeepL key saved." : "Online translation uses Google without a DeepL key.";
    }

    private void SaveKey_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if ((DeepLKey.Text?.Trim().Length ?? 0) <= 8) { Status.Text = "Enter a valid DeepL key."; return; }
            TranslateSettings.SaveDeepLKey(DeepLKey.Text!);
            UpdateProvider();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async void ClearKey_Click(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmWindow.Ask(this, "Translation settings", "Remove the saved DeepL key?")) return;
        try { TranslateSettings.ClearKey(); UpdateProvider(); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async void Clear_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy || !await ConfirmWindow.Ask(this, "Clear cache", "Clear saved translations? Current lines will stay.")) return;
        try { DutchTranslator.ClearCache(); Status.Text = "Cache cleared."; }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async void Online_Click(object? sender, RoutedEventArgs e) => await TranslateAsync(true);
    private async void Offline_Click(object? sender, RoutedEventArgs e) => await TranslateAsync(false);
    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
    private void Stop_Click(object? sender, RoutedEventArgs e) => _work?.Cancel();
}
