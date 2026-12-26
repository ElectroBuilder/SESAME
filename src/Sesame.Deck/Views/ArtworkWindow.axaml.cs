using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Sesame.Models;
using Sesame.Services.GameOptimizer;

namespace Sesame.Deck.Views;

public partial class ArtworkWindow : Window
{
    private static readonly string[] Kinds = ["cover", "wide", "hero", "logo", "icon", "set"];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly OptimizerGame _game = new();
    private readonly Action? _persist;
    private readonly List<ArtworkChoice> _choices = [];
    private bool _applying;

    public sealed record Option(string Title, string Subtitle, ArtworkChoice Main, List<ArtworkChoice> Extras);

    public ArtworkWindow()
    {
        InitializeComponent();
        Kind.ItemsSource = new[] { "Cover", "Wide", "Hero", "Logo", "Icon", "Sets" };
        Kind.SelectedIndex = 0;
        Kind.SelectionChanged += (_, _) => Filter();
        Choices.SelectionChanged += (_, _) => ApplyButton.IsEnabled = !_applying && Choices.SelectedItem != null;
        Closed += (_, _) => _lifetime.Cancel();
    }

    public ArtworkWindow(OptimizerGame game, Action persist) : this()
    {
        _game = game;
        _persist = persist;
        GameTitle.Text = game.DisplayName;
        Masks.IsChecked = OptimizerSettings.UseMasks;
        Opened += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var ct = _lifetime.Token;
        try
        {
            RefreshPreview();
            Status.Text = "Looking for artwork…";
            _choices.AddRange(await ArtworkGallery.SearchAsync(_game, ct));
            Filter();
            foreach (var choice in _choices)
            {
                ct.ThrowIfCancellationRequested();
                choice.Preview = Decode(await ArtworkClient.DownloadAsync(choice.ThumbUrl, ct));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void Filter()
    {
        if (Kind.SelectedIndex < 0) return;
        var kind = Kinds[Kind.SelectedIndex];
        var options = kind == "set"
            ? ArtworkPacks.Build(_choices).Where(p => p.PieceCount != 0)
                .Select(p => new Option(p.Title, p.Subtitle, p.Pieces.First(), p.Pieces.Skip(1).ToList())).ToList()
            : _choices.Where(c => c.Kind == kind)
                .Select(c => new Option(c.Label, $"{c.Author}   {c.Width} × {c.Height}", c, [])).ToList();
        Choices.ItemsSource = options;
        Status.Text = options.Count > 0 ? $"{options.Count} options" : "No results. Try a different search title or category.";
    }

    private async void Use_Click(object? sender, RoutedEventArgs e)
    {
        if (Choices.SelectedItem is not Option option || _applying) return;
        _applying = true;
        Kind.IsEnabled = Choices.IsEnabled = ApplyButton.IsEnabled = false;
        try
        {
            Status.Text = "Loading selection…";
            if (!await ArtworkGallery.ApplyAsync(_game, option.Extras.Prepend(option.Main),
                () => !_lifetime.IsCancellationRequested, _lifetime.Token))
            {
                Status.Text = "Could not load the selection. Previous artwork kept.";
                return;
            }
            RefreshPreview();
            _persist?.Invoke();
            Status.Text = "Selection saved for the next Steam sync.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            _applying = false;
            Kind.IsEnabled = Choices.IsEnabled = ApplyButton.IsEnabled = true;
        }
    }

    private static Bitmap? Decode(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            using var stream = new MemoryStream(bytes);
            return Bitmap.DecodeToWidth(stream, 320);
        }
        catch { return null; }
    }

    private void RefreshPreview()
    {
        var profile = ArtworkGallery.Profile(_game);
        var mask = OptimizerSettings.UseMaskFor(profile.Id);
        var portrait = _game.GridBytes ?? _game.WideBytes;
        var wide = _game.WideBytes ?? portrait;
        Cover.Source = Decode(mask && portrait != null
            ? CoverMask.Portrait(portrait, profile, _game.IsRomHack, _game.IsTranslation) : portrait);
        Wide.Source = Decode(mask && wide != null
            ? CoverMask.Landscape(wide, profile, _game.IsRomHack, _game.IsTranslation) : wide);
        if (Cover.Source != null) _game.Cover = Cover.Source;
        if (Wide.Source != null) _game.CoverWide = Wide.Source;
        Hero.Source = Decode(_game.HeroBytes);
        Logo.Source = Decode(_game.LogoBytes);
        GameIcon.Source = Decode(_game.IconBytes);
    }

    private void Mask_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            OptimizerSettings.UseMasks = Masks.IsChecked == true;
            OptimizerSettings.Save();
            RefreshPreview();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void Done_Click(object? sender, RoutedEventArgs e) => Close();
}
