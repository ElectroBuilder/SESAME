using Sesame.Services;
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
    public RecompWindow()
    {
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
            try { await RecompDirectory.RefreshAsync(true); Render(); }
            catch (Exception ex) { StatusLine.Text = ex.Message; }
            finally { Check.IsEnabled = true; }
        };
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
    }

#if !WINDOWS
    internal void HandlePad(PadAction action)
    {
        if (action == PadAction.Back) Close();
        if (action == PadAction.Confirm) OpenLink((Results.SelectedItem as RecompDirectory.Row)?.Link);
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
