using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Sesame.Models;
using Sesame.Services;
using Sesame.Services.GameOptimizer;

namespace Sesame.Deck.Views;

public partial class GamesPage : UserControl
{
    private readonly ObservableCollection<GameEntry> _games = new();
    private bool _busy;

    public event Action<OptimizerGame>? ManualChanged;
    public event Action<string?>? ManualRemoved;
    public event Action<string>? OpenFolder;
    public event Action<StoreGame?>? SearchPacks;
    public event Func<GameEntry?, Task>? InstallMod, PatchRom, TranslateDutch;
    private void Mod_Click(object? sender, RoutedEventArgs e) => _ = InstallMod?.Invoke(GameList.SelectedItem as GameEntry);
    private void Patch_Click(object? sender, RoutedEventArgs e) => _ = PatchRom?.Invoke(GameList.SelectedItem as GameEntry);
    private void Dutch_Click(object? sender, RoutedEventArgs e) => _ = TranslateDutch?.Invoke(GameList.SelectedItem as GameEntry);
    public event Action<string>? StatusChanged;
    public IReadOnlyList<GameEntry> Items => _games;

    public GamesPage()
    {
        InitializeComponent();
        GameList.ItemsSource = _games;
        GameSearch.TextChanged += (_, _) => FilterRows();
        GameList.SelectionChanged += (_, _) => UpdateGameActions();
        UpdateGameActions();
    }

    public void OnConnected() => AddManuals();

    private async void Scan_Click(object? sender, RoutedEventArgs e) => await ScanAsync();

    public async Task ScanAsync(bool overlay = true, IReadOnlyList<RomFileHit>? snapshot = null)
    {
        var session = DeckSession.Current;
        if (!session.Connected || _busy) return;
        var key = session.Client.ActiveProfile?.Id;
        _busy = true;
        if (overlay)
        {
            BusyOverlay.IsVisible = true;
            BusyTitle.Text = "Scanning games…";
            BusyText.Text = "Reading ROM folders and mods. This can take a moment.";
        }
        try
        {
            var (found, mods) = await Task.Run(() => session.Library.ScanWithMods(session.Client, session.Catalog, snapshot));
            if (!session.Connected || session.Client.ActiveProfile?.Id != key) return;
            _games.Clear();
            foreach (var game in found)
                _games.Add(game);
            AddManuals();
            ModsScanned?.Invoke(mods);
            HintText.Text = $"{_games.Count} games.";
            StatusChanged?.Invoke($"Games: {_games.Count}");
        }
        catch (Exception ex)
        {
            HintText.Text = "Scan failed: " + ex.Message;
        }
        finally
        {
            _busy = false;
            if (overlay) BusyOverlay.IsVisible = false;
        }
    }

    private void AddManuals()
    {
        foreach (var item in ManualShortcutStore.Load()
                     .Where(x => x.AddedByUser && x.Kind.Equals("Game", StringComparison.OrdinalIgnoreCase)))
        {
            var entry = ManualShortcutStore.ToLibraryEntry(item);
            if (_games.All(g => !string.Equals(g.RomPath, entry.RomPath, StringComparison.OrdinalIgnoreCase)))
                _games.Add(entry);
        }
        FilterRows();
        GamesChanged?.Invoke();
    }

    public event Action? GamesChanged;
    public event Action<IReadOnlyDictionary<string, IReadOnlyList<string>>>? ModsScanned;

    private async void Add_Click(object? sender, RoutedEventArgs e)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null || !DeckSession.Current.Connected) return;
        var dlg = new PromptWindow("Game");
        if (await dlg.ShowDialog<bool>(owner) != true) return;
        ManualShortcutStore.Upsert(dlg.Result);
        var entry = ManualShortcutStore.ToLibraryEntry(dlg.Result);
        GameSearch.Text = "";
        _games.Add(entry);
        GamesChanged?.Invoke();
        ManualChanged?.Invoke(ManualShortcutStore.ToGame(dlg.Result));
        HintText.Text = entry.DisplayName + " added. It stays until you remove it.";
    }

    private void Remove_Click(object? sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is not GameEntry game || !game.IsManual) return;
        if (!string.IsNullOrEmpty(game.ManualId))
        {
            ManualShortcutStore.Delete(game.ManualId);
            ManualRemoved?.Invoke(game.ManualId);
        }
        _games.Remove(game);
        FilterRows();
        GamesChanged?.Invoke();
    }

    private void OpenRom_Click(object? sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is GameEntry { RomPath: var p } && !string.IsNullOrEmpty(p))
            OpenFolder?.Invoke(DeckClient.Parent(p));
    }

    private void OpenMods_Click(object? sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is GameEntry g)
            OpenFolder?.Invoke(g.ModPath ?? DeckSession.Current.Catalog.EdenMods);
    }

    private void OpenSaves_Click(object? sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is not GameEntry g) return;
        OpenFolder?.Invoke(g.SavePath ?? DeckSession.Current.Library.Eden.Primary?.Folder
            ?? DeckSession.Current.Catalog.EdenUsersRoot);
    }

    private void OpenTextures_Click(object? sender, RoutedEventArgs e)
    {
        if (GameList.SelectedItem is GameEntry g && !string.IsNullOrEmpty(g.TexturePath))
            OpenFolder?.Invoke(g.TexturePath);
    }

    private void SearchPacks_Click(object? sender, RoutedEventArgs e)
    {
        var game = GameList.SelectedItem as GameEntry;
        SearchPacks?.Invoke(game?.Identity);
    }

    private void FilterRows()
    {
        var selected = GameList.SelectedItem;
        GameList.ItemsSource = string.IsNullOrWhiteSpace(GameSearch.Text) ? _games :
            _games.Where(row => LibraryManager.Matches(row, GameSearch.Text)).ToList();
        if (selected is not null && GameList.Items.Contains(selected)) GameList.SelectedItem = selected;
    }

    public void Clear()
    {
        GameSearch.Text = "";
        _games.Clear();
        FilterRows();
        HintText.Text = "Connect to the Deck first.";
    }

    private void ClearGameSearch_Click(object? sender, RoutedEventArgs e) => GameSearch.Text = "";

    private void UpdateGameActions()
    {
        var game = GameList.SelectedItem as GameEntry;
        ModButton.IsEnabled = game != null && SwitchModLayout.ValidProgramId(game.TitleId) && SwitchModLayout.IsSwitch(game.System);
        PatchButton.IsEnabled = !string.IsNullOrEmpty(game?.RomPath);
        DutchButton.IsEnabled = game != null && LanguagePatcher.Supports(game);
        RemoveGame.IsEnabled = game?.IsManual == true;
        GameFolder.IsEnabled = !string.IsNullOrEmpty(game?.RomPath);
        GameMods.IsEnabled = !string.IsNullOrEmpty(game?.ModPath);
        GameTextures.IsEnabled = !string.IsNullOrEmpty(game?.TexturePath);
        GameSaves.IsEnabled = !string.IsNullOrEmpty(game?.SavePath);
    }
}
