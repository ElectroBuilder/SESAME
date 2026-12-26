using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Sesame.Deck.Views;
using Sesame.Deck.Input;
using Avalonia.VisualTree;
using Sesame.Services.Mii;

namespace Sesame;

public partial class MiiView
{
    private Window? Owner => TopLevel.GetTopLevel(this) as Window;

    private void InitPlatform()
    {
        // Avalonia TextChanged may be deferred. Only promote text to the draft
        // synchronously, while we still know whether the editor is loading.
        NameBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !_suppressEditorEvents) ScheduleEditorChange();
        };
        MiiQuery.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) SearchMiis();
        };
        foreach (var gallery in AllGalleries())
            gallery.AddHandler(KeyDownEvent, (_, e) => ChoiceGallery_PreviewKeyDown(gallery, e), RoutingStrategies.Tunnel);
    }

    private static void ShowControl(Control control, bool visible) => control.IsVisible = visible;
    private static bool IsShown(Control control) => control.IsVisible;
    private void SetPreview(IImage? image) => Avatar.Source = image;
    private static DispatcherOperation Defer(Action action) => Dispatcher.UIThread.InvokeAsync(action);

    private void FilterCards(string query)
    {
        var current = MiiList.SelectedItem;
        var visible = _miiCards.Where(c => c.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        MiiList.ItemsSource = visible;
        if (current is MiiCard card && visible.Contains(card)) MiiList.SelectedItem = card;
    }

    private Task<bool> AskAsync(string title, string message) =>
        Owner is { } owner ? ConfirmWindow.Ask(owner, title, message) : Task.FromResult(false);

    public Task<bool> CanLeaveAsync() => !HasDraft ? Task.FromResult(true) :
        AskAsync("Mii draft", "Discard unsaved Mii changes and leave this session?");

    private Task TellAsync(string title, string message)
    {
        if (Owner is { } owner) return ConfirmWindow.Inform(owner, title, message);
        StatusChanged?.Invoke(title + " · " + message);
        return Task.CompletedTask;
    }

    private async Task<byte[]?> PickRecordAsync()
    {
        if (Owner is not { } owner) return null;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import exact Mii record",
            FileTypeFilter = [new FilePickerFileType("Mii records") { Patterns = ["*.mii", "*.miigx"] }, FilePickerFileTypes.All]
        });
        if (files.Count == 0) return null;
        using var file = files[0];
        await using var input = await file.OpenReadAsync();
        return ReadRecord(input);
    }

    private async Task<bool> SaveFileAsync(string title, string name, byte[] bytes)
    {
        if (Owner is not { } owner) return false;
        using var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title, SuggestedFileName = name, ShowOverwritePrompt = true
        });
        if (file == null) return false;
        await using var output = await file.OpenWriteAsync();
        if (output.CanSeek) output.SetLength(0);
        await output.WriteAsync(bytes);
        return true;
    }

    private void ConfigureAdjustments(MiiTargetKind kind)
    {
        _adjustments.Clear();
        BodyAdjustments.Children.Clear();
        EyesAdjustments.Children.Clear();
        DetailsAdjustments.Children.Clear();
        foreach (var field in MiiAdjustment.For(kind))
        {
            var panel = field.Section switch
            {
                "Body" => BodyAdjustments, "Eyes" => EyesAdjustments, _ => DetailsAdjustments
            };
            var slider = new Slider
            {
                Minimum = field.Minimum, Maximum = field.Maximum, TickFrequency = 1,
                IsSnapToTickEnabled = true, SmallChange = 1, Margin = new Thickness(0, 3, 0, 12)
            };
            AutomationProperties.SetName(slider, field.Label);
            var row = new DockPanel();
            var value = new TextBlock { Text = slider.Value.ToString("0") };
            DockPanel.SetDock(value, Dock.Right);
            row.Children.Add(value);
            row.Children.Add(new TextBlock { Text = field.Label });
            panel.Children.Add(row);
            panel.Children.Add(slider);
            slider.ValueChanged += (_, e) =>
            {
                value.Text = slider.Value.ToString("0");
                ShapeChanged(slider, e);
            };
            _adjustments.Add((field, slider));
        }
    }

    private static bool IsActiveGallery(ListBox gallery) => gallery.IsEffectivelyVisible;

    // Steam Input can send keys, while GamepadPump supplies direct joystick actions.
    // Use the same selected card, part and slider controls for both input paths.
    public bool HandlePad(PadAction action)
    {
        if (IsWorking) return true;
        if (action == PadAction.Back) return false;
        if (action is PadAction.PrevTab or PadAction.NextTab)
        {
            var count = PartsBox.Items.Count;
            if (count == 0) return true;
            PartsBox.SelectedIndex = (PartsBox.SelectedIndex + count + (action == PadAction.NextTab ? 1 : -1)) % count;
            AllGalleries().FirstOrDefault(IsActiveGallery)?.Focus();
            return true;
        }

        var controls = new List<Control> { TargetBox, DatabasePathBox, RefreshBtn, MiiQuery, MiiList,
            CreateBtn, DeleteBtn, NameBox, MaleRadio, FemaleRadio, RandomizeBtn, DuplicateBtn, UndoBtn, RedoBtn, PartsBox };
        controls.AddRange(AllGalleries());
        controls.AddRange(_adjustments.Select(pair => pair.Slider));
        controls.AddRange([HairFlipBox, SaveBtn, DiscardBtn, TransferPanel, BackupBtn, ExportBtn,
            ExportDatabaseBtn, ImportBtn, BackupBox, RestoreBtn, UnknownProcessBox]);
        var enabled = controls.Where(c => c.IsEffectivelyVisible && c.IsEffectivelyEnabled).ToList();
        if (enabled.Count == 0) return true;
        var index = enabled.FindLastIndex(c => c.IsKeyboardFocusWithin);
        var current = index < 0 ? null : enabled[index];
        if (current == null || action == PadAction.Menu)
        {
            var next = enabled[(index + 1) % enabled.Count];
            next.Focus();
            next.BringIntoView();
            return true;
        }

        var key = action switch
        {
            PadAction.Left => Key.Left, PadAction.Right => Key.Right,
            PadAction.Up => Key.Up, PadAction.Down => Key.Down, _ => Key.None
        };
        var delta = action is PadAction.Left or PadAction.Up ? -1 : 1;
        if (action == PadAction.Confirm)
        {
            switch (current)
            {
                case CheckBox check: check.IsChecked = check.IsChecked != true; ShapeChanged(check, new RoutedEventArgs()); break;
                case RadioButton radio: radio.IsChecked = true; break;
                case Expander expander: expander.IsExpanded = !expander.IsExpanded; break;
                case Button button: button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); break;
                default: return HandlePad(PadAction.Menu);
            }
            return true;
        }
        if (current is ListBox gallery && gallery != MiiList)
            return MoveChoice(gallery, key);
        if (current is ListBox list && action is PadAction.Up or PadAction.Down && list.ItemCount > 0)
        {
            list.SelectedIndex = Math.Clamp(list.SelectedIndex + delta, 0, list.ItemCount - 1);
            list.ScrollIntoView(list.SelectedIndex);
        }
        else if (current is ComboBox box && action is PadAction.Left or PadAction.Right && box.ItemCount > 0)
            box.SelectedIndex = Math.Clamp(box.SelectedIndex + delta, 0, box.ItemCount - 1);
        else if (current is Slider slider && action is PadAction.Left or PadAction.Right)
            slider.Value = Math.Clamp(slider.Value + delta, slider.Minimum, slider.Maximum);
        else
        {
            var next = enabled[(index + delta + enabled.Count) % enabled.Count];
            next.Focus();
            next.BringIntoView();
        }
        return true;
    }

    private static IImage CropFace(IImage source)
    {
        if (source is not Bitmap bitmap) return source;
        var size = bitmap.PixelSize;
        var w = Math.Max(1, size.Width * 2 / 3);
        return new CroppedBitmap(bitmap, new PixelRect((size.Width - w) / 2, size.Height / 10,
            w, Math.Max(1, size.Height * 2 / 3)));
    }
}
