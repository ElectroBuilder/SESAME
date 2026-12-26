using Avalonia.Controls;

namespace Sesame.Deck.Views;

public partial class SettingsWindow : Window
{
    public Func<bool>? CanUpdate { set => Page.CanUpdate = value; }

    public SettingsWindow()
    {
        InitializeComponent();
        RequestedThemeVariant = Avalonia.Application.Current?.RequestedThemeVariant;
        Closing += (_, e) => { if (!Page.SaveOnClose() || !Page.CommitLaunchers()) e.Cancel = true; };
    }
}
