using Sesame.Services;
using Sesame.Models;
using Sesame.Services.GameOptimizer;
#if WINDOWS
using System.Windows;
namespace Sesame;
#else
using Avalonia.Controls;
using Sesame.Deck.Input;
namespace Sesame.Deck.Views;
#endif

public partial class RecompWindow : Window
{
    private readonly IReadOnlyList<OptimizerGame> _games;
    private readonly bool _connected;
    public OptimizerGame? Queued { get; private set; }
    private sealed record SourceChoice(OptimizerGame? Game, string Text)
    {
        public override string ToString() => Text;
    }

    public RecompWindow() : this([], false) { }

    public RecompWindow(IReadOnlyList<OptimizerGame> games, bool connected)
    {
        _games = games;
        _connected = connected;
        InitializeComponent();
        Filter.ItemsSource = RecompDirectory.Filters;
        Filter.SelectedIndex = 0;
        Daily.IsChecked = RecompDirectory.AutoCheck;
        Filter.SelectionChanged += (_, _) => Render();
        Query.TextChanged += (_, _) => Render();
        Results.SelectionChanged += (_, _) => ShowEntry();
        Done.Click += (_, _) => Close();
        Daily.Click += (_, _) =>
        {
            try { RecompDirectory.SetAutoCheck(Daily.IsChecked == true); }
            catch (Exception ex) { StatusLine.Text = ex.Message; Daily.IsChecked = RecompDirectory.AutoCheck; }
        };
        Check.Click += async (_, _) =>
        {
            Check.IsEnabled = false;
            StatusLine.Text = "Checking the project directory and GitHub releases…";
            try { await RecompDirectory.RefreshAsync(true, _games.Select(g => g.Generated).OfType<PortProfile>().ToList()); Render(); }
            catch (Exception ex) { StatusLine.Text = ex.Message; }
            finally { Check.IsEnabled = true; }
        };
        Inspect.Click += async (_, _) =>
        {
            if (Results.SelectedItem is not RecompDirectory.Row row || !row.CanCheck) return;
            Inspect.IsEnabled = false;
            Results.IsEnabled = false;
            StatusLine.Text = "Checking the latest package and publisher checksum…";
            try
            {
                await RecompDirectory.CheckProjectAsync(row);
                Render();
                var match = Results.ItemsSource?.Cast<RecompDirectory.Row>().FirstOrDefault(r =>
                    row.Adapter != "" ? r.Adapter == row.Adapter : r.Project?.Id == row.Project?.Id);
                if (match != null) Results.SelectedItem = match;
            }
            catch (Exception ex) { StatusLine.Text = ex.Message; }
            finally { Results.IsEnabled = true; ShowEntry(); }
        };
        QueueButton.Click += (_, _) => QueueSelection();
        OpenProject.Click += (_, _) => OpenLink((Results.SelectedItem as RecompDirectory.Row)?.Link);
        SourceButton.Click += (_, _) => OpenLink(RecompDirectory.Credit);
        Render();
    }

    private void Render()
    {
        var entries = RecompDirectory.Browse(Query.Text, Filter.SelectedIndex);
        Results.ItemsSource = entries;
        Results.SelectedIndex = entries.Count == 0 ? -1 : 0;
        StatusLine.Text = RecompDirectory.Status + $" · {entries.Count} shown";
        ShowEntry();
    }

    private void ShowEntry()
    {
        var selected = Results.SelectedItem as RecompDirectory.Row;
        Details.Text = selected?.Details ?? "No matches. Try a different name, platform or filter.";
        OpenProject.IsEnabled = selected?.Link != null;
        Inspect.IsEnabled = selected?.CanCheck == true;
        var choices = new List<SourceChoice>();
        if (selected is { Ready: true } && _connected)
        {
            var matches = RecompDirectory.Sources(selected, _games);
            choices.AddRange(matches.Select(g => new SourceChoice(g, g.SystemId == "ports"
                ? "Installed port · " + g.DisplayName : g.DisplayName + " · " + g.RomPath)));
            if (selected.Adapter == "" && selected.Profile != null &&
                !_games.Any(g => g.RomPath == selected.Profile.StandalonePath))
            {
                var initial = new SourceChoice(null, "New Steam tile · import files in the port");
                if (matches.Count == 0 || !RecompDirectory.Suggested(selected, matches[0])) choices.Insert(0, initial);
                else choices.Add(initial);
            }
        }
        bool ready = choices.Count > 0;
        QueueButton.IsEnabled = SourceList.IsEnabled = ready;
        if (!ready) choices.Add(new(null, !_connected ? "Connect to the Deck and finish scanning first" :
            selected?.Ready == true ? "Scan a matching dump first" : "No automatic profile available"));
        SourceList.ItemsSource = choices;
        SourceList.SelectedIndex = 0;
    }

    private void QueueSelection()
    {
        if (!_connected || !QueueButton.IsEnabled || Results.SelectedItem is not RecompDirectory.Row row ||
            SourceList.SelectedItem is not SourceChoice source) return;
        try
        {
            Queued = RecompDirectory.Queue(row, source.Game);
            Close();
        }
        catch (Exception ex) { StatusLine.Text = ex.Message; }
    }

#if !WINDOWS
    internal void HandlePad(PadAction action)
    {
        if (action == PadAction.Back) Close();
        if (action == PadAction.Confirm) { QueueSelection(); return; }
        if (action == PadAction.Native && SourceList.IsEnabled)
            SourceList.SelectedIndex = (SourceList.SelectedIndex + 1) % SourceList.ItemCount;
        if (action is PadAction.PrevTab or PadAction.NextTab)
            Filter.SelectedIndex = Math.Clamp(Filter.SelectedIndex + (action == PadAction.NextTab ? 1 : -1),
                0, RecompDirectory.Filters.Length - 1);
        if (Results.ItemCount == 0) return;
        var delta = action switch
        {
            PadAction.Up => -1, PadAction.Down => 1, PadAction.Left => -10, PadAction.Right => 10, _ => 0
        };
        if (delta == 0) return;
        Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + delta, 0, Results.ItemCount - 1);
        Results.ScrollIntoView(Results.SelectedIndex);
    }
#endif

    private void OpenLink(string? url)
    {
        if (url == null) return;
        try { LocalOpen.OpenLocalPath(url); }
        catch (Exception ex) { StatusLine.Text = ex.Message; }
    }
}
