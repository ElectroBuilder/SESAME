using Avalonia.Controls;
using Sesame.Deck.Input;
using Avalonia.Interactivity;

namespace Sesame.Deck.Views;

public partial class ConfirmWindow : Window
{
    public ConfirmWindow() => InitializeComponent();

    public ConfirmWindow(string title, string message) : this()
    {
        Title = title;
        MessageText.Text = message;
    }

    public static async Task<bool> Ask(Window owner, string title, string message)
    {
        var dlg = new ConfirmWindow(title, message);
        return await dlg.ShowDialog<bool>(owner);
    }

    public static Task Inform(Window owner, string title, string message)
    {
        var dialog = new ConfirmWindow(title, message);
        dialog.NoButton.IsVisible = false;
        dialog.YesButton.Content = "OK";
        return dialog.ShowDialog<bool>(owner);
    }

    public void HandlePad(PadAction action)
    {
        if (action == PadAction.Back) { Close(false); return; }
        if (action == PadAction.Confirm)
        {
            Close(!NoButton.IsVisible || YesButton.IsKeyboardFocusWithin);
            return;
        }
        if (!NoButton.IsVisible || action == PadAction.Right) YesButton.Focus();
        else if (action == PadAction.Left) NoButton.Focus();
    }

    private void Yes_Click(object? sender, RoutedEventArgs e) => Close(true);
    private void No_Click(object? sender, RoutedEventArgs e) => Close(false);
}
